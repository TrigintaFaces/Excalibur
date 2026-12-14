// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Cdc.BackfillVerification;

using Shouldly;

using Tests.Shared;
using Tests.Shared.Categories;
using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Integration.Tests.DispatchCore.Providers.SqlServer;

[IntegrationTest]
[Collection(ContainerCollections.SqlServerCdc)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.CDC)]
[Trait("Pattern", "CutoverRecovery")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerCdcBackfillCutoverShould(SqlServerCdcContainerFixture fixture) : IntegrationTestBase
{
    [Fact]
    public async Task PreserveTheSharedBoundaryAcrossRacesAndDurableRestart()
    {
        fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "Actual SQL Server CDC is required.");
        var checks = await SqlServerCdcBackfillCutoverExercise.RunAsync(
            fixture.ConnectionString, SqlServerCdcBackfillCutoverExercise.FindSchemaDirectory(), TestCancellationToken);
        checks.ShouldBe(127, "the provider scenario must complete every correctness and cost-comparison check");
    }

    [Fact]
    public async Task PreserveSqlBackfillIdentityAndTombstonesAcrossConcurrentWriters()
    {
        fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "Actual SQL Server is required.");
        var checks = await SqlServerBackfillStoreExercise.RunAsync(fixture.ConnectionString, TestCancellationToken);
        checks.ShouldBe(SqlServerBackfillStoreExercise.ExpectedChecks, "every named helper contract check must finish");
    }
}
