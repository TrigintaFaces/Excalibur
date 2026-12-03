// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

using Excalibur.A3.Authentication;
using Excalibur.A3.Authorization;
using Excalibur.Dispatch.Messaging;

using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

using DispatchAuthorizationResult = Excalibur.Dispatch.AuthorizationResult;

namespace Excalibur.Dispatch.Tests.Harnesses.AotDefaults;

/// <summary>
/// A3 attribute authorization checks a permission against the resource a message names through
/// <see cref="IAuthorizationResource"/>, natively, through the middleware <c>AddExcaliburAuthorization()</c> registers.
/// </summary>
internal static partial class Program
{
	private static async Task A3PermissionIsCheckedAgainstTheResourceTheMessageNames()
	{
		var authorization = new RecordingAuthorization();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddExcaliburAuthorization();
		_ = services.AddScoped<IDispatchAuthorizationService>(_ => authorization);
		_ = services.AddScoped<IAuthenticationToken, ProbeToken>();
		await using var provider = services.BuildServiceProvider();

		var named = await AuthorizeAsync(provider, new ShipParcel("p-9"));
		Check(named && authorization.ResourceIds is ["p-9"], "the A3 permission is checked against the named resource natively");

		authorization.ResourceIds.Clear();
		var unnamed = await AuthorizeAsync(provider, new ListParcels());
		Check(unnamed && authorization.ResourceIds is [null], "a message naming no resource is checked against the permission alone");
	}

	private static async Task<bool> AuthorizeAsync(ServiceProvider provider, IDispatchMessage message)
	{
		await using var scope = provider.CreateAsyncScope();
		var middleware = scope.ServiceProvider.GetServices<IDispatchMiddleware>()
			.Single(static m => m.Stage == DispatchMiddlewareStage.Authorization);
		var reached = false;
		var result = await middleware.InvokeAsync(
			message,
			new MessageContext(message, scope.ServiceProvider),
			(_, _, _) =>
			{
				reached = true;
				return ValueTask.FromResult(MessageResult.Success());
			},
			CancellationToken.None);
		return reached && result.Succeeded;
	}

	[RequirePermission("parcels.ship")]
	private sealed record ShipParcel(string ParcelId) : IDispatchAction, IAuthorizationResource
	{
		string? IAuthorizationResource.ResourceId => ParcelId;
	}

	[RequirePermission("parcels.read")]
	private sealed record ListParcels : IDispatchAction;

	private sealed class RecordingAuthorization : IDispatchAuthorizationService
	{
		public List<string?> ResourceIds { get; } = [];

		public Task<DispatchAuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, params IAuthorizationRequirement[] requirements)
		{
			ResourceIds.AddRange(requirements.OfType<GrantsAuthorizationRequirement>().Select(static r => r.ResourceId));
			return Task.FromResult(DispatchAuthorizationResult.Success());
		}

		public Task<DispatchAuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName) =>
			Task.FromResult(DispatchAuthorizationResult.Success());
	}

	private sealed class ProbeToken : IAuthenticationToken
	{
		public AuthenticationState AuthenticationState => AuthenticationState.Authenticated;
		public string? Jwt { get; set; }
		public IEnumerable<Claim>? Claims => [new Claim(ClaimTypes.Name, "probe")];
		public string? FirstName => null;
		public string? LastName => null;
		public string FullName => "probe";
		public string? Login => "probe";
		public string? UserId => "probe";
		public bool IsAnonymous() => false;
		public bool IsAuthenticated() => true;
	}
}
