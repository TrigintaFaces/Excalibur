// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Options.Performance;
using Excalibur.Dispatch.Options.Threading;

namespace Excalibur.Dispatch.Tests.Configuration;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class PerformanceOptionsShould
{

	// --- MicroBatchOptions ---

	[Fact]
	public void MicroBatchOptions_DefaultValues_AreCorrect()
	{
		// Act
		var options = new MicroBatchOptions();

		// Assert
		options.MaxBatchSize.ShouldBe(100);
		options.MaxBatchDelay.ShouldBe(TimeSpan.FromMilliseconds(100));
	}

	[Fact]
	public void MicroBatchOptions_AllProperties_AreSettable()
	{
		// Act
		var options = new MicroBatchOptions
		{
			MaxBatchSize = 500,
			MaxBatchDelay = TimeSpan.FromMilliseconds(500),
		};

		// Assert
		options.MaxBatchSize.ShouldBe(500);
		options.MaxBatchDelay.ShouldBe(TimeSpan.FromMilliseconds(500));
	}




}
