// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Text;
using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Serialization;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
// Common namespace is deprecated - using Messaging.Abstractions instead
using Excalibur.Dispatch.Threading;
using InboxOptions = Excalibur.Dispatch.Options.Configuration.InboxConfigurationOptions;
using MR = Excalibur.Dispatch.MessageResult;

namespace Excalibur.Dispatch.Middleware.Inbox;

/// <summary>
/// Middleware responsible for implementing inbox semantics to ensure at-most-once message processing.
/// </summary>
/// <remarks>
/// This middleware provides two modes of operation:
/// <list type="bullet">
/// <item> <strong> Full Inbox Mode </strong>: Uses persistent storage via IInboxStore for durability across restarts </item>
/// <item> <strong> Light Mode </strong>: Uses in-memory deduplication via IInMemoryDeduplicator for performance </item>
/// </list>
/// The inbox middleware implements the Idempotent Consumer pattern by:
/// <list type="number">
/// <item> Admitting a message atomically (duplicate detection) </item>
/// <item> Persisting message receipt before handler execution (inbox persistence) </item>
/// <item> Marking message as processed after successful handler completion </item>
/// <item> Handling failures with appropriate retry mechanisms </item>
/// </list>
/// <para>
/// <b>Concurrency guarantee.</b> Both modes admit through a single atomic compare-and-set, so concurrent
/// redeliveries of the same message can never both execute the handler: light mode claims through an
/// <c>IClaimableDeduplicator</c>; full mode claims through the store's lease-based
/// <see cref="ILeasedInboxStore.TryAcquireLeaseAsync(string, string, System.TimeSpan, System.Threading.CancellationToken)"/>
/// (a self-expiring lease that also reclaims a dead processor's stuck claim). A full-mode store that does
/// not implement lease claiming is admitted through its atomic first-writer-wins claim
/// (<see cref="IClaimableInboxStore"/>), which never expires on its own; a store offering none of the atomic
/// admission protocols is refused rather than run with a non-atomic check.
/// </para>
/// </remarks>
[AppliesTo(MessageKinds.All)]
public sealed partial class InboxMiddleware : IDispatchMiddleware
{
	private const int MaxCacheEntries = 1024;

	// The narrowest deduplication-identity width any shipped store declares for its key column. A key a
	// store cannot hold is not a key: depending on the substrate the write either fails the delivery or
	// shortens the value into one a different message could also produce. So an identity wider than this
	// is reported as unkeyable instead, which degrades that message to at-least-once visibly rather than
	// risking a silent suppression.
	private const int MaxDeduplicationKeyLength = 255;
	private static readonly ActivitySource InboxActivitySource = new(DispatchTelemetryConstants.ActivitySources.Inbox, "1.0.0");

	// One instrument set per container IMeterFactory. The middleware may be resolved per dispatch scope,
	// so its instruments are created once per factory (a startup cost), never once per message.
	private static readonly ConditionalWeakTable<IMeterFactory, Instruments> InstrumentsByFactory = new();

	// A message the inbox cannot key BYPASSES deduplication, so the delivery guarantee for that message
	// type degrades from effectively-once to at-least-once. That was previously recorded only as a log
	// line, which an operator reads later and a monitoring system cannot alert on -- so nothing in a
	// running deployment said that one message type was getting a weaker guarantee than the rest. This
	// counter makes the degradation observable and alertable. It does NOT change the delivery decision:
	// refusing from this position is not safe to ship, because the dead-letter bridge is gated on retry
	// exhaustion and a bare failure from here routes nowhere by default.
	//
	// inbox.message_type is bounded by the number of message types a deployment declares, which is finite
	// and known at build time -- it is not user data and carries no cardinality risk.
	// (The counter is dispatch.inbox.unkeyed; see Instruments.)

	// Bounded inbox.disposition / inbox.mode tag values (cardinality safety — bounded by construction).
	private const string DispositionDuplicate = "duplicate";
	private const string DispositionInFlight = "in-flight";
	private const string ModeFull = "full";
	private const string ModeLight = "light";

	// A duplicate skip SUCCEEDS without any handler running. A bare success is indistinguishable from a
	// handled message, so a caller that records completion on Succeeded alone marks a message complete
	// that nothing processed. Cached because it is allocation-free per skip, as MessageResult.Success() is.
	private static readonly IMessageResult DuplicateSuppressed =
		new BasicMessageResult(succeeded: true, disposition: MessageDisposition.SuppressedAsDuplicate);

	// A redelivery that finds the entry held by ANOTHER processor is not a duplicate yet: the holder may still
	// fail or crash. Success here lets a transport acknowledge, and so delete, a message no handler has
	// completed; a failure keeps it on the broker until the holder settles the entry one way or the other.
	private static readonly IMessageResult InFlightElsewhere =
		new BasicMessageResult(
			succeeded: false,
			errorMessage: "The message is being processed by another consumer and has not completed; retry the delivery later.",
			disposition: MessageDisposition.InFlightElsewhere);

	// Per-layer claim-key namespace, carried as the key's FIRST SEGMENT rather than as a raw prefix. The
	// inbox at-most-once layer claims under "inbox" so a second layer claiming under its own name on the
	// same in-memory engine structurally cannot steal its claims: SegmentedKey escapes every segment and
	// its output alphabet excludes the separator, so no term can forge a boundary and reach another
	// layer's namespace. As a raw prefix it could -- a producer-chosen message id is caller data, and one
	// spelled "<tenant>:<id>:<name>" rendered a key identical to another message's composed key.
	//
	// This is a RESERVED namespace, not a boundary against a live counterparty: no second layer claims
	// on this engine in the framework today. (The comment here previously named an "idem:" layer as
	// though one existed; it does not.)
	private const string ClaimKeyLayer = "inbox";

	// CancelAfter accepts at most int.MaxValue milliseconds; a longer processing timeout bounds finalization here.
	private static readonly TimeSpan MaxFinalizationBound = TimeSpan.FromDays(24);


	private static readonly ConcurrentDictionary<Type, PropertyInfo?> MessageIdPropertyCache = new();
	private static readonly Func<ILogger, string, string, bool, string, IDisposable?> InboxLogScope =
		LoggerMessage.DefineScope<string, string, bool, string>(
			"MessageId:{MessageId} MessageType:{MessageType} InboxEnabled:{InboxEnabled} InboxMode:{InboxMode}");

	private readonly InboxOptions _options;
	private readonly IInboxStore? _inboxStore;
	private readonly IInMemoryDeduplicator? _deduplicator;
	private readonly ITenantContext _tenantContext;

	// Deployment MODE, read from TenantContextOptions.RequireTenant (set by AddMultiTenancy()). NOT
	// "is an ITenantContext present": the framework always registers a single-tenant default, so
	// presence would report every deployment as multi-tenant.
	private readonly bool _requireTenant;
	private readonly ILogger<InboxMiddleware> _logger;
	private readonly Instruments? _instruments;

	/// <summary>
	/// Initializes a new instance of the <see cref="InboxMiddleware"/> class in light mode, deduplicating with
	/// the in-memory deduplicator. The container chooses this constructor when no <see cref="IInboxStore"/> is
	/// registered.
	/// </summary>
	/// <param name="options"> Configuration options for inbox behavior. </param>
	/// <param name="deduplicator"> The in-memory deduplicator. </param>
	/// <param name="logger"> Logger for diagnostic information. </param>
	/// <param name="meterFactory"> The container's meter factory; when null, no inbox metrics are recorded. </param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: the framework always registers a single-tenant default, so an
	/// optional one would make the key depend on whether a context happened to be registered by this or any
	/// unrelated feature. Light mode has no store to apply a tenant predicate, so the tenant term has to
	/// reach the key from here or not at all.
	/// </param>
	/// <param name="tenantContextOptions">
	/// The tenant-context options. Its <see cref="TenantContextOptions.RequireTenant"/> (set by
	/// <c>AddMultiTenancy()</c>) is the deployment MODE and is what decides whether a real tenant term
	/// reaches the deduplication key — never the mere presence of a context.
	/// </param>
	public InboxMiddleware(
		IOptions<InboxOptions> options,
		IInMemoryDeduplicator deduplicator,
		ILogger<InboxMiddleware> logger,
		ITenantContext tenantContext,
		IOptions<TenantContextOptions> tenantContextOptions,
		IMeterFactory? meterFactory = null)
		: this(
			options,
			inboxStore: null,
			deduplicator ?? throw new ArgumentNullException(nameof(deduplicator)),
			logger,
			tenantContext,
			tenantContextOptions,
			meterFactory)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="InboxMiddleware"/> class.
	/// Creates a new inbox middleware instance.
	/// </summary>
	/// <param name="options"> Configuration options for inbox behavior. </param>
	/// <param name="inboxStore"> Optional persistent inbox store for full inbox mode. </param>
	/// <param name="deduplicator"> Optional in-memory deduplicator for light mode. </param>
	/// <param name="logger"> Logger for diagnostic information. </param>
	/// <param name="meterFactory"> The container's meter factory; when null, no inbox metrics are recorded. </param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required, for the reason given on the light-mode overload. Full mode's
	/// store emits its own tenant term from the physical column it detected; light mode has no store, so
	/// the term reaches the key here.
	/// </param>
	/// <param name="tenantContextOptions">
	/// The tenant-context options. Its <see cref="TenantContextOptions.RequireTenant"/> (set by
	/// <c>AddMultiTenancy()</c>) is the deployment MODE and is what decides whether a real tenant term
	/// reaches the deduplication key — never the mere presence of a context.
	/// </param>
	public InboxMiddleware(
		IOptions<InboxOptions> options,
		IInboxStore? inboxStore,
		IInMemoryDeduplicator? deduplicator,
		ILogger<InboxMiddleware> logger,
		ITenantContext tenantContext,
		IOptions<TenantContextOptions> tenantContextOptions,
		IMeterFactory? meterFactory = null)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);
		ArgumentNullException.ThrowIfNull(tenantContext);
		ArgumentNullException.ThrowIfNull(tenantContextOptions);

		_options = options.Value;
		_inboxStore = inboxStore;
		_deduplicator = deduplicator;
		_tenantContext = tenantContext;
		_requireTenant = tenantContextOptions.Value.RequireTenant;
		_logger = logger;
		_instruments = meterFactory is null ? null : InstrumentsByFactory.GetValue(meterFactory, static factory => new Instruments(factory));

		// Validate configuration
		if (_options.Enabled && _inboxStore == null && _deduplicator == null)
		{
			throw new InvalidOperationException(
				ErrorMessages.InboxMiddlewareEnabledButNeitherStoreNorDeduplicatorRegistered);
		}
	}

	/// <inheritdoc />
	public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

	/// <inheritdoc />
	public MessageKinds ApplicableMessageKinds => MessageKinds.All;

	/// <inheritdoc />
	public async ValueTask<IMessageResult> InvokeAsync(
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(nextDelegate);

		// Skip inbox processing if disabled
		if (!_options.Enabled)
		{
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		if (message is IExecuteInBackground)
		{
			return MessageResult.Failed("Inbox processing requires completed work. Background execution requires a durable outbox handoff.");
		}

		// Extract message identifier
		var messageId = GetMessageId(message, context);
		if (string.IsNullOrEmpty(messageId))
		{
			RecordUnkeyed(message);
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		// Set up logging scope and activity tags
		using var logScope = CreateInboxLoggingScope(messageId, message);
		SetInboxActivityTags(messageId, message);

		LogProcessingMessage(messageId);

		// Re-parent the consumer span on the incoming producer trace: parse the transmitted
		// W3C traceparent into the parent ActivityContext so the consumer span CONTINUES the producer's
		// distributed trace instead of starting a new root. Activity parenting MUST be set at creation;
		// a missing/malformed traceparent leaves a default context -> a root span (fail-open, never throws).
		var parentContext = default(ActivityContext);
		var incomingTraceParent = context.GetTraceParent();
		if (!string.IsNullOrEmpty(incomingTraceParent))
		{
			_ = ActivityContext.TryParse(incomingTraceParent, traceState: null, out parentContext);
		}

		// Create a tracing activity for inbox processing to enable distributed trace correlation
		using var inboxActivity = InboxActivitySource.StartActivity(
			"inbox.process", ActivityKind.Consumer, parentContext);
		_ = (inboxActivity?.SetTag("messaging.message_id", messageId));
		_ = (inboxActivity?.SetTag("messaging.handler_type", message.GetType().Name));
		_ = (inboxActivity?.SetTag("inbox.mode", _inboxStore != null ? "full" : "light"));

		// Propagate W3C trace context from incoming message headers if available
		if (context.CorrelationId is not null)
		{
			_ = (inboxActivity?.SetTag("messaging.correlation_id", context.CorrelationId));
		}

		try
		{
			// Use full inbox mode if available, otherwise fall back to light mode
			IMessageResult result;
			if (_inboxStore != null)
			{
				result = await ProcessWithFullInboxAsync(messageId, message, context, nextDelegate, cancellationToken)
					.ConfigureAwait(false);
			}
			else if (_deduplicator != null)
			{
				result = await ProcessWithLightModeAsync(messageId, message, context, nextDelegate, cancellationToken)
					.ConfigureAwait(false);
			}
			else
			{
				// This should not happen due to constructor validation, but handle gracefully
				LogNoInboxStoreOrDeduplicator();
				result = await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
			}

			var inboxMode = _inboxStore != null ? "full" : "light";
			_ = (inboxActivity?.SetTag("inbox.result", result.Succeeded ? "success" : "failure"));
			_instruments?.Processed.Add(
				1,
				new KeyValuePair<string, object?>("inbox.result", result.Succeeded ? "success" : "failure"),
				new KeyValuePair<string, object?>("inbox.mode", inboxMode));
			return result;
		}
		catch (Exception ex)
		{
			_ = (inboxActivity?.SetStatus(ActivityStatusCode.Error, ex.Message));
			_instruments?.Processed.Add(
				1,
				new KeyValuePair<string, object?>("inbox.result", "error"),
				new KeyValuePair<string, object?>("inbox.mode", _inboxStore != null ? "full" : "light"));
			LogExceptionDuringInboxProcessing(messageId, ex);
			throw;
		}
	}

	/// <summary>
	/// Records that a message passed through the inbox without being deduplicated, because no identity
	/// could be resolved for it.
	/// </summary>
	/// <remarks>
	/// Three surfaces, because they reach different readers and a log reaches none of them in time: the
	/// counter is what a monitoring system alerts on, the activity tag is what shows in the trace of the
	/// affected request, and the log names the type for whoever is reading logs. The message TYPE is the
	/// load-bearing detail and the previous log carried none of it, so an operator could see that
	/// something was bypassing deduplication and not which thing.
	/// </remarks>
	private void RecordUnkeyed(IDispatchMessage message)
	{
		var messageTypeName = message.GetType().Name;

		_instruments?.Unkeyed.Add(
			1,
			new KeyValuePair<string, object?>("inbox.message_type", messageTypeName));

		// The inbox's own activity is not started on this path, so the tag goes on whatever span is
		// current. A null Activity is the normal case when nothing is sampling and must not throw.
		_ = Activity.Current?.SetTag("inbox.deduplicated", false);
		_ = Activity.Current?.SetTag("inbox.unkeyed_message_type", messageTypeName);

		LogCannotProcessMessageWithoutIdentifier(messageTypeName);
	}

	/// <summary>
	/// Records a deduplication disposition (a duplicate skip or a stuck-Processing timeout reset)
	/// on the <c>dispatch.inbox.deduplicated</c> counter so dedup-rate is independently observable.
	/// </summary>
	private void RecordDeduplicated(string disposition, string mode) =>
		_instruments?.Deduplicated.Add(
			1,
			new KeyValuePair<string, object?>("inbox.disposition", disposition),
			new KeyValuePair<string, object?>("inbox.mode", mode));

	/// <summary>
	/// Resolves the deduplication identity of a message, bounded to a width every store can hold.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The bound is applied here, at the resolver's single exit, rather than inside each source: every
	/// source is consumer data, and a source added later is bounded without its author having to know
	/// that. An identity wider than the bound yields NO key and is reported as unkeyable; it is never
	/// shortened to fit, because a truncated key is one two different messages can share, and sharing a
	/// key means the second is suppressed as a duplicate of the first on the success path, where nothing
	/// reports a dropped message.
	/// </para>
	/// </remarks>
	private static string? GetMessageId(IDispatchMessage message, IMessageContext context)
	{
		var candidate = ResolveMessageIdCandidate(message, context);

		return candidate is not null && candidate.Length > MaxDeduplicationKeyLength ? null : candidate;
	}

	/// <summary>
	/// Resolves the deduplication identity of a message, preferring the sources that survive a
	/// redelivery over the sources that are cheapest to read.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <strong>A deduplication key must be a property of the MESSAGE, never of the DELIVERY.</strong>
	/// The guarantee this subsystem provides is effectively-once processing of each
	/// <c>(MessageId, HandlerType)</c>, and that is worth nothing unless two deliveries of one message
	/// resolve to the SAME key. So the order below is ranked by stability across a redelivery.
	/// </para>
	/// <para>
	/// <strong>Why <see cref="IMessageContext.MessageId" /> is not consulted first, which it used to be.</strong>
	/// A message context is constructed per dispatch, and <c>MessageContext.MessageId</c> mints a fresh
	/// GUID in its own getter when nobody has assigned one. Read first, that made the key per-delivery:
	/// a redelivery of the same message produced a different key, no duplicate was ever detected, the
	/// handler ran again, and the dispatch reported success — the failure is silent, which is this
	/// framework's catastrophic class. Reading it first also made every source below it unreachable,
	/// because the minted value is never empty.
	/// </para>
	/// <para>
	/// <strong>And an assigned value is not automatically a message identity either.</strong> "Somebody
	/// set this" is a property of the WRITE; what a deduplication key needs is a property of the VALUE —
	/// that it is invariant across deliveries of one message. Those are different predicates, and three
	/// reachable public paths USED TO satisfy the first with a per-delivery value: <c>InMemoryTransportAdapter</c>
	/// and <c>CronTimerTransportAdapter</c> each assigned a fresh per-receive GUID, and
	/// <c>MessageMetadata.CreateDefault()</c> minted one that <c>IMessageMetadata.ApplyToContext()</c> then
	/// assigned. <b>All three now take or derive a stable identity instead</b> -- the adapters accept the
	/// delivery's own id, and the factory requires the caller to supply one. That is still why a
	/// payload-borne identity outranks the context entirely rather than merely outranking a minted one:
	/// the ordering does not depend on those three being fixed, and a consumer can always assign a
	/// per-delivery value by hand.
	/// </para>
	/// <para>
	/// <strong>RESIDUAL GAP, stated because an overstated guard is read as a closed one.</strong> The
	/// minted-value check below is NECESSARY AND NOT SUFFICIENT: it rejects a value the context invented
	/// and nobody assigned, and it cannot reject one that was invented and then assigned. <b>The three
	/// framework paths that did that are fixed, so the remaining exposure is a CONSUMER who assigns a
	/// per-delivery value of their own</b> -- narrower than before, and not closed. No bit on the context
	/// can separate "assigned" from "invariant", so closing it entirely still needs a refusal at the
	/// bottom of this order rather than a better guess in the middle of it: there is no stable identity to
	/// find for a message that has none, and manufacturing one is what produced the defect in the first
	/// place.
	/// </para>
	/// <para>
	/// <strong>What is NOT a substitute, and the reason is sharper than "it is a correlation key".</strong>
	/// <c>IMessageIdentityFeature.ExternalId</c> is a plain <see cref="string" /> that is never fabricated
	/// and already round-trips on the wire, which makes it a tempting slot. <strong>It carries TWO
	/// meanings.</strong> Its own contract documents it as "an external identifier for correlation with
	/// external systems" and every neighbour in that feature is a grouping key, so a consumer may
	/// legitimately set it to an order number; but the inbox retry drain writes a per-message identity into
	/// it. The value carries no provenance, so a reader cannot tell which writer wrote it — structurally
	/// the same defect as a context identifier that cannot say whether it was assigned or invented, which
	/// is why no guard on the member would fix it either. Keying on it would therefore sometimes collapse
	/// every message naming one external entity into a single entry, and that direction is the worse of
	/// the two: a message suppressed as a duplicate it never was is unrecoverable, where a handler running
	/// twice is covered by the standing idempotency obligation.
	/// </para>
	/// </remarks>
	[UnconditionalSuppressMessage(
		"Trimming",
		"IL2075:'this' argument does not satisfy 'DynamicallyAccessedMemberTypes.PublicProperties' in call to target method",
		Justification = "Message types are preserved through source generation and DI registration")]
	private static string? ResolveMessageIdCandidate(IDispatchMessage message, IMessageContext context)
	{
		// 1. The message's own identity, typed. IDomainEvent.EventId is an interface member carrying a
		//    per-event unique value that is part of the serialized payload, so it is identical on every
		//    delivery of that event by construction. This arm did not exist, and its absence is why the
		//    reflective fallback below used to resolve a domain event's CORRELATION id: DomainEvent
		//    exposes EventId, CorrelationId and CausationId and no MessageId at all. Typed rather than
		//    reflective, so it also costs nothing and raises no trimming question.
		if (message is IDomainEvent domainEvent && !string.IsNullOrEmpty(domainEvent.EventId))
		{
			return domainEvent.EventId;
		}

		// 2. The wire envelope's identity -- the producer's, carried with the message.
		if (context.GetItem<object>("MessageEnvelope") is IMessageEnvelope envelope
			&& !string.IsNullOrEmpty(envelope.MessageId))
		{
			return envelope.MessageId;
		}

		// 3. An identity a middleware placed in Items.
		var contextMessageId = context.GetItem<object>("MessageId");
		if (contextMessageId != null)
		{
			var fromItems = ToIdentityString(contextMessageId);
			if (!string.IsNullOrEmpty(fromItems))
			{
				return fromItems;
			}
		}

		// 4. An identity ASSIGNED to the context -- by the wire deserializer, or restored from the
		//    durable inbox entry on a retry drain. Only an assigned value is considered: a value the
		//    context minted for itself describes this delivery and not the message. For a context
		//    implementation that cannot distinguish the two, the value is taken as assigned, which is
		//    correct for every implementation that does not mint one.
		if (TryGetAssignedMessageId(context, out var assigned))
		{
			return assigned;
		}

		// 5. A consumer convention: a MessageId property on the message type. Kept because it is the
		//    only route for a message that is neither a domain event nor carried in an envelope. The
		//    CorrelationId arm that used to sit here is REMOVED -- a correlation id names a CONVERSATION,
		//    so using it as the key collapsed every message in one conversation to a single entry and
		//    suppressed all but the first as duplicates.
		var messageType = message.GetType();

		if (!MessageIdPropertyCache.TryGetValue(messageType, out var messageIdProperty))
		{
			messageIdProperty = messageType.GetProperty("MessageId");

			// Bounded cache: skip caching when full to prevent unbounded memory growth
			if (MessageIdPropertyCache.Count < MaxCacheEntries)
			{
				MessageIdPropertyCache.TryAdd(messageType, messageIdProperty);
			}
		}

		if (messageIdProperty != null)
		{
			var messageIdPropertyValue = messageIdProperty.GetValue(message);
			var fromProperty = ToIdentityString(messageIdPropertyValue);
			if (!string.IsNullOrEmpty(fromProperty))
			{
				return fromProperty;
			}
		}

		return null;
	}

	/// <summary>
	/// Gets the context's message identifier only when it was ASSIGNED rather than minted by the context
	/// itself.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <see cref="MessageContext" /> records whether its identifier was assigned, and that bit is the
	/// difference between "a producer told us what this message is" and "this context invented a value a
	/// microsecond ago" — two opposite facts that the <see cref="string" /> alone cannot separate. The bit
	/// is read through a pattern match rather than added to <see cref="IMessageContext" />, so no shipped
	/// interface changes and no consumer implementation acquires a member it has no concept of.
	/// </para>
	/// <para>
	/// The bit is read from the INTERFACE, never inferred from the concrete type. Inferring it is what
	/// made this unsound: the question is asked of an <see cref="IMessageContext" /> while only one
	/// implementation could answer it, so every other implementation had its identifier trusted by
	/// default — including one that mints its own in its constructor. Testing for the types known to mint
	/// does not fix that, it only moves it: the set of implementations is open, so each test closes one
	/// case and leaves the next silently trusted.
	/// </para>
	/// <para>
	/// An implementation that does not state its provenance answers <see langword="false" /> and supplies
	/// no key from here, which is the safe direction: the resolver then derives a key from a source whose
	/// meaning is unambiguous rather than treating a possibly-per-delivery value as the message's
	/// identity. Such a context is not stranded — an identity in <c>Items</c> and the wire envelope's own
	/// identifier both outrank this source and both state one meaning — and a message's payload-borne
	/// identity outranks the context entirely in either case.
	/// </para>
	/// </remarks>
	private static bool TryGetAssignedMessageId(IMessageContext context, out string? messageId)
	{
		if (!context.MessageIdWasAssigned)
		{
			messageId = null;
			return false;
		}

		messageId = context.MessageId;
		return !string.IsNullOrEmpty(messageId);
	}

	/// <summary>
	/// Renders a candidate identity as text, yielding <see langword="null" /> for a value whose textual
	/// form is not an identity.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The two untyped sources — an identity a middleware placed in <c>Items</c>, and a <c>MessageId</c>
	/// property found by convention — carry <see cref="object" />, so this conversion is what decides
	/// whether a value becomes a deduplication key. <see cref="object.ToString" /> is the wrong
	/// instrument for that decision: it is defined on every type and documented to return an
	/// implementation-specific description, so it answers for types that carry no identity semantics at
	/// all. A type that does not override it returns its own type NAME — the same text for every
	/// instance — so two unrelated messages render one key and the second is suppressed as a duplicate of
	/// the first. That happens on the success path, where nothing reports a dropped message.
	/// </para>
	/// <para>
	/// The accepted set is therefore closed, and every member's textual form is a documented,
	/// round-trippable identity: text as itself, a GUID in its canonical form, and the integral types.
	/// Anything else yields no key, which leaves the message undeduplicated and RECORDED as such, rather
	/// than keyed on a value that cannot tell it apart from another message. Formatting is
	/// culture-invariant because a key written on one host and read back on another must be the same key.
	/// </para>
	/// </remarks>
	private static string? ToIdentityString(object? value) => value switch
	{
		string text => text,
		Guid guid => guid.ToString("D", CultureInfo.InvariantCulture),
		long or ulong or int or uint or short or ushort or byte or sbyte =>
			((IFormattable)value).ToString(format: null, CultureInfo.InvariantCulture),
		_ => null,
	};

	/// <summary>
	/// Sets OpenTelemetry activity tags for inbox tracing.
	/// </summary>
	private static void SetInboxActivityTags(string messageId, IDispatchMessage message)
	{
		var activity = Activity.Current;
		if (activity == null)
		{
			return;
		}

		_ = activity.SetTag("inbox.enabled", value: true);
		_ = activity.SetTag("inbox.message_id", messageId);
		_ = activity.SetTag("inbox.message_type", message.GetType().Name);
	}

	[LoggerMessage(MiddlewareEventId.InboxDuplicateDetected, LogLevel.Information,
		"Message {MessageId} is duplicate, skipping")]
	private static partial void LogMessageIsDuplicate(ILogger<InboxMiddleware> logger, string messageId);

	[LoggerMessage(MiddlewareEventId.InboxDuplicateDetected + 30, LogLevel.Debug,
		"Marked message {MessageId} as processed in light mode")]
	private static partial void LogMarkedMessageAsProcessedInLightMode(ILogger<InboxMiddleware> logger, string messageId);

	[LoggerMessage(MiddlewareEventId.InboxDuplicateDetected + 31, LogLevel.Warning,
		"Message {MessageId} processing failed in light mode with error: {ErrorMessage}")]
	private static partial void LogMessageProcessingFailedInLightMode(
		ILogger<InboxMiddleware> logger,
		string messageId,
		string errorMessage);

	[LoggerMessage(MiddlewareEventId.InboxDuplicateDetected + 32, LogLevel.Error,
		"Exception during light mode processing for message {MessageId}")]
	private static partial void LogExceptionDuringLightModeProcessing(
		ILogger<InboxMiddleware> logger,
		string messageId,
		Exception ex);

	// Source-generated logging methods
	[LoggerMessage(MiddlewareEventId.InboxMiddlewareExecuting, LogLevel.Warning,
		"No identity could be resolved for {MessageTypeName}, so it passed through the inbox WITHOUT "
		+ "deduplication -- this message type is receiving at-least-once rather than effectively-once "
		+ "delivery. Give the message type its own identity, or configure a transport that supplies one.")]
	private partial void LogCannotProcessMessageWithoutIdentifier(string messageTypeName);

	[LoggerMessage(MiddlewareEventId.InboxMiddlewareExecuting + 10, LogLevel.Debug,
		"Processing message {MessageId} with inbox semantics")]
	private partial void LogProcessingMessage(string messageId);

	[LoggerMessage(MiddlewareEventId.InboxMiddlewareExecuting + 11, LogLevel.Warning,
		"No inbox store or deduplicator available, processing without inbox semantics")]
	private partial void LogNoInboxStoreOrDeduplicator();

	[LoggerMessage(MiddlewareEventId.InboxMiddlewareExecuting + 12, LogLevel.Error,
		"Exception occurred during inbox processing for message {MessageId}")]
	private partial void LogExceptionDuringInboxProcessing(string messageId, Exception ex);

	[LoggerMessage(MiddlewareEventId.InboxMessageProcessed, LogLevel.Information,
		"Message {MessageId} has already been processed, skipping")]
	private partial void LogMessageAlreadyProcessed(string messageId);

	[LoggerMessage(MiddlewareEventId.InboxMessageProcessed + 20, LogLevel.Warning,
		"Message {MessageId} is held by another processor and has not completed; returning a retryable failure so the delivery is not acknowledged")]
	private partial void LogMessageBeingProcessed(string messageId);

	[LoggerMessage(MiddlewareEventId.InboxMessageProcessed + 27, LogLevel.Warning,
		"Deduplication claim term lost before releasing message {MessageId}; the claim expired mid-handler and another caller re-claimed the id, so nothing was released. The re-claiming caller owns the message now.")]
	private partial void LogDedupClaimTermLostOnRelease(string messageId);

	[LoggerMessage(MiddlewareEventId.InboxMessageProcessed + 28, LogLevel.Warning,
		"Deduplication entry for message {MessageId} no longer existed when its handler completed (it outlived the deduplication window), so the completion was not recorded.")]
	private partial void LogDedupClaimTermLostOnComplete(string messageId);

	[LoggerMessage(MiddlewareEventId.InboxMessageProcessed + 26, LogLevel.Warning,
		"Lease term lost before finalizing message {MessageId} for handler {HandlerType}; the lease expired mid-handler and another processor reclaimed the entry. The reclaiming processor owns the outcome. Increase the inbox ProcessingTimeout if this recurs.")]
	private partial void LogLeaseTermLostOnFinalize(string messageId, string handlerType);

	[LoggerMessage(MiddlewareEventId.InboxMessageProcessed + 29, LogLevel.Warning,
		"The outcome of message {MessageId} for handler {HandlerType} could not be recorded after the handler returned; the handler's own result or exception is what the caller sees, and the entry is left for its lease or claim to settle. A redelivery after the lease expires can run the handler again.")]
	private partial void LogOutcomeNotRecorded(string messageId, string handlerType, Exception ex);

	[LoggerMessage(MiddlewareEventId.InboxMessageProcessed + 22, LogLevel.Debug,
		"Marked message {MessageId} as processed")]
	private partial void LogMarkedMessageAsProcessed(string messageId);

	[LoggerMessage(MiddlewareEventId.InboxMessageProcessed + 23, LogLevel.Warning,
		"Marked message {MessageId} as failed with error: {ErrorMessage}")]
	private partial void LogMarkedMessageAsFailed(string messageId, string errorMessage);

	[LoggerMessage(MiddlewareEventId.InboxMessageProcessed + 24, LogLevel.Error,
		"Marked message {MessageId} as failed due to exception")]
	private partial void LogMarkedMessageAsFailedDueToException(string messageId, Exception ex);

	/// <summary>
	/// Processes message using full inbox semantics with persistent storage.
	/// </summary>
	private async Task<IMessageResult> ProcessWithFullInboxAsync(
		string messageId,
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		// REFUSED UNTIL PROVEN OTHERWISE. Reaching this method means a dedup decision is about to be taken,
		// so from here on the honest default is that this dispatch was refused; the mark is upgraded to
		// Admitted immediately beside each handler invocation below.
		//
		// The reason it is set HERE rather than on each refusing exit is that the caller's guard is a
		// DENYLIST: a drain finalizes an entry unless the stage said Declined, so a new exit added later
		// that forgets to mark would read as consent and finalize an entry whose handler never ran, which
		// is silent and unrecoverable by retry. Defaulting to Declined inverts that: a forgotten mark costs
		// a redelivery against an idempotent handler, which is loud and recoverable. NotEvaluated then
		// means exactly one thing to the caller -- no dedup decision was reached, so the handler ran
		// through the rest of the pipeline -- which is what the three early-outs above leave behind.
		MarkInboxDisposition(context, InboxLeaseDisposition.Declined);

		// The composite key's second term, and it carries the MESSAGE's name -- this stage runs before the
		// handler fan-out, so no handler identity exists here and one claim covers every handler of this
		// dispatch. The parameter the stores name `handlerType` has never held a handler on any path.
		//
		// The value is the name the message DECLARES, not its CLR type name: a derived name embeds the
		// namespace and the assembly, so a namespace move or a rename changed the key of every message in
		// flight and a redelivery after the deployment missed its own entry and ran again. Light mode
		// composes its single-string key from the same term, so the two modes now agree.
		var handlerType = MessageNameHelper.GetDeduplicationName(message.GetType());

		// Highest-precedence atomic path: IScopedTransactionalInboxStore — a native transaction that commits
		// the handler's enlisted writes and the processed-mark together, giving an exactly-once STATE
		// TRANSITION over at-least-once delivery.
		//
		// Two families reach it, and the second is easy to miss. A document store brings its own scope (a
		// MongoDB session, a Cosmos DB TransactionalBatch). A RELATIONAL store reaches it too: SQL Server,
		// Postgres and Oracle each hold a row lock — UPDLOCK/HOLDLOCK or FOR UPDATE — from the claim-read,
		// through the handler, to the processed-mark commit, on one connection in one local transaction.
		// That lock is strictly stronger than the claim protocol's lease, so a second processor blocks,
		// unblocks, reads Processed and declines. Only a store that declares NEITHER the scoped capability
		// nor a decorator bridging onto one falls through to the idempotent claim protocol below.
		//
		// (This comment previously read "Everything else — including relational stores — falls through
		// UNCHANGED to the idempotent claim protocol below." That was superseded by the bridge and is the
		// opposite of what the three relational stores now do; OracleInboxStore states the bridge's intent
		// in prose and OracleInboxScopedSeamShould.SatisfyTheMiddlewareAtomicPathPredicate_WhenUndecorated
		// locks it. Removing the capability to match the old comment would demote three shipped stores from
		// an exactly-once state transition to at-least-once.)
		//
		// The SCOPED capability is probed, not the
		// union SupportsTransactional: the union is also satisfied by a plain relational store, which offers
		// no scope to hand the handler, so the union does not decide this branch. A decorated relational
		// store is a different case and still qualifies — the decorators bridge the scoped seam onto a
		// relational inner and report the scoped capability accordingly. Probed via the EFFECTIVE capability
		// (composing through decorators) with a fallback to the direct interface for plain stores, matching
		// the ValidateOnStart capability guards.
		var supportsScopedTransactional = _inboxStore is IInboxStoreCapabilities capabilities
			? capabilities.SupportsScopedTransactional
			: _inboxStore is IScopedTransactionalInboxStore;

		if (supportsScopedTransactional && _inboxStore is IScopedTransactionalInboxStore scopedTransactionalStore)
		{
			return await ProcessWithScopedTransactionAsync(
				scopedTransactionalStore, messageId, handlerType, message, context, nextDelegate, cancellationToken)
				.ConfigureAwait(false);
		}

		// Preferred path: a single atomic lease-claim admits exactly one processor and reclaims a dead
		// processor's expired lease in one compare-and-set — removing the check-then-act TOCTOU below under
		// which two concurrent redeliveries of the same (messageId, handlerType) could both be admitted. The
		// lease duration is the stuck-processing timeout. Stores that do not support lease claiming fall back
		// to the durable-status check-then-act path (the registration guard surfaces that weaker guarantee).
		// Probed via the EFFECTIVE capability so a decorator that declares ILeasedInboxStore but wraps a
		// non-leasing inner is not selected here (it would forward into a store with no lease path). Plain
		// stores fall back to the direct interface check. A type check ALONE was never sufficient: the two
		// claim protocols were once overloads on one interface, so declaring the interface said nothing
		// about which protocol the store actually implemented, and the unimplemented one threw at the first
		// deduplicated message.
		var supportsLeasedClaim = _inboxStore is IInboxStoreCapabilities leaseCapabilities
			? leaseCapabilities.SupportsLeasedClaim
			: _inboxStore is ILeasedInboxStore;

		if (supportsLeasedClaim && _inboxStore is ILeasedInboxStore leasedStore)
		{
			// The drain owns attempt accounting and any dead-letter handoff. Recognize that borrowed
			// responsibility before trying another acquisition: expiry must not let this stage replace
			// the drain's term and consume its final attempt before the drain can publish the outcome.
			if (CallerHoldsLeaseOnEntry(context, messageId, handlerType))
			{
				MarkInboxDisposition(context, InboxLeaseDisposition.Admitted);
				return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
			}

			var lease = await leasedStore
				.TryAcquireLeaseAsync(messageId, handlerType, _options.ProcessingTimeout, cancellationToken)
				.ConfigureAwait(false);

			if (lease is not { } heldLease)
			{
				// The refusal does not say whether the entry is terminal or held by a live lease, and only the
				// first is a settled duplicate. Read it to find out: this is the refusal path, not the hot path.
				MarkInboxDisposition(context, InboxLeaseDisposition.Declined);
				var refusedEntry = await _inboxStore!.GetEntryAsync(messageId, handlerType, cancellationToken).ConfigureAwait(false);
				return RefuseUnlessProcessed(messageId, refusedEntry?.Status);
			}

			MarkInboxDisposition(context, InboxLeaseDisposition.Admitted);

			// Finalize under the TERM the acquisition returned, never through the unfenced
			// MarkProcessedAsync/MarkFailedAsync. Those carry nothing identifying the holder, so a handler
			// that outran its lease would write onto the record of the processor that reclaimed it.
			return await ExecuteHandlerAndFinalizeUnderLeaseAsync(
					leasedStore, heldLease, messageId, handlerType, message, context, nextDelegate, cancellationToken)
				.ConfigureAwait(false);
		}

		// Remaining path: the claim protocol (IClaimableInboxStore). The claim is one atomic first-writer-wins
		// write in the store, so exactly one of N concurrent deliveries is admitted. This path used to read the
		// entry and decide on THIS host's clock whether a Processing entry had timed out, then re-admit it by a
		// separate write: two redeliveries after the timeout both read the expired entry and both ran the
		// handler. A claim never expires on its own, so a holder that crashes leaves the entry Processing and
		// every redelivery is refused as in flight -- loud, and settled by the broker's own redelivery limit --
		// rather than admitted twice. A store that needs a bounded stall declares the lease protocol.
		var supportsClaim = _inboxStore is IInboxStoreCapabilities claimCapabilities
			? claimCapabilities.SupportsClaim
			: _inboxStore is IClaimableInboxStore;

		if (!supportsClaim || _inboxStore is not IClaimableInboxStore claimableStore)
		{
			throw new InvalidOperationException(
				$"The registered inbox store '{_inboxStore!.GetType().FullName}' supports none of the atomic admission "
				+ $"protocols ({nameof(IScopedTransactionalInboxStore)}, {nameof(ILeasedInboxStore)}, "
				+ $"{nameof(IClaimableInboxStore)}). Without one, concurrent duplicate deliveries could both run the "
				+ "handler, so the inbox refuses to deduplicate with it. Implement one of them on the store.");
		}

		if (!await claimableStore.TryClaimAsync(messageId, handlerType, cancellationToken).ConfigureAwait(false))
		{
			MarkInboxDisposition(context, InboxLeaseDisposition.Declined);
			var refusedEntry = await _inboxStore.GetEntryAsync(messageId, handlerType, cancellationToken).ConfigureAwait(false);
			return RefuseUnlessProcessed(messageId, refusedEntry?.Status);
		}

		MarkInboxDisposition(context, InboxLeaseDisposition.Admitted);

		return await ExecuteHandlerAndFinalizeUnderClaimAsync(
				claimableStore, messageId, handlerType, message, context, nextDelegate, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <summary>
	/// Builds the result for a delivery whose entry this caller could not claim: a settled duplicate when the
	/// entry is <see cref="InboxStatus.Processed"/>, otherwise a retryable failure, because an entry held by
	/// another processor has not been handled yet.
	/// </summary>
	private IMessageResult RefuseUnlessProcessed(string messageId, InboxStatus? status)
	{
		if (status == InboxStatus.Processed)
		{
			LogMessageAlreadyProcessed(messageId);
			RecordDeduplicated(DispositionDuplicate, ModeFull);
			return DuplicateSuppressed;
		}

		LogMessageBeingProcessed(messageId);
		RecordDeduplicated(DispositionInFlight, ModeFull);
		return InFlightElsewhere;
	}

	/// <summary>
	/// Reports what this stage did with the dispatch, so a caller that owns finalization of the entry can
	/// tell an invocation that ran from one that was refused. The two are otherwise indistinguishable: both
	/// surface as a successful dispatch.
	/// </summary>
	private static void MarkInboxDisposition(IMessageContext context, InboxLeaseDisposition disposition) =>
		context.GetOrCreateInboxLeaseFeature().Disposition = disposition;

	/// <summary>
	/// Determines whether the dispatching caller already holds a lease on this exact entry, and is therefore
	/// the claim holder rather than a competitor for it.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The match is on the entry the term was issued for, not merely on a term being present, and that is
	/// load-bearing rather than defensive: a batch context copies every feature from the first message's
	/// context onto a context representing many messages, so a term issued for one entry is reachable from a
	/// dispatch covering others. The identity check is what stops it admitting them. Do not reduce this to a
	/// presence test.
	/// </para>
	/// <para>
	/// The term is not re-validated against the store, and cannot be: no leased-store operation checks a term
	/// without acquiring one, so a read here would be a check-then-act and would reintroduce the race the
	/// lease protocol exists to remove. A lease that lapses between the caller's acquisition and this point is
	/// therefore undetectable here -- but the caller already runs the handler under a term it never
	/// re-validates, learning of a lapse only at its own fenced finalize. This moves that exposure rather than
	/// widening it.
	/// </para>
	/// </remarks>
	private static bool CallerHoldsLeaseOnEntry(IMessageContext context, string messageId, string handlerType)
	{
		var held = context.GetInboxLeaseFeature();

		return held is { Lease: not null }
			&& string.Equals(held.MessageId, messageId, StringComparison.Ordinal)
			&& string.Equals(held.HandlerType, handlerType, StringComparison.Ordinal);
	}

	/// <summary>
	/// Runs the handler for a message admitted through the lease protocol, then finalizes the durable entry
	/// under the term the acquisition returned: <see cref="InboxStatus.Processed"/> on success,
	/// <see cref="InboxStatus.Failed"/> on failure or exception.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A <see langword="false"/> result from either fenced write means this caller lost its term: its lease
	/// lapsed and another processor reclaimed the entry mid-handler. The message is NOT re-run and NOT
	/// failed here — the live holder owns the outcome now. The handler having already run is the documented
	/// at-least-once behaviour, so this is logged rather than raised, but it is logged as a warning because
	/// it means the configured processing timeout is shorter than real handler duration.
	/// </para>
	/// <para>
	/// The finalizing write runs under <see cref="CreateFinalizationCancellation"/>, never the caller's token:
	/// once the handler has returned its effect exists, and a cancellation that stopped the write would leave
	/// the entry to its lease and let a redelivery run the handler again. A write that fails or times out is
	/// logged and the handler's own result or exception is what the caller sees.
	/// </para>
	/// </remarks>
	private async Task<IMessageResult> ExecuteHandlerAndFinalizeUnderLeaseAsync(
		ILeasedInboxStore leasedStore,
		LeaseToken lease,
		string messageId,
		string handlerType,
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		IMessageResult result;
		try
		{
			result = await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			// The handler's exception is what the caller must see; recording the failure only keeps the entry retryable.
			using var failure = CreateFinalizationCancellation();
			try
			{
				if (!await leasedStore.FailAsync(messageId, handlerType, lease, ex.Message, failure.Token).ConfigureAwait(false))
				{
					LogLeaseTermLostOnFinalize(messageId, handlerType);
				}
				else
				{
					LogMarkedMessageAsFailedDueToException(messageId, ex);
				}
			}
			catch (Exception finalizeException)
			{
				LogOutcomeNotRecorded(messageId, handlerType, finalizeException);
			}

			throw;
		}

		using var finalization = CreateFinalizationCancellation();
		try
		{
			if (result.Succeeded)
			{
				if (await leasedStore.CompleteAsync(messageId, handlerType, lease, finalization.Token).ConfigureAwait(false))
				{
					LogMarkedMessageAsProcessed(messageId);
				}
				else
				{
					LogLeaseTermLostOnFinalize(messageId, handlerType);
				}
			}
			else
			{
				var errorMessage = result.ErrorMessage ?? "Message processing failed";

				if (await leasedStore.FailAsync(messageId, handlerType, lease, errorMessage, finalization.Token).ConfigureAwait(false))
				{
					LogMarkedMessageAsFailed(messageId, errorMessage);
				}
				else
				{
					LogLeaseTermLostOnFinalize(messageId, handlerType);
				}
			}
		}
		catch (Exception finalizeException)
		{
			LogOutcomeNotRecorded(messageId, handlerType, finalizeException);
		}

		return result;
	}

	/// <summary>
	/// Creates the cancellation for a write that records the outcome of a handler that has already returned.
	/// </summary>
	/// <remarks>
	/// It is deliberately not linked to the caller's token. A caller cancels for its own reasons -- a client
	/// disconnect, a transport's handler timeout, a host stopping -- and by this point none of them can undo the
	/// handler's effect; all a cancellation can still do is stop the inbox from recording it, which turns one
	/// execution into two on the next delivery. The write is bounded instead by the processing timeout, the
	/// same span the lease runs for, so a store that never answers cannot hold the dispatch longer than the
	/// lease would have held the entry.
	/// </remarks>
	private CancellationTokenSource CreateFinalizationCancellation()
	{
		var source = new CancellationTokenSource();
		BoundFinalization(source);
		return source;
	}

	private void BoundFinalization(CancellationTokenSource source)
	{
		var bound = _options.ProcessingTimeout;
		if (bound > TimeSpan.Zero)
		{
			source.CancelAfter(bound < MaxFinalizationBound ? bound : MaxFinalizationBound);
		}
	}

	/// <summary>
	/// Runs the handler for a message admitted through the claim protocol, then finalizes the claim:
	/// <see cref="IInboxStore.MarkProcessedAsync"/> on success, <see cref="IClaimableInboxStore.ReleaseAsync"/>
	/// on failure or exception, so a redelivery can claim the message again.
	/// </summary>
	private async Task<IMessageResult> ExecuteHandlerAndFinalizeUnderClaimAsync(
		IClaimableInboxStore claimableStore,
		string messageId,
		string handlerType,
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		IMessageResult result;
		try
		{
			result = await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			// The handler's exception is what the caller must see; the release only keeps the message retryable.
			using var release = CreateFinalizationCancellation();
			try
			{
				await claimableStore.ReleaseAsync(messageId, handlerType, release.Token).ConfigureAwait(false);
				LogMarkedMessageAsFailedDueToException(messageId, ex);
			}
			catch (Exception finalizeException)
			{
				LogOutcomeNotRecorded(messageId, handlerType, finalizeException);
			}

			throw;
		}

		// Not the caller's token, for the reason given on CreateFinalizationCancellation.
		using var finalization = CreateFinalizationCancellation();
		try
		{
			if (result.Succeeded)
			{
				await _inboxStore!.MarkProcessedAsync(messageId, handlerType, finalization.Token).ConfigureAwait(false);
				LogMarkedMessageAsProcessed(messageId);
			}
			else
			{
				await claimableStore.ReleaseAsync(messageId, handlerType, finalization.Token).ConfigureAwait(false);
				LogMarkedMessageAsFailed(messageId, result.ErrorMessage ?? "Message processing failed");
			}
		}
		catch (Exception finalizeException)
		{
			LogOutcomeNotRecorded(messageId, handlerType, finalizeException);
		}

		return result;
	}
	/// <summary>
	/// Processes an admitted full-inbox message through a document-store native transaction
	/// (<see cref="IScopedTransactionalInboxStore"/>): the handler runs and the processed-mark commits inside a
	/// single provider-native transaction that rolls back together on failure (exactly-once).
	/// </summary>
	private async Task<IMessageResult> ProcessWithScopedTransactionAsync(
		IScopedTransactionalInboxStore store,
		string messageId,
		string handlerType,
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		IMessageResult? capturedResult = null;

		// The store runs its own statements -- the claim read, the processed-mark, the commit or rollback --
		// under storeCancellation. Until the handler starts it follows the caller, so a caller that gives up
		// while waiting on another processor's lock stops waiting. Once the handler starts it stops following
		// the caller, and once the handler returns it is bounded by the processing timeout instead: the
		// handler's effect exists by then, and a caller cancellation could only stop the inbox from recording
		// it (see CreateFinalizationCancellation).
		using var storeCancellation = new CancellationTokenSource();
		var followCaller = cancellationToken.UnsafeRegister(
			static source => ((CancellationTokenSource)source!).Cancel(), storeCancellation);

		try
		{
			var processed = await store.TryProcessTransactionallyAsync(
				messageId,
				handlerType,
				async (scope, _) =>
				{
					// Waits for a cancellation already in flight, so after this line the store's token can no
					// longer be cancelled by the caller; one that landed first means the handler never starts.
					await followCaller.DisposeAsync().ConfigureAwait(false);
					storeCancellation.Token.ThrowIfCancellationRequested();

					// Expose the opaque provider-native scope (under the shared key that
					// MessageContextExtensions.GetInboxTransactionScope reads) so a consumer handler can enlist
					// its own writes (scope.AsMongoSession() / scope.AsCosmosBatch()) atomically with the mark.
					context.SetItem(MessageContextExtensions.InboxTransactionScopeKey, scope);

					IMessageResult result;
					try
					{
						result = await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
					}
					finally
					{
						BoundFinalization(storeCancellation);
					}

					capturedResult = result;

					// The handler ran on THIS dispatch, so the caller may finalize the entry. Marked after
					// the invocation returns rather than before it, so the mark reports what happened
					// instead of what was intended. A failure result aborts the transaction below and the
					// caller throws on the failed result before it ever reads this, so an abort cannot
					// leave a committed Admitted behind.
					MarkInboxDisposition(context, InboxLeaseDisposition.Admitted);

					if (!result.Succeeded)
					{
						// Roll the native transaction back so nothing is marked processed and the message is
						// redelivered — never commit a mark for a handler that reported failure.
						throw new InboxTransactionAbortException();
					}
				},
				storeCancellation.Token).ConfigureAwait(false);

			if (!processed)
			{
				LogMessageAlreadyProcessed(messageId);
				RecordDeduplicated(DispositionDuplicate, ModeFull);
				return DuplicateSuppressed;
			}

			LogMarkedMessageAsProcessed(messageId);
			return capturedResult ?? MR.Success();
		}
		catch (InboxTransactionAbortException)
		{
			// Handler reported a failure result; the transaction was rolled back. Surface the failure result.
			var errorMessage = capturedResult?.ErrorMessage ?? "Message processing failed";
			LogMarkedMessageAsFailed(messageId, errorMessage);
			return capturedResult!;
		}
		finally
		{
			// A no-op once the handler has started; covers the store returning without ever invoking it.
			await followCaller.DisposeAsync().ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Internal sentinel used to roll a transactional-inbox handler back when the handler returns a
	/// <em>failure</em> result (as opposed to throwing): it aborts the provider transaction so nothing is
	/// marked processed, and is caught by the transactional path which then returns the captured failure result.
	/// </summary>
	[SuppressMessage(
		"Design",
		"CA1064:Exceptions should be public",
		Justification = "Private control-flow sentinel used only to roll back the transactional-inbox handler; " +
			"it never escapes the middleware and is never observed by consumers.")]
	private sealed class InboxTransactionAbortException : Exception
	{
	}

	/// <summary>
	/// The TENANT term of the deduplication key. Always concrete, so the key's shape does not vary by
	/// deployment mode.
	/// </summary>
	/// <remarks>
	/// <para>
	/// With no tenant context registered, or none resolved, the term is the framework's reserved
	/// untenanted sentinel rather than an absent segment — the same representation the document stores'
	/// composed ids use. A resolved tenant that cannot name a partition (over-length, or carrying
	/// surrounding whitespace) fails closed here, matching what the relational stores already do with
	/// such a term rather than quietly deduplicating under a value nobody established.
	/// </para>
	/// <para>
	/// <b>A known weakening, stated because it is the cost of closing a worse hole.</b> The tenant is
	/// read from ambient context, so it is a property of the DELIVERY where every other term is a
	/// property of the message. A redelivery that arrives outside the scope the first delivery ran under
	/// resolves a different term and the handler runs again — at-least-once, which handlers are already
	/// required to tolerate. Omitting the term instead makes two tenants sharing one producer-chosen
	/// message id collapse onto one key, which acknowledges and discards the loser's message with
	/// nothing reporting it. The second failure is silent and the first is not, so the term stays.
	/// </para>
	/// </remarks>
	// Keyed on deployment MODE, never on whether a context happens to be registered. The framework always
	// registers a single-tenant default, so "is an ITenantContext present" reports every deployment as
	// multi-tenant -- the same reasoning the compliance stores carry, and the reason they take the context
	// and the options as required parameters rather than a nullable context.
	//
	// BEHAVIOUR IS PRESERVED EXACTLY, which matters because this feeds the dedup key and a changed key
	// strands every existing entry:
	//   RequireTenant == false  -> Untenanted.TenantId, which is what a null context produced before
	//   RequireTenant == true   -> FromContext(...), which is what a registered resolving context produced
	private string DedupTenantTerm() =>
		_requireTenant
			? KeyedTenantPartition.FromContext(_tenantContext).TenantId
			: KeyedTenantPartition.Untenanted.TenantId;

	/// <summary>
	/// Processes message using light mode with in-memory deduplication.
	/// </summary>
	private async Task<IMessageResult> ProcessWithLightModeAsync(
		string messageId,
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		// REFUSED UNTIL PROVEN OTHERWISE, for the reason given at the top of the full-inbox path: the
		// caller's guard is a denylist, so an unmarked exit must read as a refusal rather than as consent.
		MarkInboxDisposition(context, InboxLeaseDisposition.Declined);

		var expiry = TimeSpan.FromHours(_options.DeduplicationExpiryHours);

		// Single atomic-claim primitive (converged dedup seam): claim-before-execute through
		// IClaimableDeduplicator, replacing the racy IsDuplicateAsync -> MarkProcessedAsync check-then-mark
		// (a TOCTOU race under which two concurrent duplicates could both observe "not duplicate" and both
		// run the handler). IsDuplicateAsync/MarkProcessedAsync remain on the interface for read-only stats,
		// but are no longer the dedup decision path.
		if (_deduplicator is not IClaimableDeduplicator claim)
		{
			// Fail LOUD rather than silently degrade to the non-atomic path: the whole point of the seam is
			// that concurrent-duplicate admission is atomic. The default InMemoryDeduplicator is claim-capable.
			throw new InvalidOperationException(
				$"The registered IInMemoryDeduplicator ('{_deduplicator!.GetType().FullName}') does not implement " +
				"IClaimableDeduplicator. Without atomic claiming the inbox light mode would fall back to a non-atomic " +
				"check-then-act under which concurrent duplicates can both execute the handler. Register a claim-capable " +
				"deduplicator (the default InMemoryDeduplicator supports atomic claiming).");
		}

		// The WHOLE triple, not the bare message id. Light mode has no store to hold a composite column
		// key and no store to emit a tenant predicate, so every term the guarantee names has to be in
		// this one string or it is in nothing: the key used to be the layer prefix plus the message id,
		// which made two message types sharing one producer-chosen id, and two tenants sharing one, read
		// as duplicates of each other. Both drop a message on the SUCCESS path -- the loser is
		// acknowledged, so the transport deletes a message no handler ever saw, and nothing raises.
		var claimKey = SegmentedKey.Compose(
			ClaimKeyLayer,
			DedupTenantTerm(),
			messageId,
			MessageNameHelper.GetDeduplicationName(message.GetType()));

		// Atomically claim the message id: first writer wins and proceeds; the rest are duplicates.
		var claimToken = await claim.TryClaimAsync(claimKey, expiry, cancellationToken).ConfigureAwait(false);
		if (claimToken is not { } heldClaim)
		{
			// Only a completed claim is a settled duplicate. A claim still running may yet fail and release,
			// so acknowledging this delivery would let the transport delete a message nothing has finished.
			if (await claim.IsCompletedAsync(claimKey, cancellationToken).ConfigureAwait(false))
			{
				LogMessageIsDuplicate(_logger, messageId);
				RecordDeduplicated(DispositionDuplicate, ModeLight);
				return DuplicateSuppressed;
			}

			LogMessageBeingProcessed(messageId);
			RecordDeduplicated(DispositionInFlight, ModeLight);
			return InFlightElsewhere;
		}

		try
		{
			// Execute the message handler while holding the claim.
			var result = await nextDelegate(message, context, cancellationToken)
				.ConfigureAwait(false);

			// The handler ran on this dispatch, so the caller may finalize.
			MarkInboxDisposition(context, InboxLeaseDisposition.Admitted);


			if (result.Succeeded)
			{
				// Settle the claim so a redelivery reads as a duplicate rather than as still in flight. Recorded
				// whoever holds the id now; false only when the entry has expired away.
				if (!await claim.CompleteAsync(claimKey, heldClaim, cancellationToken).ConfigureAwait(false))
				{
					LogDedupClaimTermLostOnComplete(messageId);
				}

				LogMarkedMessageAsProcessedInLightMode(_logger, messageId);
			}
			else
			{
				// Release the claim so a redelivery of the failed message can be re-admitted. A false result
				// means this caller's claim had already lapsed and been taken by another caller, so there was
				// nothing of ours to release -- read it rather than discarding it, or a release that did
				// nothing is indistinguishable from one that worked.
				if (!await claim.ReleaseAsync(claimKey, heldClaim, cancellationToken).ConfigureAwait(false))
				{
					LogDedupClaimTermLostOnRelease(messageId);
				}

				LogMessageProcessingFailedInLightMode(_logger, messageId, result.ErrorMessage ?? string.Empty);
			}

			return result;
		}
		catch (Exception ex)
		{
			// Release the claim on exception so the message stays retryable on redelivery. As above, a false
			// result means the claim had already lapsed and belongs to someone else now.
			if (!await claim.ReleaseAsync(claimKey, heldClaim, cancellationToken).ConfigureAwait(false))
			{
				LogDedupClaimTermLostOnRelease(messageId);
			}

			LogExceptionDuringLightModeProcessing(_logger, messageId, ex);
			throw;
		}
	}

	/// <summary>
	/// Creates a logging scope with inbox context.
	/// </summary>
	private IDisposable? CreateInboxLoggingScope(string messageId, IDispatchMessage message)
	{
		var inboxMode = _inboxStore != null ? "Full" : "Light";
		return InboxLogScope(_logger, messageId, message.GetType().Name, true, inboxMode);
	}

	private sealed class Instruments
	{
		[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
			Justification = "The meter is owned by the IMeterFactory, which disposes it with the container.")]
		internal Instruments(IMeterFactory meterFactory)
		{
			var meter = meterFactory.Create(DispatchTelemetryConstants.Meters.Inbox, "1.0.0");
			Processed = meter.CreateCounter<long>(
				"dispatch.inbox.processed",
				unit: "{messages}",
				description: "Number of inbox messages processed, tagged with inbox.result (success/failure/error) and inbox.mode (full/light).");

			// dispatch.inbox.processed folds a duplicate skip into inbox.result=success (total throughput);
			// this counter records the dedup dispositions separately, so dedup-rate is computable.
			Deduplicated = meter.CreateCounter<long>(
				"dispatch.inbox.deduplicated",
				unit: "{messages}",
				description: "Number of inbox messages skipped by deduplication, tagged with inbox.disposition (duplicate/in-flight) and inbox.mode (full/light).");
			Unkeyed = meter.CreateCounter<long>(
				"dispatch.inbox.unkeyed",
				unit: "{messages}",
				description: "Number of messages that passed through the inbox WITHOUT deduplication because no "
					+ "identity could be resolved, tagged with inbox.message_type. A non-zero value means that "
					+ "message type is receiving at-least-once rather than effectively-once delivery.");
		}

		internal Counter<long> Processed { get; }

		internal Counter<long> Deduplicated { get; }

		internal Counter<long> Unkeyed { get; }
	}
}
