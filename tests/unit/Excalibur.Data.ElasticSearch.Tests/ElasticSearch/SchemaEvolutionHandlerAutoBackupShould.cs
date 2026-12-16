// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.ElasticSearch;
using Excalibur.Data.ElasticSearch.IndexManagement;
using Excalibur.Data.ElasticSearch.Internal;
using Excalibur.Data.ElasticSearch.Projections;

using Microsoft.Extensions.Options;

namespace Excalibur.Data.Tests.ElasticSearch.Projections;

/// <summary>
/// Pins <see cref="SchemaEvolutionOptions.AutoBackup"/> to the observable a consumer can act on —
/// that a copy of the source index is written before the migration touches anything — rather than
/// to the fact that the option was read.
/// </summary>
/// <remarks>
/// <para>
/// These arms also cover the step types the handler does not implement. Before this suite,
/// <c>ExecuteStepAsync</c> answered <c>Backup</c>, <c>Transform</c>, <c>Validate</c> and
/// <c>DeleteIndex</c> with a bare <c>return true</c>, so a plan carrying any of them reported
/// <c>Success = true</c> for work that never ran — the one failure a caller cannot detect.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Data)]
public sealed class SchemaEvolutionHandlerAutoBackupShould
{
	private const string SourceIndex = "orders-v1";
	private const string TargetIndex = "orders-v2";
	private const string ProjectionType = "OrderProjection";

	[Fact]
	public async Task CopyTheSourceIndexBeforeMigratingWhenAutoBackupIsOn()
	{
		var (ops, history, migrationHistory, inspection, aliasManager, logger) = CreateSeamFakes();
		var options = CreateOptions(autoBackup: true);
		StubHistorySeams(history, migrationHistory);
		StubCreateIndex(ops);
		A.CallTo(() => inspection.CountDocumentsAsync(A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult<long?>(100));
		A.CallTo(() => ops.MigrateAsync(A<string>._, A<string>._, A<object?>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new MigrationStepOutcome(Success: true, ErrorDetails: null)));

		using var handler = new SchemaEvolutionHandler(
			ops, history, migrationHistory, inspection, aliasManager, options, logger);

		var plan = await handler.PlanMigrationAsync(Request(), CancellationToken.None);
		var result = await handler.ExecuteMigrationAsync(plan, CancellationToken.None);

		// The backup index name is derived from the plan id, so the assertion names the exact index
		// the copy must land in — not merely "some seam was called".
		var backupIndex = $"{SourceIndex}-backup-{plan.PlanId}";
		A.CallTo(() => ops.MigrateAsync(SourceIndex, backupIndex, null, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		result.Success.ShouldBeTrue();

		// And the backup runs FIRST: a copy taken after the migration is not a backup.
		plan.Steps[0].OperationType.ShouldBe(StepOperationType.Backup);
		plan.Steps[0].IsCritical.ShouldBeTrue();
	}

	[Fact]
	public async Task NotCopyTheSourceIndexWhenAutoBackupIsOff()
	{
		var (ops, history, migrationHistory, inspection, aliasManager, logger) = CreateSeamFakes();
		var options = CreateOptions(autoBackup: false);
		StubHistorySeams(history, migrationHistory);
		A.CallTo(() => inspection.CountDocumentsAsync(A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult<long?>(100));
		A.CallTo(() => ops.MigrateAsync(A<string>._, A<string>._, A<object?>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new MigrationStepOutcome(Success: true, ErrorDetails: null)));

		using var handler = new SchemaEvolutionHandler(
			ops, history, migrationHistory, inspection, aliasManager, options, logger);

		var plan = await handler.PlanMigrationAsync(Request(), CancellationToken.None);
		_ = await handler.ExecuteMigrationAsync(plan, CancellationToken.None);

		// A consumer who declined the backup must not pay for it. This is the guard's other side:
		// without it, a fix that always backs up passes the arm above.
		plan.Steps.ShouldNotContain(step => step.OperationType == StepOperationType.Backup);
		A.CallTo(() => ops.MigrateAsync(
				A<string>._,
				A<string>.That.Contains("-backup-"),
				A<object?>._,
				A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task StopTheMigrationWhenTheBackupFails()
	{
		var (ops, history, migrationHistory, inspection, aliasManager, logger) = CreateSeamFakes();
		var options = CreateOptions(autoBackup: true);
		StubHistorySeams(history, migrationHistory);
		A.CallTo(() => inspection.CountDocumentsAsync(A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult<long?>(100));

		// Everything succeeds except the backup itself.
		A.CallTo(() => ops.MigrateAsync(A<string>._, A<string>._, A<object?>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new MigrationStepOutcome(Success: true, ErrorDetails: null)));
		A.CallTo(() => ops.MigrateAsync(
				A<string>._,
				A<string>.That.Contains("-backup-"),
				A<object?>._,
				A<CancellationToken>._))
			.Returns(Task.FromResult(new MigrationStepOutcome(Success: false, ErrorDetails: "disk full")));

		using var handler = new SchemaEvolutionHandler(
			ops, history, migrationHistory, inspection, aliasManager, options, logger);

		var plan = await handler.PlanMigrationAsync(Request(), CancellationToken.None);
		var result = await handler.ExecuteMigrationAsync(plan, CancellationToken.None);

		// A migration that proceeds on a backup that was not taken is the defect this guards.
		result.Success.ShouldBeFalse();
		result.CompletedSteps.Count.ShouldBe(1);
		result.CompletedSteps[0].Name.ShouldBe("Backup");
		A.CallTo(() => ops.MigrateAsync(SourceIndex, TargetIndex, A<object?>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	/// <summary>
	/// Values 3, 4 and 6 are not declared members: they named document transformation, integrity
	/// validation and index deletion, none of which was built. A plan carrying one of them was cast in
	/// from outside the enum, and the step fails by name rather than reporting success for work that did
	/// not happen.
	/// </summary>
	[Theory]
	[InlineData(3)]
	[InlineData(4)]
	[InlineData(6)]
	public async Task FailByNameForAStepTypeItDoesNotPerform(int undeclaredOperationType)
	{
		var operationType = (StepOperationType)undeclaredOperationType;
		Enum.IsDefined(operationType).ShouldBeFalse("the arm's premise is that this value is not a member");

		var (ops, history, migrationHistory, inspection, aliasManager, logger) = CreateSeamFakes();
		var options = CreateOptions(autoBackup: false);
		StubHistorySeams(history, migrationHistory);

		using var handler = new SchemaEvolutionHandler(
			ops, history, migrationHistory, inspection, aliasManager, options, logger);

		var plan = new SchemaMigrationPlan
		{
			PlanId = "p1",
			ProjectionType = ProjectionType,
			Strategy = MigrationStrategy.Reindex,
			Steps =
			[
				new MigrationStep
				{
					StepNumber = 1,
					Name = operationType.ToString(),
					Description = "a step nothing performs",
					OperationType = operationType,
					IsCritical = true,
				},
			],
		};

		var result = await handler.ExecuteMigrationAsync(plan, CancellationToken.None);

		result.Success.ShouldBeFalse();
		result.Errors.ShouldNotBeNull();
		result.Errors!.ShouldContain(error => error.Contains(operationType.ToString(), StringComparison.Ordinal));
	}

	private static SchemaMigrationRequest Request() => new()
	{
		ProjectionType = ProjectionType,
		SourceIndex = SourceIndex,
		TargetIndex = TargetIndex,
		Strategy = MigrationStrategy.Reindex,
		NewSchema = new { mapping = "placeholder" },
	};

	private static IOptions<ElasticSearchProjectionManagementOptions> CreateOptions(bool autoBackup) =>
		Options.Create(new ElasticSearchProjectionManagementOptions
		{
			IndexPrefix = "test",
			SchemaEvolution = new SchemaEvolutionOptions { AutoBackup = autoBackup },
		});

	private static void StubCreateIndex(ISchemaEvolutionOperations ops) =>
		A.CallTo(() => ops.EnsureMigrationIndexAsync(A<string>._, A<object?>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new MigrationStepOutcome(Success: true, ErrorDetails: null)));

	private static void StubHistorySeams(ISchemaHistoryStore history, IMigrationHistoryStore migrationHistory)
	{
		A.CallTo(() => history.EnsureHistoryIndexAsync(A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult(true));
		A.CallTo(() => migrationHistory.EnsureHistoryIndexAsync(A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult(true));
		A.CallTo(() => migrationHistory.WriteMigrationResultAsync(
				A<string>._, A<string>._, A<MigrationHistoryRecord>._, A<CancellationToken>._))
			.Returns(Task.FromResult(true));
	}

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
