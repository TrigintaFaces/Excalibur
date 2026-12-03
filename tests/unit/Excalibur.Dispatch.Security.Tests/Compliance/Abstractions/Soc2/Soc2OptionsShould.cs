// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Security.Tests.Compliance.Abstractions.Soc2;

/// <summary>
/// Unit tests for <see cref="Soc2Options"/>.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
[Trait("Feature", "Soc2")]
public sealed class Soc2OptionsShould : UnitTestBase
{
	[Fact]
	public void HaveSensibleDefaults()
	{
		// Act
		var options = new Soc2Options();

		// Assert
		_ = options.EnabledCategories.ShouldNotBeNull();
		options.EnabledCategories.ShouldContain(TrustServicesCategory.Security);
		options.EnabledCategories.Length.ShouldBe(1);
		options.Monitoring.EnableContinuousMonitoring.ShouldBeTrue();
		options.Monitoring.MonitoringInterval.ShouldBe(TimeSpan.FromHours(1));
		options.Monitoring.EnableAlerts.ShouldBeTrue();
		options.Monitoring.AlertThreshold.ShouldBe(GapSeverity.Medium);
		options.SystemDescription.ShouldBeNull();
		options.DefaultTestSampleSize.ShouldBe(25);
		options.MinimumTypeIIPeriodDays.ShouldBe(90);
	}

	[Fact]
	public void AllowConfiguringAllCategories()
	{
		// Act
		var options = new Soc2Options
		{
			EnabledCategories =
			[
				TrustServicesCategory.Security,
				TrustServicesCategory.Availability,
				TrustServicesCategory.ProcessingIntegrity,
				TrustServicesCategory.Confidentiality,
				TrustServicesCategory.Privacy
			]
		};

		// Assert
		options.EnabledCategories.Length.ShouldBe(5);
	}

	[Fact]
	public void AllowDisablingContinuousMonitoring()
	{
		// Act
		var options = new Soc2Options
		{
			Monitoring = new Soc2MonitoringOptions { EnableContinuousMonitoring = false }
		};

		// Assert
		options.Monitoring.EnableContinuousMonitoring.ShouldBeFalse();
	}

	[Fact]
	public void AllowCustomMonitoringInterval()
	{
		// Act
		var options = new Soc2Options
		{
			Monitoring = new Soc2MonitoringOptions { MonitoringInterval = TimeSpan.FromMinutes(30) }
		};

		// Assert
		options.Monitoring.MonitoringInterval.ShouldBe(TimeSpan.FromMinutes(30));
	}

	[Theory]
	[InlineData(GapSeverity.Low)]
	[InlineData(GapSeverity.Medium)]
	[InlineData(GapSeverity.High)]
	[InlineData(GapSeverity.Critical)]
	public void AllowAllAlertThresholds(GapSeverity threshold)
	{
		// Act
		var options = new Soc2Options
		{
			Monitoring = new Soc2MonitoringOptions { AlertThreshold = threshold }
		};

		// Assert
		options.Monitoring.AlertThreshold.ShouldBe(threshold);
	}

	[Fact]
	public void AllowConfiguringSampleSize()
	{
		// Act
		var options = new Soc2Options
		{
			DefaultTestSampleSize = 50
		};

		// Assert
		options.DefaultTestSampleSize.ShouldBe(50);
	}

	[Fact]
	public void AllowConfiguringTypeIIPeriod()
	{
		// Act
		var options = new Soc2Options
		{
			MinimumTypeIIPeriodDays = 180 // 6 months
		};

		// Assert
		options.MinimumTypeIIPeriodDays.ShouldBe(180);
	}
}
