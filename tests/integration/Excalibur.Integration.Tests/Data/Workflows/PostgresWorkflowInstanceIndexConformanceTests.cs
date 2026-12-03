// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Postgres;
using Excalibur.Integration.Tests.Data.EventStore;

using Excalibur.Testing.Conformance;
using Excalibur.Workflows;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Npgsql;

using Shouldly;

using Tests.Shared.Helpers;

namespace Excalibur.Integration.Tests.Data.Workflows;

/// <summary>
/// The PostgreSQL workflow instance index against real PostgreSQL: the shipped schema script, the real
/// registration, and the server's own clock deciding every claim and lease. Never skipped.
/// </summary>
[Collection(PostgresEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Workflows")]
public sealed class PostgresWorkflowInstanceIndexConformanceTests
    : WorkflowInstanceIndexConformanceTestKit, IClassFixture<PostgresEventStoreContainerFixture>, IAsyncLifetime
{
    private readonly PostgresEventStoreContainerFixture _fixture;

    public PostgresWorkflowInstanceIndexConformanceTests(PostgresEventStoreContainerFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        _fixture.DockerAvailable.ShouldBeTrue("the PostgreSQL instance index runs against real infrastructure and is never skipped");
        await _fixture.EnsureInitializedAsync().ConfigureAwait(false);

        // The schema the package ships, applied the way a consumer applies it.
        await using var connection = _fixture.CreateConnection();
        await connection.OpenAsync().ConfigureAwait(false);
#pragma warning disable CA2100 // The script is the package's own shipped script.
        await using var command = new NpgsqlCommand(
            ShippedSchemaScript.Read("src/Excalibur/Excalibur.Workflows.Postgres/Scripts/001_CreateWorkflowInstanceIndexSchema.sql"),
            connection);
#pragma warning restore CA2100
        _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected override Task<IWorkflowInstanceIndex> CreateIndexAsync()
    {
        var services = new ServiceCollection();
        services.AddWorkflows();
        services.AddPostgresWorkflowInstanceIndex(o => o.ConnectionString = _fixture.ConnectionString);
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
    /// Two pumps claiming concurrently never hold one entry under the same token: each due entry is claimed
    /// exactly once across both batches.
    /// </summary>
    [Fact]
    public async Task ConcurrentPumps_ClaimEachDueEntryOnce()
    {
        var index = await CreateIndexAsync();
        for (var round = 0; round < 10; round++)
        {
            var keys = Enumerable.Range(0, 40).Select(_ => new WorkflowIndexKey("race", Guid.NewGuid().ToString("N"))).ToHashSet();
            foreach (var key in keys)
            {
                var claim = (await index.CreateAndClaimAsync(key, "wf", "starter", TimeSpan.FromMinutes(5), CancellationToken.None))!;
                (await index.ReleaseAsync(claim, new WorkflowIndexRelease(WorkflowIndexStatus.Active, claim.StoreNow), CancellationToken.None)).ShouldBeTrue();
            }

            using var go = new ManualResetEventSlim();
            var pumps = Enumerable.Range(0, 8).Select(p => Task.Run(async () =>
            {
                go.Wait();
                return await index.ClaimDueAsync("pump-" + p, 100, TimeSpan.FromMinutes(5), CancellationToken.None);
            })).ToArray();
            go.Set();
            var batches = await Task.WhenAll(pumps);
            foreach (var other in batches.SelectMany(b => b).Where(c => !keys.Contains(c.Key)))
            {
                _ = await index.ReleaseAsync(other, new WorkflowIndexRelease(WorkflowIndexStatus.Active, other.StoreNow), CancellationToken.None);
            }

            var ours = batches.SelectMany(b => b).Where(c => keys.Contains(c.Key)).ToArray();
            ours.Select(c => c.Key).Distinct().Count().ShouldBe(ours.Length, "an entry was claimed by two pumps");
            ours.Length.ShouldBe(keys.Count, "every due entry is claimed");
        }
    }

    /// <summary>
    /// The consumer-visible property: an instance waiting on a signal in one process is resumed by a
    /// different process, over a PostgreSQL journal and a PostgreSQL index, with nothing held in memory.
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
            await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
            _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        // The earlier script's table, with one unfinished entry in it.
        await ExecAsync($"""
            CREATE TABLE public.{table} (
                tenant_id TEXT COLLATE "C" NOT NULL,
                instance_id TEXT COLLATE "C" NOT NULL,
                workflow_name TEXT NOT NULL,
                status SMALLINT NOT NULL,
                next_wake_at TIMESTAMPTZ NULL,
                owner TEXT COLLATE "C" NULL,
                lease_until TIMESTAMPTZ NULL,
                fencing_token BIGINT NOT NULL,
                wake_seq BIGINT NOT NULL,
                CONSTRAINT pk_{table} PRIMARY KEY (tenant_id, instance_id));
            INSERT INTO public.{table} (tenant_id, instance_id, workflow_name, status, next_wake_at, fencing_token, wake_seq)
            VALUES ('{TenantDefaults.DefaultTenantId}', 'legacy', 'wf', 0, now(), 3, 0);
            """).ConfigureAwait(false);

        var script = ShippedSchemaScript.Read("src/Excalibur/Excalibur.Workflows.Postgres/Scripts/001_CreateWorkflowInstanceIndexSchema.sql")
            .Replace("workflow_instance_index", table, StringComparison.Ordinal);
        await ExecAsync(script).ConfigureAwait(false);
        await ExecAsync(script).ConfigureAwait(false);

        var services = new ServiceCollection();
        services.AddWorkflows();
        services.AddPostgresWorkflowInstanceIndex(o =>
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

        await ExecAsync($"DROP TABLE public.{table};").ConfigureAwait(false);
    }

    [Fact]
    public async Task ResumeAnInstanceInAnotherProcess_WhenItsSignalArrives()
    {
        var instanceId = "wf-" + Guid.NewGuid().ToString("N");

        await using (var a = BuildHost())
        {
            var executor = a.GetRequiredService<IWorkflowExecutor>();
            await executor.StartAsync("approval", instanceId, "order-1", CancellationToken.None);
            (await executor.GetStatusAsync(instanceId, CancellationToken.None)).ShouldBe(WorkflowStatus.Running);
        }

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
            new PostgresEventStore(_fixture.ConnectionString, NullLogger<PostgresEventStore>.Instance, SingleTenantTestContext.Instance));
        services.AddSingleton<IEventSerializer>(new JsonEventSerializer());
        services.AddWorkflows();
        services.AddPostgresWorkflowInstanceIndex(o => o.ConnectionString = _fixture.ConnectionString);
        services.AddWorkflow<string, string>("approval", async (context, input, ct) =>
            input + ":" + await context.WaitForSignalAsync<string>("approved", ct));
        return services.BuildServiceProvider();
    }
}
