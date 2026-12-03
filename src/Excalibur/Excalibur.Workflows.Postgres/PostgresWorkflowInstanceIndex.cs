// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using Microsoft.Extensions.Options;

using Npgsql;

using NpgsqlTypes;

namespace Excalibur.Workflows.Postgres;

/// <summary>
/// The PostgreSQL <see cref="IWorkflowInstanceIndex"/>. Every write is one statement that compares against
/// the server's clock (<c>now()</c>) inside the conditional write, so no client clock decides a claim, a
/// lease expiry or a release.
/// </summary>
/// <remarks>
/// Create is an <c>INSERT ... ON CONFLICT DO NOTHING</c> against the (tenant, instance) primary key, so it
/// can never reset an existing entry's token. Claims lock their rows <c>FOR UPDATE SKIP LOCKED</c>, so
/// concurrent pumps skip each other's rows rather than claiming one twice. Renew and release are UPDATEs
/// predicated on (owner, token).
/// </remarks>
internal sealed class PostgresWorkflowInstanceIndex : IWorkflowInstanceIndex, IWorkflowStoreAdmin
{
    private const string KeyPredicate = "tenant_id = @tenant_id AND instance_id = @instance_id";

    private readonly PostgresWorkflowInstanceIndexOptions _options;
    private readonly string _table;
    private readonly ITenantContext _tenantContext;

    public PostgresWorkflowInstanceIndex(IOptions<PostgresWorkflowInstanceIndexOptions> options, ITenantContext tenantContext)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tenantContext);
        _tenantContext = tenantContext;
        _options = options.Value;
        _table = $"\"{_options.SchemaName}\".\"{_options.TableName}\"";
    }

    /// <inheritdoc/>
    public async ValueTask<WorkflowIndexClaim?> CreateAndClaimAsync(
        WorkflowIndexKey key,
        string workflowName,
        string owner,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowName);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);

        var sql = $"""
            INSERT INTO {_table}
                (tenant_id, instance_id, workflow_name, status, next_wake_at, owner, lease_until, fencing_token, wake_seq, created_at)
            VALUES (@tenant_id, @instance_id, @workflow_name, 0, now(), @owner, now() + @lease_ms * interval '1 millisecond', 1, 0, now())
            ON CONFLICT (tenant_id, instance_id) DO NOTHING
            RETURNING now();
            """;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        AddKey(command, key);
        command.Parameters.AddWithValue("workflow_name", workflowName);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("lease_ms", LeaseMilliseconds(lease));

        // No row back means the key exists: a create is never an upsert.
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is DateTime now
            ? new WorkflowIndexClaim(key, workflowName, owner, 1, 0, Utc(now))
            : null;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<WorkflowIndexClaim>> ClaimDueAsync(
        string owner,
        int max,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        if (max <= 0)
        {
            return [];
        }

        // The locking subquery re-checks its predicate against the row it locks, so a row another pump
        // claimed between the scan and the lock is skipped, not claimed twice.
        var sql = $"""
            WITH due AS (
                SELECT tenant_id, instance_id
                FROM {_table}
                WHERE status = 0 AND next_wake_at <= now() AND (owner IS NULL OR lease_until <= now())
                ORDER BY next_wake_at
                LIMIT @max
                FOR UPDATE SKIP LOCKED)
            UPDATE {_table} AS e
               SET fencing_token = e.fencing_token + 1,
                   owner = @owner,
                   lease_until = now() + @lease_ms * interval '1 millisecond'
              FROM due
             WHERE e.tenant_id = due.tenant_id AND e.instance_id = due.instance_id
            RETURNING e.tenant_id, e.instance_id, e.workflow_name, e.fencing_token, e.wake_seq, now(), e.next_wake_at;
            """;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        command.Parameters.AddWithValue("max", max);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("lease_ms", LeaseMilliseconds(lease));

        var claims = new List<(DateTime Due, WorkflowIndexClaim Claim)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            claims.Add((reader.GetDateTime(6), new WorkflowIndexClaim(
                new WorkflowIndexKey(reader.GetString(0), reader.GetString(1)),
                reader.GetString(2),
                owner,
                reader.GetInt64(3),
                reader.GetInt64(4),
                Utc(reader.GetDateTime(5)))));
        }

        return claims.OrderBy(c => c.Due).Select(c => c.Claim).ToArray();
    }

    /// <inheritdoc/>
    public async ValueTask<bool> RenewAsync(WorkflowIndexClaim claim, TimeSpan lease, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);

        var sql = $"""
            UPDATE {_table}
               SET lease_until = now() + @lease_ms * interval '1 millisecond'
             WHERE {KeyPredicate} AND owner = @owner AND fencing_token = @token AND status = 0;
            """;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        AddHolder(command, claim);
        command.Parameters.AddWithValue("lease_ms", LeaseMilliseconds(lease));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> ReleaseAsync(WorkflowIndexClaim claim, WorkflowIndexRelease next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);

        // One statement: the (owner, token) condition, and the WakeSeq rule that keeps a wake admitted
        // during the episode from being overwritten by the episode's own next wake time. A Suspended (2)
        // release that a wake overtook records Active (0), due now, so the next episode reads the journal again.
        var sql = $"""
            UPDATE {_table}
               SET status = CASE WHEN @status = 2 AND wake_seq <> @wake_seq_at_claim THEN 0 ELSE @status END,
                   next_wake_at = CASE WHEN @status = 1 THEN NULL
                                       WHEN wake_seq = @wake_seq_at_claim THEN @next_wake_at
                                       ELSE now() END,
                   owner = NULL,
                   lease_until = NULL,
                   outcome = CASE WHEN @status = 1 THEN @outcome ELSE NULL END,
                   ended_at = CASE WHEN @status = 1 THEN now() ELSE NULL END
             WHERE {KeyPredicate} AND owner = @owner AND fencing_token = @token;
            """;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        AddHolder(command, claim);
        command.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Smallint)
        {
            Value = (short)next.Status,
        });
        command.Parameters.AddWithValue("wake_seq_at_claim", claim.WakeSeqAtClaim);
        command.Parameters.Add(new NpgsqlParameter("next_wake_at", NpgsqlDbType.TimestampTz)
        {
            Value = next.NextWakeAt is { } at ? at.ToUniversalTime() : DBNull.Value,
        });
        command.Parameters.Add(new NpgsqlParameter("outcome", NpgsqlDbType.Smallint)
        {
            Value = next.Outcome is { } outcome ? (short)outcome : DBNull.Value,
        });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async ValueTask WakeAsync(WorkflowIndexKey key, CancellationToken cancellationToken)
    {
        var sql = $"""
            UPDATE {_table}
               SET wake_seq = wake_seq + 1, next_wake_at = now()
             WHERE {KeyPredicate};
            """;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        AddKey(command, key);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask ResumeAsync(WorkflowIndexKey key, CancellationToken cancellationToken)
    {
        var sql = $"""
            UPDATE {_table}
               SET wake_seq = wake_seq + 1, next_wake_at = now(),
                   status = CASE WHEN status = 2 THEN 0 ELSE status END
             WHERE {KeyPredicate};
            """;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        AddKey(command, key);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<WorkflowInstanceSummary>> QueryWorkflowsAsync(WorkflowQueryFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var sql = $"""
            SELECT tenant_id, instance_id, workflow_name, status, outcome, created_at, ended_at
            FROM {_table}
            WHERE tenant_id = @tenant_id
              AND (@workflow_name::text IS NULL OR workflow_name = @workflow_name)
              AND (@filter::smallint IS NULL OR (@filter = 0 AND status = 0) OR (@filter = 6 AND status = 2) OR (status = 1 AND outcome = @filter))
            ORDER BY created_at DESC, instance_id
            OFFSET @skip LIMIT @take;
            """;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        command.Parameters.AddWithValue("tenant_id", KeyedTenantPartition.FromContext(_tenantContext).TenantId);
        command.Parameters.Add(new NpgsqlParameter("workflow_name", NpgsqlDbType.Text) { Value = (object?)filter.WorkflowName ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("filter", NpgsqlDbType.Smallint) { Value = filter.Status is { } status ? (short)status : DBNull.Value });
        command.Parameters.AddWithValue("skip", Math.Max(filter.Skip, 0));
        command.Parameters.AddWithValue("take", filter.Take <= 0 ? 50 : Math.Min(filter.Take, 1000));
        return await ReadSummariesAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<WorkflowInstanceSummary?> GetSummaryAsync(string instanceId, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT tenant_id, instance_id, workflow_name, status, outcome, created_at, ended_at
            FROM {_table}
            WHERE {KeyPredicate};
            """;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        AddKey(command, new WorkflowIndexKey(KeyedTenantPartition.FromContext(_tenantContext).TenantId, instanceId));
        return (await ReadSummariesAsync(command, cancellationToken).ConfigureAwait(false)).SingleOrDefault();
    }

    /// <inheritdoc/>
    public async ValueTask<WorkflowStoreStatistics> GetStatisticsAsync(CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT count(*) FILTER (WHERE status = 0),
                   count(*) FILTER (WHERE status = 1 AND outcome = 1),
                   count(*) FILTER (WHERE status = 1 AND outcome = 2),
                   count(*)
            FROM {_table}
            WHERE tenant_id = @tenant_id;
            """;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        command.Parameters.AddWithValue("tenant_id", KeyedTenantPartition.FromContext(_tenantContext).TenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new WorkflowStoreStatistics
        {
            Running = reader.GetInt64(0),
            Completed = reader.GetInt64(1),
            Faulted = reader.GetInt64(2),
            Total = reader.GetInt64(3),
        };
    }

    private static async Task<IReadOnlyList<WorkflowInstanceSummary>> ReadSummariesAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var summaries = new List<WorkflowInstanceSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            summaries.Add(new WorkflowInstanceSummary
            {
                TenantId = reader.GetString(0),
                InstanceId = reader.GetString(1),
                WorkflowName = reader.GetString(2),
                Status = reader.GetInt16(3) == 0 ? WorkflowStatus.Running
                    : reader.GetInt16(3) == 2 ? WorkflowStatus.Suspended
                    : await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? WorkflowStatus.Completed : (WorkflowStatus)reader.GetInt16(4),
                StartedAt = Utc(reader.GetDateTime(5)),
                CompletedAt = await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false) ? null : Utc(reader.GetDateTime(6)),
            });
        }

        return summaries;
    }

    private static DateTimeOffset Utc(DateTime value) =>
        new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static long LeaseMilliseconds(TimeSpan lease)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        return checked((long)Math.Ceiling(lease.TotalMilliseconds));
    }

    private static void AddKey(NpgsqlCommand command, WorkflowIndexKey key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.InstanceId);
        command.Parameters.AddWithValue("tenant_id", key.TenantId);
        command.Parameters.AddWithValue("instance_id", key.InstanceId);
    }

    private static void AddHolder(NpgsqlCommand command, WorkflowIndexClaim claim)
    {
        AddKey(command, claim.Key);
        command.Parameters.AddWithValue("owner", claim.Owner);
        command.Parameters.AddWithValue("token", claim.FencingToken);
    }

#pragma warning disable CA2100 // Every caller builds its text from validated options only; values are parameters.
    private NpgsqlCommand Command(NpgsqlConnection connection, string sql) =>
        new(sql, connection) { CommandTimeout = _options.CommandTimeoutSeconds };
#pragma warning restore CA2100

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(_options.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
