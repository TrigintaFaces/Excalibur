// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.SqlServer;
using Excalibur.Integration.Tests.Data.EventStore;

using Excalibur.Testing.Conformance;
using Excalibur.Workflows;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

using Tests.Shared.Helpers;

namespace Excalibur.Integration.Tests.Data.Workflows;

/// <summary>
/// The SQL Server workflow instance index against real SQL Server: the shipped schema script, the real
/// registration, and the server's own clock deciding every claim and lease. Never skipped.
/// </summary>
[Collection(SqlServerEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Workflows")]
public sealed class SqlServerWorkflowInstanceIndexConformanceTests
    : WorkflowInstanceIndexConformanceTestKit, IClassFixture<SqlServerEventStoreContainerFixture>, IAsyncLifetime
{
    private readonly SqlServerEventStoreContainerFixture _fixture;

    public SqlServerWorkflowInstanceIndexConformanceTests(SqlServerEventStoreContainerFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        _fixture.DockerAvailable.ShouldBeTrue("the SQL Server instance index runs against real infrastructure and is never skipped");
        await _fixture.EnsureInitializedAsync().ConfigureAwait(false);

        // The schema the package ships, applied the way a consumer applies it.
        await using var connection = _fixture.CreateConnection();
        await connection.OpenAsync().ConfigureAwait(false);
        foreach (var batch in ShippedSchemaScript.ReadSqlCmdBatches(
            "src/Excalibur/Excalibur.Workflows.SqlServer/Scripts/002_CreateWorkflowInstanceIndexSchema.sql"))
        {
#pragma warning disable CA2100 // The batch is the package's own shipped script.
            await using var command = new SqlCommand(batch, connection);
#pragma warning restore CA2100
            _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected override Task<IWorkflowInstanceIndex> CreateIndexAsync()
    {
        var services = new ServiceCollection();
        services.AddWorkflows();
        services.AddSqlServerWorkflowInstanceIndex(o => o.ConnectionString = _fixture.ConnectionString);
        return Task.FromResult(services.BuildServiceProvider().GetRequiredService<IWorkflowInstanceIndex>());
    }

    [Fact]
    public override Task CreateAndClaim_InsertsOnce_WithTokenOne() => base.CreateAndClaim_InsertsOnce_WithTokenOne();

    [Fact]
    public override Task ClaimDue_SkipsLeased_AndIncrementsTheToken() => base.ClaimDue_SkipsLeased_AndIncrementsTheToken();

    [Fact]
    public override Task ExpiredLease_IsClaimable_AndTheStaleHolderIsRefused() => base.ExpiredLease_IsClaimable_AndTheStaleHolderIsRefused();

    [Fact]
    public override Task WakeDuringEpisode_IsNotLostToItsRelease() => base.WakeDuringEpisode_IsNotLostToItsRelease();

    [Fact]
    public override Task FutureWake_IsClaimedOnlyWhenDue() => base.FutureWake_IsClaimedOnlyWhenDue();

    [Fact]
    public override Task TerminalEntry_IsNeverClaimed() => base.TerminalEntry_IsNeverClaimed();

    [Fact]
    public override Task SuspendedEntry_IsNeverClaimed_UntilResumed() => base.SuspendedEntry_IsNeverClaimed_UntilResumed();

    [Fact]
    public override Task SuspendedRelease_OvertakenByAWake_IsDue() => base.SuspendedRelease_OvertakenByAWake_IsDue();

    [Fact]
    public override Task SameInstanceIdUnderTwoTenants_IsTwoEntries() => base.SameInstanceIdUnderTwoTenants_IsTwoEntries();

    [Fact]
    public override Task ConformanceSuite_ShouldWireEveryArm() => base.ConformanceSuite_ShouldWireEveryArm();

    [Fact]
    public override Task Admin_ListsAndSummarizesTheAmbientTenantsEntries() => base.Admin_ListsAndSummarizesTheAmbientTenantsEntries();

    /// <summary>
    /// The consumer-visible property: an instance waiting on a signal in one process is resumed by a
    /// different process, over a SQL Server journal and a SQL Server index, with nothing held in memory.
    /// </summary>
    /// <summary>
    /// A table provisioned by an earlier version of the shipped script (no visibility columns) is migrated in
    /// place by re-running the current script, twice, and keeps its row: the entry is claimable, can be
    /// released Suspended, and lists.
    /// </summary>
    [Fact]
    public async Task MigrateATableFromTheEarlierScript_InPlace_AndKeepItsRows()
    {
        var table = "wf_index_v1_" + Guid.NewGuid().ToString("N")[..12];
        await using var connection = _fixture.CreateConnection();
        await connection.OpenAsync().ConfigureAwait(false);
        async Task ExecAsync(string sql)
        {
#pragma warning disable CA2100 // Test-owned DDL against a test-owned table name.
            await using var command = new SqlCommand(sql, connection);
#pragma warning restore CA2100
            _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        // The earlier script's table, with one unfinished entry in it.
        await ExecAsync($"""
            CREATE TABLE [dbo].[{table}] (
                TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2 NOT NULL,
                TenantIdLength AS DATALENGTH(TenantId) PERSISTED NOT NULL,
                InstanceId NVARCHAR(200) COLLATE Latin1_General_BIN2 NOT NULL,
                WorkflowName NVARCHAR(200) NOT NULL,
                Status TINYINT NOT NULL,
                NextWakeAt DATETIMEOFFSET(7) NULL,
                Owner NVARCHAR(200) COLLATE Latin1_General_BIN2 NULL,
                LeaseUntil DATETIMEOFFSET(7) NULL,
                FencingToken BIGINT NOT NULL,
                WakeSeq BIGINT NOT NULL,
                CONSTRAINT PK_{table} PRIMARY KEY (TenantId, TenantIdLength, InstanceId));
            INSERT INTO [dbo].[{table}] (TenantId, InstanceId, WorkflowName, Status, NextWakeAt, FencingToken, WakeSeq)
            VALUES (N'{TenantDefaults.DefaultTenantId}', N'legacy', N'wf', 0, SYSDATETIMEOFFSET(), 3, 0);
            """).ConfigureAwait(false);

        for (var run = 0; run < 2; run++)
        {
            foreach (var batch in ShippedSchemaScript.ReadSqlCmdBatches(
                "src/Excalibur/Excalibur.Workflows.SqlServer/Scripts/002_CreateWorkflowInstanceIndexSchema.sql"))
            {
                await ExecAsync(batch.Replace("workflow_instance_index", table, StringComparison.Ordinal)).ConfigureAwait(false);
            }
        }

        var services = new ServiceCollection();
        services.AddWorkflows();
        services.AddSqlServerWorkflowInstanceIndex(o =>
        {
            o.ConnectionString = _fixture.ConnectionString;
            o.TableName = table;
        });
        await using var provider = services.BuildServiceProvider();
        var index = provider.GetRequiredService<IWorkflowInstanceIndex>();
        var claim = (await index.ClaimDueAsync("migrated", 10, TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false)).Single();
        claim.Key.InstanceId.ShouldBe("legacy");
        claim.FencingToken.ShouldBe(4, "the migration kept the entry's token");
        (await index.ReleaseAsync(claim, new WorkflowIndexRelease(WorkflowIndexStatus.Suspended, null), CancellationToken.None).ConfigureAwait(false))
            .ShouldBeTrue();
        var summary = await provider.GetRequiredService<IWorkflowStoreAdmin>().GetSummaryAsync("legacy", CancellationToken.None).ConfigureAwait(false);
        summary!.Status.ShouldBe(WorkflowStatus.Suspended);

        await ExecAsync($"DROP TABLE [dbo].[{table}];").ConfigureAwait(false);
    }

    [Fact]
    public async Task ResumeAnInstanceInAnotherProcess_WhenItsSignalArrives()
    {
        var instanceId = "wf-" + Guid.NewGuid().ToString("N");

        // Process A starts the instance; it parks on the signal and its episode ends.
        await using (var a = BuildHost())
        {
            var executor = a.GetRequiredService<IWorkflowExecutor>();
            await executor.StartAsync("approval", instanceId, "order-1", CancellationToken.None);
            (await executor.GetStatusAsync(instanceId, CancellationToken.None)).ShouldBe(WorkflowStatus.Running);
            (await a.GetRequiredService<IWorkflowResumer>().ResumeDueAsync(10, CancellationToken.None)).ShouldBe(0);
        }

        // Process B, a fresh container over the same database, delivers the signal and resumes it.
        await using var b = BuildHost();
        var executorB = b.GetRequiredService<IWorkflowExecutor>();
        await executorB.SignalAsync(instanceId, "approved", "sig-1", "yes", CancellationToken.None);

        var resumer = b.GetRequiredService<IWorkflowResumer>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (await executorB.GetStatusAsync(instanceId, CancellationToken.None) != WorkflowStatus.Completed
               && DateTime.UtcNow < deadline)
        {
            _ = await resumer.ResumeDueAsync(10, CancellationToken.None);
        }

        var state = await executorB.GetStateAsync(instanceId, CancellationToken.None);
        state!.Status.ShouldBe(WorkflowStatus.Completed);
        state.ResultJson.ShouldBe("\"order-1:yes\"");

        // Visibility through the real registration, with the outcome the driver recorded at the terminal release.
        var summary = await b.GetRequiredService<IWorkflowStoreAdmin>().GetSummaryAsync(instanceId, CancellationToken.None);
        summary!.Status.ShouldBe(WorkflowStatus.Completed);
        summary.CompletedAt.ShouldNotBeNull();
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Test host.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Test host.")]
    private ServiceProvider BuildHost()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IEventStore>(
            new SqlServerEventStore(_fixture.ConnectionString, NullLogger<SqlServerEventStore>.Instance, SingleTenantTestContext.Instance));
        services.AddSingleton<IEventSerializer>(new JsonEventSerializer());
        services.AddWorkflows();
        services.AddSqlServerWorkflowInstanceIndex(o => o.ConnectionString = _fixture.ConnectionString);
        services.AddWorkflow<string, string>("approval", async (context, input, ct) =>
            input + ":" + await context.WaitForSignalAsync<string>("approved", ct));
        return services.BuildServiceProvider();
    }
}
