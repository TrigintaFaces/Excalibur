// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.ElasticSearch;
using Excalibur.Data.ElasticSearch.IndexManagement;
using Excalibur.Data.ElasticSearch.Internal;
using Excalibur.Data.ElasticSearch.Projections;

using Microsoft.Extensions.Options;

namespace Excalibur.Data.Tests.ElasticSearch.Projections;

/// <summary>
/// Pins <see cref="SchemaEvolutionOptions.Enabled"/>, which was read by nothing, so schema-evolution
/// tracking could not be turned off.
/// </summary>
/// <remarks>
/// <para>
/// The split the arms below pin: tracking off means the two tracking indices are never created and a
/// completed migration's result is not recorded, because the migration is the work and the record of it
/// is the tracking that was declined. It does <b>not</b> mean a read of the history quietly answers
/// empty — an empty history cannot be told apart from "nothing was ever registered", so the operations
/// whose only purpose is the tracking indices refuse by name instead.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Data)]
public sealed class SchemaEvolutionHandlerTrackingEnabledShould
{
	private const string SourceIndex = "orders-v1";
	private const string TargetIndex = "orders-v2";
	private const string ProjectionType = "OrderProjection";

	[Fact]
	public async Task CreateNoTrackingIndexAndRecordNoResultWhenTrackingIsOff()
	{
		var (ops, history, migrationHistory, inspection, aliasManager, logger) = CreateSeamFakes();
		using var handler = Handler(enabled: false, ops, history, migrationHistory, inspection, aliasManager, logger);

		var plan = await handler.PlanMigrationAsync(Request(), CancellationToken.None);
		var result = await handler.ExecuteMigrationAsync(plan, CancellationToken.None);

		// The migration still ran and reported honestly.
		result.ShouldNotBeNull();

		// Nothing touched either tracking index: no creation, no write.
		A.CallTo(() => history.EnsureHistoryIndexAsync(A<string>._, A<CancellationToken>._))
			.MustNotHaveHappened();
		A.CallTo(() => migrationHistory.EnsureHistoryIndexAsync(A<string>._, A<CancellationToken>._))
			.MustNotHaveHappened();
		A.CallTo(() => migrationHistory.WriteMigrationResultAsync(
				A<string>._, A<string>._, A<MigrationHistoryRecord>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task CreateTheTrackingIndicesAndRecordTheResultWhenTrackingIsOn()
	{
		var (ops, history, migrationHistory, inspection, aliasManager, logger) = CreateSeamFakes();
		A.CallTo(() => history.EnsureHistoryIndexAsync(A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult(true));
		A.CallTo(() => migrationHistory.EnsureHistoryIndexAsync(A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult(true));
		A.CallTo(() => migrationHistory.WriteMigrationResultAsync(
				A<string>._, A<string>._, A<MigrationHistoryRecord>._, A<CancellationToken>._))
			.Returns(Task.FromResult(true));

		using var handler = Handler(enabled: true, ops, history, migrationHistory, inspection, aliasManager, logger);

		var plan = await handler.PlanMigrationAsync(Request(), CancellationToken.None);
		_ = await handler.ExecuteMigrationAsync(plan, CancellationToken.None);

		// The guard's other side: without this arm, never tracking at all would pass the arm above.
		A.CallTo(() => migrationHistory.WriteMigrationResultAsync(
				A<string>._, A<string>._, A<MigrationHistoryRecord>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task RefuseToRegisterASchemaVersionWhenTrackingIsOff()
	{
		var (ops, history, migrationHistory, inspection, aliasManager, logger) = CreateSeamFakes();
		using var handler = Handler(enabled: false, ops, history, migrationHistory, inspection, aliasManager, logger);

		var error = await Should.ThrowAsync<InvalidOperationException>(
			() => handler.RegisterSchemaVersionAsync(
				new SchemaVersionRegistration
				{
					ProjectionType = ProjectionType,
					Version = "2.0.0",
					Schema = new { mapping = "placeholder" },
				},
				CancellationToken.None));

		error.Message.ShouldContain("Enabled");
		A.CallTo(() => history.WriteSchemaVersionAsync(
				A<string>._, A<string>._, A<SchemaHistoryRecord>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task RefuseToReadSchemaHistoryWhenTrackingIsOff()
	{
		var (ops, history, migrationHistory, inspection, aliasManager, logger) = CreateSeamFakes();
		using var handler = Handler(enabled: false, ops, history, migrationHistory, inspection, aliasManager, logger);

		var error = await Should.ThrowAsync<InvalidOperationException>(
			() => handler.GetSchemaHistoryAsync(ProjectionType, CancellationToken.None));

		error.Message.ShouldContain("Enabled");

		// The point of the refusal: an empty answer would have read as a measurement.
		A.CallTo(() => history.QueryHistoryAsync(A<string>._, A<string>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task StillCompareSchemasWhenTrackingIsOff()
	{
		var (ops, history, migrationHistory, inspection, aliasManager, logger) = CreateSeamFakes();
		A.CallTo(() => ops.GetSchemaVersionAsync(A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new SchemaVersion("1.0.0", """{"id":"keyword"}""")));

		using var handler = Handler(enabled: false, ops, history, migrationHistory, inspection, aliasManager, logger);

		// Tracking is not the feature; comparing and migrating must not be collateral damage.
		var comparison = await handler.CompareSchemaAsync(SourceIndex, TargetIndex, CancellationToken.None);

		comparison.AreIdentical.ShouldBeTrue();
	}

	private static SchemaEvolutionHandler Handler(
		bool enabled,
		ISchemaEvolutionOperations ops,
		ISchemaHistoryStore history,
		IMigrationHistoryStore migrationHistory,
		IIndexInspection inspection,
		IIndexAliasManager aliasManager,
		ILogger<SchemaEvolutionHandler> logger)
	{
		var options = Options.Create(new ElasticSearchProjectionManagementOptions
		{
			IndexPrefix = "test",

			// AutoBackup off so these arms are about tracking alone.
			SchemaEvolution = new SchemaEvolutionOptions { Enabled = enabled, AutoBackup = false },
		});

		A.CallTo(() => ops.EnsureMigrationIndexAsync(A<string>._, A<object?>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new MigrationStepOutcome(Success: true, ErrorDetails: null)));
		A.CallTo(() => ops.MigrateAsync(A<string>._, A<string>._, A<object?>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new MigrationStepOutcome(Success: true, ErrorDetails: null)));
		A.CallTo(() => inspection.CountDocumentsAsync(A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult<long?>(10));

		return new SchemaEvolutionHandler(
			ops, history, migrationHistory, inspection, aliasManager, options, logger);
	}

	private static SchemaMigrationRequest Request() => new()
	{
		ProjectionType = ProjectionType,
		SourceIndex = SourceIndex,
		TargetIndex = TargetIndex,
		Strategy = MigrationStrategy.Reindex,
		NewSchema = new { mapping = "placeholder" },
	};

	private static (
		ISchemaEvolutionOperations ops,
		ISchemaHistoryStore history,
		IMigrationHistoryStore migrationHistory,
		IIndexInspection inspection,
		IIndexAliasManager aliasManager,
		ILogger<SchemaEvolutionHandler> logger) CreateSeamFakes() => (
			A.Fake<ISchemaEvolutionOperations>(),
			A.Fake<ISchemaHistoryStore>(),
			A.Fake<IMigrationHistoryStore>(),
			A.Fake<IIndexInspection>(),
			A.Fake<IIndexAliasManager>(),
			A.Fake<ILogger<SchemaEvolutionHandler>>());
}
