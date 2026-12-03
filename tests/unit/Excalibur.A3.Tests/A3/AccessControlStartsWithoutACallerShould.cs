// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3;
using Excalibur.A3.Authentication;
using Excalibur.A3.Authorization;
using Excalibur.Domain;

using Microsoft.Extensions.Hosting;

using Tests.Shared.Helpers;

namespace Excalibur.Tests.A3;

/// <summary>
/// Locks that <c>AddExcaliburA3()</c> starts in a host where nothing identifies the caller, and that such a
/// host is told what to register at the point it asks for a decision.
/// </summary>
/// <remarks>
/// <para>
/// The registration used to add two services that required an <see cref="IAuthenticationToken"/> while
/// registering none, so a host that manages grants and never evaluates one — an administration tool, a
/// provisioning worker — could not be built with container validation on. Only the ASP.NET Core package
/// registers a token, and the failure named neither it nor the alternative.
/// </para>
/// <para>
/// Every arm builds a real host with container validation on. The cache and the volatile-store opt-in are
/// supplied because their absence is refused by name, by checks with arms of their own.
/// </para>
/// </remarks>
[Collection("ApplicationContext")]
[Trait("Category", "Unit")]
[Trait("Component", "A3")]
public sealed class AccessControlStartsWithoutACallerShould : IDisposable
{
	public AccessControlStartsWithoutACallerShould() =>
		ApplicationContext.Init(new Dictionary<string, string?> { ["ApplicationName"] = "TestApp" });

	public void Dispose() => ApplicationContext.Reset();

	/// <summary>SAFETY: the host starts with no caller identity registered.</summary>
	[Fact]
	public async Task Start_when_nothing_identifies_the_caller()
	{
		using var host = Build(caller: null);

		await host.StartAsync(TestContext.Current.CancellationToken);
		await host.StopAsync(TestContext.Current.CancellationToken);
	}

	/// <summary>SAFETY: asking such a host for a decision fails, naming what to register.</summary>
	[Fact]
	public async Task Name_what_to_register_when_a_policy_is_asked_for_without_a_caller()
	{
		using var host = Build(caller: null);
		using var scope = host.Services.CreateScope();
		var provider = scope.ServiceProvider.GetRequiredService<IAuthorizationPolicyProvider>();

		var error = await Should.ThrowAsync<InvalidOperationException>(provider.GetPolicyAsync);

		error.Message.ShouldContain("no IAuthenticationToken is registered");
		error.Message.ShouldContain("AddHttpGrantAuthorization");
	}

	/// <summary>SAFETY: with no caller there is no access token, rather than a container failure.</summary>
	[Fact]
	public void Resolve_no_access_token_when_nothing_identifies_the_caller()
	{
		using var host = Build(caller: null);
		using var scope = host.Services.CreateScope();

		scope.ServiceProvider.GetService<IAccessToken>().ShouldBeNull();
	}

	/// <summary>LIVENESS: a host that does identify the caller gets a policy and an access token for that caller.</summary>
	[Fact]
	public async Task Evaluate_for_the_registered_caller()
	{
		var caller = A.Fake<IAuthenticationToken>();
		A.CallTo(() => caller.UserId).Returns("user-1");
		using var host = Build(caller);
		await host.StartAsync(TestContext.Current.CancellationToken);

		using var tenant = TenantContextHolder.BeginScope("tenant-1");
		using var scope = host.Services.CreateScope();
		var policy = await scope.ServiceProvider.GetRequiredService<IAuthorizationPolicyProvider>().GetPolicyAsync();

		policy.UserId.ShouldBe("user-1");
		scope.ServiceProvider.GetRequiredService<IAccessToken>().UserId.ShouldBe("user-1");
	}

	private static IHost Build(IAuthenticationToken? caller) =>
		StartupComposition.Build(services =>
		{
			_ = services.AddDistributedMemoryCache();
			_ = services.AddApplicationScopedDistributedCache(o => o.Scope = "starts-without-a-caller");
			_ = services.Configure<GrantDurabilityOptions>(o => o.AllowVolatileGrantStore = true);
			if (caller is not null)
			{
				_ = services.AddSingleton(caller);
			}

			_ = services.AddExcaliburA3();
		});
}
