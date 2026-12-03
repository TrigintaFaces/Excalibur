// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Versioning;
using Excalibur.EventSourcing.Diagnostics;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// Background service that hosts a <see cref="IGlobalStreamProjection{TState}"/>,
/// continuously reading from the global event stream via <see cref="IGlobalStreamQuery"/>
/// and applying events to the projection state.
/// </summary>
/// <typeparam name="TState">The projection state type.</typeparam>
/// <remarks>
/// <para>
/// This host manages the lifecycle of a global stream projection, including:
/// <list type="bullet">
/// <item>Reading events from the global stream in configurable batches</item>
/// <item>Applying events to the projection via <see cref="IGlobalStreamProjection{TState}.ApplyAsync"/></item>
/// <item>Tracking processing position for checkpoint/resume</item>
/// <item>Graceful shutdown with cancellation support</item>
/// </list>
/// </para>
/// <para>
/// Events from the event store are <see cref="StoredEvent"/> records and must be
/// deserialized to <see cref="IDomainEvent"/> before applying to the projection.
/// This host uses <see cref="IEventSerializer"/> for deserialization.
/// </para>
/// </remarks>
public sealed partial class GlobalStreamProjectionHost<TState> : BackgroundService
	where TState : class, new()
{
	// This host is a singleton BackgroundService, but IGlobalStreamQuery / IGlobalStreamProjection /
	// ISubscriptionCheckpointStore / ICursorMapStore are typically scoped (provider-specific SQL impls).
	// Capturing them directly would be a captive dependency (scope-validation throw, or a connection
	// pinned for the process lifetime), so they are resolved from a fresh scope per polling cycle
	// — the same pattern the sibling AsyncProjectionProcessingHost documents and uses.
	private readonly IServiceScopeFactory _scopeFactory;
	private Guid _bindingId;
	private readonly IOptions<GlobalStreamProjectionOptions> _options;
	private readonly ILogger<GlobalStreamProjectionHost<TState>> _logger;
	private readonly ProjectionObservability? _observability;
	private readonly ProjectionHealthState? _healthState;
	private readonly StoredEventResolver _eventResolver;

	private readonly Dictionary<string, long> _pendingCursorUpdates = new(StringComparer.Ordinal);
	private GlobalStreamPosition _currentPosition = GlobalStreamPosition.Start;

	// The last position durably persisted to the checkpoint store. On a flush/processing failure the host
	// rolls _currentPosition back to this so it resumes from the durable checkpoint and reprocesses the
	// un-checkpointed events — the checkpoint, not the in-memory position, is the source of truth.
	private GlobalStreamPosition _checkpointedPosition = GlobalStreamPosition.Start;

	/// <summary>
	/// The position this host last saw DURABLY stored, or null when it has never stored one.
	/// </summary>
	/// <remarks>
	/// Kept separately from <see cref="_checkpointedPosition"/> because that field cannot express "no
	/// checkpoint yet" -- it defaults to position 0, which is also a legitimate stored value. The
	/// compare-and-set needs those two states distinguished: a host that believes no checkpoint exists
	/// must lose to a writer that has since created one.
	/// </remarks>
	private long? _durableCheckpoint;
	private long _eventsSinceCheckpoint;

	/// <summary>Consecutive supersessions, reset by this reader's next durable advance.</summary>
	/// <remarks>
	/// A single supersession is ordinary: two readers overlap during a rolling deploy and one adopts the
	/// other's mark. REPEATED supersession with no advance in between is a standoff, and re-contending
	/// forever is a LIVELOCK that no log line makes visible -- the reader is running, polling, and never
	/// processing. Standing down was a silent permanent stall; re-contending without this counter is a
	/// silent permanent livelock, which is better only in that it recovers if the winner stops.
	/// </remarks>
	private int _consecutiveSupersessions;

	// Consecutive polls held at a gap or refused as unordered; bounded the same way as supersessions so a
	// stall that never clears reaches health rather than only the log.
	private int _consecutiveHeldPages;

	/// <summary>Consecutive supersessions this reader tolerates before reporting itself unhealthy.</summary>
	/// <remarks>
	/// Deliberately a constant and deliberately small. A rolling deploy overlaps two readers for a few
	/// cycles, so one or two losses are normal and must not raise an alarm; a reader that has lost five
	/// times without once advancing is not overlapping, it is losing a standoff it cannot win. The value
	/// is not configurable because a consumer tuning it upward would be silencing the only signal that
	/// distinguishes a livelock from ordinary contention, and the correct response to a false alarm here
	/// is to find the second writer rather than to widen the window.
	/// </remarks>
	private const int SupersessionsBeforeUnhealthy = 5;

	/// <summary>
	/// Initializes a new instance of the <see cref="GlobalStreamProjectionHost{TState}"/> class.
	/// </summary>
	/// <param name="scopeFactory">
	/// The scope factory used to resolve the (typically scoped) global-stream query, projection, checkpoint
	/// store, and optional cursor-map store from a fresh scope per polling cycle (avoids a captive dependency
	/// in this singleton host).
	/// </param>
	/// <param name="eventSerializer">The event serializer for deserializing stored events.</param>
	/// <param name="options">The projection host options.</param>
	/// <param name="logger">The logger.</param>
	/// <param name="serviceProvider">The service provider for resolving internal observability services.</param>
	public GlobalStreamProjectionHost(
		IServiceScopeFactory scopeFactory,
		IEventSerializer eventSerializer,
		IOptions<GlobalStreamProjectionOptions> options,
		ILogger<GlobalStreamProjectionHost<TState>> logger,
		IServiceProvider serviceProvider)
	{
		_scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
		ArgumentNullException.ThrowIfNull(eventSerializer);
		_options = options ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));

		// Resolve internal observability types from DI (optional, never fails)
		ArgumentNullException.ThrowIfNull(serviceProvider);
		_observability = serviceProvider.GetService(typeof(ProjectionObservability))
			as ProjectionObservability;
		_healthState = serviceProvider.GetService(typeof(ProjectionHealthState))
			as ProjectionHealthState;

		// The same resolver every reader uses, so the read model folds the shape the write model does.
		_eventResolver = StoredEventResolver.Create(eventSerializer, serviceProvider);
	}

	/// <summary>
	/// This host's stable subscription name: always namespaced to this host kind, and distinguished
	/// within it by the configured projection name when the consumer supplied one, or by
	/// <typeparamref name="TState"/> when they did not.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A roster is keyed by subscription name, so two hosts sharing a name share one roster. The
	/// namespace prefix is applied UNCONDITIONALLY rather than only to the derived form, which is what
	/// makes a collision with the asynchronous processing host's subscription inexpressible instead of
	/// merely unlikely: that host binds under the configured name bare, so a configured name that was
	/// returned bare here would bind both hosts to one roster. This host's work set is a single plain
	/// state instance and is never an entry in that host's projection registry, so every member of the
	/// shared roster would be permanently unattestable by one side or the other — a liveness failure that
	/// satisfies every safety assertion while denying every attestation forever.
	/// </para>
	/// <para>
	/// The configured name is COMPOSED INTO the namespaced form rather than replacing it, so an explicit
	/// name still distinguishes two global-stream hosts over the same state type from one another — which
	/// is what a consumer running two of them needs — while neither can reach the other host kind's
	/// namespace.
	/// </para>
	/// </remarks>
	private string SubscriptionName
	{
		get
		{
			var configured = _options.Value.ProjectionName;
			var distinguisher =
				string.IsNullOrWhiteSpace(configured)
				|| string.Equals(configured, GlobalStreamProjectionOptions.DefaultProjectionName, StringComparison.Ordinal)
					? ProjectionKey
					: configured;

			return SubscriptionNamespace + distinguisher;
		}
	}

	/// <summary>
	/// The namespace every subscription name this host binds under begins with.
	/// </summary>
	private const string SubscriptionNamespace = "GlobalStreamProjection:";

	/// <summary>
	/// This host's single roster member key, and the second half of every cursor key it addresses.
	/// </summary>
	/// <remarks>
	/// Shared by the binding and the cursor rather than spelled at each site: the member row and its
	/// checkpoint are addressed by the SAME pair, so a cursor derived any other way is aimed at a row the
	/// binding never wrote — read as absent, advanced as an orphan, and left behind by a release that
	/// nonetheless reports success.
	/// </remarks>
	private static string ProjectionKey => SubscriptionKeys.ProjectionKey(typeof(TState));

	/// <summary>
	/// Binds this host's single-member roster before any cursor is read or advanced.
	/// </summary>
	/// <param name="checkpointStore">The checkpoint store for this run.</param>
	/// <param name="options">The resolved projection options.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A task that completes when the binding is established or already matches.</returns>
	/// <remarks>
	/// <para>
	/// THIS HOST PREVIOUSLY BOUND NOTHING. It read and compare-and-set advanced a cursor keyed on the
	/// subscription name while calling the binding operation nowhere, so the one shared cursor a binding
	/// most obviously protects was the only cursor with no binding at all. Two deployments configured
	/// with different state types under one subscription name would each advance it as if they owned it.
	/// </para>
	/// <para>
	/// Its roster has exactly one member, and that is a property of this host rather than a
	/// simplification: it is generic over a single state type and holds no projection registry, so that
	/// type IS its work set. The destination is empty because this host advertises no destination
	/// identity, which is the case the contract already requires a consumer to cover through the
	/// subscription scope.
	/// </para>
	/// <para>
	/// Extracted from the execute loop rather than inlined there, because inlining it pushed that
	/// method past the class-coupling limit. The limit was the right signal: this is a distinct
	/// responsibility with its own failure mode.
	/// </para>
	/// </remarks>
	private async Task<SubscriptionMember> BindRosterAsync(
		ISubscriptionCheckpointStore checkpointStore,
		GlobalStreamProjectionOptions options,
		CancellationToken cancellationToken)
	{
		var member = new SubscriptionMember(
			ProjectionKey: ProjectionKey,
			DefinitionHash: SubscriptionKeys.DefinitionFingerprint(
				options.SubscriptionScope,
				options.SubscriptionRevision,
				typeof(TState).Assembly.GetName().Name ?? string.Empty,
				ProjectionKey,
				destination: string.Empty),
			Destination: string.Empty);

		var roster = await checkpointStore.BindSubscriptionAsync(SubscriptionName, [member], cancellationToken).ConfigureAwait(false);
		return roster.Members.Single(m => m.ProjectionKey == ProjectionKey);
	}

	/// <inheritdoc />
	[UnconditionalSuppressMessage("AOT", "IL3050",
		Justification = "Event deserialization is inherently dynamic; projection host requires runtime type resolution.")]
	[UnconditionalSuppressMessage("Trimming", "IL2026",
		Justification = "Event deserialization requires type metadata; consumers must preserve event types.")]
    private async Task<long?> RestoreCheckpointAsync(GlobalStreamProjectionOptions options, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = ProjectionCapacitySource.Checkpoints(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ISubscriptionCheckpointStore>());
        var member = await BindRosterAsync(store, options, cancellationToken).ConfigureAwait(false);
        _bindingId = member.BindingId;
        return member.Position;
    }

    private async Task ReconcileCheckpointAsync(ISubscriptionCheckpointStore store, CancellationToken cancellationToken)
    {
        var current = await store.ReadSubscriptionAsync(SubscriptionName, cancellationToken).ConfigureAwait(false);
        var member = current.Members.FirstOrDefault(m => m.ProjectionKey == ProjectionKey);
        if (member?.BindingId != _bindingId)
        {
            throw new SubscriptionBindingRetiredException();
        }
        _durableCheckpoint = member.Position;
        _currentPosition = new GlobalStreamPosition(member.Position ?? 0, DateTimeOffset.MinValue);
        _checkpointedPosition = _currentPosition;
    }

	/// <inheritdoc />
	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		var opts = _options.Value;
		var state = new TState();

		// BIND BEFORE READING OR ADVANCING A CURSOR. This host previously bound NOTHING: it read and
		// compare-and-set advanced a cursor keyed on the subscription name while calling
		// BindSubscriptionAsync nowhere, so the one shared cursor a binding most obviously protects was
		// the only cursor with no binding at all. Two deployments configured with different state types
		// under one subscription name would each advance that cursor as if they owned it.
		//
		// Its roster has exactly one member, and that is a property of this host rather than a
		// simplification: it is generic over a single TState and holds no projection registry, so the
		// state type IS its work set. The destination is empty because this host advertises no
		// destination identity capability -- the subscription scope must identify the destination, which
		// is what the contract already requires of a consumer in that case.
		var lastCheckpoint = await RestoreCheckpointAsync(opts, stoppingToken).ConfigureAwait(false);

		// RESUMING IS ONLY CORRECT IF THE STATE SURVIVED TOO, and a fresh TState was just constructed above.
		//
		// This host restores its POSITION from a durable checkpoint while always starting from new TState().
		// For an ACCUMULATOR -- a counter, a dashboard aggregate, an in-memory view a consumer reads -- that
		// combination silently discards every event before the resume point, and it does so WORSE the better
		// the consumer configured their infrastructure: with an in-memory checkpoint the host replays from
		// zero and is accidentally right, while a durable checkpoint store -- which the projections
		// documentation recommends registering -- resumes at the stored position holding nothing.
		// Durability made this host worse, which is the inversion that makes it a defect rather than a
		// limitation.
		//
		// For SCRATCH state the same combination is correct, because the durable effect already landed
		// inside the apply method and replaying would repeat it. Neither behaviour is safe for both
		// readings, so the consumer declares which one they built and the host obeys it rather than
		// SO THE DEFAULT IS THE SAFE ONE AND RESUMING IS THE OPT-IN. An undeclared consumer gets the
		// rebuild, which is correct for the accumulator reading their own contract documents -- the apply
		// method is handed 'the current projection state', and a fresh instance at position 500 is not that.
		//
		// Replaying is tolerable for the scratch reading precisely because this framework ALREADY requires
		// it: CheckpointInterval's own remarks state that external handler effects must be idempotent,
		// since their commit and the checkpoint commit are separate operations. A consumer relying on that
		// contract survives a replay; one relying on an accumulator does NOT survive a resume. Only one of
		// the two defaults is safe under both readings, and this is it.
		//
		// Refusing an undeclared value at startup was the first design and it was wrong: it would have
		// broken every existing consumer's boot to fix a defect that a safe default fixes silently and
		// correctly, and a mandatory startup refusal is the exact shape that has already cost a production
		// outage in this framework.
		var resumeFromCheckpoint =
			opts.StateDurability == GlobalStreamProjectionStateDurability.ProcessLocalScratch;

		if (lastCheckpoint.HasValue && resumeFromCheckpoint)
		{
			_currentPosition = new GlobalStreamPosition(lastCheckpoint.Value, DateTimeOffset.MinValue);
			_checkpointedPosition = _currentPosition;
		}

		// AND THE EXPECTED VALUE MUST AGREE WITH WHERE WE ACTUALLY STARTED. _durableCheckpoint is what the
		// advance presents as the CAS's EXPECTED position. Carrying the stored value while folding from
		// zero would make this host's first advance a REWIND -- expected 500, writing 10 -- which the store's
		// rewind guard exists to refuse. Not resuming and still claiming the stored position is incoherent,
		// and it would have turned a fix into a stall.
		_durableCheckpoint = resumeFromCheckpoint ? lastCheckpoint : null;

		LogProjectionHostStarted(SubscriptionName);

		while (!stoppingToken.IsCancellationRequested)
		{
			try
			{
				// Resolve the (scoped) query/projection/stores from a fresh scope per polling cycle so this
				// singleton host never captures a scoped dependency. Host-level accumulators
				// (_currentPosition, _checkpointedPosition, _eventsSinceCheckpoint, _pendingCursorUpdates,
				// state) stay on the host; only the DI-resolved collaborators are per-cycle.
				await using var scope = _scopeFactory.CreateAsyncScope();
				var provider = scope.ServiceProvider;
				var globalStreamQuery = provider.GetRequiredService<IGlobalStreamQuery>();
				var projection = provider.GetRequiredService<IGlobalStreamProjection<TState>>();
				var checkpointStore = ProjectionCapacitySource.Checkpoints(provider, provider.GetRequiredService<ISubscriptionCheckpointStore>());
				var cursorMapStore = provider.GetService<ICursorMapStore>();

				var events = await ProjectionCapacitySource.ReadAsync(provider, globalStreamQuery,
                    ct => globalStreamQuery.ReadAllAsync(_currentPosition, opts.BatchSize, ct), stoppingToken).ConfigureAwait(false);

				if (events.Count == 0)
				{
					// No new events; wait before polling again
					await Task.Delay(opts.IdlePollingInterval, stoppingToken).ConfigureAwait(false);
					continue;
				}

				// Apply each event through the shared page loop. On a poison event (deserialize failure, null
				// deserialization, or apply failure) the walk STOPS at that event and the checkpoint never
				// advances past it, so the read model can never silently drift from the event log. The host
				// marks itself unhealthy and re-reads from the last good position on the next poll: a
				// transient failure self-heals on retry; a permanent one stays unhealthy until an operator
				// acts. The checkpoint written below claims every position at or below it was applied, so the
				// walk also cuts the page at its first missing position, here where the checkpoint is
				// written, and not only in the contiguity decorator a consumer's earlier IGlobalStreamQuery
				// registration displaces.
				//
				// A category projection receives only its declared aggregate types; the others are passed
				// over unread and the checkpoint advances through them.
				var categories = (projection as IGlobalStreamCategoryProjection<TState>)?.AggregateTypes;
				var walk = await WalkPageAsync(events, globalStreamQuery, categories, projection, state, cursorMapStore is not null,
					stoppingToken).ConfigureAwait(false);
				var poisonEncountered = walk.BackOff;
				var lastGoodPosition = walk.DeliveredThrough is { } through
					? new GlobalStreamPosition(through.GlobalPosition, through.Event.Timestamp)
					: null;
				_eventsSinceCheckpoint += walk.Covered;

				if (walk.PoisonEvent is { } poisonEvent)
				{
					// Poison event: record + mark unhealthy. The walk already halted at it.
					LogEventProcessingError(SubscriptionName, poisonEvent.Event.EventId, walk.PoisonError!);
					try
					{
						_observability?.RecordError(typeof(TState).Name, walk.PoisonError!.GetType().Name);
					}
					catch
					{
						/* swallow */
					}

					try
					{
						_healthState?.RecordInlineError(typeof(TState).Name);
					}
					catch
					{
						/* swallow */
					}
				}

				// Advance ONLY to the last successfully-applied event's global position. On a poison
				// event this leaves the checkpoint at/just-before it so it is reprocessed on the next
				// read, never skipped. If the first event in the batch was poison, position is unchanged.
				if (lastGoodPosition is not null)
				{
					_currentPosition = lastGoodPosition;
				}

				// Checkpoint if needed -- persist position so restarts resume here (only ever the
				// last-good position; never past a poison event).
				if (_eventsSinceCheckpoint >= opts.CheckpointInterval)
				{
					// Save the cursor map FIRST, then advance the checkpoint. The checkpoint is the source
					// of truth on restart (the host resumes reading events AFTER the checkpoint position),
					// so the only safe partial-failure direction is cursor-map-ahead-of-checkpoint: if the
					// checkpoint write fails, the cursor map is merely ahead and a restart reprocesses
					// (idempotent whole-map replace), never skips. Writing the checkpoint first would let it
					// advance past an un-saved cursor map, and a multi-stream resume would then skip events.
					// Invariant: cursor-map >= checkpoint, NEVER checkpoint > cursor-map. (The two stores are
					// decoupled and neither is transaction-bearing, so ordering — not a cross-store
					// transaction — is the fix.)
					if (cursorMapStore is not null && _pendingCursorUpdates.Count > 0)
					{
						await ProjectionCapacitySource.WriteAsync(provider, cursorMapStore,
                            ct => cursorMapStore.SaveCursorMapAsync(SubscriptionName, _pendingCursorUpdates, ct), stoppingToken)
							.ConfigureAwait(false);
						_pendingCursorUpdates.Clear();
					}

					// Compare-and-set, not a blind write. If another reader of this subscription has moved
					// the checkpoint since we last saw it, writing ours would drag the mark BACKWARDS and
					// the whole span between the two positions would be delivered again.
					var outcome = await checkpointStore.AdvanceCheckpointAsync(
							SubscriptionName, ProjectionKey, _bindingId, _durableCheckpoint, _currentPosition.Position,
							stoppingToken)
						.ConfigureAwait(false);

					if (outcome == CheckpointAdvanceOutcome.Superseded)
					{
						// STAND BY, DO NOT EXIT. Returning here ends the background service permanently,
						// and that is only safe if the winner is guaranteed to keep running. Nothing
						// guarantees it: after a rolling deploy the surviving process would be the one
						// that stood down, no reader would be processing this subscription, and the
						// application would still report healthy. A permanent exit turns a transient
						// overlap into a permanent stall, which is the worse failure precisely because
						// nothing downstream can detect it.
						LogCheckpointSuperseded(SubscriptionName, _currentPosition.Position);

						// A BOUND ON REPEATED LOSSES, surfaced through health rather than a log line. A warning
						// is read by whoever goes looking; a health state is read by the orchestrator that
						// decides whether this instance is doing its job. Swallowed exactly as the poison-event
						// recording below is, because a health sink must never be able to stop the loop it
						// describes.
						_consecutiveSupersessions++;

						if (_consecutiveSupersessions >= SupersessionsBeforeUnhealthy)
						{
							try
							{
								_healthState?.RecordInlineError(typeof(TState).Name);
							}
							catch
							{
								/* swallow */
							}
						}

						// Adopt the winner's mark so this reader stops re-reading the span already
						// covered, then keep polling. If the winner stops, this reader takes over.
						await ReconcileCheckpointAsync(checkpointStore, stoppingToken).ConfigureAwait(false);

						_eventsSinceCheckpoint = 0;
						continue;
					}

					// THIS reader advanced, so any standoff is over. Reset before the rollback target is
					// recorded: a reader that wins once is contending normally, whatever it lost before.
					_consecutiveSupersessions = 0;

					// The checkpoint is now durable — record it as the rollback target.
					_durableCheckpoint = _currentPosition.Position;
					_checkpointedPosition = _currentPosition;

					LogCheckpointSaved(SubscriptionName, _currentPosition.Position);
					_eventsSinceCheckpoint = 0;
				}

				// Report lag as current position (consumers compute actual lag externally)
				try
				{
				}
				catch
				{
					/* swallow */
				}

				LogBatchProcessed(SubscriptionName, events.Count, _currentPosition.Position);

				// On a poison event, back off before re-reading so we don't tight-loop on a permanent
				// failure; the next read resumes from the unadvanced checkpoint (reprocess, not skip).
				if (poisonEncountered)
				{
					await Task.Delay(opts.IdlePollingInterval, stoppingToken).ConfigureAwait(false);
				}
			}
			catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
			{
				break;
			}
            catch (SubscriptionBindingRetiredException)
            {
                // A retired lifetime cannot recover by retrying its old token.
                throw;
            }
			catch (Exception ex)
			{
				LogProjectionHostError(SubscriptionName, ex);

				// Roll back to the last durably-checkpointed position and discard the pending cursor updates
				// for the un-checkpointed batch. A failed flush (cursor-map OR checkpoint write) must never
				// leave the in-memory position or the pending buffer ahead of what is durable: the host
				// re-reads from the checkpoint and reprocesses (idempotent), so no cursor entry is lost, the
				// checkpoint never advances past its cursor map, and _pendingCursorUpdates stays bounded
				// across repeated failures.
				_currentPosition = _checkpointedPosition;
				_eventsSinceCheckpoint = 0;
				_pendingCursorUpdates.Clear();

				// Wait before retrying to avoid tight error loops
				await Task.Delay(opts.IdlePollingInterval, stoppingToken).ConfigureAwait(false);
			}
		}

		// Persist final checkpoint position on graceful shutdown (scoped resolution — no captive dependency).
		if (_eventsSinceCheckpoint > 0)
		{
			try
			{
				await using var finalScope = _scopeFactory.CreateAsyncScope();
				var finalProvider = finalScope.ServiceProvider;
				var checkpointStore = ProjectionCapacitySource.Checkpoints(finalProvider, finalProvider.GetRequiredService<ISubscriptionCheckpointStore>());
				var cursorMapStore = finalProvider.GetService<ICursorMapStore>();

				// Same ordering invariant as the periodic checkpoint: cursor map FIRST, checkpoint LAST,
				// so a partial failure can only leave the cursor map ahead of the checkpoint, never the
				// reverse (which would skip events on a multi-stream resume).
				if (cursorMapStore is not null && _pendingCursorUpdates.Count > 0)
				{
					await ProjectionCapacitySource.WriteAsync(finalProvider, cursorMapStore,
                            ct => cursorMapStore.SaveCursorMapAsync(SubscriptionName, _pendingCursorUpdates, ct), CancellationToken.None)
						.ConfigureAwait(false);
					_pendingCursorUpdates.Clear();
				}

				var shutdownOutcome = await checkpointStore.AdvanceCheckpointAsync(
						SubscriptionName, ProjectionKey, _bindingId, _durableCheckpoint, _currentPosition.Position,
						CancellationToken.None)
					.ConfigureAwait(false);

				if (shutdownOutcome == CheckpointAdvanceOutcome.Superseded)
				{
					// We are shutting down anyway, so there is nothing to stop. Record it: a superseded
					// shutdown write means another reader took this subscription over while we ran, which
					// is worth knowing when reconciling what each instance processed.
					LogCheckpointSuperseded(SubscriptionName, _currentPosition.Position);
				}
				else
				{
					_durableCheckpoint = _currentPosition.Position;
					_checkpointedPosition = _currentPosition;

					LogCheckpointSaved(SubscriptionName, _currentPosition.Position);
				}
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				LogProjectionHostError(SubscriptionName, ex);
			}
		}

		LogProjectionHostStopped(SubscriptionName);
	}

	#region Logging

	[LoggerMessage(EventSourcingEventId.ProjectionStarted, LogLevel.Information,
		"Global stream projection host started for {ProjectionName}")]
	private partial void LogProjectionHostStarted(string projectionName);

	[LoggerMessage(EventSourcingEventId.ProjectionStopped, LogLevel.Information,
		"Global stream projection host stopped for {ProjectionName}")]
	private partial void LogProjectionHostStopped(string projectionName);

	[LoggerMessage(EventSourcingEventId.ProjectionCheckpointSaved, LogLevel.Debug,
		"Checkpoint saved for {ProjectionName} at position {Position}")]
	private partial void LogCheckpointSaved(string projectionName, long position);

	[LoggerMessage(EventSourcingEventId.ProjectionCheckpointSuperseded, LogLevel.Warning,
		"Projection {ProjectionName} could not advance its checkpoint to {Position}: another reader has "
		+ "moved it. This host is standing down; the other reader owns the subscription.")]
	private partial void LogCheckpointSuperseded(string projectionName, long position);

	[LoggerMessage(EventSourcingEventId.ProjectionBatchProcessed, LogLevel.Debug,
		"Batch of {EventCount} events processed for {ProjectionName}, position now at {Position}")]
	private partial void LogBatchProcessed(string projectionName, int eventCount, long position);

	[LoggerMessage(EventSourcingEventId.ProjectionError, LogLevel.Error,
		"Error processing event {EventId} in projection {ProjectionName}")]
	private partial void LogEventProcessingError(string projectionName, string eventId, Exception ex);

	[LoggerMessage(EventSourcingEventId.ErasedEventSkipped, LogLevel.Debug,
		"Skipping erased (tombstoned) event {EventId} at global position {GlobalPosition}; advancing past it")]
	private partial void LogErasedEventSkipped(string eventId, long globalPosition);

	[LoggerMessage(EventSourcingEventId.ProjectionBehind, LogLevel.Error,
		"Global stream projection host error for {ProjectionName}")]
	private partial void LogProjectionHostError(string projectionName, Exception ex);

	[LoggerMessage(EventSourcingEventId.ProjectionCheckpointHeldAtGap, LogLevel.Warning,
		"Projection {ProjectionName} read a page with position {MissingPosition} missing; its checkpoint is held "
		+ "below it until the position commits. The global stream query must return the contiguous run.")]
	private partial void LogCheckpointHeldAtGap(string projectionName, long missingPosition);

	#endregion Logging

	/// <summary>
	/// Walks a page through the shared page loop from the current position, so the checkpoint written for
	/// it cannot pass a missing position or a poison event, and reports a held page to health once it persists.
	/// </summary>
	/// <param name="events">The page as read.</param>
	/// <param name="query">The query that produced it, named in diagnostics.</param>
	/// <param name="categories">The aggregate types a category projection declares, or <see langword="null"/>.</param>
	/// <param name="projection">The projection each applicable event is applied to.</param>
	/// <param name="state">The projection state.</param>
	/// <param name="trackCursors">Whether a cursor map store is registered.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>How far the checkpoint may advance; an unordered page is reported as held at the current position.</returns>
	private async ValueTask<GlobalStreamPageWalk> WalkPageAsync(
		IReadOnlyList<PositionedEvent> events, IGlobalStreamQuery query, IReadOnlySet<string>? categories,
		IGlobalStreamProjection<TState> projection, TState state, bool trackCursors, CancellationToken cancellationToken)
	{
		GlobalStreamPageWalk walk;
		try
		{
			walk = await GlobalStreamPageLoop.WalkAsync(
				_currentPosition.Position,
				events,
				query.GetType().Name,
				through: null,
				categories is null ? null : stored => categories.Contains(stored.Event.AggregateType),
				stored =>
				{
					LogErasedEventSkipped(stored.Event.EventId, stored.GlobalPosition);

					// Advance the per-stream cursor alongside the checkpoint. Erasure preserves the event's
					// stream identity and version, and advancing the checkpoint while leaving the cursor map
					// behind is the one direction this host treats as unsafe: a multi-stream resume from a
					// checkpoint that is ahead of the cursor map can skip events.
					TrackCursor(stored.Event, trackCursors);
				},
				async (stored, token) =>
				{
					var domainEvent = _eventResolver.Resolve(stored.Event)!;
					await projection.ApplyAsync(domainEvent, state, token).ConfigureAwait(false);

					// Applied: track the per-stream cursor (the GLOBAL ordinal is the walk's, not the Version).
					TrackCursor(stored.Event, trackCursors);
				},
				cancellationToken).ConfigureAwait(false);

			if (walk.MissingPosition is { } position)
			{
				LogCheckpointHeldAtGap(SubscriptionName, position);
			}
		}
		catch (InvalidOperationException ex)
		{
			// An unordered or repeating page is a provider fault, refused by the walk before anything is
			// applied. Handled here rather than by the outer catch, which rolls the position back and would
			// re-apply the events already folded since the last checkpoint into the in-memory state on every
			// retry. Reported to health at once rather than after the held-page bound.
			LogProjectionHostError(SubscriptionName, ex);
			walk = new GlobalStreamPageWalk(0, null, _currentPosition.Position + 1, null, null);
			_consecutiveHeldPages = SupersessionsBeforeUnhealthy - 1;
		}

		var held = walk.MissingPosition is not null;
		if (!held)
		{
			_consecutiveHeldPages = 0;
		}
		else if (++_consecutiveHeldPages >= SupersessionsBeforeUnhealthy)
		{
			try
			{
				_healthState?.RecordInlineError(typeof(TState).Name);
			}
			catch
			{
				/* swallow: a health sink must never stop the loop it describes */
			}
		}

		return walk;
	}

	private void TrackCursor(StoredEvent stored, bool trackCursors)
	{
		if (trackCursors)
		{
			_pendingCursorUpdates[$"{stored.AggregateType}:{stored.AggregateId}"] = stored.Version;
		}
	}

    private sealed class SubscriptionBindingRetiredException : InvalidOperationException
    {
        public SubscriptionBindingRetiredException()
            : base("The global projection binding was retired. Restart the host to bind a new lifetime.") { }
    }

}
