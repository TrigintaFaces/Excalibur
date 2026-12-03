// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.A3.AspNetCore.Tests;

/// <summary>
/// Locks what a host is told when the HTTP tenant context sits beside a tenant-scoped store in
/// single-tenant mode, and that a host which requires a tenant is not told anything.
/// </summary>
/// <remarks>
/// <c>AddHttpGrantAuthorization()</c> resolves the tenant from the request principal, which is a resolving
/// context. Beside a store that scopes rows by tenant, in a host that has not declared itself multi-tenant,
/// that is the combination start-up validation refuses. The refusal has to name this method, because the
/// host registered no tenant context of its own to go looking for.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "A3")]
[Trait("Feature", "Authorization")]
public sealed class HttpTenancyBesideATenantScopedStoreShould
{
	/// <summary>SAFETY: the refusal names the registration method, in either order.</summary>
	/// <param name="storeFirst">Whether the store's registration runs before the HTTP bridge's.</param>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void Name_AddHttpGrantAuthorization_when_the_host_is_refused(bool storeFirst)
	{
		using var provider = Build(storeFirst, requireTenant: false);

		var error = Should.Throw<OptionsValidationException>(() => provider.ValidateStartupGates());

		error.Message.ShouldContain("'HttpContextTenantContext' was installed by AddHttpGrantAuthorization");
		error.Message.ShouldContain("AddMultiTenancy");
	}

	/// <summary>LIVENESS: a host that requires a tenant starts with the HTTP context.</summary>
	[Fact]
	public void Start_when_the_host_requires_a_tenant()
	{
		using var provider = Build(storeFirst: true, requireTenant: true);

		_ = Should.NotThrow(() => provider.GetRequiredService<IOptions<TenantContextOptions>>().Value);
		provider.GetRequiredService<ITenantContext>().GetType().Name.ShouldBe("HttpContextTenantContext");
	}

	private static ServiceProvider Build(bool storeFirst, bool requireTenant)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddRouting();

		if (storeFirst)
		{
			// What every tenant-scoped store registration calls.
			_ = services.AddDefaultTenantContext();
		}

		_ = services.AddHttpGrantAuthorization();

		if (!storeFirst)
		{
			_ = services.AddDefaultTenantContext();
		}

		if (requireTenant)
		{
			_ = services.Configure<TenantContextOptions>(static o => o.RequireTenant = true);
		}

		return services.BuildServiceProvider();
	}
}
