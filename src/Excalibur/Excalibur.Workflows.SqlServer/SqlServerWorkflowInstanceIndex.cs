// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;

using Excalibur.Dispatch;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Excalibur.Workflows.SqlServer;

/// <summary>
/// The SQL Server <see cref="IWorkflowInstanceIndex"/>. Every write is one statement that compares against
/// the server's clock (<c>SYSDATETIMEOFFSET()</c>) inside the conditional write, so no client clock decides
/// a claim, a lease expiry or a release.
/// </summary>
/// <remarks>
/// Create is an INSERT against the (tenant, instance) primary key, so it can never reset an existing
/// entry's token. Claims take <c>UPDLOCK, READPAST</c> row locks, so concurrent pumps skip each other's
/// rows rather than claiming one twice. Renew and release are UPDATEs predicated on (owner, token).
/// </remarks>
internal sealed class SqlServerWorkflowInstanceIndex : IWorkflowInstanceIndex, IWorkflowStoreAdmin
{
    private const int DuplicateKey = 2627;
    private const int DuplicateIndex = 2601;

    private readonly Func<SqlConnection> _connectionFactory;
    private readonly SqlServerWorkflowInstanceIndexOptions _options;
    private readonly string _table;
    private readonly ITenantContext _tenantContext;

    public SqlServerWorkflowInstanceIndex(IOptions<SqlServerWorkflowInstanceIndexOptions> options, ITenantContext tenantContext)
        : this(() => new SqlConnection(options.Value.ConnectionString), options.Value, tenantContext)
    {
    }

    internal SqlServerWorkflowInstanceIndex(
        Func<SqlConnection> connectionFactory,
        SqlServerWorkflowInstanceIndexOptions options,
        ITenantContext tenantContext)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tenantContext);
        _connectionFactory = connectionFactory;
        _options = options;
        _tenantContext = tenantContext;
        _table = $"[{options.SchemaName}].[{options.TableName}]";
    }

    private const string KeyPredicate =
        "TenantId = @TenantId AND TenantIdLength = DATALENGTH(@TenantId) AND InstanceId = @InstanceId";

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

#pragma warning disable CA2100 // The table identifier comes from validated options; every value is a parameter.
        var sql = $"""
            DECLARE @now DATETIMEOFFSET(7) = SYSDATETIMEOFFSET();
            INSERT INTO {_table}
                (TenantId, InstanceId, WorkflowName, Status, NextWakeAt, Owner, LeaseUntil, FencingToken, WakeSeq, CreatedAt)
            VALUES (@TenantId, @InstanceId, @WorkflowName, 0, @now, @Owner, DATEADD(MILLISECOND, @LeaseMs, @now), 1, 0, @now);
            SELECT @now;
            """;
#pragma warning restore CA2100

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        AddKey(command, key);
        command.Parameters.Add("@WorkflowName", SqlDbType.NVarChar, 200).Value = workflowName;
        command.Parameters.Add("@Owner", SqlDbType.NVarChar, 200).Value = owner;
        command.Parameters.Add("@LeaseMs", SqlDbType.Int).Value = LeaseMilliseconds(lease);
        try
        {
            var now = (DateTimeOffset)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            return new WorkflowIndexClaim(key, workflowName, owner, 1, 0, now);
        }
        catch (SqlException ex) when (ex.Number is DuplicateKey or DuplicateIndex)
        {
            return null;
        }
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

#pragma warning disable CA2100 // The table identifier comes from validated options; every value is a parameter.
        // READPAST needs READ COMMITTED, and a pooled connection keeps whatever isolation level its last
        // user set, so the batch states it rather than inheriting it.
        var sql = $"""
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
            DECLARE @now DATETIMEOFFSET(7) = SYSDATETIMEOFFSET();
            DECLARE @claimed TABLE (TenantId NVARCHAR(64) NOT NULL, InstanceId NVARCHAR(200) NOT NULL, WorkflowName NVARCHAR(200) NOT NULL,
                                    FencingToken BIGINT NOT NULL, WakeSeq BIGINT NOT NULL, NextWakeAt DATETIMEOFFSET(7) NULL);
            WITH due AS (
                SELECT TOP (@Max) *
                FROM {_table} WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE Status = 0 AND NextWakeAt <= @now AND (Owner IS NULL OR LeaseUntil <= @now)
                ORDER BY NextWakeAt)
            UPDATE due
               SET FencingToken = FencingToken + 1,
                   Owner = @Owner,
                   LeaseUntil = DATEADD(MILLISECOND, @LeaseMs, @now)
            OUTPUT INSERTED.TenantId, INSERTED.InstanceId, INSERTED.WorkflowName,
                   INSERTED.FencingToken, INSERTED.WakeSeq, INSERTED.NextWakeAt
              INTO @claimed;
            SELECT TenantId, InstanceId, WorkflowName, FencingToken, WakeSeq, @now
            FROM @claimed
            ORDER BY NextWakeAt;
            """;
#pragma warning restore CA2100

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        command.Parameters.Add("@Max", SqlDbType.Int).Value = max;
        command.Parameters.Add("@Owner", SqlDbType.NVarChar, 200).Value = owner;
        command.Parameters.Add("@LeaseMs", SqlDbType.Int).Value = LeaseMilliseconds(lease);

        var claims = new List<WorkflowIndexClaim>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var storeNow = await reader.GetFieldValueAsync<DateTimeOffset>(5, cancellationToken).ConfigureAwait(false);
            claims.Add(new WorkflowIndexClaim(
                new WorkflowIndexKey(reader.GetString(0), reader.GetString(1)),
                reader.GetString(2),
                owner,
                reader.GetInt64(3),
                reader.GetInt64(4),
                storeNow));
        }

        return claims;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> RenewAsync(WorkflowIndexClaim claim, TimeSpan lease, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);

#pragma warning disable CA2100 // The table identifier comes from validated options; every value is a parameter.
        var sql = $"""
            UPDATE {_table}
               SET LeaseUntil = DATEADD(MILLISECOND, @LeaseMs, SYSDATETIMEOFFSET())
             WHERE {KeyPredicate} AND Owner = @Owner AND FencingToken = @Token AND Status = 0;
            """;
#pragma warning restore CA2100

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        AddHolder(command, claim);
        command.Parameters.Add("@LeaseMs", SqlDbType.Int).Value = LeaseMilliseconds(lease);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> ReleaseAsync(WorkflowIndexClaim claim, WorkflowIndexRelease next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);

        // One statement: the (owner, token) condition, and the WakeSeq rule that keeps a wake admitted
        // during the episode from being overwritten by the episode's own next wake time. A Suspended (2)
        // release that a wake overtook records Active (0), due now, so the next episode reads the journal again.
#pragma warning disable CA2100 // The table identifier comes from validated options; every value is a parameter.
        var sql = $"""
            UPDATE {_table}
               SET Status = CASE WHEN @Status = 2 AND WakeSeq <> @WakeSeqAtClaim THEN 0 ELSE @Status END,
                   NextWakeAt = CASE WHEN @Status = 1 THEN NULL
                                     WHEN WakeSeq = @WakeSeqAtClaim THEN @NextWakeAt
                                     ELSE SYSDATETIMEOFFSET() END,
                   Owner = NULL,
                   LeaseUntil = NULL,
                   Outcome = CASE WHEN @Status = 1 THEN @Outcome ELSE NULL END,
                   EndedAt = CASE WHEN @Status = 1 THEN SYSDATETIMEOFFSET() ELSE NULL END
             WHERE {KeyPredicate} AND Owner = @Owner AND FencingToken = @Token;
            """;
#pragma warning restore CA2100

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        AddHolder(command, claim);
        command.Parameters.Add("@Status", SqlDbType.TinyInt).Value = (byte)next.Status;
        command.Parameters.Add("@WakeSeqAtClaim", SqlDbType.BigInt).Value = claim.WakeSeqAtClaim;
        command.Parameters.Add("@NextWakeAt", SqlDbType.DateTimeOffset).Value =
            next.NextWakeAt is { } at ? at : DBNull.Value;
        command.Parameters.Add("@Outcome", SqlDbType.TinyInt).Value =
            next.Outcome is { } outcome ? (byte)outcome : DBNull.Value;
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc/>
    public async ValueTask WakeAsync(WorkflowIndexKey key, CancellationToken cancellationToken)
    {
#pragma warning disable CA2100 // The table identifier comes from validated options; every value is a parameter.
        var sql = $"""
            UPDATE {_table}
               SET WakeSeq = WakeSeq + 1, NextWakeAt = SYSDATETIMEOFFSET()
             WHERE {KeyPredicate};
            """;
#pragma warning restore CA2100

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        AddKey(command, key);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask ResumeAsync(WorkflowIndexKey key, CancellationToken cancellationToken)
    {
#pragma warning disable CA2100 // The table identifier comes from validated options; every value is a parameter.
        var sql = $"""
            UPDATE {_table}
               SET WakeSeq = WakeSeq + 1, NextWakeAt = SYSDATETIMEOFFSET(),
                   Status = CASE WHEN Status = 2 THEN 0 ELSE Status END
             WHERE {KeyPredicate};
            """;
#pragma warning restore CA2100

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        AddKey(command, key);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<WorkflowInstanceSummary>> QueryWorkflowsAsync(WorkflowQueryFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var take = filter.Take <= 0 ? 50 : Math.Min(filter.Take, 1000);

#pragma warning disable CA2100 // The table identifier comes from validated options; every value is a parameter.
        var sql = $"""
            SELECT TenantId, InstanceId, WorkflowName, Status, Outcome, CreatedAt, EndedAt
            FROM {_table}
            WHERE {TenantPredicate}
              AND (@WorkflowName IS NULL OR WorkflowName = @WorkflowName)
              AND (@Filter IS NULL OR (@Filter = 0 AND Status = 0) OR (@Filter = 6 AND Status = 2) OR (Status = 1 AND Outcome = @Filter))
            ORDER BY CreatedAt DESC, InstanceId
            OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;
            """;
#pragma warning restore CA2100

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        AddTenant(command);
        command.Parameters.Add("@WorkflowName", SqlDbType.NVarChar, 200).Value = (object?)filter.WorkflowName ?? DBNull.Value;
        command.Parameters.Add("@Filter", SqlDbType.TinyInt).Value = filter.Status is { } status ? (byte)status : DBNull.Value;
        command.Parameters.Add("@Skip", SqlDbType.Int).Value = Math.Max(filter.Skip, 0);
        command.Parameters.Add("@Take", SqlDbType.Int).Value = take;
        return await ReadSummariesAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<WorkflowInstanceSummary?> GetSummaryAsync(string instanceId, CancellationToken cancellationToken)
    {
#pragma warning disable CA2100 // The table identifier comes from validated options; every value is a parameter.
        var sql = $"""
            SELECT TenantId, InstanceId, WorkflowName, Status, Outcome, CreatedAt, EndedAt
            FROM {_table}
            WHERE {KeyPredicate};
            """;
#pragma warning restore CA2100

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        AddKey(command, new WorkflowIndexKey(KeyedTenantPartition.FromContext(_tenantContext).TenantId, instanceId));
        return (await ReadSummariesAsync(command, cancellationToken).ConfigureAwait(false)).SingleOrDefault();
    }

    /// <inheritdoc/>
    public async ValueTask<WorkflowStoreStatistics> GetStatisticsAsync(CancellationToken cancellationToken)
    {
#pragma warning disable CA2100 // The table identifier comes from validated options; every value is a parameter.
        var sql = $"""
            SELECT COUNT_BIG(CASE WHEN Status = 0 THEN 1 END),
                   COUNT_BIG(CASE WHEN Status = 1 AND Outcome = 1 THEN 1 END),
                   COUNT_BIG(CASE WHEN Status = 1 AND Outcome = 2 THEN 1 END),
                   COUNT_BIG(*)
            FROM {_table}
            WHERE {TenantPredicate};
            """;
#pragma warning restore CA2100

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, sql);
        AddTenant(command);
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

    private const string TenantPredicate = "TenantId = @TenantId AND TenantIdLength = DATALENGTH(@TenantId)";

    private void AddTenant(SqlCommand command) =>
        command.Parameters.Add("@TenantId", SqlDbType.NVarChar, 64).Value = KeyedTenantPartition.FromContext(_tenantContext).TenantId;

    private static async Task<IReadOnlyList<WorkflowInstanceSummary>> ReadSummariesAsync(SqlCommand command, CancellationToken cancellationToken)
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
                Status = reader.GetByte(3) == 0 ? WorkflowStatus.Running
                    : reader.GetByte(3) == 2 ? WorkflowStatus.Suspended
                    : await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? WorkflowStatus.Completed : (WorkflowStatus)reader.GetByte(4),
                StartedAt = await reader.GetFieldValueAsync<DateTimeOffset>(5, cancellationToken).ConfigureAwait(false),
                CompletedAt = await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false) ? null : await reader.GetFieldValueAsync<DateTimeOffset>(6, cancellationToken).ConfigureAwait(false),
            });
        }

        return summaries;
    }

    private static int LeaseMilliseconds(TimeSpan lease)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        return checked((int)Math.Ceiling(lease.TotalMilliseconds));
    }

    private static void AddKey(SqlCommand command, WorkflowIndexKey key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.InstanceId);
        command.Parameters.Add("@TenantId", SqlDbType.NVarChar, 64).Value = key.TenantId;
        command.Parameters.Add("@InstanceId", SqlDbType.NVarChar, 200).Value = key.InstanceId;
    }

    private static void AddHolder(SqlCommand command, WorkflowIndexClaim claim)
    {
        AddKey(command, claim.Key);
        command.Parameters.Add("@Owner", SqlDbType.NVarChar, 200).Value = claim.Owner;
        command.Parameters.Add("@Token", SqlDbType.BigInt).Value = claim.FencingToken;
    }

#pragma warning disable CA2100 // Every caller builds its text from validated options only; values are parameters.
    private SqlCommand Command(SqlConnection connection, string sql) =>
        new(sql, connection) { CommandTimeout = _options.CommandTimeoutSeconds };
#pragma warning restore CA2100

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = _connectionFactory();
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
