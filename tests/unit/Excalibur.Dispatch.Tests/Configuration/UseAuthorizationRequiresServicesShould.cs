// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Middleware.Auth;

namespace Excalibur.Dispatch.Tests.Configuration;

/// <summary>
/// The framework ships no implementation of the core authorization or authentication service, so
/// <c>UseAuthorization()</c> / <c>UseAuthentication()</c> without one must refuse at startup rather than
/// fail on the first message.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class UseAuthorizationRequiresServicesShould
{
	[Fact]
	public void RefuseStartup_WhenUseAuthorizationHasNoAuthorizationService()
	{
		using var provider = Build(static b => b.UseAuthorization(), registerAuthorizationService: false);

		var ex = Should.Throw<InvalidOperationException>(() => RunValidators(provider));
		ex.Message.ShouldContain(nameof(IAuthorizationService));
		ex.Message.ShouldContain("Excalibur.A3");
		ex.Message.ShouldContain("Excalibur.Dispatch.Hosting.AspNetCore");
	}

	[Fact]
	public void RefuseStartup_WhenUseAuthenticationHasNoAuthenticationService()
	{
		using var provider = Build(static b => b.UseAuthentication(), registerAuthorizationService: false);

		var ex = Should.Throw<InvalidOperationException>(() => RunValidators(provider));
		ex.Message.ShouldContain(nameof(IAuthenticationService));
	}

	[Fact]
	public void Start_WhenUseAuthorizationHasAnAuthorizationService()
	{
		using var provider = Build(static b => b.UseAuthorization(), registerAuthorizationService: true);

		Should.NotThrow(() => RunValidators(provider));
	}

	[Fact]
	public void Start_WhenAuthorizationIsNotUsed()
	{
		using var provider = Build(static _ => { }, registerAuthorizationService: false);

		Should.NotThrow(() => RunValidators(provider));
	}

	private static ServiceProvider Build(Action<IDispatchBuilder> configure, bool registerAuthorizationService)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(configure);
		if (registerAuthorizationService)
		{
			_ = services.AddSingleton(A.Fake<IAuthorizationService>());
		}

		return services.BuildServiceProvider();
	}

	private static void RunValidators(IServiceProvider provider)
	{
		foreach (var validator in provider.GetServices<IStartupPrerequisiteValidator>())
		{
			validator.Validate();
		}
	}
}
