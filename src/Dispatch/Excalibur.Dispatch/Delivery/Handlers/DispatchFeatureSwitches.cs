// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>
/// Compatibility switches for selecting Dispatch service defaults.
/// </summary>
internal static class DispatchFeatureSwitches
{
	/// <summary>
	/// Gets a value indicating whether to select the <see cref="HandlerInvoker"/> compatibility facade.
	/// </summary>
	/// <value>
	/// <see langword="true"/> when dynamic code is supported and the application has not set the
	/// <c>Excalibur.Dispatch.UseReflectionInvoker</c> switch to <see langword="false"/>.
	/// </value>
	/// <remarks>
	/// The switch name and selection behavior remain for compatibility. A false value selects
	/// <see cref="HandlerInvokerAot"/>. Both facades use the same compiled invocation registrations;
	/// neither enables reflective invocation or runtime expression compilation. The switch does not
	/// replace the metadata-preservation requirements of handler activation or configured serializers.
	/// </remarks>
	[FeatureSwitchDefinition("Excalibur.Dispatch.UseReflectionInvoker")]
	internal static bool UseReflectionInvoker =>
		System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported
		&& (!AppContext.TryGetSwitch("Excalibur.Dispatch.UseReflectionInvoker", out var enabled) || enabled);
}
