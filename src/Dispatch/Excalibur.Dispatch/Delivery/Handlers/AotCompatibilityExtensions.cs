// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>
/// Extension methods for configuring AOT-compatible handler invocation.
/// </summary>
public static class AotCompatibilityExtensions
{
	/// <summary>
	/// Selects the compatibility facade for the shared compiled invocation authority.
	/// </summary>
	/// <remarks>
	/// Selects <see cref="HandlerInvoker"/> when dynamic code is supported and the legacy
	/// <c>Excalibur.Dispatch.UseReflectionInvoker</c> switch is enabled; otherwise selects
	/// <see cref="HandlerInvokerAot"/>. Both facades use the same compiled registrations and selection rules.
	/// The switch does not enable reflective invocation or runtime expression compilation. An existing
	/// custom <see cref="IHandlerInvoker"/> registration is preserved.
	/// </remarks>
	public static IServiceCollection ConfigureHandlerInvoker(this IServiceCollection services)
	{
		if (DispatchFeatureSwitches.UseReflectionInvoker)
		{
			// Preserve the legacy facade selection without changing invocation semantics.
			services.TryAddSingleton<IHandlerInvoker, HandlerInvoker>();
		}
		else
		{
			// Native AOT compatibility facade over the same compiled registration authority.
			services.TryAddSingleton<IHandlerInvoker, HandlerInvokerAot>();
		}

		return services;
	}

	/// <summary>
	/// Checks if the application is running in AOT mode.
	/// </summary>
	public static bool IsRunningAot()
		=> !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported;
}
