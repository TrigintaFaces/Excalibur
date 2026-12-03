// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

using Tests.Shared.Helpers;

namespace Excalibur.Dispatch.Tests.Tenancy;

/// <summary>
/// Locks that when a host is refused because a resolving tenant context sits beside a tenant-scoped store in
/// single-tenant mode, the refusal names the registration that installed the context.
/// </summary>
/// <remarks>
/// The refusal used to tell every such host to remove its custom context. A host whose context was installed
/// for it, by a registration method of a package it had added, had no custom context to remove and no way
/// to learn which call had done it.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class TenantContextRefusalNamesItsRegistrationShould
{
	/// <summary>SAFETY: a context installed on the host's behalf is traced to the method that installed it.</summary>
	[Fact]
	public async Task Name_the_registration_method_that_called_AddTenantContext_for_the_host()
	{
		using var host = StartupComposition.Build(services =>
		{
			_ = services.AddDefaultTenantContext();
			AddSomePackage(services);
		});

		var error = await Should.ThrowAsync<OptionsValidationException>(
			() => host.StartAsync(TestContext.Current.CancellationToken));

		error.Message.ShouldContain("was installed by AddTenantContext, called from AddSomePackage");
		error.Message.ShouldContain("AddMultiTenancy");
		error.Message.ShouldNotContain("custom");
	}

	/// <summary>SAFETY: the order of the two registrations does not change what is named.</summary>
	[Fact]
	public async Task Name_it_whichever_registration_came_first()
	{
		using var host = StartupComposition.Build(services =>
		{
			AddSomePackage(services);
			_ = services.AddDefaultTenantContext();
		});

		var error = await Should.ThrowAsync<OptionsValidationException>(
			() => host.StartAsync(TestContext.Current.CancellationToken));

		error.Message.ShouldContain("was installed by AddTenantContext, called from AddSomePackage");
	}

	/// <summary>SAFETY: a mode contributed by a package's own registration method is traced to that method.</summary>
	[Fact]
	public async Task Name_the_registration_method_that_contributed_a_mode()
	{
		using var host = StartupComposition.Build(services =>
		{
			_ = services.AddDefaultTenantContext();
			AddSomeTenancy(services);
		});

		var error = await Should.ThrowAsync<OptionsValidationException>(
			() => host.StartAsync(TestContext.Current.CancellationToken));

		error.Message.ShouldContain("was installed by AddSomeTenancy");
	}

	/// <summary>SAFETY: a context the host registered itself is still called that, and is not blamed on a mode.</summary>
	[Fact]
	public async Task Say_so_when_the_host_registered_the_context_itself()
	{
		using var host = StartupComposition.Build(services =>
		{
			_ = services.AddSingleton<ITenantContext, OwnTenantContext>();
			_ = services.AddDefaultTenantContext();
		});

		var error = await Should.ThrowAsync<OptionsValidationException>(
			() => host.StartAsync(TestContext.Current.CancellationToken));

		error.Message.ShouldContain("A custom ITenantContext ('OwnTenantContext') is registered directly");
		error.Message.ShouldNotContain("was installed by");
	}

	/// <summary>LIVENESS: a host that registers nothing about tenancy beside a store starts.</summary>
	[Fact]
	public async Task Start_a_host_that_registers_nothing_about_tenancy()
	{
		using var host = StartupComposition.Build(services => services.AddDefaultTenantContext());

		await host.StartAsync(TestContext.Current.CancellationToken);

		host.Services.GetRequiredService<ITenantContext>().TenantId.ShouldBe(TenantDefaults.DefaultTenantId);
	}

	/// <summary>LIVENESS: a host that requires a tenant keeps the context it configured.</summary>
	[Fact]
	public async Task Start_a_host_that_requires_a_tenant_with_its_ambient_context()
	{
		using var host = StartupComposition.Build(services =>
		{
			_ = services.AddDefaultTenantContext();
			_ = services.AddTenantContext(static o => o.RequireTenant = true);
		});

		await host.StartAsync(TestContext.Current.CancellationToken);

		using (TenantContextHolder.BeginScope("acme"))
		{
			host.Services.GetRequiredService<ITenantContext>().TenantId.ShouldBe("acme");
		}
	}

	// Stands for a package's registration method that registers the ambient context for its host.
	private static void AddSomePackage(IServiceCollection services) => _ = services.AddTenantContext();

	// Stands for a package's registration method that contributes a mode of its own.
	private static void AddSomeTenancy(IServiceCollection services) => _ = services.AddTenantContextMode<OwnMode>();

	private sealed class OwnTenantContext : ITenantContext
	{
		public string? TenantId => "own";

		public bool HasTenant => true;
	}

	private sealed class OwnMode : ITenantContextMode
	{
		public int Precedence => 5;

		public ITenantContext Create(IServiceProvider services) => new OwnTenantContext();
	}
}
