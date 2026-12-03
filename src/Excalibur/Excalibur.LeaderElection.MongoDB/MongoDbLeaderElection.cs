// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.MongoDB.Diagnostics;
using Excalibur.Dispatch.LeaderElection;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MongoDB.Driver;

namespace Excalibur.LeaderElection.MongoDB;

/// <summary>
/// MongoDB implementation of <see cref="ILeaderElection"/> using an atomic <c>findOneAndUpdate</c> lease.
/// </summary>
/// <remarks>
/// <para>
/// One document per resource is the lock. Acquisition is a single aggregation-pipeline
/// <c>findOneAndUpdate</c> that decides takeover on the MongoDB server's clock and, in the same document
/// write, advances the document's fencing counter. The token is therefore assigned by the step that grants
/// the claim, so token order equals tenure order: a candidate whose claim was superseded cannot hold a token
/// greater than the current holder's.
/// </para>
/// <para>
/// Local belief in leadership expires on a monotonic deadline of <c>RenewIntervalSeconds</c> plus
/// <see cref="LeaderElectionOptions.GracePeriod"/>, measured from the start of the last successful
/// acquisition or renewal request, so a leader cut off from the store stops reporting leadership within that
/// bound even while every renewal throws.
/// </para>
/// <para>
/// Releasing leadership expires the document in place rather than deleting it, so the fencing counter
/// survives a graceful handover.
/// </para>
/// </remarks>
public sealed partial class MongoDbLeaderElection : ILeaderElection, IAsyncDisposable
{
	private const string StoppedReason = "stopped";

	[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Owned field is disposed by memoized DisposeCoreAsync after producer seal and join.")]
	private readonly CancellationTokenSource _lifetimeStop = new();
	private readonly Lock _lifecycleGate = new();
	private readonly LeaderElectionProducerLifetime _producers = new();
	private readonly LeaderElectionNotifications _notifications;
	private readonly TimeProvider _timeProvider;
	private readonly IMongoClient _client;
	private readonly IMongoCollection<MongoDbLeaderElectionDocument> _collection;
	private readonly MongoDbLeaseStore _store;
	private readonly string _resourceName;
	private readonly MongoDbLeaderElectionOptions _options;
	private readonly LeaderElectionOptions _electionOptions;
	private readonly ILogger<MongoDbLeaderElection> _logger;
	private readonly TimeSpan _tenureBudget;
	private Task? _disposalTask;
	private Task? _startTask;
	private Task? _stopTask;
	private Task? _actorTask;
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Each run's kernel is disposed by the memoized stop and dispose paths after its actor is joined.")]
	private RenewalTenureDeadline? _kernel;
	[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Owned field is disposed by the memoized stop and dispose paths after the actor is joined.")]
	private CancellationTokenSource? _runCts;
	private bool _isStarted;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="MongoDbLeaderElection"/> class.
	/// </summary>
	/// <param name="client">The MongoDB client.</param>
	/// <param name="resourceName">The resource name for the election lock.</param>
	/// <param name="mongoOptions">The MongoDB leader election options.</param>
	/// <param name="electionOptions">The leader election options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="timeProvider">
	/// Optional time provider used for the local tenure deadline, scheduling and event timestamps. Defaults to
	/// <see cref="TimeProvider.System"/>.
	/// </param>
	/// <exception cref="InvalidOperationException">
	/// Thrown when the options are invalid: when <see cref="LeaderElectionOptions.GracePeriod"/> is not
	/// positive, or when <c>RenewIntervalSeconds</c> plus the grace period is not less than
	/// <c>LeaseDurationSeconds</c> plus <c>TakeoverGraceSeconds</c>, in which case a leader that cannot renew
	/// could still believe it leads after another candidate has taken the lease over.
	/// </exception>
	public MongoDbLeaderElection(
		IMongoClient client,
		string resourceName,
		IOptions<MongoDbLeaderElectionOptions> mongoOptions,
		IOptions<LeaderElectionOptions> electionOptions,
		ILogger<MongoDbLeaderElection> logger,
		TimeProvider? timeProvider = null)
	{
		ArgumentNullException.ThrowIfNull(client);
		ArgumentException.ThrowIfNullOrWhiteSpace(resourceName);
		ArgumentNullException.ThrowIfNull(mongoOptions);
		ArgumentNullException.ThrowIfNull(electionOptions);
		ArgumentNullException.ThrowIfNull(logger);

		_client = client;
		_resourceName = resourceName;
		_options = mongoOptions.Value;
		_options.Validate();
		_electionOptions = electionOptions.Value;
		if (_electionOptions.GracePeriod <= TimeSpan.Zero)
		{
			throw new InvalidOperationException("GracePeriod must be positive.");
		}

		_tenureBudget = TimeSpan.FromSeconds(_options.RenewIntervalSeconds) + _electionOptions.GracePeriod;
		if (_tenureBudget >= TimeSpan.FromSeconds((long)_options.LeaseDurationSeconds + _options.TakeoverGraceSeconds))
		{
			throw new InvalidOperationException(
				"RenewIntervalSeconds plus GracePeriod must be less than LeaseDurationSeconds plus TakeoverGraceSeconds; " +
				"otherwise a leader that cannot renew could still believe it leads after another candidate has taken the lease over.");
		}

		_logger = logger;
		_notifications = new LeaderElectionNotifications(LogElectionError);
		_timeProvider = timeProvider ?? TimeProvider.System;
		CandidateId = LeaderCandidateIdentity.Resolve(_electionOptions.InstanceId);
		// Majority-acknowledged, so a claim and the token it assigns survive a primary failover.
		_collection = client.GetDatabase(_options.DatabaseName)
			.GetCollection<MongoDbLeaderElectionDocument>(_options.CollectionName)
			.WithWriteConcern(WriteConcern.WMajority);
		_store = new MongoDbLeaseStore(_collection, _resourceName, CandidateId, _options);
	}

	/// <inheritdoc/>
	public event EventHandler<LeaderElectionEventArgs>? BecameLeader;

	/// <inheritdoc/>
	public event EventHandler<LeaderElectionEventArgs>? LostLeadership;

	/// <inheritdoc/>
	public event EventHandler<LeaderChangedEventArgs>? LeaderChanged;

	/// <inheritdoc/>
	public event EventHandler<LeaderElectionAcquisitionFailedEventArgs>? AcquisitionFailed;

	/// <inheritdoc/>
	public string CandidateId { get; }

	/// <inheritdoc />
	public Task NotificationsCompleted => _notifications.NotificationsCompleted;

	/// <inheritdoc/>
	public bool IsLeader => !_disposed && CurrentKernel()?.Current is not null;

	/// <inheritdoc/>
	public Leadership? CurrentLeadership
	{
		get
		{
			var held = _disposed ? null : CurrentKernel()?.Current;
			return held is null ? null : new Leadership(held.FencingToken, held.AcquiredAt);
		}
	}

	/// <inheritdoc/>
	public string? CurrentLeaderId
	{
		get
		{
			var kernel = CurrentKernel();
			if (kernel is null) { return null; }
			var status = kernel.ReadStatus();
			return status.Tenure is not null ? CandidateId : status.ObservedHolder;
		}
	}

	/// <summary>Test seam invoked immediately after the claim step returns a granted claim.</summary>
	internal Func<CancellationToken, Task>? AfterClaimForTesting { get; set; }

	/// <inheritdoc/>
	public Task StartAsync(CancellationToken cancellationToken)
	{
		_notifications.ThrowIfReentrant();
		Task start;
		lock (_lifecycleGate)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			if (_isStarted) { return WaitForStartAsync(_startTask ?? Task.CompletedTask, cancellationToken); }
			if (_stopTask is { IsCompletedSuccessfully: false }) { throw new InvalidOperationException("Previous stop has not completed successfully."); }
			_isStarted = true;
			_stopTask = null;
			_runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeStop.Token);
			var kernel = new RenewalTenureDeadline(_timeProvider, _tenureBudget, RetireAsync, Notify,
				observe: NotifyObservation, notifications: _notifications);
			_kernel = kernel;
			var token = _runCts.Token;
			_startTask = start = RunProducerAsync(() => StartCoreAsync(kernel, token));
		}
		return WaitForStartAsync(start, cancellationToken);
	}

	/// <inheritdoc/>
	public Task StopAsync(CancellationToken cancellationToken)
	{
		Task stop;
		lock (_lifecycleGate)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			if (_stopTask is not null) { return _stopTask.WaitAsync(cancellationToken); }
			if (!_isStarted) { return Task.CompletedTask; }
			_isStarted = false;
			_kernel?.RequestStop();
			_stopTask = stop = RunProducerAsync(StopCoreAsync);
		}
		return stop.WaitAsync(cancellationToken);
	}

	/// <inheritdoc/>
	public ValueTask DisposeAsync()
	{
		lock (_lifecycleGate)
		{
			if (_disposalTask is not null) { return new ValueTask(_disposalTask); }
			_disposed = true;
			_isStarted = false;
			_kernel?.RequestStop();
			_disposalTask = LeaderElectionExecution.RunAsync(DisposeCoreAsync);
			return new ValueTask(_disposalTask);
		}
	}

	private RenewalTenureDeadline? CurrentKernel() { lock (_lifecycleGate) { return _kernel; } }

	private bool StopRequested() { lock (_lifecycleGate) { return _disposed || !_isStarted; } }

	private async Task RunProducerAsync(Func<Task> action)
	{
		if (!_producers.TryEnter(out var lease)) { throw new ObjectDisposedException(GetType().Name); }
		using (lease) { await LeaderElectionExecution.RunAsync(action).ConfigureAwait(false); }
	}

	private async Task WaitForStartAsync(Task start, CancellationToken cancellationToken)
	{
		try { await start.WaitAsync(cancellationToken).ConfigureAwait(false); }
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			// Retain shutdown ownership when a canceled waiter leaves admitted startup work behind.
			try { _ = StopAsync(CancellationToken.None); }
			catch (ObjectDisposedException) when (_disposed) { }
			throw;
		}
	}

	private static void ThrowFailures(List<Exception> failures)
	{
		var distinct = failures.Distinct<Exception>(ReferenceEqualityComparer.Instance).ToArray();
		if (distinct.Length == 1) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(distinct[0]).Throw(); }
		if (distinct.Length > 1) { throw new AggregateException("Leader election resource cleanup failed.", distinct); }
	}

	private async Task StartCoreAsync(RenewalTenureDeadline kernel, CancellationToken cancellationToken)
	{
		await _notifications.DrainTask.WaitAsync(cancellationToken).ConfigureAwait(false);
		await MongoDbLeaderElectionSchema.EnsureSchemaAsync(_client, _options, _collection, _resourceName, cancellationToken).ConfigureAwait(false);
		var initial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		lock (_lifecycleGate)
		{
			if (_disposed || !_isStarted || !ReferenceEquals(_kernel, kernel)) { return; }
			_actorTask = RunProducerAsync(() => RunActorAsync(kernel, initial, cancellationToken));
		}
		await initial.Task.ConfigureAwait(false);
		_notifications.EnqueueDiagnostic(LogStarted, _resourceName, CandidateId);
	}

	private async Task StopCoreAsync()
	{
		var failures = new List<Exception>();
		await StopRunAsync(failures).ConfigureAwait(false);
		_notifications.EnqueueDiagnostic(LogStopped, _resourceName, CandidateId);
		ThrowFailures(failures);
	}

	private async Task DisposeCoreAsync()
	{
		var failures = new List<Exception>();
		var producers = _producers.Seal();
		try
		{
			try { await _lifetimeStop.CancelAsync().ConfigureAwait(false); }
			catch (Exception error) { failures.Add(error); }
			try { await producers.ConfigureAwait(false); }
			catch (Exception error) { failures.Add(error); }
			Task? stop;
			lock (_lifecycleGate) { stop = _stopTask; }
			if (stop is not null)
			{
				// A stop already owns this run's cleanup and reported its outcome to its own caller.
				try { await stop.ConfigureAwait(false); }
				catch (Exception) { }
			}
			else
			{
				await StopRunAsync(failures).ConfigureAwait(false);
			}

			try { _lifetimeStop.Dispose(); }
			catch (Exception error) { failures.Add(error); }
		}
		finally { _notifications.Seal(); }
		ThrowFailures(failures);
	}

	/// <summary>Seals the current run, joins its actor, and releases its lock through the tenure kernel.</summary>
	private async Task StopRunAsync(List<Exception> failures)
	{
		RenewalTenureDeadline? kernel;
		CancellationTokenSource? source;
		Task?[] tasks;
		lock (_lifecycleGate)
		{
			kernel = _kernel;
			source = _runCts;
			tasks = [_startTask, _actorTask];
		}

		kernel?.RequestStop();
		if (source is not null)
		{
			try { await source.CancelAsync().ConfigureAwait(false); }
			catch (Exception error) { failures.Add(error); }
		}

		foreach (var task in tasks)
		{
			if (task is null) { continue; }
			try { await task.ConfigureAwait(false); }
			catch (OperationCanceledException) when (source?.IsCancellationRequested == true) { }
			catch (Exception error) { failures.Add(error); }
		}

		if (kernel is not null)
		{
			try { await kernel.DisposeAsync().ConfigureAwait(false); }
			catch (Exception error) { failures.Add(error); }
		}

		lock (_lifecycleGate)
		{
			if (ReferenceEquals(_runCts, source)) { _runCts = null; }
			if (ReferenceEquals(_kernel, kernel)) { _kernel = null; }
			_actorTask = null;
		}

		try { source?.Dispose(); }
		catch (Exception error) { failures.Add(error); }
	}

	private async Task RunActorAsync(RenewalTenureDeadline kernel, TaskCompletionSource initial, CancellationToken cancellationToken)
	{
		try
		{
			await kernel.WaitForNotificationDrainAsync(cancellationToken).ConfigureAwait(false);
			var renewInterval = TimeSpan.FromSeconds(_options.RenewIntervalSeconds);
			while (!cancellationToken.IsCancellationRequested && !StopRequested())
			{
				var attempt = new Attempt();
				long generation;
				try { generation = kernel.BeginAcquisition(attempt, attempt.Acquire); }
				catch (InvalidOperationException) when (cancellationToken.IsCancellationRequested || StopRequested()) { break; }
				var start = _timeProvider.GetTimestamp();
				_ = attempt.Acquire.TryLaunch(async () =>
				{
					attempt.Outcome = await _store.AcquireAsync(cancellationToken).ConfigureAwait(false);
					if (attempt.Outcome.Granted && AfterClaimForTesting is { } afterClaim)
					{
						await afterClaim(cancellationToken).ConfigureAwait(false);
					}

					if (!attempt.Outcome.Granted)
					{
						attempt.OtherLeader = await _store.GetCurrentHolderAsync(cancellationToken).ConfigureAwait(false);
					}
				});
				try
				{
					await attempt.Acquire.Completion.ConfigureAwait(false);
					var outcome = attempt.Outcome;
					if (cancellationToken.IsCancellationRequested || StopRequested())
					{
						kernel.Retire(generation, StoppedReason);
					}
					else if (outcome.Granted)
					{
						if (!kernel.Publish(generation, start, attempt, outcome.FencingToken, _timeProvider.GetUtcNow()))
						{
							kernel.ReportObservation(generation, false, null, "acquisition proof expired before publication", null, _timeProvider.GetUtcNow());
						}
					}
					else if (outcome.Exhausted)
					{
						_notifications.EnqueueDiagnostic(LogFencingTokenExhausted, CandidateId, _resourceName);
						kernel.ReportObservation(generation, true, attempt.OtherLeader, "fencing token domain exhausted", null, _timeProvider.GetUtcNow());
						kernel.Retire(generation, "fencing token domain exhausted");
					}
					else
					{
						kernel.ReportObservation(generation, true, attempt.OtherLeader, "lost the acquisition race", null, _timeProvider.GetUtcNow());
						kernel.Retire(generation, "acquisition race lost");
					}
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { kernel.Retire(generation, StoppedReason); }
				catch (Exception error)
				{
					// The response may have been lost after the server applied the claim, so release by holder.
					attempt.Ambiguous = true;
					_notifications.EnqueueDiagnostic(LogElectionError, error);
					kernel.Retire(generation, "acquisition failed", error);
					kernel.ReportObservation(generation, false, null, "error during acquisition", error, _timeProvider.GetUtcNow());
				}
				finally { initial.TrySetResult(); }

				var cadenceStart = start;
				var delay = renewInterval;
				while (!cancellationToken.IsCancellationRequested && kernel.Current is not null)
				{
					await LeaderElectionDelay.WaitFromAsync(cadenceStart, delay, _timeProvider, cancellationToken).ConfigureAwait(false);
					var operation = new OwnedOperationLatch();
					if (!kernel.TryRegisterOperation(generation, operation)) { break; }
					var renewalStart = _timeProvider.GetTimestamp();
					cadenceStart = renewalStart;
					var renewed = false;
					_ = operation.TryLaunch(async () =>
						renewed = await _store.RenewAsync(attempt.Outcome.FencingToken, cancellationToken).ConfigureAwait(false));
					try
					{
						await operation.Completion.ConfigureAwait(false);
						if (renewed)
						{
							_ = kernel.Confirm(generation, renewalStart);
							delay = renewInterval;
						}
						else { kernel.Retire(generation, "the lock document no longer names this tenure"); }
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
					catch (Exception error)
					{
						// The tenure deadline, not this handler, bounds how long a failing leader keeps leading.
						_notifications.EnqueueDiagnostic(LogElectionError, error);
						delay = _electionOptions.RetryInterval;
					}
				}

				kernel.Retire(generation, cancellationToken.IsCancellationRequested ? StoppedReason : "tenure ended");
				await kernel.SettleRetirementAsync(generation, cancellationToken.IsCancellationRequested).ConfigureAwait(false);
				await kernel.WaitForNotificationDrainAsync(cancellationToken).ConfigureAwait(false);
				await LeaderElectionDelay.WaitFromAsync(cadenceStart, _electionOptions.RetryInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
		finally { initial.TrySetResult(); }
	}

	private async Task RetireAsync(RenewalTenureDeadline.Retirement retirement)
	{
		var attempt = (Attempt)retirement.AcquisitionOwner;
		if (retirement.OperationCompletion is not null)
		{
			try { await retirement.OperationCompletion.ConfigureAwait(false); }
			catch (OperationCanceledException) { }
			catch (Exception error) { _notifications.EnqueueDiagnostic(LogElectionError, error); }
		}

		if (!attempt.Outcome.Granted && !attempt.Ambiguous) { return; }
		try
		{
			await _store.ReleaseAsync(attempt.Outcome.Granted ? attempt.Outcome.FencingToken : null).ConfigureAwait(false);
		}
		catch (Exception error) when (!string.Equals(retirement.Reason, StoppedReason, StringComparison.Ordinal))
		{
			// A runtime retirement (deadline, lost lock) has already ended local belief, and the lease expires
			// server-side on its own. Only a stop reports a failed release to its caller.
			_notifications.EnqueueDiagnostic(LogElectionError, error);
		}
	}

	private void Notify(RenewalTenureDeadline.Transition transition)
	{
		var args = new LeaderElectionEventArgs(CandidateId, _resourceName, timestamp: transition.Timestamp);
		_notifications.InvokeEach(transition.Acquired ? BecameLeader : LostLeadership, this, args);
		_notifications.InvokeEach(LeaderChanged, this, new LeaderChangedEventArgs(
			transition.Acquired ? transition.PreviousHolder : CandidateId,
			transition.Acquired ? CandidateId : null, _resourceName,
			fencingToken: transition.Acquired ? transition.FencingToken : null, timestamp: transition.Timestamp));
		if (transition.Acquired)
		{
			_notifications.EnqueueDiagnostic(LogBecameLeader, _resourceName, CandidateId);
			if (transition.FencingToken is { } fence) { _notifications.EnqueueDiagnostic(LogFencingTokenIssued, CandidateId, fence, _resourceName); }
		}
		else { _notifications.EnqueueDiagnostic(LogLostLeadership, _resourceName, CandidateId); }
	}

	private void NotifyObservation(RenewalTenureDeadline.Observation observation)
	{
		if (observation.HasHolder && !string.Equals(observation.PreviousHolder, observation.Holder, StringComparison.Ordinal))
		{
			_notifications.InvokeEach(LeaderChanged, this,
				new LeaderChangedEventArgs(observation.PreviousHolder, observation.Holder, _resourceName, timestamp: observation.Timestamp));
		}

		if (observation.FailureReason is not null)
		{
			_notifications.InvokeEach(AcquisitionFailed, this, new LeaderElectionAcquisitionFailedEventArgs(
				CandidateId, _resourceName, observation.FailureReason, observation.Timestamp, observation.Cause));
		}
	}

	private sealed class Attempt
	{
		internal OwnedOperationLatch Acquire { get; } = new();
		internal MongoDbLeaseStore.ClaimOutcome Outcome { get; set; }
		internal string? OtherLeader { get; set; }
		internal bool Ambiguous { get; set; }
	}

	[LoggerMessage(DataMongoDbEventId.LeaderElectionStarted, LogLevel.Information,
		"MongoDB leader election started for resource '{ResourceName}' with candidate '{CandidateId}'")]
	private partial void LogStarted(string resourceName, string candidateId);

	[LoggerMessage(DataMongoDbEventId.LeaderElectionStopped, LogLevel.Information,
		"MongoDB leader election stopped for resource '{ResourceName}' with candidate '{CandidateId}'")]
	private partial void LogStopped(string resourceName, string candidateId);

	[LoggerMessage(DataMongoDbEventId.LeaderElectionBecameLeader, LogLevel.Information,
		"Candidate became leader for resource '{ResourceName}' with candidate '{CandidateId}'")]
	private partial void LogBecameLeader(string resourceName, string candidateId);

	[LoggerMessage(DataMongoDbEventId.LeaderElectionLostLeadership, LogLevel.Warning,
		"Candidate lost leadership for resource '{ResourceName}' with candidate '{CandidateId}'")]
	private partial void LogLostLeadership(string resourceName, string candidateId);

	[LoggerMessage(DataMongoDbEventId.LeaderElectionError, LogLevel.Error, "Error in leader election loop")]
	private partial void LogElectionError(Exception exception);

	[LoggerMessage(DataMongoDbEventId.LeaderElectionFencingTokenIssued, LogLevel.Information,
		"Candidate {CandidateId} acquired fencing token {Token} for resource {Resource}")]
	private partial void LogFencingTokenIssued(string candidateId, long token, string resource);

	[LoggerMessage(DataMongoDbEventId.LeaderElectionFencingTokenMintFailed, LogLevel.Critical,
		"Candidate {CandidateId} cannot take leadership of resource {Resource}: the fencing token domain is exhausted, so no strictly greater token can be issued")]
	private partial void LogFencingTokenExhausted(string candidateId, string resource);
}
