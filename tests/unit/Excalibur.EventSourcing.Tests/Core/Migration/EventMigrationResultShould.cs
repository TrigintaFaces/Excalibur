// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Migration;

namespace Excalibur.EventSourcing.Tests.Core.Migration;

[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class EventMigrationResultShould
{
	[Fact]
	public void SumItsPlans()
	{
		var plan = new MigrationPlan("Order", "a", "b");
		var sut = new EventMigrationResult(
			[
				new MigrationPlanResult(plan, MigrationPlanOutcome.Completed, 5, 2, 1, 7, 6, null),
				new MigrationPlanResult(plan, MigrationPlanOutcome.Unknown, 10, 20, 30, 59, 29, "lost"),
			],
			IsDryRun: false);

		sut.EventsAppended.ShouldBe(15);
		sut.EventsAlreadyInTarget.ShouldBe(22);
		sut.EventsSkipped.ShouldBe(31);
	}

	[Fact]
	public void DefaultAnOutcomeToNotRunRatherThanToSuccess() =>
		default(MigrationPlanOutcome).ShouldBe(MigrationPlanOutcome.NotRun);
}
