// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows;

/// <summary>
/// The in-process <see cref="IWorkflowInstanceIndex"/>: the same conditional-write contract as a durable
/// index, held in memory, with the registered <see cref="TimeProvider"/> as the store clock.
/// </summary>
/// <remarks>
/// It is the default so that tests and single-process hosts run the same driver as production. Its
/// entries end with the process: an instance that is waiting when the process ends is not resumed by a
/// later process unless a durable index is registered. Every operation takes one lock, which makes each
/// conditional write atomic.
/// </remarks>
internal sealed class InMemoryWorkflowInstanceIndex(TimeProvider timeProvider, Excalibur.Dispatch.ITenantContext tenantContext)
    : IWorkflowInstanceIndex, IWorkflowStoreAdmin
{
    private readonly System.Threading.Lock _gate = new();
    private readonly Dictionary<WorkflowIndexKey, Entry> _entries = [];

    /// <inheritdoc/>
    public ValueTask<WorkflowIndexClaim?> CreateAndClaimAsync(
        WorkflowIndexKey key,
        string workflowName,
        string owner,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_entries.ContainsKey(key))
            {
                return ValueTask.FromResult<WorkflowIndexClaim?>(null);
            }

            var now = timeProvider.GetUtcNow();
            var entry = new Entry
            {
                WorkflowName = workflowName,
                Status = WorkflowIndexStatus.Active,
                NextWakeAt = now,
                Owner = owner,
                LeaseUntil = now + lease,
                Token = 1,
                CreatedAt = now,
            };
            _entries.Add(key, entry);
            return ValueTask.FromResult<WorkflowIndexClaim?>(ClaimOf(key, entry, now));
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<WorkflowIndexClaim>> ClaimDueAsync(
        string owner,
        int max,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var now = timeProvider.GetUtcNow();
            var claims = new List<WorkflowIndexClaim>();
            foreach (var (key, entry) in _entries
                         .Where(pair => IsClaimable(pair.Value, now))
                         .OrderBy(pair => pair.Value.NextWakeAt)
                         .Take(Math.Max(max, 0))
                         .ToArray())
            {
                entry.Token++;
                entry.Owner = owner;
                entry.LeaseUntil = now + lease;
                claims.Add(ClaimOf(key, entry, now));
            }

            return ValueTask.FromResult<IReadOnlyList<WorkflowIndexClaim>>(claims);
        }
    }

    /// <inheritdoc/>
    public ValueTask<bool> RenewAsync(WorkflowIndexClaim claim, TimeSpan lease, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!Holds(claim, out var entry))
            {
                return ValueTask.FromResult(false);
            }

            entry.LeaseUntil = timeProvider.GetUtcNow() + lease;
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public ValueTask<bool> ReleaseAsync(WorkflowIndexClaim claim, WorkflowIndexRelease next, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!Holds(claim, out var entry))
            {
                return ValueTask.FromResult(false);
            }

            var woken = entry.WakeSeq != claim.WakeSeqAtClaim;

            // A suspended release that a wake overtook stays active and due: the next episode reads again.
            entry.Status = next.Status == WorkflowIndexStatus.Suspended && woken ? WorkflowIndexStatus.Active : next.Status;
            if (next.Status == WorkflowIndexStatus.Terminal)
            {
                entry.Outcome = next.Outcome;
                entry.EndedAt = timeProvider.GetUtcNow();
            }

            entry.NextWakeAt = next.Status == WorkflowIndexStatus.Terminal
                ? null
                : woken ? timeProvider.GetUtcNow() : next.NextWakeAt;
            entry.Owner = null;
            entry.LeaseUntil = DateTimeOffset.MinValue;
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public ValueTask WakeAsync(WorkflowIndexKey key, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                entry.WakeSeq++;
                entry.NextWakeAt = timeProvider.GetUtcNow();
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask ResumeAsync(WorkflowIndexKey key, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                entry.WakeSeq++;
                entry.NextWakeAt = timeProvider.GetUtcNow();
                if (entry.Status == WorkflowIndexStatus.Suspended)
                {
                    entry.Status = WorkflowIndexStatus.Active;
                }
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<WorkflowInstanceSummary>> QueryWorkflowsAsync(WorkflowQueryFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var tenant = Excalibur.Dispatch.KeyedTenantPartition.FromContext(tenantContext).TenantId;
        lock (_gate)
        {
            IReadOnlyList<WorkflowInstanceSummary> page = _entries
                .Where(pair => string.Equals(pair.Key.TenantId, tenant, StringComparison.Ordinal))
                .Where(pair => filter.WorkflowName is null || string.Equals(pair.Value.WorkflowName, filter.WorkflowName, StringComparison.Ordinal))
                .Where(pair => filter.Status is null || StatusOf(pair.Value) == filter.Status)
                .OrderByDescending(pair => pair.Value.CreatedAt)
                .ThenBy(pair => pair.Key.InstanceId, StringComparer.Ordinal)
                .Skip(Math.Max(filter.Skip, 0))
                .Take(WorkflowStoreAdminPaging.Take(filter))
                .Select(pair => SummaryOf(pair.Key, pair.Value))
                .ToArray();
            return ValueTask.FromResult(page);
        }
    }

    /// <inheritdoc/>
    public ValueTask<WorkflowInstanceSummary?> GetSummaryAsync(string instanceId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        var key = new WorkflowIndexKey(Excalibur.Dispatch.KeyedTenantPartition.FromContext(tenantContext).TenantId, instanceId);
        lock (_gate)
        {
            return ValueTask.FromResult(_entries.TryGetValue(key, out var entry) ? SummaryOf(key, entry) : null);
        }
    }

    /// <inheritdoc/>
    public ValueTask<WorkflowStoreStatistics> GetStatisticsAsync(CancellationToken cancellationToken)
    {
        var tenant = Excalibur.Dispatch.KeyedTenantPartition.FromContext(tenantContext).TenantId;
        lock (_gate)
        {
            var statuses = _entries.Where(pair => string.Equals(pair.Key.TenantId, tenant, StringComparison.Ordinal))
                .Select(pair => StatusOf(pair.Value)).ToArray();
            return ValueTask.FromResult(new WorkflowStoreStatistics
            {
                Running = statuses.LongCount(s => s == WorkflowStatus.Running),
                Completed = statuses.LongCount(s => s == WorkflowStatus.Completed),
                Faulted = statuses.LongCount(s => s == WorkflowStatus.Faulted),
                Total = statuses.LongLength,
            });
        }
    }

    // A terminal entry reports the outcome its release recorded.
    private static WorkflowStatus StatusOf(Entry entry) => entry.Status switch
    {
        WorkflowIndexStatus.Active => WorkflowStatus.Running,
        WorkflowIndexStatus.Suspended => WorkflowStatus.Suspended,
        _ => entry.Outcome ?? WorkflowStatus.Completed,
    };

    private static WorkflowInstanceSummary SummaryOf(WorkflowIndexKey key, Entry entry) => new()
    {
        InstanceId = key.InstanceId,
        WorkflowName = entry.WorkflowName,
        Status = StatusOf(entry),
        StartedAt = entry.CreatedAt,
        CompletedAt = entry.EndedAt,
        TenantId = key.TenantId,
    };

    private static bool IsClaimable(Entry entry, DateTimeOffset now) =>
        entry.Status == WorkflowIndexStatus.Active
        && entry.NextWakeAt is { } due && due <= now
        && (entry.Owner is null || entry.LeaseUntil <= now);

    private bool Holds(WorkflowIndexClaim claim, out Entry entry) =>
        _entries.TryGetValue(claim.Key, out entry!)
        && string.Equals(entry.Owner, claim.Owner, StringComparison.Ordinal)
        && entry.Token == claim.FencingToken;

    private static WorkflowIndexClaim ClaimOf(WorkflowIndexKey key, Entry entry, DateTimeOffset now) =>
        new(key, entry.WorkflowName, entry.Owner!, entry.Token, entry.WakeSeq, now);

    private sealed class Entry
    {
        public string WorkflowName { get; init; } = string.Empty;
        public WorkflowIndexStatus Status { get; set; }
        public DateTimeOffset? NextWakeAt { get; set; }
        public string? Owner { get; set; }
        public DateTimeOffset LeaseUntil { get; set; }
        public long Token { get; set; }
        public long WakeSeq { get; set; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? EndedAt { get; set; }
        public WorkflowStatus? Outcome { get; set; }
    }
}
