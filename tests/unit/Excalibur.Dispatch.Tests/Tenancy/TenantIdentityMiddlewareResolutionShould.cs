// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Auth;
using Excalibur.Dispatch.Options.Middleware;

namespace Excalibur.Dispatch.Tests.Tenancy;

/// <summary>
/// Tenant resolution through the real registration path: the tenant comes from the configured header,
/// from <see cref="ITenantAware"/> on the message (no reflection), or from an authenticated tenant claim;
/// a required tenant that does not resolve fails rather than becoming the default tenant.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Middleware)]
public sealed class TenantIdentityMiddlewareResolutionShould
{
	[Fact]
	public async Task ResolveTheTenantFromITenantAware_EvenWhenImplementedExplicitly()
	{
		var seen = await RunAsync(new ExplicitTenantMessage(), requireTenant: false, configure: null);

		seen.ShouldBe("tenant-from-message");
	}

	[Fact]
	public async Task FailWhenATenantIsRequiredAndNoneResolves()
	{
		_ = await Should.ThrowAsync<TenantRequiredException>(
			RunAsync(new UntenantedMessage(), requireTenant: true, configure: null));
	}

	[Fact]
	public async Task FallBackToTheDefaultTenantWhenATenantIsNotRequired()
	{
		var seen = await RunAsync(new UntenantedMessage(), requireTenant: false, configure: null);

		seen.ShouldBe(TenantDefaults.DefaultTenantId);
	}

	[Fact]
	public async Task RefuseAnAssertedTenantThatContradictsTheAuthenticatedTenantClaim()
	{
		_ = await Should.ThrowAsync<UnauthorizedAccessException>(
			RunAsync(new UntenantedMessage(), requireTenant: true, configure: static ctx =>
			{
				ctx.SetItem("X-Tenant-ID", "tenant-b");
				ctx.SetItem("Principal", Authenticated("tenant-a"));
			}));
	}

	[Fact]
	public async Task UseTheAuthenticatedTenantClaim_WhenNothingElseAssertsATenant()
	{
		var seen = await RunAsync(new UntenantedMessage(), requireTenant: true, configure: static ctx =>
			ctx.SetItem("Principal", Authenticated("tenant-a")));

		seen.ShouldBe("tenant-a");
	}

	[Fact]
	public async Task AcceptAnAssertedTenantThatMatchesTheAuthenticatedTenantClaim()
	{
		var seen = await RunAsync(new UntenantedMessage(), requireTenant: true, configure: static ctx =>
		{
			ctx.SetItem("X-Tenant-ID", "tenant-a");
			ctx.SetItem("Principal", Authenticated("tenant-a"));
		});

		seen.ShouldBe("tenant-a");
	}

	private static ClaimsPrincipal Authenticated(string tenant) =>
		new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim("tenant_id", tenant)], "Bearer"));

	private static async Task<string?> RunAsync(IDispatchMessage message, bool requireTenant, Action<IMessageContext>? configure)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static b => b.UseTenantIdentity());
		_ = services.Configure<TenantIdentityOptions>(static o => o.TenantIdPattern = null);
		_ = services.Configure<TenantContextOptions>(o => o.RequireTenant = requireTenant);

		await using var provider = services.BuildServiceProvider();
		await using var scope = provider.CreateAsyncScope();
		var middleware = scope.ServiceProvider.GetRequiredService<TenantIdentityMiddleware>();

		var context = DispatchContextInitializer.CreateFromMetadata(new Dictionary<string, string?>(StringComparer.Ordinal));
		configure?.Invoke(context);

		string? seen = null;
		_ = await middleware.InvokeAsync(
			message,
			context,
			(_, ctx, _) =>
			{
				seen = ctx.GetTenantId();
				return new ValueTask<IMessageResult>(MessageResult.Success());
			},
			CancellationToken.None);

		return seen;
	}

	private sealed class UntenantedMessage : IDispatchAction;

	private sealed class ExplicitTenantMessage : IDispatchAction, ITenantAware
	{
		string ITenantAware.TenantId => "tenant-from-message";
	}
}
