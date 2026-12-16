// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Serialization;
using Excalibur.EventSourcing.Diagnostics;
using Excalibur.EventSourcing.Implementation;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Outbox;

/// <summary>
/// Stages integration messages that an append committed and a save never managed to stage.
/// </summary>
/// <remarks>
/// <para>
/// THE HOLE THIS CLOSES. <c>SaveAsync</c> appends events, then stages their integration messages. The
/// two writes go to stores that share no atomic unit, and the only record that a message is owed is a
/// per-instance field, so it dies with the process. A crash or a staging failure between the two
/// leaves the event durable, no outbox row, and nothing that distinguishes it from an event that was
/// published. Silent, and reachable with one connection fault after the append.
/// </para>
/// <para>
/// THE EVENT STORE IS THE OBLIGATION RECORD. Nothing new is persisted to mark a message owed. This
/// service reads appended integration events and stages them, which needs no atomic unit spanning
/// two stores -- the reason it works for providers that cannot offer a transaction -- and adds
/// nothing at all to the per-dispatch path.
/// </para>
/// <para>
/// THREE PROPERTIES, each from <c>spec/tla/OutboxAppendStageReconcile.tla</c> rather than from taste,
/// and the third was found as a defect in the first draft of this design:
/// </para>
/// <list type="number">
/// <item><description>
/// <c>Conflict</c> COUNTS AS ACCEPTED. The receipt and the message row are inserted in one
/// <b>Serializable transaction</b>, the receipt written second; they share a commit, so a receipt
/// existing means this message was accepted. (This read "one conditional write" until the
/// distinction was found to matter: a receipt can never be durable without its row, but the row
/// CAN outlive the receipt, because receipt cleanup is expiry-driven while an unsent row is never
/// purged. A row without a receipt is therefore a reachable state, and it is not handled here.) Only
/// <c>AdmissionExpired</c> and <c>Unknown</c> are refusals. This is also why the reconciler need not
/// reproduce the repository's submission identity at all.
/// </description></item>
/// <item><description>
/// THE DEADLINE IS FRESH. Derived from this service's clock, never from the event. An event-derived
/// deadline can already be expired when the reconciler reaches it, and then every retry recomputes
/// the same expired value and is refused forever -- the <c>_O_StaleDeadline</c> arm.
/// </description></item>
/// <item><description>
/// THE CHECKPOINT ADVANCES ONLY PAST ACCEPTED EVENTS, AND STOPS AT THE FIRST REFUSAL. Without a
/// checkpoint the reconciler stays eligible after a successful stage; cleanup then deletes the
/// receipt, nothing refuses a second attempt, and one event yields TWO message rows. Advancing past
/// a REFUSED event is the opposite failure: it drops the obligation silently, which is the defect
/// this service exists to prevent.
/// </description></item>
/// </list>
/// <para>
/// A refusal is signalled by throwing from the apply callback, which <see cref="GlobalStreamPageLoop"/>
/// reports as a poison event while returning the last SUCCESSFUL position -- so the checkpoint
/// advances to exactly the prefix that was accepted and no further.
/// </para>
/// </remarks>
internal sealed partial class OutboxReconciliationService : BackgroundService
{
	private const string ProjectionKey = "owed-integration-messages";

	private readonly IGlobalStreamQuery _query;
	private readonly IOutboxPreparer _preparer;
	private readonly ISubscriptionCheckpointStore _checkpoints;
	private readonly StoredEventResolver _resolver;
	private readonly IPayloadSerializer _payloadSerializer;
	private readonly OutboxReconciliationOptions _options;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger<OutboxReconciliationService> _logger;

	public OutboxReconciliationService(
		IGlobalStreamQuery query,
		IOutboxStore outboxStore,
		ISubscriptionCheckpointStore checkpoints,
		IEventSerializer eventSerializer,
		IPayloadSerializer payloadSerializer,
		IServiceProvider serviceProvider,
		IOptions<OutboxReconciliationOptions> options,
		TimeProvider timeProvider,
		ILogger<OutboxReconciliationService> logger)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(outboxStore);
		_query = query ?? throw new ArgumentNullException(nameof(query));

		// The preparer is a CAPABILITY of the store rather than a DI service, exactly as the repository
		// obtains it. Refusing here is the earliest honest point: a reconciler without it could bind a
		// subscription, read pages, and stage nothing, which is indistinguishable from having no
		// reconciler while reporting a healthy host.
		_preparer = outboxStore.GetService(typeof(IOutboxPreparer)) as IOutboxPreparer
			?? throw new InvalidOperationException(
				$"The outbox reconciler requires an outbox store offering {nameof(IOutboxPreparer)}; " +
				$"'{outboxStore.GetType().Name}' does not. The SQL Server and in-memory stores offer it once " +
				"outbox metadata serialization is registered.");
		_checkpoints = checkpoints ?? throw new ArgumentNullException(nameof(checkpoints));
		_payloadSerializer = payloadSerializer ?? throw new ArgumentNullException(nameof(payloadSerializer));
		_resolver = StoredEventResolver.Create(eventSerializer, serviceProvider);
		_options = options.Value;
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));

		if (_options.BatchSize <= 0)
		{
			throw new ArgumentOutOfRangeException(nameof(options), _options.BatchSize, "BatchSize must be positive.");
		}

		if (_options.AdmissionWindow <= TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException(nameof(options), _options.AdmissionWindow, "AdmissionWindow must be positive.");
		}
	}

	/// <inheritdoc />
	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		// The binding is what makes this a single reconciler rather than a race between hosts: the
		// checkpoint advance below is conditional on still holding it.
		var member = new SubscriptionMember(ProjectionKey, DefinitionHash: "outbox-owed-v1", Destination: "outbox");
		var roster = await _checkpoints
			.BindSubscriptionAsync(_options.SubscriptionName, [member], stoppingToken)
			.ConfigureAwait(false);

		// Refuse rather than poll forever against a subscription this host does not own. A reconciler that
		// cannot advance a checkpoint would restage the same prefix on every pass, forever.
		var bound = roster.Members.FirstOrDefault(m => string.Equals(m.ProjectionKey, ProjectionKey, StringComparison.Ordinal))
			?? throw new InvalidOperationException(
				$"The outbox reconciler could not bind '{ProjectionKey}' under subscription '{_options.SubscriptionName}'.");

		while (!stoppingToken.IsCancellationRequested)
		{
			var progressed = false;
			try
			{
				progressed = await ReconcileOnePageAsync(bound.BindingId, stoppingToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				return;
			}
			catch (Exception ex)
			{
				// The obligation is durable in the event store, so a failed pass loses nothing: the next
				// pass reads the same prefix. Backing off and continuing is therefore strictly better than
				// ending the host, which would leave the owed messages unstaged for good.
				LogPassFailed(ex);
			}

			if (!progressed)
			{
				await Task.Delay(_options.IdleDelay, _timeProvider, stoppingToken).ConfigureAwait(false);
			}
		}
	}

	/// <summary>Reads one page and stages whatever it finds owed. Returns whether anything advanced.</summary>
	/// <remarks>
	/// Internal rather than private so the arms can drive exactly ONE pass. Driving ExecuteAsync instead
	/// would make every assertion depend on the idle delay and on when cancellation lands, which is the
	/// shape that produces a test that passes for timing reasons rather than for the property.
	/// </remarks>
	internal async Task<bool> ReconcileOnePageAsync(Guid bindingId, CancellationToken cancellationToken)
	{
		var position = await _checkpoints
			.GetCheckpointAsync(_options.SubscriptionName, ProjectionKey, cancellationToken)
			.ConfigureAwait(false) ?? 0L;

		var page = await _query
			.ReadAllAsync(new GlobalStreamPosition(position, DateTimeOffset.MinValue), _options.BatchSize, cancellationToken)
			.ConfigureAwait(false);

		if (page.Count == 0)
		{
			return false;
		}

		var walk = await GlobalStreamPageLoop.WalkAsync(
			position,
			page,
			source: "outbox-reconciler",
			through: null,
			include: null,
			tombstone: null,
			apply: StageIfOwedAsync,
			cancellationToken).ConfigureAwait(false);

		if (walk.PoisonEvent is { } refused)
		{
			LogRefused(refused.GlobalPosition, walk.PoisonError);
		}

		if (walk.DeliveredThrough is not { } accepted)
		{
			// Nothing was accepted, so the checkpoint must not move. Returning false backs off rather
			// than spinning on a prefix that is currently refusing.
			return false;
		}

		var outcome = await _checkpoints.AdvanceCheckpointAsync(
			_options.SubscriptionName,
			ProjectionKey,
			bindingId,
			expectedPosition: position,
			newPosition: accepted.GlobalPosition,
			cancellationToken).ConfigureAwait(false);

		if (outcome != CheckpointAdvanceOutcome.Advanced)
		{
			// Another host holds the binding, or the position moved under this pass. Both mean this pass's
			// work is already someone else's; staging was idempotent, so nothing is lost by standing down.
			LogAdvanceDeclined(outcome);
			return false;
		}

		return !walk.BackOff;
	}

	/// <summary>Stages one event's integration message, or passes over an event that owes nothing.</summary>
	private async ValueTask StageIfOwedAsync(PositionedEvent stored, CancellationToken cancellationToken)
	{
		var domainEvent = _resolver.Resolve(stored.Event);
		if (domainEvent is not IIntegrationEvent)
		{
			// Not an integration event, or an erasure tombstone the resolver declined. Nothing is owed, so
			// the walk may cover it and the checkpoint may pass it.
			return;
		}

		// The SAME construction the repository uses, deliberately: one shared factory is what keeps a
		// replayed message identical to the one a live save would have staged.
		var message = IntegrationMessageFactory.Create(
			domainEvent,
			stored.Event.AggregateId,
			stored.Event.AggregateType,
			_payloadSerializer,
			_timeProvider);

		var prepared = await _preparer
			.PrepareMessageAsync(message, _timeProvider.GetUtcNow() + _options.AdmissionWindow, cancellationToken)
			.ConfigureAwait(false);

		var result = await prepared.StageAsync(cancellationToken).ConfigureAwait(false);

		// Conflict is ACCEPTED: a receipt exists, and the receipt and the row are written in one
		// Serializable transaction, so the message is there. Only a refusal throws -- which halts the walk
		// and leaves the checkpoint at the last accepted event.
		//
		// KNOWN GAP, do not read the halt as safe in every case: a row whose receipt has been deleted by
		// expiry cleanup -- which an unsent row outlives, because only a SENT row is ever purged -- makes
		// this insert hit the primary key and answer Unknown. Unknown is a refusal, so the walk halts
		// here forever and the checkpoint never advances past this event, blocking every later one.
		if (result is not (OutboxStageResult.Staged or OutboxStageResult.AlreadyStaged or OutboxStageResult.Conflict))
		{
			throw new InvalidOperationException(
				$"Reconciling the integration message for event '{stored.Event.EventId}' at global position {stored.GlobalPosition} was refused ({result}). The checkpoint stays below it so the obligation is retried.");
		}

		LogReconciled(stored.Event.EventId, stored.GlobalPosition, result);
	}

	[LoggerMessage(EventId = EventSourcingEventId.OutboxReconcilerStaged, Level = LogLevel.Information,
		Message = "Reconciled an owed integration message for event {EventId} at global position {Position} ({Result}).")]
	private partial void LogReconciled(string eventId, long position, OutboxStageResult result);

	[LoggerMessage(EventId = EventSourcingEventId.OutboxReconcilerRefused, Level = LogLevel.Warning,
		Message = "The outbox reconciler was refused at global position {Position}; the checkpoint stays below it and the obligation is retried.")]
	private partial void LogRefused(long position, Exception? error);

	[LoggerMessage(EventId = EventSourcingEventId.OutboxReconcilerAdvanceDeclined, Level = LogLevel.Information,
		Message = "The outbox reconciler's checkpoint advance was declined ({Outcome}); another host holds the binding or the position moved.")]
	private partial void LogAdvanceDeclined(CheckpointAdvanceOutcome outcome);

	[LoggerMessage(EventId = EventSourcingEventId.OutboxReconcilerPassFailed, Level = LogLevel.Warning,
		Message = "An outbox reconciliation pass failed. The obligation is durable in the event store, so the next pass reads the same prefix.")]
	private partial void LogPassFailed(Exception error);
}
