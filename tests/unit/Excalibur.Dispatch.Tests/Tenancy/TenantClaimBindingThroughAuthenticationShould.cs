// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Auth;
using Excalibur.Dispatch.Options.Middleware;

namespace Excalibur.Dispatch.Tests.Tenancy;

/// <summary>
/// Tenant resolution runs before the in-pipeline authentication step, so the authenticated principal's tenant
/// claim must still bind the tenant once that step establishes the principal. Dispatched through a real
/// <c>AddDispatch(UseAuthentication, UseTenantIdentity)</c> container. RED while the claim is consulted only by
/// tenant resolution, which never sees a principal authenticated later in the pipeline.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Middleware)]
public sealed class TenantClaimBindingThroughAuthenticationShould
{
	public TenantClaimBindingThroughAuthenticationShould()
	{
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<TenantedCommand, RecordingHandler>();
	}

	[Fact]
	public async Task RefuseAHeaderTenantThatContradictsTheAuthenticatedTenantClaim()
	{
		var (handler, error) = await DispatchAsync(headerTenant: "tenant-b", claimTenant: "tenant-a");

		error.ShouldBeOfType<UnauthorizedAccessException>();
		handler.Tenants.ShouldBeEmpty("a caller-chosen tenant must never reach the handler");
	}

	[Fact]
	public async Task AdmitAHeaderTenantThatMatchesTheAuthenticatedTenantClaim()
	{
		var (handler, error) = await DispatchAsync(headerTenant: "tenant-a", claimTenant: "tenant-a");

		error.ShouldBeNull();
		handler.Tenants.ShouldBe(["tenant-a"]);
	}

	[Fact]
	public async Task RunAsTheClaimedTenant_WhenNoTenantWasAssertedAndTheDefaultWasUsed()
	{
		var (handler, error) = await DispatchAsync(headerTenant: null, claimTenant: "tenant-a");

		error.ShouldBeNull();
		handler.Tenants.ShouldBe(["tenant-a"], "the default tenant is not an assertion; the authenticated claim replaces it");
	}

	[Fact]
	public async Task KeepTheHeaderTenant_WhenThePrincipalCarriesNoTenantClaim()
	{
		var (handler, error) = await DispatchAsync(headerTenant: "tenant-b", claimTenant: null);

		error.ShouldBeNull();
		handler.Tenants.ShouldBe(["tenant-b"]);
	}

	private static async Task<(RecordingHandler Handler, Exception? Error)> DispatchAsync(string? headerTenant, string? claimTenant)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		var handler = new RecordingHandler();
		_ = services.AddSingleton<IActionHandler<TenantedCommand>>(handler);
		_ = services.AddSingleton(handler);
		_ = services.AddSingleton(AuthenticatesAs(claimTenant));
		_ = services.AddDispatch(static b => b.UseAuthentication().UseTenantIdentity());
		_ = services.Configure<TenantIdentityOptions>(static o => o.TenantIdPattern = null);

		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext(new TenantedCommand(), provider);
		context.SetItem("Authorization", "Bearer token-for-alice");
		if (headerTenant is not null)
		{
			context.SetItem("X-Tenant-ID", headerTenant);
		}

		try
		{
			_ = await dispatcher.DispatchAsync(new TenantedCommand(), context, CancellationToken.None);
			return (handler, null);
		}
		catch (Exception ex)
		{
			return (handler, ex);
		}
	}

	private sealed class TenantedCommand : IDispatchAction;

	private sealed class RecordingHandler : IActionHandler<TenantedCommand>
	{
		public List<string?> Tenants { get; } = [];

		public ValueTask HandleAsync(TenantedCommand action, IMessageContext context, CancellationToken cancellationToken)
		{
			Tenants.Add(TenantContextHolder.Current);
			return ValueTask.CompletedTask;
		}
	}

	// Every authentication entry point answers with one authenticated principal carrying the given tid claim.
	private static IAuthenticationService AuthenticatesAs(string? tenant)
	{
		List<Claim> claims = [new(ClaimTypes.NameIdentifier, "alice")];
		if (tenant is not null)
		{
			claims.Add(new Claim("tid", tenant));
		}

		var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
		var service = A.Fake<IAuthenticationService>();
		A.CallTo(service).WithReturnType<Task<ClaimsPrincipal?>>().Returns(Task.FromResult<ClaimsPrincipal?>(principal));
		return service;
	}
}
