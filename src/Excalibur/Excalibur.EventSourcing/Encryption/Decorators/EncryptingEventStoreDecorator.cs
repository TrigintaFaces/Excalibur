// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Diagnostics.CodeAnalysis;

using Excalibur.Compliance;
using Excalibur.Compliance.Configuration;
using Excalibur.Compliance.CryptoShredding;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Decorators;

using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Encryption.Decorators;

/// <summary>
/// Decorates an <see cref="IEventStore"/> with transparent field-level encryption.
/// </summary>
/// <remarks>
/// <para>
/// This decorator provides mixed-mode read support during encryption migration.
/// On reads, it uses <see cref="EncryptedData.IsFieldEncrypted(byte[])"/> to detect encrypted data
/// and decrypts only when needed, allowing seamless handling of both plaintext and encrypted events.
/// </para>
/// <para>
/// On writes, the behavior is controlled by <see cref="EncryptionMode"/>:
/// <list type="bullet">
/// <item><see cref="EncryptionMode.EncryptAndDecrypt"/>: Encrypt all event data</item>
/// <item><see cref="EncryptionMode.EncryptNewDecryptAll"/>: Encrypt with primary provider</item>
/// <item><see cref="EncryptionMode.DecryptOnlyWritePlaintext"/>: Write plaintext (migration mode)</item>
/// <item><see cref="EncryptionMode.DecryptOnlyReadOnly"/>: Reject writes</item>
/// <item><see cref="EncryptionMode.Disabled"/>: Pass through without transformation</item>
/// </list>
/// </para>
/// <para>
/// Both append entry points validate stream identifiers and required arguments before encryption or
/// storage access. With valid arguments, pre-cancelled calls stop before personal fields are mutated,
/// including when encryption is disabled or the store is configured read-only.
/// </para>
/// </remarks>
public sealed class EncryptingEventStoreDecorator : IsolatingEventStoreDecorator, IEventStoreErasure
{
	private readonly IEventStore _inner;
	private readonly IEncryptionProviderRegistry _registry;
	private readonly IOptions<EncryptionOptions> _options;
	private readonly SubjectFieldCryptor _subjectFieldCryptor;
	private readonly IEventSerializer _eventSerializer;
	/// <summary>
	/// Resolves the tenant of the operation in flight. Consulted PER CALL, never captured.
	/// </summary>
	/// <remarks>
	/// The AES-GCM provider binds this into the Additional Authenticated Data, and its own comment
	/// names cross-tenant decryption as the thing that prevents. Stamping it once at construction from
	/// a process-wide option made every record in a multi-tenant host carry the SAME tenant, so the
	/// component advertised as the cross-tenant control contributed nothing on exactly the paths that
	/// encrypt stored data. A construction-time context cannot carry a per-operation value, so the
	/// cached field is removed rather than corrected -- a constant stamp now has nowhere to live.
	/// </remarks>
	private readonly ITenantContext _tenantContext;

	/// <summary>
	/// Initializes a new instance of the <see cref="EncryptingEventStoreDecorator"/> class.
	/// </summary>
	/// <param name="inner">The underlying event store to decorate.</param>
	/// <param name="registry">The encryption provider registry for multi-provider support.</param>
	/// <param name="subjectFieldCryptor">
	/// The per-subject field encryptor that protects <c>[PersonalData]</c> fields of a data-subject event under the
	/// subject's own key, so destroying that key crypto-shreds only that subject's personal fields (GDPR erasure).
	/// </param>
	/// <param name="eventSerializer">
	/// The event serializer used to resolve an event's runtime type from its stored name and to materialize its
	/// payload, so personal fields can be encrypted before append and decrypted on load. It must be the host's
	/// serializer, the one that encoded the payloads this decorator receives.
	/// </param>
	/// <param name="options">The encryption configuration options.</param>
	/// <param name="tenantContext">
	/// Resolves the tenant each operation runs as, so the AAD binds the DATA's tenant rather than a
	/// process-wide constant. Required: a single-tenant host receives the framework's single-tenant default.
	/// </param>
	public EncryptingEventStoreDecorator(
		IEventStore inner,
		IEncryptionProviderRegistry registry,
		SubjectFieldCryptor subjectFieldCryptor,
		IEventSerializer eventSerializer,
		IOptions<EncryptionOptions> options,
		ITenantContext tenantContext)
		: base(inner)
	{
		_inner = Inner;
		_registry = registry ?? throw new ArgumentNullException(nameof(registry));
		_subjectFieldCryptor = subjectFieldCryptor ?? throw new ArgumentNullException(nameof(subjectFieldCryptor));
		_eventSerializer = eventSerializer ?? throw new ArgumentNullException(nameof(eventSerializer));
		_options = options ?? throw new ArgumentNullException(nameof(options));
		_tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
	}

	/// <inheritdoc/>
	public override async ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		var events = await _inner.LoadAsync(aggregateId, aggregateType, cancellationToken).ConfigureAwait(false);
		return await DecryptEventsAsync(events, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public override async ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(
		string aggregateId,
		string aggregateType,
		long fromVersion,
		CancellationToken cancellationToken)
	{
		var events = await _inner.LoadAsync(aggregateId, aggregateType, fromVersion, cancellationToken).ConfigureAwait(false);
		return await DecryptEventsAsync(events, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public override async ValueTask<AppendResult> AppendAsync(
		string aggregateId,
		string aggregateType,
		IEnumerable<EventData> events,
		long expectedVersion,
		CancellationToken cancellationToken)
	{
		ValidateAppendArguments(aggregateId, aggregateType, events);
		cancellationToken.ThrowIfCancellationRequested();
		var mode = _options.Value.Mode;

		if (mode == EncryptionMode.DecryptOnlyReadOnly)
		{
			throw new InvalidOperationException(
				Resources.Encryption_ReadOnlyEventStore);
		}

		if (mode is EncryptionMode.Disabled or EncryptionMode.DecryptOnlyWritePlaintext)
		{
			return await _inner.AppendAsync(aggregateId, aggregateType, events, expectedVersion, cancellationToken)
				.ConfigureAwait(false);
		}

		// EncryptAndDecrypt / EncryptNewDecryptAll: encrypt the personal fields of each serialized event
		// before writing.
		var encryptedEvents = await EncryptEventsAsync(events, aggregateType, cancellationToken).ConfigureAwait(false);
		return await _inner.AppendAsync(aggregateId, aggregateType, encryptedEvents, expectedVersion, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Erasure tombstones the stored event rows and is orthogonal to field encryption: the erase operates on the
	/// rows this decorator wrote through its inner store, so it forwards to the inner store's erasure capability
	/// unchanged. (Per-subject crypto-shredding — destroying a subject's key so their <c>[PersonalData]</c> fields
	/// decrypt to a tombstone — is a separate GDPR mechanism handled on the read path, not by this tombstoning erase.)
	/// </remarks>
	public override Task<int> EraseEventsAsync(
		string aggregateId,
		string aggregateType,
		Guid erasureRequestId,
		CancellationToken cancellationToken)
		=> RequireInnerErasure().EraseEventsAsync(aggregateId, aggregateType, erasureRequestId, cancellationToken);

	/// <inheritdoc/>
	public override Task<bool> IsErasedAsync(
		string aggregateId,
		string aggregateType,
		CancellationToken cancellationToken)
		=> RequireInnerErasure().IsErasedAsync(aggregateId, aggregateType, cancellationToken);

	private static void ValidateAppendArguments(string aggregateId, string aggregateType, IEnumerable<EventData> events)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		ArgumentNullException.ThrowIfNull(events);
	}

	private async ValueTask<IReadOnlyList<EventData>> EncryptEventsAsync(
		IEnumerable<EventData> events,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		// Per-subject field encryption: encrypt each [PersonalData] field of a data-subject event under that
		// subject's own key BEFORE the inner store writes it, so the bytes reach the store with the subject's
		// personal fields already ciphertext ("at rest"), and destroying the subject's key renders only that
		// subject's fields unrecoverable (GDPR crypto-shred) while non-personal structure stays readable.
		// Validate the complete owned batch before key access or field encryption. The inner store
		// rejects duplicate identities too, but reaching it after encryption is already too late.
		var result = events.ToList();
		var identities = result.Count > 1 ? new HashSet<string>(StringComparer.Ordinal) : null;
		foreach (var evt in result)
		{
			ArgumentNullException.ThrowIfNull(evt);
			if (identities is not null && !identities.Add(evt.EventId))
			{
				throw new ArgumentException("An append requires distinct event identifiers.", nameof(events));
			}
		}

		cancellationToken.ThrowIfCancellationRequested();
		for (var index = 0; index < result.Count; index++)
		{
			result[index] = await EncryptSubjectFieldsAsync(result[index], aggregateType, cancellationToken).ConfigureAwait(false);
		}

		return result;
	}

	private async ValueTask<EventData> EncryptSubjectFieldsAsync(
		EventData evt,
		string aggregateType,
		CancellationToken cancellationToken)
	{
		// A resolution failure propagates rather than passing the event through: an event this decorator
		// cannot inspect may carry personal data, and writing it unencrypted would silently defeat the
		// decorator's purpose.
		var eventType = _eventSerializer.ResolveType(evt.EventType);

		// Byte-identical passthrough for a type declaring no [PersonalData] members: there is nothing to
		// encrypt, and the decision is a cached property of the type. The question is whether the type
		// carries the attribute AT ALL, not whether a member is encryptable: a type whose only personal
		// member cannot be encrypted must still reach the cryptor, which is what refuses it.
		if (!SubjectFieldCryptor.DeclaresPersonalData(eventType))
		{
			return evt;
		}

		var domainEvent = _eventSerializer.DeserializeEvent(evt.Data.ToArray(), eventType);

		// The aggregate type is what decides WHICH key protects these fields. An aggregate type under a
		// declared erasure retention must survive an erasure of the subject and stay readable, so its
		// fields are protected by a key of that type's own rather than by the subject key the erasure
		// destroys. Every other type resolves to the subject key. An event with no [DataSubjectId] is left
		// untouched by the cryptor.
		await _subjectFieldCryptor.EncryptFieldsAsync(domainEvent, aggregateType, cancellationToken)
			.ConfigureAwait(false);

		// A type the host declared as stored unencrypted, with no member that can be encrypted: nothing was
		// changed, so the caller's bytes are written as they came rather than a re-serialization of them.
		if (!SubjectFieldCryptor.HasPersonalDataFields(eventType))
		{
			return evt;
		}

		return new EventData(evt.EventId, evt.EventType, evt.OccurredAt, _eventSerializer.SerializeEvent(domainEvent), evt.Metadata);
	}

	private static EncryptedData DeserializeEncryptedData(byte[] data)
	{
		// Validate legacy or versioned EXCR framing, then retain this reader's JSON policy.
		var envelopeData = EncryptedData.UnwrapEnvelope(data);
		return System.Text.Json.JsonSerializer.Deserialize(
			   envelopeData,
			   EventSourcingEncryptionJsonContext.Default.EncryptedData)
			   ?? throw new EncryptionException(
				   Resources.Encryption_FailedToDeserializeEncryptedDataEnvelope);
	}

	private async ValueTask<IReadOnlyList<StoredEvent>> DecryptEventsAsync(
		IReadOnlyList<StoredEvent> events,
		CancellationToken cancellationToken,
		EncryptionContext? boundContext = null,
		EncryptionMode? boundMode = null)
	{
		var mode = boundMode ?? _options.Value.Mode;

		if (mode == EncryptionMode.Disabled)
		{
			return events;
		}

		var results = new List<StoredEvent>(events.Count);

		foreach (var evt in events)
		{
			cancellationToken.ThrowIfCancellationRequested();
			// Erasure markers may retain replacement payload bytes. Neither those nor their metadata
			// require keys or type resolution; preserve the marker exactly as the store returned it.
			if (evt.EventData is null || ErasedEventMarker.IsErased(evt.EventType))
			{
				results.Add(evt);
				continue;
			}

			// 1. Legacy whole-blob decrypt (mixed-mode migration: data written by the whole-blob provider path).
			var decryptedEventData = await TryDecryptFieldAsync(evt.EventData, cancellationToken, boundContext).ConfigureAwait(false);
			var decryptedMetadata = evt.Metadata is not null
				? await TryDecryptFieldAsync(evt.Metadata, cancellationToken, boundContext).ConfigureAwait(false)
				: null;

			var current = ReferenceEquals(decryptedEventData, evt.EventData) && ReferenceEquals(decryptedMetadata, evt.Metadata)
				? evt
				: evt with { EventData = decryptedEventData, Metadata = decryptedMetadata };

			// 2. Per-subject field decrypt: materialize the domain event and decrypt its [PersonalData] fields under
			// the subject's key. A field whose subject key was destroyed decrypts to a null tombstone, leaving the
			// rest of the event intact (so the aggregate still loads after erasure).
			current = await DecryptSubjectFieldsAsync(current, cancellationToken).ConfigureAwait(false);

			results.Add(current);
		}

		return results;
	}

	private async ValueTask<StoredEvent> DecryptSubjectFieldsAsync(StoredEvent stored, CancellationToken cancellationToken)
	{
		if (stored.EventData is null)
		{
			return stored;
		}

		Type eventType;
		try
		{
			eventType = _eventSerializer.ResolveType(stored.EventType);
		}
		catch (UnknownEventTypeException)
		{
			// An event whose type name is not registered was not written through this decorator's
			// field-encryption path, so there is nothing here to decrypt and it is returned unchanged.
			// Only THIS outcome is swallowed: a decryption or deserialization fault on a KNOWN type is a
			// real failure and must surface, not be handed back to the caller as if it were untouched data.
			return stored;
		}

		// Byte-identical passthrough. An event type declaring no [PersonalData] members has nothing to
		// decrypt, and materializing it only to re-emit it would hand the caller bytes that are merely
		// EQUIVALENT to the stored ones: property order, string escaping, and number and date formatting all
		// differ between the stored form and a re-serialization. A consumer that hashes, signs, compares or
		// diffs the stored payload reads that difference as tampering. The decision is a property of the
		// TYPE and the plan behind it is cached, so this is a dictionary lookup, not a per-event walk.
		if (!SubjectFieldCryptor.HasPersonalDataFields(eventType))
		{
			return stored;
		}

		var domainEvent = _eventSerializer.DeserializeEvent(stored.EventData, eventType);

		await _subjectFieldCryptor.DecryptFieldsAsync(domainEvent, stored.TenantId, cancellationToken).ConfigureAwait(false);

		var reserialized = _eventSerializer.SerializeEvent(domainEvent);
		return stored with { EventData = reserialized };
	}

	private async ValueTask<byte[]> TryDecryptFieldAsync(byte[] data, CancellationToken cancellationToken,
		EncryptionContext? boundContext = null)
	{
		if (!EncryptedData.IsFieldEncrypted(data))
		{
			return data;
		}

		var encryptedData = DeserializeEncryptedData(data);
		var provider = _registry.FindDecryptionProvider(encryptedData)
					   ?? throw new EncryptionException(
						   Resources.Encryption_NoProviderCanDecrypt);

		return await provider.DecryptAsync(encryptedData, boundContext ?? CurrentEncryptionContext(), cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Wraps a capability of the decorated store so events still pass through encryption on their way to it.
	/// </summary>
	/// <param name="serviceType">The capability interface being resolved.</param>
	/// <returns>An encrypting view over the capability, or <see langword="null"/> when the inner store lacks it.</returns>
	/// <remarks>
	/// The transactional append is an append: handing it over unwrapped would write the caller's events to
	/// the store in plaintext, through the very object that exists to prevent that. The view therefore
	/// applies the same encryption the ordinary append path applies, and honours the same modes.
	/// </remarks>
	protected override object? WrapCapability(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		if (serviceType == typeof(IEventStoreStreamReader)
			&& Inner.GetService(serviceType) is IEventStoreStreamReader reader)
		{
			return new EncryptingStreamReader(this, reader);
		}

		if (serviceType == typeof(ITransactionalEventStore)
			&& Inner.GetService(typeof(ITransactionalEventStore)) is ITransactionalEventStore transactional)
		{
			return new EncryptingTransactionalView(this, transactional);
		}

		return null;
	}

	private void RequirePartition(KeyedTenantPartition tenant, string aggregateId, string aggregateType,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
		ArgumentException.ThrowIfNullOrWhiteSpace(aggregateType);
		cancellationToken.ThrowIfCancellationRequested();
		if (!KeyedTenantPartition.FromContext(_tenantContext).Equals(tenant))
		{
			throw new InvalidOperationException("The requested stream is outside the reader's authorized tenant.");
		}
		cancellationToken.ThrowIfCancellationRequested();
	}

	private sealed class EncryptingStreamReader(EncryptingEventStoreDecorator outer, IEventStoreStreamReader inner)
		: IEventStoreStreamReader
	{
		public ValueTask<long> GetHeadAsync(KeyedTenantPartition tenant, string aggregateId, string aggregateType,
			CancellationToken cancellationToken)
		{
			outer.RequirePartition(tenant, aggregateId, aggregateType, cancellationToken);
			return inner.GetHeadAsync(tenant, aggregateId, aggregateType, cancellationToken);
		}

		public async ValueTask<IReadOnlyList<StoredEvent>> LoadPageAsync(KeyedTenantPartition tenant, string aggregateId,
			string aggregateType, long afterVersion, int maxCount, CancellationToken cancellationToken)
		{
			ArgumentOutOfRangeException.ThrowIfLessThan(afterVersion, -1);
			ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
			outer.RequirePartition(tenant, aggregateId, aggregateType, cancellationToken);
			var options = outer._options.Value;
			var mode = options.Mode;
			var context = new EncryptionContext
			{
				TenantId = tenant.TenantId,
				Purpose = options.DefaultPurpose,
				RequireFipsCompliance = options.RequireFipsCompliance,
			};
			cancellationToken.ThrowIfCancellationRequested();
			var events = await inner.LoadPageAsync(tenant, aggregateId, aggregateType, afterVersion, maxCount, cancellationToken)
				.ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();

			// Validate the entire page before any key access, including when transformation is disabled.
			var count = events.Count;
			if (count < 0 || count > maxCount)
			{
				throw new InvalidOperationException("The stream reader exceeded the requested page bound.");
			}
			// IReadOnlyList does not guarantee immutable membership. A decrypt callback must not swap
			// a later row after validation and thereby send an unvalidated owner to a key provider.
			var page = new StoredEvent[count];
			for (var index = 0; index < page.Length; index++)
			{
				page[index] = events[index];
			}
			var cursor = afterVersion;
			foreach (var row in page)
			{
				if (row is null || cursor == long.MaxValue || row.Version != cursor + 1
					|| !string.Equals(row.TenantId, tenant.TenantId, StringComparison.Ordinal)
					|| !string.Equals(row.AggregateId, aggregateId, StringComparison.Ordinal)
					|| !string.Equals(row.AggregateType, aggregateType, StringComparison.Ordinal))
				{
					throw new InvalidOperationException("The stream reader returned a noncontiguous page or a different stream identity.");
				}
				cursor = row.Version;
			}
			return await outer.DecryptEventsAsync(page, cancellationToken, context, mode).ConfigureAwait(false);
		}
	}

	private sealed class EncryptingTransactionalView(
		EncryptingEventStoreDecorator outer,
		ITransactionalEventStore capability)
		: EventStoreCapabilityView(outer), ITransactionalEventStore
	{
		public async ValueTask<AppendResult> AppendWithOutboxStagingAsync(
			string aggregateId,
			string aggregateType,
			IEnumerable<EventData> events,
			long expectedVersion,
			Func<IDbTransaction, CancellationToken, ValueTask> stageOutbox,
			CancellationToken cancellationToken)
		{
			ValidateAppendArguments(aggregateId, aggregateType, events);
			ArgumentNullException.ThrowIfNull(stageOutbox);
			cancellationToken.ThrowIfCancellationRequested();
			var mode = outer._options.Value.Mode;

			if (mode == EncryptionMode.DecryptOnlyReadOnly)
			{
				throw new InvalidOperationException(Resources.Encryption_ReadOnlyEventStore);
			}

			var toAppend = mode is EncryptionMode.Disabled or EncryptionMode.DecryptOnlyWritePlaintext
				? events
				: await outer.EncryptEventsAsync(events, aggregateType, cancellationToken).ConfigureAwait(false);

			return await capability.AppendWithOutboxStagingAsync(
				aggregateId, aggregateType, toAppend, expectedVersion, stageOutbox, cancellationToken)
				.ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Builds the encryption context for the operation in flight, binding the tenant it is running as.
	/// </summary>
	/// <remarks>
	/// Ordinary loads resolve the required tenant context here. Bounded reads instead pass an explicit
	/// context captured from their authorized partition before storage is invoked.
	/// </remarks>
	private EncryptionContext CurrentEncryptionContext() => new()
	{
		Purpose = _options.Value.DefaultPurpose,
		TenantId = _tenantContext.TenantId,
		RequireFipsCompliance = _options.Value.RequireFipsCompliance
	};
}
