// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;

using Microsoft.Extensions.DependencyInjection;

using Excalibur.Dispatch.Routing;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Validation;

namespace Excalibur.Dispatch.Messaging;

/// <summary>
/// High-performance implementation of <see cref="IMessageContext" /> optimized for zero-allocation scenarios.
/// Uses lazy ID generation and direct field storage for the 7 core properties.
/// Cross-cutting concerns (identity, routing, processing state, etc.) are accessed via the Features dictionary.
/// </summary>
/// <param name="message">The message being processed.</param>
/// <param name="requestServices">The service provider for dependency resolution during message processing.</param>
public class MessageContext(IDispatchMessage message, IServiceProvider requestServices) : IMessageContext
{
	private readonly bool _usesInheritedItemsStorage;

	/// <summary>
	/// Opts a sealed framework-owned context into the inherited item-storage implementation.
	/// </summary>
	internal MessageContext(IDispatchMessage message, IServiceProvider requestServices, bool usesInheritedItemsStorage)
		: this(message, requestServices)
	{
		_usesInheritedItemsStorage = usesInheritedItemsStorage;
	}

	/// <summary>
	/// Custom derived contexts keep their interface dictionary semantics unless explicitly opted in internally.
	/// </summary>
	internal bool UsesDefaultItemsStorage
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => _usesInheritedItemsStorage || GetType() == typeof(MessageContext);
	}

	private static readonly IMessageVersionMetadata DefaultVersionMetadata = new MessageVersionMetadata();
	private static readonly IValidationResult DefaultValidationResult = SerializableValidationResult.Success();
	private static readonly IAuthorizationResult DefaultAuthorizationResult = Excalibur.Dispatch.AuthorizationResult.Success();
	private static readonly object RoutingDefaultMarker = true;

	/// <summary>
	/// Lazily initialized items dictionary. Only allocated when first write occurs.
	/// </summary>
	private volatile Dictionary<string, object>? _items;

	// An explicitly assigned null is still a present dictionary entry.
	private bool _messageTypeWasSet;

	/// <summary>
	/// Lazily initialized features dictionary. Only allocated when first feature is set.
	/// </summary>
	private Dictionary<Type, object>? _features;

	private readonly Lock _lockObject = new();

	// Lazy MessageId generation (PERF-5)
	// volatile ensures cross-thread visibility for lazy-initialized fields
	private Guid _messageIdGuid;
	private volatile string? _messageId;
	private volatile bool _messageIdWasExplicitlySet;

	// Lazy CorrelationId generation (PERF-6)
	private volatile string? _correlationId;
	private volatile bool _correlationIdLazyEnabled;
	private volatile bool _correlationIdWasExplicitlySet;

	// Lazy CausationId generation (PERF-6)
	private volatile string? _causationId;
	private volatile bool _causationIdLazyEnabled;
	private volatile bool _causationIdWasExplicitlySet;

	// Implementation-only fields (not on IMessageContext interface)
	private volatile IMessageVersionMetadata _versionMetadata = DefaultVersionMetadata;
	private volatile IValidationResult _validationResult = DefaultValidationResult;
	private volatile IAuthorizationResult _authorizationResult = DefaultAuthorizationResult;
	private volatile IServiceProvider _requestServices = requestServices ?? throw new ArgumentNullException(nameof(requestServices));
	private volatile IServiceProvider? _defaultServiceProvider;
	private object? _pipelineFinalHandler;
	private object? _pipelineTypedFinalHandler;

	// Once an instance has been reset it is being recycled, so the ambient holder publishes a slot that the
	// next reset revokes instead of the instance itself (see AmbientValue).
	private bool _recycled;

	// Set when the pool takes the instance back and cleared when it is rented again. While set, the items and
	// features refuse access: a reference kept past the dispatch must not read or write a context nobody owns.
	private bool _returned;
	private AmbientMessageContextSlot? _ambientSlot;

	/// <summary>
	/// Backing field for the message type, which every dispatch reads and writes. Held here rather than
	/// in <see cref="Items"/> so the hot path costs a field access instead of a dictionary read plus a
	/// dictionary write, the same treatment <see cref="MarkForLazyCorrelation"/> gives correlation.
	/// The value is surfaced into <see cref="Items"/> whenever that dictionary is materialized, so
	/// callers that enumerate or read it see exactly what they saw before.
	/// </summary>
	internal string? MessageTypeName;

	/// <summary>
	/// Backing field for the routing-default marker that accompanies <see cref="MessageTypeName"/>.
	/// Hoisted out of <see cref="Items"/> for the same reason.
	/// </summary>
	internal bool MessageTypeIsRoutingDefault;

	/// <summary>
	/// Cached routing decision for hot-path optimization. Avoids dictionary lookups
	/// through the Features dictionary on every <c>GetRoutingDecision()</c> call.
	/// Follows the <c>HttpContext</c> pattern of caching frequently-accessed features as direct fields.
	/// </summary>
	internal RoutingDecision? CachedRoutingDecision;

	/// <summary>
	/// The one placeholder provider every context built without a provider carries. It resolves nothing, so an
	/// activation path recognises it by reference and goes to the host's provider instead.
	/// </summary>
	internal static readonly IServiceProvider SharedEmptyServiceProvider = new EmptyServiceProvider();

	/// <summary>
	/// Parameterless constructor for object pooling.
	/// </summary>
	public MessageContext()
		: this(EmptyMessage.Instance, SharedEmptyServiceProvider)
	{
	}

	/// <inheritdoc />
	/// <remarks>
	/// PERF-5: Uses lazy string conversion. If MessageId is never set and never accessed,
	/// no string allocation occurs.
	/// </remarks>
	public string? MessageId
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			if (_messageIdWasExplicitlySet)
			{
				return _messageId;
			}

			if (_messageId is not null)
			{
				return _messageId;
			}

			if (_messageIdGuid == Guid.Empty)
			{
				_messageIdGuid = Guid.NewGuid();
			}

			return _messageId = _messageIdGuid.ToString();
		}
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set
		{
			_messageId = value;
			_messageIdWasExplicitlySet = true;
		}
	}

	/// <summary>
	/// Gets a value indicating whether <see cref="MessageId" /> was ASSIGNED rather than minted by this
	/// context.
	/// </summary>
	/// <value>
	/// <see langword="true" /> when something assigned the identifier; <see langword="false" /> when
	/// reading <see cref="MessageId" /> would mint one, or already has.
	/// </value>
	/// <remarks>
	/// <para>
	/// Deliberately <see langword="internal" />, and the distinction it carries is load-bearing rather
	/// than cosmetic. <see cref="MessageId" /> mints a fresh GUID in its own getter when nobody assigned
	/// one, which is correct for logging and correlation and WRONG for a deduplication key: a minted value
	/// describes this delivery, so a redelivery of the same message produces a different one. The string
	/// alone cannot separate "a producer told us what this message is" from "this context invented a value
	/// a microsecond ago", and those are opposite facts.
	/// </para>
	/// <para>
	/// Note what this does NOT establish: an assigned value is not necessarily a message identity either.
	/// Two public transport adapters assign a fresh per-receive GUID, so a reader that needs stability
	/// across a redelivery must prefer an identity carried in the message payload over this context
	/// entirely, and use this bit only to reject a minted one.
	/// </para>
	/// </remarks>
	internal bool MessageIdWasAssigned => _messageIdWasExplicitlySet;

	/// <inheritdoc />
	/// <remarks>
	/// PERF-6: Uses lazy generation. UUID7 string is only generated on first access.
	/// </remarks>
	public string? CorrelationId
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			if (_correlationIdWasExplicitlySet)
			{
				return _correlationId;
			}

			if (_correlationId is not null)
			{
				return _correlationId;
			}

			if (_correlationIdLazyEnabled)
			{
				return _correlationId = Uuid7Extensions.GenerateGuid().ToString();
			}

			return null;
		}
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set
		{
			_correlationId = value;
			_correlationIdWasExplicitlySet = true;
			_correlationIdLazyEnabled = false;
		}
	}

	/// <inheritdoc />
	/// <remarks>
	/// PERF-6: When lazy-enabled, defaults to CorrelationId on first access.
	/// </remarks>
	public string? CausationId
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			if (_causationIdWasExplicitlySet)
			{
				return _causationId;
			}

			if (_causationId is not null)
			{
				return _causationId;
			}

			if (_causationIdLazyEnabled)
			{
				return _causationId = CorrelationId;
			}

			return null;
		}
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set
		{
			_causationId = value;
			_causationIdWasExplicitlySet = true;
			_causationIdLazyEnabled = false;
		}
	}

	/// <inheritdoc />
	public IDispatchMessage? Message { get; set; } = message ?? throw new ArgumentNullException(nameof(message));

	/// <inheritdoc />
	public IServiceProvider RequestServices
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => _requestServices;
		set
		{
			ArgumentNullException.ThrowIfNull(value);
			_requestServices = value;
		}
	}

	/// <inheritdoc />
	public IDictionary<string, object> Items => EnsureItems();

	/// <inheritdoc />
	public IDictionary<Type, object> Features => EnsureFeatures();

	// ===== Implementation-only properties (not on IMessageContext) =====

	/// <summary>
	/// Gets or sets the message metadata.
	/// </summary>
	public IMessageMetadata? Metadata { get; set; }

	/// <summary>
	/// Gets or sets the version metadata for the message.
	/// </summary>
	public IMessageVersionMetadata VersionMetadata
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => _versionMetadata;
		set
		{
			ArgumentNullException.ThrowIfNull(value);
			_versionMetadata = value;
		}
	}

	/// <summary>
	/// Gets or sets the validation result for the message.
	/// </summary>
	public IValidationResult ValidationResult
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => _validationResult;
		set
		{
			ArgumentNullException.ThrowIfNull(value);
			_validationResult = value;
		}
	}

	/// <summary>
	/// Gets or sets the authorization result for the message.
	/// </summary>
	public IAuthorizationResult AuthorizationResult
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => _authorizationResult;
		set
		{
			ArgumentNullException.ThrowIfNull(value);
			_authorizationResult = value;
		}
	}

	/// <summary>
	/// Gets a value indicating whether all processing steps were successful.
	/// </summary>
	/// <remarks>
	/// Both <c>_validationResult</c> and <c>_authorizationResult</c> are <see langword="volatile"/>
	/// fields. This getter reads them without acquiring a lock; its latency depends on the workload
	/// and runtime. The two reads do not constitute an atomic snapshot of both results.
	/// </remarks>
	public bool Success
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => _validationResult.IsValid && _authorizationResult.IsAuthorized;
	}

	// ===== Internal helpers =====

	/// <summary>
	/// Ends this instance's lifetime until it is rented again. Called by the pool when it takes the instance
	/// back; a caller resetting a context it owns does not end its lifetime.
	/// </summary>
	internal void MarkReturned() => _returned = true;

	/// <summary>
	/// Gets a value indicating whether a pool currently holds this instance. A pool consults it so that a
	/// second return of the same instance is ignored rather than putting it in the pool twice.
	/// </summary>
	internal bool IsReturned => _returned;

	/// <summary>
	/// Begins a new lifetime for an instance the pool is handing out.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void MarkRented()
	{
		if (_returned)
		{
			_returned = false;
		}
	}

	[System.Diagnostics.CodeAnalysis.DoesNotReturn]
	private static void ThrowReturned() =>
		throw new ObjectDisposedException(
			nameof(IMessageContext),
			"The dispatch has finished and its message context has been returned. Do not keep a message context beyond the handler's awaited work.");

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private Dictionary<string, object> EnsureItems()
	{
		if (_returned)
		{
			ThrowReturned();
		}

		if (_items is not null)
		{
			return _items;
		}

		lock (_lockObject)
		{
			if (_items is null)
			{
				var items = new Dictionary<string, object>(StringComparer.Ordinal);

				// Values kept in dedicated fields for the hot path still belong to Items from a caller's
				// point of view -- transports and telemetry enumerate this dictionary. Seed them on the
				// first materialization so the dictionary's contents are unchanged by the hoisting.
				if (_messageTypeWasSet)
				{
					items[MessageContextExtensions.MessageTypeKey] = MessageTypeName!;
				}

				if (MessageTypeIsRoutingDefault)
				{
					items[MessageContextExtensions.MessageTypeIsRoutingDefaultKey] = RoutingDefaultMarker;
				}

				// Readers may observe the dictionary without taking this lock. Publish only after
				// deferred entries are seeded; the volatile write pairs with their acquiring reads.
				_items = items;
			}

			return _items;
		}
	}

	/// <summary>
	/// Stores the message type without touching <see cref="Items"/> unless that dictionary already
	/// exists, in which case it is kept in step so readers of either see the same value.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void SetMessageTypeFast(string? value)
	{
		MessageTypeName = value;
		_messageTypeWasSet = true;

		if (_items is not null)
		{
			_items[MessageContextExtensions.MessageTypeKey] = value!;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal string? GetMessageTypeFast() => _items is null
		? MessageTypeName
		: _items.TryGetValue(MessageContextExtensions.MessageTypeKey, out var value) ? value as string : null;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool IsMessageTypeRoutingDefaultFast() => _items is null
		? MessageTypeIsRoutingDefault
		: _items.TryGetValue(MessageContextExtensions.MessageTypeIsRoutingDefaultKey, out var value) && value is true;

	/// <summary>
	/// Records the routing-default marker without touching <see cref="Items"/> unless that dictionary
	/// already exists.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void MarkMessageTypeAsRoutingDefaultFast()
	{
		MessageTypeIsRoutingDefault = true;

		if (_items is not null)
		{
			_items[MessageContextExtensions.MessageTypeIsRoutingDefaultKey] = RoutingDefaultMarker;
		}
	}

	/// <summary>
	/// Reads the logical item bag without allocating its deferred dictionary.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool TryGetItemWithoutMaterializing(string key, out object? value)
	{
		ArgumentNullException.ThrowIfNull(key);
		if (_items is not null)
		{
			return _items.TryGetValue(key, out value);
		}

		if (key == MessageContextExtensions.MessageTypeKey && _messageTypeWasSet)
		{
			value = MessageTypeName;
			return true;
		}

		if (key == MessageContextExtensions.MessageTypeIsRoutingDefaultKey && MessageTypeIsRoutingDefault)
		{
			value = RoutingDefaultMarker;
			return true;
		}

		value = null;
		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void RemoveItemWithoutMaterializing(string key)
	{
		ArgumentNullException.ThrowIfNull(key);
		if (_items is not null)
		{
			_items.Remove(key);
			return;
		}

		if (key == MessageContextExtensions.MessageTypeKey)
		{
			MessageTypeName = null;
			_messageTypeWasSet = false;
		}
		else if (key == MessageContextExtensions.MessageTypeIsRoutingDefaultKey)
		{
			MessageTypeIsRoutingDefault = false;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private Dictionary<Type, object> EnsureFeatures()
	{
		if (_returned)
		{
			ThrowReturned();
		}

		if (_features is not null)
		{
			return _features;
		}

		lock (_lockObject)
		{
			_features ??= [];
			return _features;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool TryGetFeatureFast(Type key, out object? value)
	{
		if (_features?.TryGetValue(key, out value) == true)
		{
			return true;
		}

		value = null;
		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool TryGetItemFast(string key, out object? value)
	{
		if (_items?.TryGetValue(key, out value) == true)
		{
			return true;
		}

		value = null;
		return false;
	}

	/// <summary>
	/// Gets a value indicating whether any features have been set on this context.
	/// Used by fast-path accessors to avoid triggering <see cref="EnsureFeatures()"/> allocation.
	/// </summary>
	internal bool HasFeatures
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => _features is not null;
	}

	/// <summary>
	/// Marks this context for lazy CorrelationId generation (PERF-6).
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void MarkForLazyCorrelation()
	{
		if (_correlationId is null)
		{
			_correlationIdLazyEnabled = true;
			_correlationIdWasExplicitlySet = false;
		}
	}

	/// <summary>
	/// Marks this context for lazy CausationId generation (PERF-6).
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void MarkForLazyCausation()
	{
		if (_causationId is null)
		{
			_causationIdLazyEnabled = true;
			_causationIdWasExplicitlySet = false;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void SetPipelineFinalHandler(object? handler) => _pipelineFinalHandler = handler;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool TryGetPipelineFinalHandler(out object? handler)
	{
		handler = _pipelineFinalHandler;
		return handler is not null;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void SetPipelineTypedFinalHandler(object? handler) => _pipelineTypedFinalHandler = handler;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool TryGetPipelineTypedFinalHandler(out object? handler)
	{
		handler = _pipelineTypedFinalHandler;
		return handler is not null;
	}

	/// <summary>
	/// Gets the value the ambient context holder stores for this instance: the instance itself until it is first
	/// reset, and from then on a slot that lives until the next reset.
	/// </summary>
	/// <remarks>
	/// One slot per lifetime, created on the first publication in that lifetime, so a recycled instance costs one
	/// small allocation per message and an instance that is never reset costs nothing.
	/// </remarks>
	internal object AmbientValue
	{
		get
		{
			if (!_recycled)
			{
				return this;
			}

			var slot = _ambientSlot;
			if (slot is null)
			{
				var created = new AmbientMessageContextSlot(this);
				slot = Interlocked.CompareExchange(ref _ambientSlot, created, null) ?? created;
			}

			return slot;
		}
	}

	/// <summary>
	/// Creates a MessageContext for deserialization scenarios where no actual message is available.
	/// </summary>
	public static MessageContext CreateForDeserialization(IServiceProvider serviceProvider) => new(EmptyMessage.Instance, serviceProvider);

	/// <summary>
	/// High-performance reset that reuses cached instances to eliminate allocations.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Reset()
	{
		// End the lifetime the ambient holder published, before any field is cleared: a flow that captured it
		// (work a handler started and did not await) then reads no context, rather than this instance after it
		// has been handed to another message.
		_recycled = true;
		if (_ambientSlot is { } slot)
		{
			_ambientSlot = null;
			slot.Revoke();
		}

		_items?.Clear();
		_features?.Clear();

		// PERF-5/6: Reset lazy ID generation.
		// Guard writes to avoid unnecessary cache-line dirtying when fields are already at defaults.
		if (_messageIdGuid != Guid.Empty)
		{
			_messageIdGuid = Guid.Empty;
		}

		if (_messageId is not null)
		{
			_messageId = null;
		}

		if (_messageIdWasExplicitlySet)
		{
			_messageIdWasExplicitlySet = false;
		}

		if (_correlationId is not null)
		{
			_correlationId = null;
		}

		// These were set during InitializeDirectLocalContext, always reset them.
		MessageTypeName = null;
		_messageTypeWasSet = false;
		MessageTypeIsRoutingDefault = false;
		_correlationIdLazyEnabled = false;
		_correlationIdWasExplicitlySet = false;
		_causationId = null;
		_causationIdLazyEnabled = false;
		_causationIdWasExplicitlySet = false;

		Message = null;

		if (Metadata is not null)
		{
			Metadata = null;
		}

		// PERF: Skip volatile writes when values are already at their defaults.
		// On the direct-local fast path, these fields are never modified during dispatch,
		// so the volatile write overhead is wasted.
		if (!ReferenceEquals(_versionMetadata, DefaultVersionMetadata))
		{
			_versionMetadata = DefaultVersionMetadata;
		}

		if (!ReferenceEquals(_validationResult, DefaultValidationResult))
		{
			_validationResult = DefaultValidationResult;
		}

		if (!ReferenceEquals(_authorizationResult, DefaultAuthorizationResult))
		{
			_authorizationResult = DefaultAuthorizationResult;
		}

		if (_defaultServiceProvider != null && !ReferenceEquals(_requestServices, _defaultServiceProvider))
		{
			_requestServices = _defaultServiceProvider;
		}

		if (_pipelineFinalHandler is not null)
		{
			_pipelineFinalHandler = null;
		}

		if (_pipelineTypedFinalHandler is not null)
		{
			_pipelineTypedFinalHandler = null;
		}

		if (CachedRoutingDecision is not null)
		{
			CachedRoutingDecision = null;
		}
	}

	/// <summary>
	/// Initializes the context with a service provider after being retrieved from the pool.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Initialize(IServiceProvider requestServices)
	{
		ArgumentNullException.ThrowIfNull(requestServices);
		// PERF: Skip re-assignment if the provider hasn't changed (common case for recycled contexts).
		if (!ReferenceEquals(_requestServices, requestServices))
		{
			_requestServices = requestServices;
			_defaultServiceProvider = requestServices;
		}

		if (_returned)
		{
			_returned = false;
		}
	}

	/// <summary>
	/// Fast initialization path for internal callers that guarantee non-null service provider.
	/// Skips the null check and volatile write guard for maximum throughput on the recycled context path.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void InitializeFast(IServiceProvider requestServices)
	{
		// PERF: Caller guarantees non-null. Skip ArgumentNullException.ThrowIfNull.
		// PERF: Skip re-assignment if the provider hasn't changed (common case for recycled contexts).
		if (!ReferenceEquals(_requestServices, requestServices))
		{
			_requestServices = requestServices;
			_defaultServiceProvider = requestServices;
		}

		if (_returned)
		{
			_returned = false;
		}
	}

	/// <summary>
	/// Stands in for a message on a context that does not have one yet.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is not only the pooling placeholder. It is also what <see cref="CreateForDeserialization" /> installs, so every context built
	/// by a factory that does not take a message carries it: creating a default context, building one from transport headers, and
	/// deserializing one from a transport attribute dictionary on the receive side. A context obtained that way holds this instance until a
	/// real message is dispatched through it.
	/// </para>
	/// <para>
	/// It implements <see cref="IDispatchMessage" /> and nothing else, which would classify as the least-protected kind were it ever
	/// classified. It is not: middleware applicability is determined from the type of the message passed to the pipeline, never from the
	/// message a context happens to be carrying, so this type does not reach the classifier from any of those factories. That is a property
	/// of where the classification input comes from, not a property of this type — if a caller is ever added that classifies a context's own
	/// message, this becomes reachable and must be exempted explicitly at the classifier rather than left to the default.
	/// </para>
	/// </remarks>
	internal sealed class EmptyMessage : IDispatchMessage
	{
		public static readonly EmptyMessage Instance = new();

		private EmptyMessage()
		{
		}

		/// <inheritdoc />
		public string MessageId => string.Empty;

		/// <inheritdoc />
		public DateTimeOffset Timestamp => DateTimeOffset.MinValue;

		/// <inheritdoc />
		public IReadOnlyDictionary<string, object> Headers => new Dictionary<string, object>(StringComparer.Ordinal);

		/// <inheritdoc />
		public object Body => new();

		/// <inheritdoc />
		public string MessageType => nameof(EmptyMessage);

		/// <inheritdoc />
		public IMessageFeatures Features => new DefaultMessageFeatures();

		/// <inheritdoc />
		public Guid Id => Guid.Empty;
	}

	/// <summary>
	/// Empty service provider used as a placeholder when context is in the pool.
	/// </summary>
	/// <remarks>
	/// It resolves nothing, and it answers <see cref="IServiceProviderIsService"/> accordingly. Handler
	/// activation does not ask: it recognises <see cref="SharedEmptyServiceProvider"/> by reference and goes to
	/// the host's provider, because this instance is the default for every context built by the parameterless
	/// constructor and attempting it would throw and catch on every dispatch.
	/// </remarks>
	private sealed class EmptyServiceProvider : IServiceProvider, IServiceProviderIsService
	{
		public object? GetService(Type serviceType) =>
			serviceType == typeof(IServiceProviderIsService) ? this : null;

		public bool IsService(Type serviceType) => false;
	}
}
