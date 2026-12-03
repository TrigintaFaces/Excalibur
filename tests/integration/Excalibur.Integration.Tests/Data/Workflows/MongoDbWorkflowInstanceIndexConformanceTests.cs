// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing;
using Excalibur.EventSourcing.MongoDB;
using Excalibur.Integration.Tests.Data.EventStore;

using Excalibur.Testing.Conformance;
using Excalibur.Workflows;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

namespace Excalibur.Integration.Tests.Data.Workflows;

/// <summary>
/// The MongoDB workflow instance index against a real MongoDB server: the real registration, and the
/// server's own clock (<c>$$NOW</c>) deciding every claim and lease. Never skipped.
/// </summary>
[Collection(MongoDbEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Workflows")]
public sealed class MongoDbWorkflowInstanceIndexConformanceTests
    : WorkflowInstanceIndexConformanceTestKit, IClassFixture<MongoDbEventStoreContainerFixture>, IAsyncLifetime
{
    private readonly MongoDbEventStoreContainerFixture _fixture;
    private readonly string _collection = "workflow_instance_index_" + Guid.NewGuid().ToString("N");

    public MongoDbWorkflowInstanceIndexConformanceTests(MongoDbEventStoreContainerFixture fixture) => _fixture = fixture;

    public ValueTask InitializeAsync()
    {
        _fixture.DockerAvailable.ShouldBeTrue("the MongoDB instance index runs against real infrastructure and is never skipped");
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected override Task<IWorkflowInstanceIndex> CreateIndexAsync()
    {
        var services = new ServiceCollection();
        services.AddWorkflows();
        services.AddMongoDbWorkflowInstanceIndex(o =>
        {
            o.ConnectionString = _fixture.ConnectionString;
            o.DatabaseName = _fixture.DatabaseName;
            o.CollectionName = _collection;
        });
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
    /// Concurrent creates of one key insert once; concurrent pumps claim each due entry exactly once.
    /// </summary>
    [Fact]
    public async Task ConcurrentCreatesAndPumps_InsertOnce_AndClaimEachDueEntryOnce()
    {
        var index = await CreateIndexAsync();
        var contested = new WorkflowIndexKey("race", Guid.NewGuid().ToString("N"));
        var creates = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            index.CreateAndClaimAsync(contested, "wf", "starter-" + i, TimeSpan.FromMinutes(5), CancellationToken.None).AsTask()));
        creates.Count(c => c is not null).ShouldBe(1, "exactly one concurrent create may insert");

        var keys = Enumerable.Range(0, 20).Select(_ => new WorkflowIndexKey("race", Guid.NewGuid().ToString("N"))).ToArray();
        foreach (var key in keys)
        {
            var claim = (await index.CreateAndClaimAsync(key, "wf", "starter", TimeSpan.FromMinutes(5), CancellationToken.None))!;
            (await index.ReleaseAsync(claim, new WorkflowIndexRelease(WorkflowIndexStatus.Active, claim.StoreNow), CancellationToken.None)).ShouldBeTrue();
        }

        var batches = await Task.WhenAll(Enumerable.Range(0, 4).Select(p =>
            index.ClaimDueAsync("pump-" + p, 100, TimeSpan.FromMinutes(5), CancellationToken.None).AsTask()));
        var ours = batches.SelectMany(b => b).Where(c => keys.Contains(c.Key)).ToArray();
        ours.Select(c => c.Key).Distinct().Count().ShouldBe(ours.Length, "an entry was claimed by two pumps");
        ours.Length.ShouldBe(keys.Length, "every due entry is claimed");
    }

    /// <summary>
    /// The consumer-visible property: an instance waiting on a signal in one process is resumed by a
    /// different process, over a MongoDB journal and a MongoDB index, with nothing held in memory.
    /// </summary>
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
        services.AddSingleton<IEventStore>(new MongoDbEventStore(
            Options.Create(new MongoDbEventStoreOptions { ConnectionString = _fixture.ConnectionString, DatabaseName = _fixture.DatabaseName }),
            NullLogger<MongoDbEventStore>.Instance,
            SingleTenantTestContext.Instance));
        services.AddSingleton<IEventSerializer>(new JsonEventSerializer());
        services.AddWorkflows();
        services.AddMongoDbWorkflowInstanceIndex(o =>
        {
            o.ConnectionString = _fixture.ConnectionString;
            o.DatabaseName = _fixture.DatabaseName;
            o.CollectionName = _collection;
        });
        services.AddWorkflow<string, string>("approval", async (context, input, ct) =>
            input + ":" + await context.WaitForSignalAsync<string>("approved", ct));
        return services.BuildServiceProvider();
    }
}
