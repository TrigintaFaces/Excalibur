// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

using Excalibur.A3;
using Excalibur.A3.Authorization;

using Microsoft.AspNetCore.Authorization;

namespace Excalibur.Tests.A3.Authorization;

/// <summary>
/// A <see cref="RequirePermissionAttribute"/> permission on a message that names its resource through
/// <see cref="IAuthorizationResource"/> is checked against that resource, read without reflection, through the
/// middleware the real <c>AddExcaliburAuthorization()</c> registration composes.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "A3")]
[Trait("Feature", "Authorization")]
public sealed class AuthorizationResourceIdShould : IAsyncDisposable
{
	private readonly List<GrantsAuthorizationRequirement> _requirements = [];
	private readonly ServiceProvider _provider;

	public AuthorizationResourceIdShould()
	{
		var authorization = A.Fake<IDispatchAuthorizationService>();
		A.CallTo(() => authorization.AuthorizeAsync(
				A<ClaimsPrincipal>.Ignored,
				A<string>.Ignored,
				A<IAuthorizationRequirement[]>.Ignored))
			.Invokes((ClaimsPrincipal _, object _, IAuthorizationRequirement[] requirements) =>
				_requirements.AddRange(requirements.OfType<GrantsAuthorizationRequirement>()))
			.Returns(Excalibur.Dispatch.AuthorizationResult.Success());

		var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddExcaliburAuthorization();
		_ = services.AddScoped(_ => authorization);
		_ = services.AddScoped<Excalibur.A3.Authentication.IAuthenticationToken>(_ =>
		{
			var token = A.Fake<IAccessToken>();
			A.CallTo(() => token.Login).Returns("caller");
			A.CallTo(() => token.IsAuthenticated()).Returns(true);
			return token;
		});
		_provider = services.BuildServiceProvider();
	}

	public ValueTask DisposeAsync() => _provider.DisposeAsync();

	[Fact]
	public async Task CheckThePermissionAgainstTheResourceTheMessageNames()
	{
		var reached = await DispatchAsync(new UpdateOrder("order-7"));

		reached.ShouldBeTrue();
		_requirements.Count.ShouldBe(1);
		_requirements[0].ActivityName.ShouldBe("orders.update");
		_requirements[0].ResourceId.ShouldBe("order-7");
	}

	[Fact]
	public async Task CheckThePermissionAloneForAMessageThatNamesNoResource()
	{
		var reached = await DispatchAsync(new ListOrders());

		reached.ShouldBeTrue();
		_requirements.Count.ShouldBe(1);
		_requirements[0].ActivityName.ShouldBe("orders.read");
		_requirements[0].ResourceId.ShouldBeNull();
	}

	private async Task<bool> DispatchAsync(IDispatchMessage message)
	{
		await using var scope = _provider.CreateAsyncScope();
		var middleware = scope.ServiceProvider.GetServices<IDispatchMiddleware>()
			.Single(m => m.Stage == DispatchMiddlewareStage.Authorization);

		var context = A.Fake<IMessageContext>();
		A.CallTo(() => context.RequestServices).Returns(scope.ServiceProvider);
		var reached = false;

		var result = await middleware.InvokeAsync(
			message,
			context,
			(_, _, _) =>
			{
				reached = true;
				return ValueTask.FromResult(Excalibur.Dispatch.MessageResult.Success());
			},
			CancellationToken.None);

		result.Succeeded.ShouldBe(reached);
		return reached;
	}

	[RequirePermission("orders.update")]
	private sealed record UpdateOrder(string OrderId) : IDispatchAction, IAuthorizationResource
	{
		string? IAuthorizationResource.ResourceId => OrderId;
	}

	[RequirePermission("orders.read")]
	private sealed record ListOrders : IDispatchAction;
}
