// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Aspire;

/// <summary>
/// Switches for what <c>AddDispatchServiceDefaults</c> registers, bound from the
/// <c>Aspire:Excalibur:Dispatch</c> configuration section.
/// </summary>
/// <remarks>
/// Named and bound as the first-party Aspire client integrations name and bind theirs: every switch is
/// on by default, configuration is applied first, and the delegate passed in code is applied last.
/// </remarks>
public sealed class DispatchAspireSettings
{
	/// <summary>Gets or sets a value indicating whether the transport health check is left unregistered.</summary>
	/// <value><see langword="false"/> by default.</value>
	public bool DisableHealthChecks { get; set; }

	/// <summary>Gets or sets a value indicating whether Excalibur activity sources are left out of OpenTelemetry tracing.</summary>
	/// <value><see langword="false"/> by default.</value>
	public bool DisableTracing { get; set; }

	/// <summary>Gets or sets a value indicating whether Excalibur meters are left out of OpenTelemetry metrics.</summary>
	/// <value><see langword="false"/> by default.</value>
	public bool DisableMetrics { get; set; }
}
