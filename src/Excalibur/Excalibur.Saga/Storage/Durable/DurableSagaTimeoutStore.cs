// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Abstractions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Saga.Storage.Durable;

/// <summary>
/// A durable saga timeout store over any database that can conditionally replace one record: every
/// operation reads one saga scope's document, applies the protocol in <see cref="SagaTimeoutScopeEngine"/>,
/// and writes the result back only if the record is unchanged since it was read, retrying otherwise.
/// </summary>
/// <remarks>
/// <para>
/// A provider supplies the five storage primitives below and nothing else. Leases are judged on the clock
/// each read returns, which a provider takes from the database where the database exposes one, so two hosts
/// with skewed clocks still agree whether a lease has run out.
/// </para>
/// <para>
/// Claim discovery and due reads are estate-wide: the delivery service runs with no tenant established and
/// re-establishes each timeout's tenant from the timeout before dispatching it. Every other operation is
/// addressed by the current tenant and the saga identifier, so it can only reach its own tenant's scope.
/// </para>
/// </remarks>
internal abstract class DurableSagaTimeoutStore
	: ISagaTimeoutStore, ISagaTimeoutClaimRenewal, ISagaTimeoutFailureStore, ISagaTimerRecoveryStore
{
	private const int MaxWriteAttempts = 32;

	private readonly ITenantContext _tenantContext;
	private readonly ConcurrentDictionary<(string TenantId, string SagaKey), DateTimeOffset> _backingOff = new();

	protected DurableSagaTimeoutStore(ITenantContext tenantContext, string target, TimeSpan lease)
	{
		_tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
		Engine = new SagaTimeoutScopeEngine(target, lease);
	}

	internal SagaTimeoutScopeEngine Engine { get; }

	/// <summary>One stored scope: its document (null when absent), the version a conditional write must match,
	/// and the database's own clock at the time of the read.</summary>
	protected internal sealed record ScopeRead(SagaTimeoutScopeDocument? Document, object? Version, DateTimeOffset Now);

	/// <summary>Reads one scope's stored document, or <see langword="null"/> when none is stored.</summary>
	internal async Task<SagaTimeoutScopeDocument?> ReadScopeDocumentAsync(string tenantId, string sagaKey,
		CancellationToken cancellationToken) =>
		(await ReadScopeAsync(tenantId, sagaKey, cancellationToken).ConfigureAwait(false)).Document;

	/// <summary>Reads one scope's document and the store clock.</summary>
	protected abstract Task<ScopeRead> ReadScopeAsync(string tenantId, string sagaKey, CancellationToken cancellationToken);

	/// <summary>Writes a scope only if it still carries <paramref name="expectedVersion"/>; a null version means
	/// the scope must not exist yet. Returns <see langword="false"/> when another writer got there first.</summary>
	protected abstract Task<bool> TryWriteScopeAsync(SagaTimeoutScopeDocument document, SagaTimeoutScopeIndex index,
		object? expectedVersion, CancellationToken cancellationToken);

	/// <summary>Finds scopes holding a timer that may be claimable: an unclaimed unheld timer due by
	/// <paramref name="asOf"/>, or a claimed unheld timer whose lease has run out on the store clock.</summary>
	protected abstract Task<IReadOnlyList<(string TenantId, string SagaKey)>> FindClaimableAsync(DateTimeOffset asOf, int limit,
		CancellationToken cancellationToken);

	/// <summary>Finds every scope holding a timer due by <paramref name="asOf"/>.</summary>
	protected abstract Task<IReadOnlyList<SagaTimeoutScopeDocument>> FindDueAsync(DateTimeOffset asOf, CancellationToken cancellationToken);

	/// <summary>Finds every scope of <paramref name="tenantId"/> holding a held timer, optionally of one saga.</summary>
	protected abstract Task<IReadOnlyList<SagaTimeoutScopeDocument>> FindHeldAsync(string tenantId, string? sagaKey,
		CancellationToken cancellationToken);

	/// <summary>Confirms the storage the store needs exists, failing with an actionable message when it does not.</summary>
	protected abstract ValueTask ValidateStorageAsync(CancellationToken cancellationToken);

	private string CurrentTenant() => KeyedTenantPartition.FromContext(_tenantContext).TenantId;

	/// <inheritdoc />
	public Task ScheduleTimeoutAsync(SagaTimeout timeout, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(timeout);

		// The owning tenant is stamped from the tenant context, never from timeout.TenantId.
		var stamped = timeout with { TenantId = CurrentTenant() };
		return MutateAsync(stamped.TenantId, SagaTimeoutScopeEngine.SagaKey(stamped.SagaId), create: true, (scope, _, _) =>
		{
			Engine.Schedule(scope!, stamped);
			return (true, true);
		}, cancellationToken);
	}

	/// <inheritdoc />
	public Task CancelTimeoutAsync(string sagaId, string timeoutId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(sagaId);
		ArgumentException.ThrowIfNullOrWhiteSpace(timeoutId);
		return CancelAsync(sagaId, timeoutId, cancellationToken);
	}

	/// <inheritdoc />
	public Task CancelAllTimeoutsAsync(string sagaId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(sagaId);
		return CancelAsync(sagaId, null, cancellationToken);
	}

	private Task CancelAsync(string sagaId, string? timeoutId, CancellationToken cancellationToken)
	{
		var key = SagaTimeoutScopeEngine.SagaKey(sagaId);

		// A tracked (GUID) scope records the cancellation as receiver authority even when nothing is pending,
		// so the scope is created; an untracked scope with nothing pending has nothing to record.
		return MutateAsync(CurrentTenant(), key, create: Guid.TryParse(key, out _), (scope, _, _) =>
		{
			if (scope is null) { return (true, false); }
			Engine.Cancel(scope, timeoutId);
			return (true, true);
		}, cancellationToken);
	}

	/// <inheritdoc />
	public virtual async Task<IReadOnlyList<ClaimedSagaTimeout>> ClaimDueTimeoutsAsync(DateTimeOffset asOf, int batchSize,
		CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

		var claimed = new List<ClaimedSagaTimeout>(batchSize);
		var tried = new HashSet<(string, string)>();
		bool faulted;
		do
		{
			// A scope that failed is skipped here and, for one lease, on later polls too; discovery is asked for that
			// many more candidates so a failing scope at the head of the due order cannot fill the nomination.
			faulted = false;
			var limit = batchSize - claimed.Count + tried.Count + BackingOffCount();
			foreach (var scopeKey in await FindClaimableAsync(asOf, limit, cancellationToken).ConfigureAwait(false))
			{
				var remaining = batchSize - claimed.Count;
				if (remaining <= 0) { break; }
				if (!tried.Add(scopeKey) || IsBackingOff(scopeKey)) { continue; }

				try
				{
					// Conditional on the version read: two processors that read the same scope cannot both land a claim,
					// and the loser re-reads and finds the timer already leased.
					claimed.AddRange(await MutateAsync(scopeKey.TenantId, scopeKey.SagaKey, create: false, (scope, now, _) =>
					{
						if (scope is null) { return (new List<ClaimedSagaTimeout>(), false); }
						var taken = Engine.Claim(scope, asOf, now, remaining);
						return (taken, taken.Count != 0);
					}, cancellationToken).ConfigureAwait(false));
				}
				catch (Exception error) when (!cancellationToken.IsCancellationRequested)
				{
					ReportScopeFault(scopeKey, error);
					faulted = true;
				}
			}
		}
		while (faulted && claimed.Count < batchSize);

		return claimed;
	}

	/// <summary>Gets or sets the logger that reports a skipped scope; the provider's registration supplies it.</summary>
	internal ILogger Logger { get; set; } = NullLogger.Instance;

	/// <summary>Gets or sets the host clock that times a failing scope's back-off.</summary>
	internal TimeProvider HostClock { get; set; } = TimeProvider.System;

	/// <summary>Attaches the host's logger and clock to a store a provider registration has just constructed.</summary>
	internal static TStore WithHostServices<TStore>(TStore store, IServiceProvider services) where TStore : DurableSagaTimeoutStore
	{
		store.Logger = (ILogger?)services.GetService<ILoggerFactory>()?.CreateLogger<DurableSagaTimeoutStore>() ?? NullLogger.Instance;
		store.HostClock = services.GetService<TimeProvider>() ?? TimeProvider.System;
		return store;
	}

	/// <summary>Whether a scope failed recently enough that claiming skips it.</summary>
	protected bool IsBackingOff((string TenantId, string SagaKey) scope) =>
		_backingOff.TryGetValue(scope, out var until) && until > HostClock.GetUtcNow();

	/// <summary>How many scopes are being skipped, which claim discovery over-fetches by.</summary>
	protected int BackingOffCount()
	{
		var now = HostClock.GetUtcNow();
		foreach (var pair in _backingOff)
		{
			if (pair.Value <= now) { _ = _backingOff.TryRemove(pair); }
		}

		return _backingOff.Count;
	}

	/// <summary>
	/// Records that one scope could not be claimed: it is logged and counted, and skipped for one lease so the
	/// rest of the estate keeps being claimed. The scope's timers are untouched and are claimed again once it
	/// can be read and written.
	/// </summary>
	protected void ReportScopeFault((string TenantId, string SagaKey) scope, Exception error)
	{
		var until = HostClock.GetUtcNow() + Engine.Lease;
		_backingOff[scope] = until;
		DurableSagaTimeoutDiagnostics.ScopeSkipped(Logger, Engine.Target, scope.TenantId, scope.SagaKey, until, error);
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<SagaTimeout>> GetDueTimeoutsAsync(DateTimeOffset asOf, CancellationToken cancellationToken) =>
		(await FindDueAsync(asOf, cancellationToken).ConfigureAwait(false))
			.SelectMany(scope => SagaTimeoutScopeEngine.Due(scope, asOf)).OrderBy(t => t.DueAt).ToArray();

	/// <inheritdoc />
	public Task<SagaTimeoutRetirementOutcome> MarkDeliveredAsync(ClaimedSagaTimeout claim, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(claim);
		return MutateAsync(CurrentTenant(), SagaTimeoutScopeEngine.SagaKey(claim.Timeout.SagaId), create: false, (scope, _, _) =>
			scope is not null && SagaTimeoutScopeEngine.Retire(scope, claim)
				? (SagaTimeoutRetirementOutcome.Retired, true)
				: (SagaTimeoutRetirementOutcome.Superseded, false), cancellationToken);
	}

	/// <inheritdoc />
	public Task<bool> TryRenewClaimAsync(ClaimedSagaTimeout claim, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(claim);
		return MutateAsync(CurrentTenant(), SagaTimeoutScopeEngine.SagaKey(claim.Timeout.SagaId), create: false, (scope, now, _) =>
		{
			var renewed = scope is not null && Engine.Renew(scope, claim, now);
			return (renewed, renewed);
		}, cancellationToken);
	}

	/// <inheritdoc />
	bool ISagaTimeoutFailureStore.HoldsSurviveProcessRestart => true;

	/// <inheritdoc />
	ValueTask ISagaTimeoutFailureStore.ValidateFailureStorageAsync(CancellationToken cancellationToken) =>
		ValidateStorageAsync(cancellationToken);

	/// <inheritdoc />
	async ValueTask<SagaTimeoutHoldAttempt> ISagaTimeoutFailureStore.TryHoldFailureAsync(SagaTimeoutFailureObservation observation,
		ClaimedSagaTimeout claim, Guid operationId, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(observation);
		ArgumentNullException.ThrowIfNull(claim);
		ArgumentNullException.ThrowIfNull(claim.Timeout);
		ArgumentException.ThrowIfNullOrEmpty(claim.ClaimToken);
		if (operationId == Guid.Empty) { throw new ArgumentException("A hold operation ID must be nonempty.", nameof(operationId)); }

		var tenant = CurrentTenant();
		return await MutateAsync(tenant, SagaTimeoutScopeEngine.SagaKey(observation.OriginalClaim.Timeout.SagaId), create: false, (scope, _, _) =>
		{
			if (scope is null)
			{
				// Nothing stored can prove the observation ended until the address itself is shown to be ours.
				var probe = SagaTimeoutScopeEngine.NewScope(tenant, string.Empty);
				return (Engine.Hold(probe, tenant, observation, claim, operationId, out _), false);
			}
			var attempt = Engine.Hold(scope, tenant, observation, claim, operationId, out var changed);
			return (attempt, changed);
		}, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	async ValueTask<SagaTimeoutHoldReceipt?> ISagaTimeoutFailureStore.TryResumeHeldFailureAsync(SagaTimeoutHoldToken token,
		Guid commandId, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(token);
		if (commandId == Guid.Empty) { throw new ArgumentException("A resume command ID must be nonempty.", nameof(commandId)); }

		// The token names the scope it was issued in; it is honoured only for the current tenant, and only
		// while that scope still stores it.
		if (!SagaTimeoutScopeEngine.TryReadHoldToken(token.Value, out var tenantId, out var sagaKey)
			|| !string.Equals(tenantId, CurrentTenant(), StringComparison.Ordinal))
		{ return null; }

		return await MutateAsync(tenantId, sagaKey, create: false, (scope, _, _) =>
		{
			if (scope is null) { return (default(SagaTimeoutHoldReceipt), false); }
			var receipt = Engine.Resume(scope, token, commandId, out var changed);
			return (receipt, changed);
		}, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	async ValueTask<SagaTimeoutHoldPage> ISagaTimeoutFailureStore.GetHeldFailuresAsync(string tenantId, string? sagaId, int pageSize,
		string? cursor, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenantId);
		ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
		ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 256);

		// An exact-partition filter is not an authorization grant; require the ambient partition too.
		if (!string.Equals(tenantId, CurrentTenant(), StringComparison.Ordinal))
		{ throw new InvalidOperationException("Held timer query tenant differs from the current receiver authority."); }
		var prefix = Engine.CursorPrefix(tenantId, sagaId);
		var after = SagaTimeoutScopeEngine.ReadCursor(cursor, prefix);
		var scopes = await FindHeldAsync(tenantId, sagaId is null ? null : SagaTimeoutScopeEngine.SagaKey(sagaId), cancellationToken)
			.ConfigureAwait(false);
		var rows = scopes.SelectMany(scope => SagaTimeoutScopeEngine.Held(scope, sagaId))
			.Where(row => after is not { } a || Compare(row.TimeoutId, row.SagaKey, a.TimeoutId, a.SagaKey) > 0)
			.OrderBy(row => row.TimeoutId, StringComparer.Ordinal).ThenBy(row => row.SagaKey, StringComparer.Ordinal)
			.Take(pageSize + 1).ToArray();
		var page = rows.Take(pageSize).ToArray();
		var next = rows.Length > pageSize ? SagaTimeoutScopeEngine.Cursor(prefix, page[^1].TimeoutId, page[^1].SagaKey) : null;
		return new SagaTimeoutHoldPage(page.Select(row => row.Receipt).ToArray(), next);
	}

	private static int Compare(string timeoutId, string sagaKey, string afterTimeoutId, string afterSagaKey)
	{
		var byId = string.CompareOrdinal(timeoutId, afterTimeoutId);
		return byId != 0 ? byId : string.CompareOrdinal(sagaKey, afterSagaKey);
	}

	/// <inheritdoc />
	public async ValueTask<SagaTimerRecoveryFence> ObserveFenceAsync(SagaTimerRecoveryDomain domain, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(domain);
		var tenant = RequireTenant(domain.TenantId);

		// Concurrent first observers race to create ONE retained domain: the conditional insert lets exactly one
		// land, and the other re-reads and returns the same fence.
		return await MutateAsync(tenant, domain.SagaId.ToString("D"), create: true, (scope, _, created) =>
			(SagaTimeoutScopeEngine.Fence(scope!), created), cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async ValueTask<SagaTimerRecoveryApplyResult> ApplyAsync(SagaTimerRecoveryJournal journal, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(journal);
		var tenant = RequireTenant(journal.Scope.TenantId);
		return await MutateAsync(tenant, journal.Scope.SagaId.ToString("D"), create: false, (scope, _, _) =>
		{
			if (scope is null) { throw new InvalidOperationException("A persisted timer journal has no retained receiver authority."); }
			var result = Engine.Apply(scope, journal, tenant, out var changed);
			return (result, changed);
		}, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async ValueTask<bool> IsTimeoutDeliveryCurrentAsync(SagaTimeoutDeliveryIdentity delivery, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(delivery);
		var tenant = RequireTenant(delivery.Scope.TenantId);
		var read = await ReadScopeAsync(tenant, delivery.Scope.SagaId.ToString("D"), cancellationToken).ConfigureAwait(false);
		return SagaTimeoutScopeEngine.IsDeliveryCurrent(read.Document, delivery);
	}

	private string RequireTenant(string tenantId)
	{
		var current = CurrentTenant();
		if (!string.Equals(tenantId, current, StringComparison.Ordinal))
		{ throw new InvalidOperationException("Timer recovery tenant differs from the current receiver authority."); }
		return current;
	}

	/// <summary>
	/// Reads a scope, applies <paramref name="operation"/>, and writes the result back conditionally, retrying
	/// on a lost race. The operation runs against a freshly read document on every attempt, so a retry never
	/// sees a half-applied earlier attempt.
	/// </summary>
	private async Task<T> MutateAsync<T>(string tenantId, string sagaKey, bool create,
		Func<SagaTimeoutScopeDocument?, DateTimeOffset, bool, (T Result, bool Write)> operation, CancellationToken cancellationToken)
	{
		for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var read = await ReadScopeAsync(tenantId, sagaKey, cancellationToken).ConfigureAwait(false);
			var document = read.Document;
			var created = document is null && create;
			if (created) { document = SagaTimeoutScopeEngine.NewScope(tenantId, sagaKey); }
			var (result, write) = operation(document, read.Now, created);
			if (!write || document is null) { return result; }
			if (await TryWriteScopeAsync(document, SagaTimeoutScopeIndex.Of(document), read.Version, cancellationToken).ConfigureAwait(false))
			{ return result; }
		}

		throw new InvalidOperationException(
			$"The saga timeout scope could not be updated after {MaxWriteAttempts} attempts because other writers kept changing it.");
	}
}
