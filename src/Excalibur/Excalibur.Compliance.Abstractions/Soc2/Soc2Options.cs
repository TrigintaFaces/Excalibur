// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.ComponentModel.DataAnnotations;

namespace Excalibur.Compliance;

/// <summary>
/// Configuration for SOC 2 compliance module.
/// </summary>
public sealed class Soc2Options
{
	/// <summary>
	/// Trust Services categories to enable.
	/// Default: Security only (minimum for SOC 2).
	/// </summary>
	public TrustServicesCategory[] EnabledCategories { get; set; } =
		[TrustServicesCategory.Security];

	/// <summary>
	/// Monitoring and alerting configuration.
	/// </summary>
	public Soc2MonitoringOptions Monitoring { get; set; } = new();

	/// <summary>
	/// System description for reports.
	/// </summary>
	public SystemDescription? SystemDescription { get; set; }

	/// <summary>
	/// Default sample size for control testing.
	/// </summary>
	[Range(1, int.MaxValue)]
	public int DefaultTestSampleSize { get; set; } = 25;

	/// <summary>
	/// Minimum period length for Type II reports (days).
	/// </summary>
	[Range(1, int.MaxValue)]
	public int MinimumTypeIIPeriodDays { get; set; } = 90;
}
