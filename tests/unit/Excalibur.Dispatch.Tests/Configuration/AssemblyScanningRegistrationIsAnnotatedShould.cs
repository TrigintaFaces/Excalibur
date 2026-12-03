// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Reflection;

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery;

namespace Excalibur.Dispatch.Tests.Configuration;

/// <summary>
/// The single-assembly scanning overload must tell a trimmed or ahead-of-time consumer that it is unsafe,
/// with a build warning at their call site, rather than suppressing the trimmer's warning inside the framework.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class AssemblyScanningRegistrationIsAnnotatedShould
{
	private static MethodInfo SingleAssemblyOverload() =>
		typeof(DispatchBuilderExtensions).GetMethod(
			nameof(DispatchBuilderExtensions.AddHandlersFromAssembly),
			[typeof(IDispatchBuilder), typeof(Assembly), typeof(ServiceLifetime), typeof(bool)])
		?? throw new InvalidOperationException("single-assembly overload not found");

	[Fact]
	public void CarryRequiresUnreferencedCodeOnTheSingleAssemblyOverload()
	{
		SingleAssemblyOverload().GetCustomAttribute<RequiresUnreferencedCodeAttribute>().ShouldNotBeNull();
	}

	[Fact]
	public void NotSuppressTrimWarningsOnTheSingleAssemblyOverload()
	{
		SingleAssemblyOverload().GetCustomAttributes<UnconditionalSuppressMessageAttribute>().ShouldBeEmpty();
	}

	[Fact]
	public void StillRegisterScannedHandlersFromTheSingleAssemblyOverload()
	{
		// Liveness: the annotation changes what the compiler tells the caller, not what the scan does.
		var services = new ServiceCollection();
		_ = services.AddDispatch(d => d.AddHandlersFromAssembly(typeof(AssemblyScanningRegistrationIsAnnotatedShould).Assembly));

		services.ShouldContain(sd => sd.ServiceType.IsGenericType
			&& sd.ServiceType.GetGenericTypeDefinition() == typeof(IActionHandler<>));
	}
}
