// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;

using Excalibur.Dispatch.LeaderElection;
using Excalibur.EventSourcing.Diagnostics;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Projections;

internal sealed partial class ProjectionRebuildService
{
	/// <summary>
	/// Rebuilds in place, durably: clears the destination once per rebuild, folds through the projection's live
	/// apply path, and checkpoints progress after every page, so a restart resumes instead of starting over.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Why the live apply path is correct here.</b> The destination is cleared before the first page, so every
	/// row it holds afterwards was written by this rebuild. The live path loads a row, skips the events at or
	/// below its position and folds the rest. On a cleared destination that is a replay; on a resumed one it is
	/// the remainder of one. A row that a crashed run wrote past its last checkpoint is handled by the same skip.
	/// </para>
	/// <para>
	/// <b>Progress is a subscription member</b> under its own subscription name, so the binding identifier the
	/// checkpoint store mints at bind is the rebuild identifier, and every progress advance is conditional on it.
	/// Completion releases the member; the next call then starts a new rebuild with a new identifier.
	/// </para>
	/// <para>
	/// <b>Exclusion.</b> When a leader-election factory is registered, the rebuild holds an election keyed by the
	/// projection for its whole run, refuses to start without it, and confirms the tenure before it writes a page
	/// and again before it checkpoints one. A holder that cannot confirm it stops without checkpointing.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode("Folds and flushes through IProjectionStore, which serializes the projection type reflectively.")]
	[RequiresDynamicCode("Folds and flushes through IProjectionStore, which serializes the projection type reflectively.")]
	private async Task ReplayDurablyAsync<TProjection>(IServiceProvider services, ProjectionRegistration registration,
		IProjectionStore<TProjection> store, IPositionedProjectionStore<TProjection> positioned, ProjectionMode mode,
		Queries.IGlobalStreamQuery globalQuery, CancellationToken cancellationToken)
		where TProjection : class
	{
		var projectionName = typeof(TProjection).Name;
		var (checkpoints, liveName) = ResolveCheckpoints(services, mode);
		var progressName = ProgressSubscriptionName(liveName);
		var (identity, scope) = await ReadDestinationAsync(services, store, cancellationToken).ConfigureAwait(false);
		var key = ProjectionRebuildProgress.Key(typeof(TProjection), scope);
		var opts = _options.Value;

		await using var lease = await RebuildLease.AcquireAsync(services, ProjectionRebuildProgress.LeaseResource(identity, scope), projectionName,
			cancellationToken).ConfigureAwait(false);

		var (member, resumed) = await BeginOrResumeAsync(services, store, positioned, mode, checkpoints, progressName, key,
			identity, scope, lease, cancellationToken).ConfigureAwait(false);
		RebuildPage page;
		var recovered = false;
		while (true)
		{
			// Every page write goes to the destination through the fenced overload, under the EPOCH of the progress it
			// extends: the token of the clear that progress rests on. A clear since then makes every such write refused,
			// whichever process holds the lease now. Without a token (no election registered) nothing is fenced.
			var foldServices = lease.Fence(services, store, ProjectionRebuildProgress.Epoch(member.DefinitionHash));
			page = new RebuildPage(progressName, key, member.BindingId, member.Position, 0,
				services.GetServices<DependencyInjection.IPositionedProjectionProbe>()
					.Where(p => p.ProjectionType == typeof(TProjection)).ToArray());
			try
			{
				while (await FoldPageAsync(foldServices, registration, checkpoints, globalQuery, lease, page, projectionName,
					cancellationToken).ConfigureAwait(false))
				{
					if (opts.BatchDelay > TimeSpan.Zero)
					{
						await Task.Delay(opts.BatchDelay, cancellationToken).ConfigureAwait(false);
					}
				}

				lease.EnsureHeld(projectionName);
				if (!await checkpoints.ReleaseSubscriptionMemberAsync(progressName, key, member.BindingId, cancellationToken)
					.ConfigureAwait(false))
				{
					throw new InvalidOperationException(
						$"Rebuild of projection '{projectionName}' folded the whole stream, but its progress record changed "
						+ "before it could be released, so another rebuild of this projection has run.");
				}

				// COMPLETE ONLY IF NO NEWER CLEAR HAS RUN, read after the release: the release and the destination are two
				// systems, so the rows are known to be this progress's complete fold only while the fence still records
				// its epoch. A clear after this read is a new rebuild, which records its own progress.
				if (lease.FencingToken is not null && ProjectionRebuildProgress.Epoch(member.DefinitionHash) is { } epoch
					&& await RunStoreAsync(services, store, positioned.GetRebuildFenceAsync, cancellationToken).ConfigureAwait(false)
						is { } fence && fence > epoch)
				{
					if (!resumed || recovered)
					{
						throw new InvalidOperationException(
							$"Rebuild of projection '{projectionName}' folded the whole stream, but the destination was cleared by "
							+ "a newer rebuild before it completed, so it is not reported complete. Re-run the rebuild.");
					}

					// Resumed progress whose clear was undone, now released: start over under this run's own token.
					recovered = true;
					(member, resumed) = await BeginOrResumeAsync(services, store, positioned, mode, checkpoints, progressName,
						key, identity, scope, lease, cancellationToken).ConfigureAwait(false);
					continue;
				}

				break;
			}
			catch (InvalidOperationException fenced) when (resumed && !recovered && RebuildLease.IsFenced(fenced))
			{
				// The resumed progress rests on a clear a newer clear has undone, so its rows are gone. Retire exactly
				// that progress and start over under this run's own token; once only, and only if nobody replaced it.
				if (!await checkpoints.ReleaseSubscriptionMemberAsync(progressName, key, member.BindingId, cancellationToken)
					.ConfigureAwait(false))
				{
					throw;
				}

				recovered = true;
				(member, resumed) = await BeginOrResumeAsync(services, store, positioned, mode, checkpoints, progressName, key,
					identity, scope, lease, cancellationToken).ConfigureAwait(false);
			}
		}

		var totalProcessed = page.Processed;
		LogRebuildPersisted(projectionName);
		_statuses[typeof(TProjection)] = new ProjectionRebuildStatus(projectionName, ProjectionRebuildState.Completed,
			Progress: 100, LastRebuiltAt: DateTimeOffset.UtcNow);
		LogRebuildCompleted(projectionName, totalProcessed);
	}

	/// <summary>Reads this projection's rebuild progress, or clears the destination and records new progress.</summary>
	private async Task<(SubscriptionMember Member, bool Resumed)> BeginOrResumeAsync<TProjection>(IServiceProvider services,
		IProjectionStore<TProjection> store, IPositionedProjectionStore<TProjection> positioned, ProjectionMode mode,
		ISubscriptionCheckpointStore checkpoints, string progressName, string key, string identity, string scope,
		RebuildLease lease, CancellationToken cancellationToken)
		where TProjection : class
	{
		var projectionName = typeof(TProjection).Name;
		var member = (await checkpoints.ReadSubscriptionAsync(progressName, cancellationToken).ConfigureAwait(false))
			.Members.FirstOrDefault(m => m.ProjectionKey == key);
		if (member is not null)
		{
			if (member.Destination != identity || member.DestinationScope != scope)
			{
				throw new InvalidOperationException(
					$"An unfinished rebuild of projection '{projectionName}' targets destination '{member.Destination}' "
					+ $"in scope '{member.DestinationScope}', not '{identity}' in scope '{scope}'. Resume it from a host "
					+ "that addresses that destination, or abandon it by releasing member "
					+ $"'{member.ProjectionKey}' (binding {member.BindingId}) of subscription '{progressName}' through "
					+ "ISubscriptionCheckpointStore.ReleaseSubscriptionMemberAsync.");
			}

			// Progress recorded without an epoch cannot be fenced, so under a fencing lease it is retired and the
			// destination cleared again rather than resumed blind.
			if (lease.FencingToken is null || ProjectionRebuildProgress.Epoch(member.DefinitionHash) is not null)
			{
				LogRebuildResumed(projectionName, member.BindingId, member.Position ?? 0);
				return (member, true);
			}

			if (!await checkpoints.ReleaseSubscriptionMemberAsync(progressName, key, member.BindingId, cancellationToken)
				.ConfigureAwait(false))
			{
				throw new InvalidOperationException(
					$"The unfinished rebuild of projection '{projectionName}' changed while this rebuild retired it. This "
					+ "rebuild stopped; only one rebuild of a projection may run at a time.");
			}
		}

		// CLEAR, THEN BIND, in that order. A crash between them leaves no progress, so the next call clears
		// again. Binding first would let a crash record progress over a destination that was never cleared.
		lease.EnsureHeld(projectionName);
		await ReleaseSubscriptionMemberAsync(services, store, mode, cancellationToken).ConfigureAwait(false);
		// FENCED AT THE DESTINATION: the store compares the tenure's token with the highest it has recorded in the
		// same statement or transaction as the delete, so a holder that stalled here past its tenure is refused
		// instead of removing rows a newer rebuild has written.
		if (!await RunStoreAsync(services, store, token => positioned.ClearAsync(lease.FencingToken, token), cancellationToken)
			.ConfigureAwait(false))
		{
			throw new InvalidOperationException(
				$"Rebuild of projection '{projectionName}' was refused at its clear: the destination has been cleared under "
				+ "a newer rebuild lease. This rebuild stopped without changing the destination.");
		}

		// Confirmed again after the clear: a holder whose tenure ended while it cleared does not record progress.
		lease.EnsureHeld(projectionName);

		// A FINGERPRINT PER RUN, so a second run that also found no progress is REFUSED at bind rather than joining
		// this one. Joining would hand it this run's binding and let it fold on top of rows its own clear removed.
		var definition = ProjectionRebuildProgress.RunFingerprint(identity, scope, lease.FencingToken);
		member = await BindOrReplaceAsync(checkpoints, progressName, new SubscriptionMember(key, definition, identity)
			{ DestinationScope = scope }, lease.FencingToken, cancellationToken).ConfigureAwait(false);
		if (member.DefinitionHash != definition)
		{
			throw new InvalidOperationException(
				$"Another rebuild of projection '{projectionName}' recorded its progress while this one was clearing the "
				+ "destination. This rebuild stopped; only one rebuild of a projection may run at a time.");
		}
		LogRebuildCleared(projectionName, member.BindingId);
		return (member, false);
	}

	/// <summary>
	/// Binds this run's progress. Progress another run recorded while this one cleared, on an OLDER clear than this
	/// one's, rests on rows this clear removed: left in place, the next resumer would continue it over them. It is
	/// replaced instead, conditionally on its binding, so a run that replaced it first is not displaced. Progress on a
	/// newer clear, or a refusal under no token, is returned as found and the caller stops.
	/// </summary>
	private static async Task<SubscriptionMember> BindOrReplaceAsync(ISubscriptionCheckpointStore checkpoints,
		string progressName, SubscriptionMember mine, long? token, CancellationToken cancellationToken)
	{
		try
		{
			var roster = await checkpoints.BindSubscriptionAsync(progressName, [mine], cancellationToken).ConfigureAwait(false);
			return roster.Members.First(m => m.ProjectionKey == mine.ProjectionKey);
		}
		catch (InvalidOperationException) when (token is not null)
		{
			var found = (await checkpoints.ReadSubscriptionAsync(progressName, cancellationToken).ConfigureAwait(false))
				.Members.FirstOrDefault(m => m.ProjectionKey == mine.ProjectionKey);
			if (found is null || found.DefinitionHash == mine.DefinitionHash
				|| (ProjectionRebuildProgress.Epoch(found.DefinitionHash) is { } epoch && epoch >= token)
				|| !await checkpoints.ReleaseSubscriptionMemberAsync(progressName, found.ProjectionKey, found.BindingId,
					cancellationToken).ConfigureAwait(false))
			{
				throw;
			}

			var roster = await checkpoints.BindSubscriptionAsync(progressName, [mine], cancellationToken).ConfigureAwait(false);
			return roster.Members.First(m => m.ProjectionKey == mine.ProjectionKey);
		}
	}

	/// <summary>Reads, folds and checkpoints one page.</summary>
	/// <returns><see langword="true"/> while the stream may hold more; <see langword="false"/> once it is exhausted.</returns>
	[RequiresUnreferencedCode("Folds through IProjectionStore, which serializes the projection type reflectively.")]
	[RequiresDynamicCode("Folds through IProjectionStore, which serializes the projection type reflectively.")]
	private async Task<bool> FoldPageAsync(IServiceProvider services, ProjectionRegistration registration,
		ISubscriptionCheckpointStore checkpoints, Queries.IGlobalStreamQuery globalQuery, RebuildLease lease,
		RebuildPage page, string projectionName, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		var position = page.Cursor ?? 0;
		var events = await ReadEventsAsync(services, globalQuery,
			new Queries.GlobalStreamPosition(position, DateTimeOffset.MinValue), _options.Value.BatchSize, cancellationToken)
			.ConfigureAwait(false);
		var batch = new List<ProjectionEvent>(events.Count);
		var walk = await GlobalStreamPageLoop.ResolveIntoAsync(position, events, globalQuery.GetType().Name, null,
			_eventResolver, batch, cancellationToken).ConfigureAwait(false);

		if (walk.DeliveredThrough is not { } last)
		{
			ThrowIfPoisoned(walk, projectionName);
			var head = await ReadHeadAsync(services, globalQuery, cancellationToken).ConfigureAwait(false);
			if (head > position)
			{
				throw new InvalidOperationException(
					$"Rebuild of projection '{projectionName}' stopped at position {position} while the stream head "
					+ $"is {head}: position {position + 1} is absent, not exhausted. Refusing to report a partial "
					+ "rebuild as Completed. Its progress is kept, so re-running the rebuild resumes here. If the "
					+ "position belongs to an append still in flight, re-run it; if it is permanently absent, apply "
					+ "the archival gap backfill for your provider first.");
			}

			return false;
		}

		if (batch.Count > 0)
		{
			// Confirmed BEFORE the page is written: a holder that lost the tenure stops here, writing nothing.
			lease.EnsureHeld(projectionName);
			var context = new EventNotificationContext(last.Event.AggregateId, last.Event.AggregateType, last.Event.Version,
				last.Event.Timestamp, IsReplay: true, GlobalPosition: last.GlobalPosition);
			await registration.InlineApply!(batch, context, services, cancellationToken).ConfigureAwait(false);
			foreach (var probe in page.Probes)
			{
				await probe.EnsureVisibleAsync(services, cancellationToken).ConfigureAwait(false);
			}
		}

		// Confirmed again BEFORE the checkpoint, so a page whose tenure ended while it was being written is never
		// recorded as done. Its rows are positioned, so the next holder skips what it wrote.
		lease.EnsureHeld(projectionName);
		var advanced = await checkpoints.AdvanceCheckpointAsync(page.ProgressName, page.Key, page.Binding, page.Cursor,
			last.GlobalPosition, cancellationToken).ConfigureAwait(false);
		if (advanced == CheckpointAdvanceOutcome.Superseded)
		{
			throw new InvalidOperationException(
				$"Rebuild of projection '{projectionName}' found its progress record changed by another rebuild and "
				+ "stopped without checkpointing. Only one rebuild of a projection may run at a time.");
		}

		page.Cursor = last.GlobalPosition;
		page.Processed += walk.Covered;
		LogBatchRebuilt(projectionName, walk.Covered, page.Processed);
		ThrowIfPoisoned(walk, projectionName);
		return true;
	}

	/// <summary>The progress a durable rebuild carries from page to page.</summary>
	private sealed class RebuildPage(string progressName, string key, Guid binding, long? cursor, long processed,
		DependencyInjection.IPositionedProjectionProbe[] probes)
	{
		internal string ProgressName { get; } = progressName;

		internal string Key { get; } = key;

		internal Guid Binding { get; } = binding;

		internal long? Cursor { get; set; } = cursor;

		internal long Processed { get; set; } = processed;

		internal DependencyInjection.IPositionedProjectionProbe[] Probes { get; } = probes;
	}

	/// <summary>The subscription under which a live subscription's rebuild progress is recorded.</summary>
	internal static string ProgressSubscriptionName(string liveSubscriptionName) => "rebuild:" + liveSubscriptionName;

	private void ThrowIfPoisoned(GlobalStreamPageWalk walk, string projectionName)
	{
		if (walk.PoisonEvent is { } poison)
		{
			// HALT at the event that cannot be folded. Everything before it on this page is written and
			// checkpointed, so a re-run resumes at the poison event rather than skipping it.
			LogEventProcessingError(projectionName, poison.Event.EventId, walk.PoisonError!);
			ExceptionDispatchInfo.Capture(walk.PoisonError!).Throw();
		}
	}

	internal static (ISubscriptionCheckpointStore Checkpoints, string Name) ResolveCheckpoints(
		IServiceProvider services, ProjectionMode mode)
	{
		var source = mode == ProjectionMode.Inline ? services.GetService<InlineProjectionSource>() : null;
		var checkpoints = source?.Checkpoints ?? services.GetService<ISubscriptionCheckpointStore>()
			?? throw new InvalidOperationException("Projection rebuild requires a subscription checkpoint store.");
		checkpoints = ProjectionCapacitySource.Checkpoints(services, checkpoints);
		var options = services.GetService<IOptions<GlobalStreamProjectionOptions>>()?.Value
			?? throw new InvalidOperationException("Projection rebuild requires configured subscription options.");
		return (checkpoints, (mode == ProjectionMode.Inline ? "Inline:" : string.Empty) + options.ProjectionName);
	}

	internal static async Task<(string Identity, string Scope)> ReadDestinationAsync<TProjection>(
		IServiceProvider services, IProjectionStore<TProjection> store, CancellationToken cancellationToken)
		where TProjection : class
	{
		var identity = (store.GetService(typeof(IProjectionDestinationIdentity)) as IProjectionDestinationIdentity)?.Identity;
		var cluster = services.GetService<ProjectionCapacity>() is { } capacity
			? await capacity.ReadScopeAsync(store, cancellationToken).ConfigureAwait(false)
			: store.GetService(typeof(IAsyncProjectionDestinationScope)) is IAsyncProjectionDestinationScope asyncScope
			? await asyncScope.GetScopeAsync(cancellationToken).ConfigureAwait(false)
			: (store.GetService(typeof(IProjectionDestinationScope)) as IProjectionDestinationScope)?.Scope;
		var scope = ProjectionTenantValidation.Scope(store, cluster);
		if (string.IsNullOrWhiteSpace(identity) || string.IsNullOrWhiteSpace(scope))
		{
			throw new InvalidOperationException(
				$"Projection '{typeof(TProjection).Name}' cannot be rebuilt in place: its store declares no destination "
				+ "identity and scope, so its rebuild progress cannot be tied to the destination it describes.");
		}

		return (identity, scope);
	}

	private static Task<TResult> RunStoreAsync<TProjection, TResult>(IServiceProvider services, IProjectionStore<TProjection> store,
		Func<CancellationToken, Task<TResult>> operation, CancellationToken cancellationToken)
		where TProjection : class =>
		services.GetService<ProjectionCapacity>() is { } capacity
			? capacity.ExecuteStoreAsync(store, ProjectionCapacityKind.Write,
				async token => await operation(token).ConfigureAwait(false), cancellationToken).AsTask()
			: operation(cancellationToken);

	[LoggerMessage(EventSourcingEventId.ProjectionRebuildCleared, LogLevel.Information,
		"Rebuild of {ProjectionName} cleared its destination and started as rebuild {RebuildId}")]
	private partial void LogRebuildCleared(string projectionName, Guid rebuildId);

	[LoggerMessage(EventSourcingEventId.ProjectionRebuildResumed, LogLevel.Information,
		"Rebuild {RebuildId} of {ProjectionName} resumed after position {Position}")]
	private partial void LogRebuildResumed(string projectionName, Guid rebuildId, long position);

	/// <summary>
	/// The cross-process exclusion a rebuild holds for its whole run, or none when no leader-election factory is
	/// registered.
	/// </summary>
	private sealed class RebuildLease : IAsyncDisposable
	{
		private readonly ILeaderElection? _election;
		private readonly Leadership _tenure;

		private RebuildLease(ILeaderElection? election, Leadership tenure)
		{
			_election = election;
			_tenure = tenure;
		}

		internal static async Task<RebuildLease> AcquireAsync(IServiceProvider services, string resource,
			string projectionName, CancellationToken cancellationToken)
		{
			if (services.GetService<ILeaderElectionFactory>() is not { } factory)
			{
				return new RebuildLease(null, default);
			}

			// A fresh candidate per rebuild: the lease belongs to this run, not to the process.
			var election = factory.CreateElection(resource, "rebuild-" + Guid.NewGuid().ToString("N"));
			try
			{
				await election.StartAsync(cancellationToken).ConfigureAwait(false);
				if (election.CurrentLeadership is not { } tenure)
				{
					throw new InvalidOperationException(
						$"A rebuild of projection '{projectionName}' is already running in another process, which holds "
						+ "its rebuild lease. Wait for it to finish, or stop it, and re-run this rebuild.");
				}

				// The destination fence orders clears by this token, so a tenure without one could not refuse a
				// stalled holder's clear. An election that issues no token excludes nothing the fence relies on.
				if (tenure.FencingToken is null)
				{
					throw new InvalidOperationException(
						$"The rebuild lease for projection '{projectionName}' carries no fencing token, so the destination "
						+ "cannot refuse a stalled holder's clear. Register an IFencingTokenProvider for the leader-election "
						+ "provider, or remove the ILeaderElectionFactory registration to rebuild without cross-process exclusion.");
				}

				return new RebuildLease(election, tenure);
			}
			catch
			{
				await StopAsync(election).ConfigureAwait(false);
				throw;
			}
		}

		/// <summary>Whether <paramref name="error"/> is a page write the destination's rebuild fence refused.</summary>
		internal static bool IsFenced(Exception error) => error is RebuildFencedException;

		/// <summary>Gets the fencing token of the tenure this run holds, or <see langword="null"/> when it holds none.</summary>
		internal long? FencingToken => _election is null ? null : _tenure.FencingToken;

		/// <summary>
		/// The services this run folds through: <paramref name="services"/> with the projection store replaced by one
		/// whose positioned advances carry <paramref name="epoch"/>, or <paramref name="services"/> itself when the run
		/// holds no token.
		/// </summary>
		internal IServiceProvider Fence<TProjection>(IServiceProvider services, IProjectionStore<TProjection> store, long? epoch)
			where TProjection : class =>
			FencingToken is not null && epoch is { } token
				? new RebuildFencedServices<TProjection>(services, new RebuildFencedProjectionStore<TProjection>(store, token))
				: services;

		/// <summary>Throws unless this run still holds the tenure it acquired.</summary>
		internal void EnsureHeld(string projectionName)
		{
			if (_election is not null && _election.CurrentLeadership != _tenure)
			{
				throw new InvalidOperationException(
					$"Rebuild of projection '{projectionName}' lost its rebuild lease and stopped without writing or "
					+ "checkpointing the current page. Re-run the rebuild to resume from its last checkpoint.");
			}
		}

		public async ValueTask DisposeAsync()
		{
			if (_election is not null)
			{
				await StopAsync(_election).ConfigureAwait(false);
			}
		}

		private static async Task StopAsync(ILeaderElection election)
		{
			try
			{
				await election.StopAsync(CancellationToken.None).ConfigureAwait(false);
			}
			finally
			{
				await election.DisposeAsync().ConfigureAwait(false);
			}
		}
	}
}
