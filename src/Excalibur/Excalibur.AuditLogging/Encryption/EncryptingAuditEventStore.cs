// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;

using Excalibur.Compliance;

using Microsoft.Extensions.Options;

namespace Excalibur.AuditLogging.Encryption;

/// <summary>
/// Delegating decorator that encrypts sensitive fields on audit events before storage
/// and decrypts them on retrieval.
/// </summary>
/// <remarks>
/// <para>
/// This decorator wraps any <see cref="IAuditStore"/> implementation and transparently
/// encrypts/decrypts configurable fields (ActorId, IpAddress, Reason, UserAgent) using
/// the registered <see cref="IEncryptionProvider"/>.
/// </para>
/// <para>
/// Encrypted fields are stored as Base64-encoded <see cref="EncryptedData"/> JSON,
/// preserving all key metadata needed for decryption. The original field format
/// is restored on retrieval via <see cref="GetByIdAsync"/> and <see cref="QueryAsync"/>.
/// </para>
/// <para>
/// Fields that are <see langword="null"/> or empty are not encrypted.
/// </para>
/// <para>
/// <b>An encrypted field is not searchable unless the store keeps an index for it, and this decorator says
/// so rather than answering nothing.</b> The cipher beneath is randomized authenticated encryption, so two
/// records holding the same value hold different ciphertext, and a server-side <c>=</c> against the caller's
/// plaintext matches no row. A query naming such a field is therefore refused with
/// <see cref="NotSupportedException"/> naming the field — never served as an empty result set, which an
/// operator would read as "this actor did nothing" when the records are present and merely unmatchable.
/// </para>
/// <para>
/// The SQL Server and Postgres audit stores keep an actor index: a keyed HMAC-SHA256 of the plaintext actor
/// id, per tenant, in its own column. Over those stores the decorator hands the store the plaintext actor
/// with the encrypted record, and an <see cref="AuditQuery.ActorId"/> filter is served through the index.
/// The index reveals which rows share an actor within a tenant, never which actor.
/// </para>
/// <para>
/// The choice is per field and belongs to the consumer, the same shape a database engine offers when it
/// distinguishes a deterministically-encrypted column (searchable, and equal values are visibly equal to
/// anyone holding the ciphertext) from a randomized one (not searchable, and queries against it fail).
/// Turning off <see cref="AuditEncryptionOptions.EncryptActorId"/> or
/// <see cref="AuditEncryptionOptions.EncryptIpAddress"/> stores that field in the clear and restores the
/// filter; leaving it on keeps the field unreadable at rest at the cost of not being able to filter on it.
/// </para>
/// </remarks>
public sealed class EncryptingAuditEventStore : IAuditStore, Excalibur.Dispatch.IStoreDecorator
{
	/// <inheritdoc />
	object Excalibur.Dispatch.IStoreDecorator.InnerStore => _inner;

	/// <summary>
	/// Every <see cref="AuditQuery"/> term this decorator can render unservable, paired with the option
	/// that decides it and the option's name for the message.
	/// </summary>
	/// <remarks>
	/// One table drives both the refusal and what it says, so a field cannot become encrypted in one place
	/// and stay silently filterable in another. A field that is encryptable but carries no
	/// <see cref="AuditQuery"/> term — Reason, UserAgent — has no row here, because there is no filter over
	/// it that could quietly miss.
	/// </remarks>
	private static readonly (string Field, string Option, Func<AuditEncryptionOptions, bool> Encrypted, Func<AuditQuery, string?> Term)[] SearchableEncryptedFields =
	[
		(nameof(AuditQuery.ActorId),
			nameof(AuditEncryptionOptions.EncryptActorId),
			static o => o.EncryptActorId,
			static q => q.ActorId),
		(nameof(AuditQuery.IpAddress),
			nameof(AuditEncryptionOptions.EncryptIpAddress),
			static o => o.EncryptIpAddress,
			static q => q.IpAddress),
	];

	private readonly IAuditStore _inner;
	private readonly IEncryptionProvider _encryption;
	private readonly AuditEncryptionOptions _options;
	private readonly Excalibur.Dispatch.ITenantContext _tenantContext;

	/// <summary>
	/// Initializes a new instance of the <see cref="EncryptingAuditEventStore"/> class that encrypts an event naming
	/// no tenant under the ambient tenant, the same tenant the inner store records it under.
	/// </summary>
	/// <remarks>
	/// The context is required, because the tenant is part of the associated data: it must be the context the inner
	/// store resolves, so a value is encrypted under the tenant its row is recorded under. Pass the container's
	/// <see cref="Excalibur.Dispatch.ITenantContext"/>; a single-tenant host has the framework default.
	/// </remarks>
	/// <param name="inner">The inner audit store to delegate to.</param>
	/// <param name="encryption">The encryption provider.</param>
	/// <param name="options">The encryption options controlling which fields are encrypted.</param>
	/// <param name="tenantContext">The tenant context the inner store resolves.</param>
	public EncryptingAuditEventStore(
		IAuditStore inner,
		IEncryptionProvider encryption,
		IOptions<AuditEncryptionOptions> options,
		Excalibur.Dispatch.ITenantContext tenantContext)
	{
		_tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
		_inner = inner ?? throw new ArgumentNullException(nameof(inner));
		_encryption = encryption ?? throw new ArgumentNullException(nameof(encryption));
		ArgumentNullException.ThrowIfNull(options);
		_options = options.Value;
	}

	/// <summary>
	/// Forwards capability resolution to the wrapped store so that optional capabilities — including
	/// durability (<see cref="IDurableAuditStore"/>) — remain discoverable through this decorator.
	/// </summary>
	/// <param name="serviceType"> The capability interface to resolve. </param>
	/// <returns> The capability from the wrapped store, or <see langword="null"/> when unavailable. </returns>
	/// <remarks>
	/// A decorator that did not forward would silently disable every capability of the store it wraps —
	/// a durable store behind encryption would report as non-durable. This forward keeps the chain transparent.
	/// </remarks>
	object? IServiceProvider.GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		// Re-indexing behind encryption must decrypt each actor id first, so the maintenance capability is this
		// decorator's own, not the store's (which would index the ciphertext).
		if (serviceType == typeof(IAuditActorIndexMaintenance) && _options.EncryptActorId && ActorIndexedStore is { } indexed)
		{
			return new AuditActorReindexer(indexed, ReadActorForIndexAsync);
		}

		return _inner.GetService(serviceType);
	}

	/// <inheritdoc />
	public async Task<AuditEventId> StoreAsync(AuditEvent auditEvent, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(auditEvent);

		// The tenant is in the associated data, so it must be the one the row will carry. A tenanted store records an
		// event that names no tenant under the ambient one; encrypting it under "no tenant" would make every field
		// this decorator wrote fail authentication on the way back out.
		var ambient = Excalibur.Dispatch.TenantScope.FromContext(_tenantContext).TenantId;
		if (string.IsNullOrWhiteSpace(auditEvent.TenantId)
			&& !string.Equals(ambient, Excalibur.Dispatch.TenantScope.UntenantedSentinel, StringComparison.Ordinal))
		{
			auditEvent = auditEvent with { TenantId = ambient };
		}

		var encrypted = await EncryptFieldsAsync(auditEvent, cancellationToken).ConfigureAwait(false);

		// A store that keeps an actor index is handed the plaintext actor beside the encrypted record, so the index
		// is computed from the value a lookup will name rather than from ciphertext that differs on every write.
		if (_options.EncryptActorId && ActorIndexedStore is { } indexed)
		{
			return await indexed.StoreAsync(encrypted, auditEvent.ActorId, cancellationToken).ConfigureAwait(false);
		}

		return await _inner.StoreAsync(encrypted, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<AuditEvent?> GetByIdAsync(string eventId, CancellationToken cancellationToken)
	{
		var result = await _inner.GetByIdAsync(eventId, cancellationToken).ConfigureAwait(false);
		if (result is null)
		{
			return null;
		}

		return await DecryptFieldsAsync(result, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	/// <exception cref="NotSupportedException">
	/// Thrown when <paramref name="query"/> filters on a field this decorator encrypts. Such a filter
	/// cannot be served and would otherwise return an empty result set indistinguishable from "no such
	/// events". See the remarks on <see cref="EncryptingAuditEventStore"/>.
	/// </exception>
	public async Task<AuditPage> QueryAsync(AuditQuery query, CancellationToken cancellationToken)
	{
		EnsureEveryFilterIsServable(query);
		await EnsureActorLookupIsCompleteAsync(query, cancellationToken).ConfigureAwait(false);

		var page = await _inner.QueryAsync(query, cancellationToken).ConfigureAwait(false);

		// RETURN THE PAGE, NOT AN EMPTY LIST. An empty page may still carry a continuation token -- the
		// inner store may have examined a stretch of its range holding nothing it could return -- so
		// substituting a fresh empty result here would drop the token and end the caller's enumeration
		// early. There is nothing to decrypt, which is not the same as nothing to say.
		if (page.Records.Count == 0)
		{
			return page;
		}

		var decrypted = new List<AuditEvent>(page.Records.Count);
		foreach (var evt in page.Records)
		{
			decrypted.Add(await DecryptFieldsAsync(evt, cancellationToken).ConfigureAwait(false));
		}

		// `with` rather than a new page: the token is this enumeration's and must survive decryption.
		return page with { Records = decrypted };
	}

	/// <inheritdoc />
	/// <exception cref="NotSupportedException">
	/// Thrown on the same terms as <see cref="QueryAsync"/>. A count is the more dangerous of the two to
	/// answer wrongly: an unservable filter would report zero, and a zero carries no hint that anything
	/// was withheld.
	/// </exception>
	public async Task<long> CountAsync(AuditQuery query, CancellationToken cancellationToken)
	{
		EnsureEveryFilterIsServable(query);
		await EnsureActorLookupIsCompleteAsync(query, cancellationToken).ConfigureAwait(false);

		return await _inner.CountAsync(query, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public Task<AuditIntegrityResult> VerifyChainIntegrityAsync(
		DateTimeOffset startDate,
		DateTimeOffset endDate,
		CancellationToken cancellationToken)
	{
		return _inner.VerifyChainIntegrityAsync(startDate, endDate, cancellationToken);
	}

	/// <inheritdoc />
	public async Task<AuditEvent?> GetLastEventAsync(CancellationToken cancellationToken)
	{
		var result = await _inner.GetLastEventAsync(cancellationToken).ConfigureAwait(false);
		if (result is null)
		{
			return null;
		}

		return await DecryptFieldsAsync(result, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Refuses a query that filters on a field this decorator encrypts, before it reaches the store.
	/// </summary>
	/// <param name="query">The query to check.</param>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="query"/> is null.</exception>
	/// <exception cref="NotSupportedException">
	/// Thrown when a filtered field is encrypted at rest, naming the field and the option that governs it.
	/// </exception>
	/// <remarks>
	/// This runs on the way in, not on the way out, so the caller learns the filter could not be honoured
	/// instead of receiving a result set that was silently unfilterable. Both read members route through
	/// here; a member that did not would reintroduce the empty answer on its own path.
	/// </remarks>
	private void EnsureEveryFilterIsServable(AuditQuery query)
	{
		ArgumentNullException.ThrowIfNull(query);

		foreach (var (field, option, encrypted, term) in SearchableEncryptedFields)
		{
			if (!encrypted(_options) || string.IsNullOrEmpty(term(query)))
			{
				continue;
			}

			// An actor filter over a store that keeps the actor index is served through that index, by the
			// plaintext the caller supplied.
			if (string.Equals(field, nameof(AuditQuery.ActorId), StringComparison.Ordinal) && ActorIndexedStore is not null)
			{
				continue;
			}

			throw new NotSupportedException(
				$"The audit store cannot filter by '{field}' because that field is encrypted at rest. "
				+ "Encryption here is randomized, so two records holding the same value hold different "
				+ "ciphertext and no comparison against the plaintext you supplied can match either of "
				+ "them. Answering this query would return an empty result set that reads as 'no such "
				+ $"events' while the events are present. Set AuditEncryptionOptions.{option} to false to "
				+ $"store '{field}' in the clear and keep it searchable, or filter on a field that is not "
				+ "encrypted.");
		}
	}

	/// <summary>
	/// Refuses an actor lookup over an encrypted actor id while a record in scope carries no actor index: such a
	/// record holds ciphertext and no index, so neither branch of the lookup can match it, and the answer would
	/// silently omit it.
	/// </summary>
	/// <exception cref="InvalidOperationException">A record in scope has not been indexed.</exception>
	private async Task EnsureActorLookupIsCompleteAsync(AuditQuery query, CancellationToken cancellationToken)
	{
		if (!_options.EncryptActorId || string.IsNullOrEmpty(query.ActorId) || ActorIndexedStore is not { } indexed)
		{
			return;
		}

		if (await indexed.HasUnindexedActorsAsync(cancellationToken).ConfigureAwait(false))
		{
			throw new InvalidOperationException(
				"The audit store cannot answer a lookup by actor yet: it holds records written before the actor index "
				+ "existed, and because their actor id is encrypted they cannot be matched. Answering would omit them "
				+ "without saying so. Index them once with auditStore.GetService(typeof(IAuditActorIndexMaintenance)) "
				+ $"and {nameof(IAuditActorIndexMaintenance.ReindexActorsAsync)}, then retry.");
		}
	}

	/// <summary>
	/// Reads a stored record's actor id in the clear for indexing: decrypted when it is an encryption envelope,
	/// as stored when it is not (a record written before encryption was enabled).
	/// </summary>
	private async ValueTask<string> ReadActorForIndexAsync(AuditEvent stored, CancellationToken cancellationToken)
	{
		EncryptedData? envelope = null;
		try
		{
			var json = Encoding.UTF8.GetString(Convert.FromBase64String(stored.ActorId));
			envelope = JsonSerializer.Deserialize(json, AuditEncryptionJsonContext.Default.EncryptedData);
		}
		catch (FormatException)
		{
		}
		catch (JsonException)
		{
		}

		if (envelope is null)
		{
			return stored.ActorId;
		}

		// An envelope that does not decrypt is an error, never a plaintext to index.
		var context = new EncryptionContext { TenantId = stored.TenantId, Purpose = _options.EncryptionPurpose };
		var plaintext = await _encryption.DecryptAsync(envelope, context, cancellationToken).ConfigureAwait(false);
		return Encoding.UTF8.GetString(plaintext);
	}

	/// <summary>Gets the actor-indexing capability of the store chain beneath, or <see langword="null"/>.</summary>
	private IAuditActorIndexedStore? ActorIndexedStore =>
		_inner.GetService(typeof(IAuditActorIndexedStore)) as IAuditActorIndexedStore;

	private async Task<AuditEvent> EncryptFieldsAsync(AuditEvent auditEvent, CancellationToken cancellationToken)
	{
		var context = new EncryptionContext
		{
			TenantId = auditEvent.TenantId,
			Purpose = _options.EncryptionPurpose,
		};

		var actorId = auditEvent.ActorId;
		var ipAddress = auditEvent.IpAddress;
		var reason = auditEvent.Reason;
		var userAgent = auditEvent.UserAgent;

		if (_options.EncryptActorId && !string.IsNullOrEmpty(actorId))
		{
			actorId = await EncryptStringAsync(actorId, context, cancellationToken).ConfigureAwait(false);
		}

		if (_options.EncryptIpAddress && !string.IsNullOrEmpty(ipAddress))
		{
			ipAddress = await EncryptStringAsync(ipAddress, context, cancellationToken).ConfigureAwait(false);
		}

		if (_options.EncryptReason && !string.IsNullOrEmpty(reason))
		{
			reason = await EncryptStringAsync(reason, context, cancellationToken).ConfigureAwait(false);
		}

		if (_options.EncryptUserAgent && !string.IsNullOrEmpty(userAgent))
		{
			userAgent = await EncryptStringAsync(userAgent, context, cancellationToken).ConfigureAwait(false);
		}

		return auditEvent with
		{
			ActorId = actorId,
			IpAddress = ipAddress,
			Reason = reason,
			UserAgent = userAgent,
		};
	}

	private async Task<AuditEvent> DecryptFieldsAsync(AuditEvent auditEvent, CancellationToken cancellationToken)
	{
		var context = new EncryptionContext
		{
			TenantId = auditEvent.TenantId,
			Purpose = _options.EncryptionPurpose,
		};

		var actorId = auditEvent.ActorId;
		var ipAddress = auditEvent.IpAddress;
		var reason = auditEvent.Reason;
		var userAgent = auditEvent.UserAgent;

		if (_options.EncryptActorId && !string.IsNullOrEmpty(actorId))
		{
			actorId = await DecryptStringAsync(actorId, context, "ActorId", auditEvent.EventId, cancellationToken).ConfigureAwait(false);
		}

		if (_options.EncryptIpAddress && !string.IsNullOrEmpty(ipAddress))
		{
			ipAddress = await DecryptStringAsync(ipAddress, context, "IpAddress", auditEvent.EventId, cancellationToken).ConfigureAwait(false);
		}

		if (_options.EncryptReason && !string.IsNullOrEmpty(reason))
		{
			reason = await DecryptStringAsync(reason, context, "Reason", auditEvent.EventId, cancellationToken).ConfigureAwait(false);
		}

		if (_options.EncryptUserAgent && !string.IsNullOrEmpty(userAgent))
		{
			userAgent = await DecryptStringAsync(userAgent, context, "UserAgent", auditEvent.EventId, cancellationToken).ConfigureAwait(false);
		}

		return auditEvent with
		{
			ActorId = actorId,
			IpAddress = ipAddress,
			Reason = reason,
			UserAgent = userAgent,
		};
	}

	private async Task<string> EncryptStringAsync(string plaintext, EncryptionContext context, CancellationToken cancellationToken)
	{
		var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
		var encrypted = await _encryption.EncryptAsync(plaintextBytes, context, cancellationToken).ConfigureAwait(false);

		// Serialize the full EncryptedData to JSON so we preserve key metadata for decryption
		var json = JsonSerializer.Serialize(encrypted, AuditEncryptionJsonContext.Default.EncryptedData);
		return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
	}

	/// <summary>
	/// Reads one encrypted audit field back to its plaintext.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>A value that cannot be read as an envelope is NEVER returned as though it had been decrypted.</b>
	/// This method used to hand the caller <c>encodedCiphertext</c> unchanged when the deserialization
	/// yielded <see langword="null"/>, which made "this field was decrypted" and "this field could not be
	/// read" the same observation — and made them the same observation on the AUDIT path, where the whole
	/// purpose of the record is to be evidence. A reader had no way to tell a genuine audit value from an
	/// unreadable one, and the stored ciphertext would have been shown, exported or attested as the value.
	/// </para>
	/// <para>
	/// <b>The reachable case is specifically valid-Base64-but-not-an-envelope</b> — a truncated or corrupt
	/// envelope, or a value written before encryption was enabled on this store. A value that is not valid
	/// Base64 at all already threw here, so the silent branch was the narrower and quieter one of the two.
	/// </para>
	/// <para>
	/// Failing loudly is the same disposition taken on the crypto-shredding field path for the same class of
	/// defect: an unreadable value is an error to be surfaced, never a plaintext to be handed on.
	/// </para>
	/// </remarks>
	/// <exception cref="EncryptionException">
	/// Thrown when the stored value decodes but does not deserialize to an encryption envelope.
	/// </exception>
	private async Task<string> DecryptStringAsync(
		string encodedCiphertext,
		EncryptionContext context,
		string fieldName,
		string auditEventId,
		CancellationToken cancellationToken)
	{
		var json = Encoding.UTF8.GetString(Convert.FromBase64String(encodedCiphertext));
		var encryptedData = JsonSerializer.Deserialize(json, AuditEncryptionJsonContext.Default.EncryptedData)
			?? throw new EncryptionException(
				$"Audit record '{auditEventId}' (tenant '{context.TenantId ?? "none"}') has a '{fieldName}' value that " +
				$"cannot be read as an encryption envelope. It decodes as Base64 but does not deserialize to the " +
				$"envelope this store writes, so it is corrupt, truncated, or was written before encryption was " +
				$"enabled for this field. It is NOT returned as the field value: an unreadable audit field must be " +
				$"visible as an error rather than presented as evidence. " +
				$"To get reading again: inspect that record's '{fieldName}' column directly. If the value predates " +
				$"encryption, either re-encrypt the affected rows or turn off this field's encryption option until " +
				$"they are migrated; if it is corrupt, the record's integrity is already in question and it should " +
				$"be treated as a tamper finding rather than a read failure.");

		var decrypted = await _encryption.DecryptAsync(encryptedData, context, cancellationToken).ConfigureAwait(false);
		return Encoding.UTF8.GetString(decrypted);
	}
}
