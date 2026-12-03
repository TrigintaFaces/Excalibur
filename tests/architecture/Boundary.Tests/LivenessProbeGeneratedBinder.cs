// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Boundary.Tests;

// The namespace is the point of this file: it is the one the configuration binding source generator emits its
// binder into, and the option liveness census must not credit a read made from it.
namespace Microsoft.Extensions.Configuration.Binder.SourceGeneration;

/// <summary>
/// Detector probe, not a framework type and not generated code. Stands in for a generated configuration
/// binder: the only reader of <see cref="LivenessProbeOptions.ReadOnlyByTheGeneratedConfigurationBinder"/>.
/// </summary>
public static class LivenessProbeGeneratedBinder
{
	/// <summary>Reads the planted option, as a generated binder reads every property it binds.</summary>
	/// <param name="options">The probe options.</param>
	/// <returns>The planted option's value.</returns>
	public static bool Read(LivenessProbeOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);
		return options.ReadOnlyByTheGeneratedConfigurationBinder;
	}
}
