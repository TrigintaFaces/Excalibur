// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Resilience;
using Excalibur.Dispatch.Options.Middleware;
using Excalibur.Dispatch.Resilience;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Tests.Messaging.Middleware;

/// <summary>
/// The one rate-limiting middleware partitions by a pluggable key, the way ASP.NET Core's rate limiter takes a
/// partitioner: the built-in keys cover tenant, user, API key, client IP and message type, and a partition can carry
/// its own limit.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class ThrottlingPartitionKeyShould
{
	[Fact]
	public async Task ChargeEachUserToTheirOwnPartitionWithItsOwnLimit()
	{
		await using var provider = Build(options =>
		{
			options.EnablePerTenantLimiting = false;
			options.PartitionKeySelector = RateLimitPartitionKeys.User;
			options.PartitionLimits["user:alice"] = OnePermit();
			options.GlobalLimit = Generous();
			options.DefaultLimit = Generous();
		});
		var middleware = provider.GetRequiredService<ThrottlingMiddleware>();

		(await InvokeAsync(middleware, "alice")).ShouldBeTrue();
		var refused = await Should.ThrowAsync<RateLimitExceededException>(() => InvokeAsync(middleware, "alice"));
		refused.RateLimiterKey.ShouldBe("user:alice");

		// Liveness: another user is charged to another partition, under the default limit.
		(await InvokeAsync(middleware, "bob")).ShouldBeTrue();
		(await InvokeAsync(middleware, "bob")).ShouldBeTrue();
	}

	[Fact]
	public async Task FallBackToTheDefaultPartitionWhenTheSelectorFindsNoKey()
	{
		await using var provider = Build(options =>
		{
			options.EnablePerTenantLimiting = false;
			options.PartitionKeySelector = RateLimitPartitionKeys.FirstOf(RateLimitPartitionKeys.ApiKey, RateLimitPartitionKeys.ClientIp);
			options.DefaultLimit = OnePermit();
			options.GlobalLimit = Generous();
		});
		var middleware = provider.GetRequiredService<ThrottlingMiddleware>();

		(await InvokeAsync(middleware, userId: null)).ShouldBeTrue();
		var refused = await Should.ThrowAsync<RateLimitExceededException>(() => InvokeAsync(middleware, userId: null));
		refused.RateLimiterKey.ShouldBe($"type:{nameof(Probe)}");
	}

	[Fact]
	public void HashTheApiKeyRatherThanUsingItAsThePartitionName()
	{
		var context = new MessageContext();
		context.SetItem("ApiKey", "secret-value");

		var key = RateLimitPartitionKeys.ApiKey(new Probe(), context);

		key.ShouldNotBeNull();
		key.ShouldStartWith("apikey:");
		key.ShouldNotContain("secret-value");
	}

	private static ServiceProvider Build(Action<RateLimitingOptions> configure)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.Configure(configure);
		_ = services.AddDispatch(dispatch => dispatch.UseThrottling());
		return services.BuildServiceProvider();
	}

	private static async Task<bool> InvokeAsync(ThrottlingMiddleware middleware, string? userId)
	{
		var context = new MessageContext();
		if (userId is not null)
		{
			context.GetOrCreateIdentityFeature().UserId = userId;
		}

		var result = await middleware.InvokeAsync(new Probe(), context,
			static (_, _, _) => new ValueTask<IMessageResult>(MessageResult.Success()), CancellationToken.None);
		return result.Succeeded;
	}

	private static RateLimitOptions OnePermit() => new()
	{
		Algorithm = RateLimitAlgorithm.FixedWindow,
		PermitLimit = 1,
		Window = TimeSpan.FromHours(1),
	};

	private static RateLimitOptions Generous() => new()
	{
		Algorithm = RateLimitAlgorithm.FixedWindow,
		PermitLimit = 1000,
		Window = TimeSpan.FromHours(1),
	};

	private sealed record Probe : IDispatchAction;
}
