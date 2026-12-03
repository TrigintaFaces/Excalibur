// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Resilience;
using Excalibur.Dispatch.Options.Middleware;
using Excalibur.Dispatch.Resilience;

using Microsoft.Extensions.Logging.Abstractions;

using MessageResult = Excalibur.Dispatch.MessageResult;

namespace Excalibur.Dispatch.Tests.Middleware.Resilience;

/// <summary>
/// Each throttled message takes exactly one permit from the global limiter and one from its own partition,
/// and a partition's limit is decided by what the partition is, never by which message reached it first.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class ThrottlingPartitionShould
{
	private static readonly TimeSpan NeverReplenished = TimeSpan.FromHours(1);

	[Fact]
	public async Task TakeExactlyOneGlobalPermitPerMessageHoweverManyDistinctKeysArrive()
	{
		// More distinct tenants than any fixed per-key table would hold, and a global budget of exactly
		// one permit each. A second global permit taken anywhere exhausts the budget early.
		const int Tenants = 1024 + 50;
		using var sut = CreateSut(new RateLimitingOptions
		{
			DefaultLimit = FixedWindow(10),
			GlobalLimit = FixedWindow(Tenants),
		});

		for (var i = 0; i < Tenants; i++)
		{
			(await IsAdmittedAsync(sut, new OrderPlaced(), $"tenant-{i}")).ShouldBeTrue(
				$"message {i + 1} of {Tenants} was refused although the global budget is one permit per message");
		}

		// The other half of "exactly one": the budget is now spent, so the permits were really taken.
		(await IsAdmittedAsync(sut, new OrderPlaced(), "one-tenant-too-many")).ShouldBeFalse();
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task GiveEachMessageTypeOfOneTenantItsOwnConfiguredLimitWhicheverArrivesFirst(bool placedFirst)
	{
		using var sut = CreateSut(new RateLimitingOptions
		{
			GlobalLimit = FixedWindow(1000),
			MessageTypeLimits =
			{
				[nameof(OrderPlaced)] = FixedWindow(2),
				[nameof(OrderCancelled)] = FixedWindow(5),
			},
		});

		// Whichever type opens the tenant's traffic must not decide the other type's limit.
		IDispatchMessage first = placedFirst ? new OrderPlaced() : new OrderCancelled();
		(await IsAdmittedAsync(sut, first, "tenant-1")).ShouldBeTrue();

		var placed = await CountAdmittedAsync(sut, () => new OrderPlaced(), "tenant-1") + (placedFirst ? 1 : 0);
		var cancelled = await CountAdmittedAsync(sut, () => new OrderCancelled(), "tenant-1") + (placedFirst ? 0 : 1);

		placed.ShouldBe(2);
		cancelled.ShouldBe(5);
	}

	[Fact]
	public async Task KeepTenantsApartAndShareOneBudgetWhenPerTenantLimitingIsOff()
	{
		using var perTenant = CreateSut(new RateLimitingOptions
		{
			DefaultLimit = FixedWindow(1),
			GlobalLimit = FixedWindow(1000),
		});
		(await IsAdmittedAsync(perTenant, new OrderPlaced(), "tenant-1")).ShouldBeTrue();
		(await IsAdmittedAsync(perTenant, new OrderPlaced(), "tenant-2")).ShouldBeTrue();
		(await IsAdmittedAsync(perTenant, new OrderPlaced(), "tenant-1")).ShouldBeFalse();

		using var shared = CreateSut(new RateLimitingOptions
		{
			EnablePerTenantLimiting = false,
			DefaultLimit = FixedWindow(1),
			GlobalLimit = FixedWindow(1000),
		});
		(await IsAdmittedAsync(shared, new OrderPlaced(), "tenant-1")).ShouldBeTrue();
		(await IsAdmittedAsync(shared, new OrderPlaced(), "tenant-2")).ShouldBeFalse();
	}

	[Fact]
	public async Task ReturnThePartitionPermitWhenTheGlobalLimiterRefuses()
	{
		var concurrencyOfOne = new RateLimitOptions { Algorithm = RateLimitAlgorithm.Concurrency, PermitLimit = 1 };
		using var sut = CreateSut(new RateLimitingOptions { DefaultLimit = concurrencyOfOne, GlobalLimit = concurrencyOfOne });

		// tenant-1 is in flight and holds the only global permit.
		var release = new TaskCompletionSource<IMessageResult>(TaskCreationOptions.RunContinuationsAsynchronously);
		var inFlight = sut.InvokeAsync(
			new OrderPlaced(), ContextFor("tenant-1"), (_, _, _) => new ValueTask<IMessageResult>(release.Task), CancellationToken.None);

		// tenant-2 takes its own partition permit and is then refused globally.
		(await IsAdmittedAsync(sut, new OrderPlaced(), "tenant-2")).ShouldBeFalse();

		release.SetResult(MessageResult.Success());
		_ = await inFlight;

		// Had the refusal kept tenant-2's partition permit, tenant-2 could never be admitted again.
		(await IsAdmittedAsync(sut, new OrderPlaced(), "tenant-2")).ShouldBeTrue();
	}

	private static RateLimitOptions FixedWindow(int permits) =>
		new() { Algorithm = RateLimitAlgorithm.FixedWindow, PermitLimit = permits, Window = NeverReplenished };

	private static ThrottlingMiddleware CreateSut(RateLimitingOptions options) =>
		new(Microsoft.Extensions.Options.Options.Create(options), NullLogger<ThrottlingMiddleware>.Instance);

	private static MessageContext ContextFor(string tenantId)
	{
		var context = new MessageContext();
		context.GetOrCreateIdentityFeature().TenantId = tenantId;
		return context;
	}

	private static async Task<bool> IsAdmittedAsync(ThrottlingMiddleware sut, IDispatchMessage message, string tenantId)
	{
		try
		{
			_ = await sut.InvokeAsync(
				message,
				ContextFor(tenantId),
				(_, _, _) => new ValueTask<IMessageResult>(MessageResult.Success()),
				CancellationToken.None);
			return true;
		}
		catch (RateLimitExceededException)
		{
			return false;
		}
	}

	private static async Task<int> CountAdmittedAsync(ThrottlingMiddleware sut, Func<IDispatchMessage> message, string tenantId)
	{
		var admitted = 0;
		while (admitted < 20 && await IsAdmittedAsync(sut, message(), tenantId))
		{
			admitted++;
		}

		return admitted;
	}

	private sealed class OrderPlaced : IDispatchMessage;

	private sealed class OrderCancelled : IDispatchMessage;
}
