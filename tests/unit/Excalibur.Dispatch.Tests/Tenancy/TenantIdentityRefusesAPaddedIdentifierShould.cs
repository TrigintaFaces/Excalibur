// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Auth;
using Excalibur.Dispatch.Options.Middleware;

using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Tests.Tenancy;

/// <summary>
/// A tenant identifier with leading or trailing whitespace is refused by tenant resolution whatever
/// supplied it, exactly as an identifier failing the configured pattern is — and a padded configured
/// default is a configuration error reported when the options are read.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Middleware)]
public sealed class TenantIdentityRefusesAPaddedIdentifierShould
{
	public static TheoryData<string> Padded => new() { "tenant-a ", " tenant-a", "tenant-a\t" };

	[Theory]
	[MemberData(nameof(Padded))]
	public async Task RefuseAPaddedHeaderTenant(string padded)
	{
		var ran = false;

		_ = await Should.ThrowAsync<UnauthorizedAccessException>(
			RunAsync(new UntenantedMessage(), ctx => ctx.SetItem("X-Tenant-ID", padded), () => ran = true));

		ran.ShouldBeFalse("nothing downstream may run under a refused tenant");
	}

	[Theory]
	[MemberData(nameof(Padded))]
	public async Task RefuseAPaddedTenantDeclaredByTheMessage(string padded)
	{
		_ = await Should.ThrowAsync<UnauthorizedAccessException>(
			RunAsync(new TenantedMessage(padded), configure: null));
	}

	[Theory]
	[MemberData(nameof(Padded))]
	public async Task RefuseAPaddedTenantClaim(string padded)
	{
		_ = await Should.ThrowAsync<UnauthorizedAccessException>(
			RunAsync(new UntenantedMessage(), ctx => ctx.SetItem("Principal", Authenticated(padded))));
	}

	[Fact]
	public async Task GiveAPaddedIdentifierTheRefusalAPatternFailureGets()
	{
		// The padded refusal is the existing invalid-format refusal, not a new failure mode: same exception
		// type, and it holds with format validation switched off, which is where a pattern is not consulted.
		var patternFailure = await Should.ThrowAsync<UnauthorizedAccessException>(
			RunAsync(new UntenantedMessage(), static ctx => ctx.SetItem("X-Tenant-ID", "tenant!"),
				options: static o => o.TenantIdPattern = "^[a-z-]+$"));
		var paddedFailure = await Should.ThrowAsync<UnauthorizedAccessException>(
			RunAsync(new UntenantedMessage(), static ctx => ctx.SetItem("X-Tenant-ID", "tenant "),
				options: static o => o.ValidateTenantAccess = false));

		paddedFailure.Message.ShouldBe(patternFailure.Message.Replace("tenant!", "tenant ", StringComparison.Ordinal));
	}

	[Fact]
	public async Task NeverFallBackToTheDefaultTenantForAPaddedIdentifier()
	{
		string? seen = "unset";

		_ = await Should.ThrowAsync<UnauthorizedAccessException>(async () =>
			seen = await RunAsync(new UntenantedMessage(), static ctx => ctx.SetItem("X-Tenant-ID", " tenant-a")));

		seen.ShouldBe("unset");
	}

	[Fact]
	public async Task StillResolveAnOrdinaryTenantAndTheDefault()
	{
		// LIVENESS.
		(await RunAsync(new UntenantedMessage(), static ctx => ctx.SetItem("X-Tenant-ID", "tenant-a"))).ShouldBe("tenant-a");
		(await RunAsync(new TenantedMessage("tenant b"), configure: null)).ShouldBe("tenant b");
		(await RunAsync(new UntenantedMessage(), configure: null)).ShouldBe(TenantDefaults.DefaultTenantId);
	}

	[Theory]
	[MemberData(nameof(Padded))]
	public void RefuseAPaddedDefaultTenantWhenTheIdentityOptionsAreRead(string padded)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static b => b.UseTenantIdentity());
		_ = services.Configure<TenantIdentityOptions>(o => o.DefaultTenantId = padded);
		using var provider = services.BuildServiceProvider();

		var failure = Should.Throw<OptionsValidationException>(
			() => provider.GetRequiredService<IOptions<TenantIdentityOptions>>().Value);

		failure.Message.ShouldContain(nameof(TenantIdentityOptions.DefaultTenantId));
	}

	[Theory]
	[MemberData(nameof(Padded))]
	public void RefuseAPaddedDefaultTenantWhenTheContextOptionsAreRead(string padded)
	{
		// Configured WITHOUT the ambient tenant-context registration: the default is settable from several
		// builders, so its shape is validated wherever the options are.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDefaultTenantContext();
		_ = services.Configure<TenantContextOptions>(o => o.DefaultTenantId = padded);
		using var provider = services.BuildServiceProvider();

		var failure = Should.Throw<OptionsValidationException>(
			() => provider.GetRequiredService<IOptions<TenantContextOptions>>().Value);

		failure.Message.ShouldContain(nameof(TenantContextOptions.DefaultTenantId));
	}

	[Fact]
	public void AcceptAnOrdinaryConfiguredDefault()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static b => b.UseTenantIdentity());
		_ = services.Configure<TenantIdentityOptions>(static o => o.DefaultTenantId = "tenant-a");
		_ = services.Configure<TenantContextOptions>(static o => o.DefaultTenantId = "tenant-a");
		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<IOptions<TenantIdentityOptions>>().Value.DefaultTenantId.ShouldBe("tenant-a");
		provider.GetRequiredService<IOptions<TenantContextOptions>>().Value.DefaultTenantId.ShouldBe("tenant-a");
	}

	[Theory]
	[MemberData(nameof(Padded))]
	public void RefuseAPaddedClaimThatWouldReplaceADefaultedTenant(string padded)
	{
		// Authentication runs after resolution and replaces a merely defaulted tenant with the claim.
		var context = DispatchContextInitializer.CreateFromMetadata(new Dictionary<string, string?>(StringComparer.Ordinal));
		context.GetOrCreateIdentityFeature().TenantId = TenantDefaults.DefaultTenantId;
		context.SetItem(TenantClaimBinding.DefaultedTenantItem, "X-Tenant-ID");

		_ = Should.Throw<UnauthorizedAccessException>(
			() => TenantClaimBinding.BindAfterAuthentication(context, Authenticated(padded)));

		context.GetTenantId().ShouldBe(TenantDefaults.DefaultTenantId, "the refused claim must not have been applied");
	}

	private static ClaimsPrincipal Authenticated(string tenant) =>
		new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim("tenant_id", tenant)], "Bearer"));

	private static async Task<string?> RunAsync(
		IDispatchMessage message,
		Action<IMessageContext>? configure,
		Action? onNext = null,
		Action<TenantIdentityOptions>? options = null)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static b => b.UseTenantIdentity());
		_ = services.Configure<TenantIdentityOptions>(o =>
		{
			o.TenantIdPattern = null;
			options?.Invoke(o);
		});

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
				onNext?.Invoke();
				seen = ctx.GetTenantId();
				return new ValueTask<IMessageResult>(MessageResult.Success());
			},
			CancellationToken.None);

		return seen;
	}

	private sealed class UntenantedMessage : IDispatchAction;

	private sealed class TenantedMessage(string tenantId) : IDispatchAction, ITenantAware
	{
		public string TenantId => tenantId;
	}
}
