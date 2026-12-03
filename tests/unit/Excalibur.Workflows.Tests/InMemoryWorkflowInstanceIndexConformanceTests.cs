// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Testing.Conformance;

namespace Excalibur.Workflows.Tests;

/// <summary>The in-process index against the same conformance scenarios a durable provider must pass.</summary>
[Trait("Category", "Unit")]
[Trait("Component", "Workflows")]
public sealed class InMemoryWorkflowInstanceIndexConformanceTests : WorkflowInstanceIndexConformanceTestKit
{
    /// <inheritdoc/>
    protected override Task<IWorkflowInstanceIndex> CreateIndexAsync()
    {
        // Resolved through the real registration, so the default the driver runs on is what is tested.
        var services = new ServiceCollection();
        services.AddWorkflows();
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
}
