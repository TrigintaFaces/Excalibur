// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Migration;

namespace Excalibur.EventSourcing.Tests.Core.Migration;

[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class MigrationRunnerOptionsShould
{
	[Fact]
	public void HaveCorrectDefaults()
	{
		var sut = new MigrationRunnerOptions();

		sut.Plans.ShouldBeEmpty();
		sut.DryRun.ShouldBeFalse();
		sut.ContinueOnError.ShouldBeFalse();
		sut.ParallelStreams.ShouldBe(1);
		sut.BatchSize.ShouldBe(500);
		sut.MaxEvents.ShouldBe(0);
		new MigrationRunnerOptionsValidator().Validate(null, sut).Succeeded.ShouldBeTrue();
	}

	[Theory]
	[InlineData(0, 500, 0, nameof(MigrationRunnerOptions.ParallelStreams))]
	[InlineData(1, 0, 0, nameof(MigrationRunnerOptions.BatchSize))]
	[InlineData(1, 500, -1, nameof(MigrationRunnerOptions.MaxEvents))]
	public void FailValidationAndNameTheSetting(int parallelStreams, int batchSize, int maxEvents, string setting)
	{
		var sut = new MigrationRunnerOptions
		{
			ParallelStreams = parallelStreams,
			BatchSize = batchSize,
			MaxEvents = maxEvents,
		};

		var result = new MigrationRunnerOptionsValidator().Validate(null, sut);

		result.Failed.ShouldBeTrue();
		result.FailureMessage.ShouldContain(setting);
	}
}
