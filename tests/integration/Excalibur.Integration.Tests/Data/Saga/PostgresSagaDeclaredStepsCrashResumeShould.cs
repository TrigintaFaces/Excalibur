// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Integration.Tests.Data.Saga;

/// <summary>
/// Runs <see cref="SagaDeclaredStepsCrashResumeArms"/> against the real PostgreSQL saga store.
/// </summary>
[Collection("PostgresSagaStore")]
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "Postgres")]
public sealed class PostgresSagaDeclaredStepsCrashResumeShould(PostgresSagaStoreContainerFixture fixture)
	: SagaDeclaredStepsCrashResumeArms, IAsyncLifetime
{
	/// <inheritdoc/>
	public async ValueTask InitializeAsync() => await fixture.EnsureInitializedAsync().ConfigureAwait(false);

	/// <inheritdoc/>
	public ValueTask DisposeAsync() => ValueTask.CompletedTask;

	[Fact]
	public Task ResumeOnlyTheUndoStillOwed_OnASecondHost() => ResumeOnlyTheUndoStillOwed_OnASecondHost_Core();

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public Task CompensateAStepThatRanAndWasNeverRecorded_AfterARestart(bool stoppedBeforeItsEffect) =>
		CompensateAStepThatRanAndWasNeverRecorded_AfterARestart_Core(stoppedBeforeItsEffect);

	[Fact]
	public Task SaveOncePerStepAndOnceAtTheEnd_AndRunNoCompensation() =>
		SaveOncePerStepAndOnceAtTheEnd_AndRunNoCompensation_Core();

	[Fact]
	public Task UndoInReverseOrder_OnASecondHost_FromTheOrderTheStoreHolds() =>
		UndoInReverseOrder_OnASecondHost_FromTheOrderTheStoreHolds_Core();

	[Fact]
	public Task StoreEveryCompletedStep_AndOweNoRun_WhenAllStepsSucceed() =>
		StoreEveryCompletedStep_AndOweNoRun_WhenAllStepsSucceed_Core();

	[Fact]
	public Task RefuseTheSecondHostsSave_WhenTwoHostsResumeOneSaga() =>
		RefuseTheSecondHostsSave_WhenTwoHostsResumeOneSaga_Core();

	/// <inheritdoc/>
	protected override void ConfigureProvider(IServiceCollection services) =>
		services.AddPostgresSagaStore(options =>
		{
			options.ConnectionString = fixture.ConnectionString;
			options.Schema = fixture.Schema;
			options.TableName = fixture.TableName;
			options.CommandTimeoutSeconds = 30;
		});
}
