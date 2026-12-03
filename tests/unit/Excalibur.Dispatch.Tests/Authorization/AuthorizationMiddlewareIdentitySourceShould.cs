// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Auth;
using Excalibur.Dispatch.Options.Middleware;
using Excalibur.Dispatch.Telemetry;

using Microsoft.Extensions.Logging.Abstractions;

using MsOptions = Microsoft.Extensions.Options.Options;
using MiddlewareAuthResult = Excalibur.Dispatch.Middleware.Auth.AuthorizationResult;

namespace Excalibur.Dispatch.Tests.Authorization;

/// <summary>
/// The core authorization middleware must authorize against the principal an authentication step
/// established, never against identity a publisher wrote into inbound message metadata.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Middleware)]
public sealed class AuthorizationMiddlewareIdentitySourceShould
{
	[Fact]
	public async Task Deny_WhenTheOnlyIdentityIsInboundMetadata()
	{
		// The real inbound path: every metadata pair is copied into Items and UserId seeds the identity feature.
		var context = DispatchContextInitializer.CreateFromMetadata(new Dictionary<string, string?>(StringComparer.Ordinal)
		{
			["UserId"] = "admin",
			["SubjectId"] = "admin",
			["Roles"] = "Administrator",
			["claim:Role"] = "Administrator",
		});
		var service = new RecordingAuthorizationService();

		_ = await Should.ThrowAsync<UnauthorizedAccessException>(
			CreateMiddleware(service).InvokeAsync(new TestMessage(), context, Next, CancellationToken.None).AsTask());

		service.Calls.ShouldBe(0, "a metadata-asserted subject must never reach the authorization service");
	}

	[Fact]
	public async Task Deny_WhenThePrincipalIsNotAuthenticated()
	{
		var context = DispatchContextInitializer.CreateFromMetadata(new Dictionary<string, string?>(StringComparer.Ordinal));
		context.SetItem("Principal", new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "admin")])));
		var service = new RecordingAuthorizationService();

		_ = await Should.ThrowAsync<UnauthorizedAccessException>(
			CreateMiddleware(service).InvokeAsync(new TestMessage(), context, Next, CancellationToken.None).AsTask());

		service.Calls.ShouldBe(0);
	}

	[Fact]
	public async Task Authorize_AgainstTheAuthenticatedPrincipal_IgnoringMetadataIdentity()
	{
		// Liveness: an authenticated principal still authorizes, and it is the principal the service sees,
		// not the metadata subject that rode along.
		var context = DispatchContextInitializer.CreateFromMetadata(new Dictionary<string, string?>(StringComparer.Ordinal)
		{
			["UserId"] = "admin",
			["Roles"] = "Administrator",
		});
		var principal = new ClaimsPrincipal(new ClaimsIdentity(
			[new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "Reader")],
			authenticationType: "Bearer"));
		context.SetItem("Principal", principal);
		var service = new RecordingAuthorizationService();

		var result = await CreateMiddleware(service).InvokeAsync(new TestMessage(), context, Next, CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		service.Calls.ShouldBe(1);
		service.LastPrincipal.ShouldBeSameAs(principal);
		service.LastPrincipal!.IsInRole("Administrator").ShouldBeFalse();
	}

	private static ValueTask<IMessageResult> Next(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) =>
		new(MessageResult.Success());

	private static AuthorizationMiddleware CreateMiddleware(IAuthorizationService service) =>
		new(
			MsOptions.Create(new AuthorizationOptions { Enabled = true, AllowAnonymousAccess = false }),
			service,
			NullTelemetrySanitizer.Instance,
			NullLogger<AuthorizationMiddleware>.Instance);

	private sealed class TestMessage : IDispatchAction;

	private sealed class RecordingAuthorizationService : IAuthorizationService
	{
		public int Calls { get; private set; }

		public ClaimsPrincipal? LastPrincipal { get; private set; }

		public Task<MiddlewareAuthResult> AuthorizeAsync(
			IDispatchMessage message,
			IMessageContext context,
			ClaimsPrincipal principal,
			CancellationToken cancellationToken)
		{
			Calls++;
			LastPrincipal = principal;
			return Task.FromResult(MiddlewareAuthResult.Success());
		}
	}
}
