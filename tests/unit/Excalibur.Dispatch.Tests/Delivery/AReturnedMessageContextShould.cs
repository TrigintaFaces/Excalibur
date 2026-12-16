// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Tests.Helpers;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A message context the pool has taken back refuses access to its items and features until it is rented
/// again, the way a finished request's <c>HttpContext</c> does.
/// </summary>
/// <remarks>
/// This is detection in one window only. A reference kept past the dispatch and used after the context has
/// been rented to another message reads that message; nothing can detect that, and not keeping the reference
/// is the consumer's obligation.
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class AReturnedMessageContextShould
{
	[Fact]
	public void RefuseItemsAndFeaturesUntilItIsRentedAgain()
	{
		using var provider = Build();
		var factory = provider.GetRequiredService<IMessageContextFactory>();
		var context = factory.CreateContext();
		context.Items["k"] = "v";

		factory.Return(context);

		_ = Should.Throw<ObjectDisposedException>(() => context.Items.Count);
		_ = Should.Throw<ObjectDisposedException>(() => context.Features.Count);
	}

	[Fact]
	public void WorkAgainOnceItIsRented()
	{
		// LIVENESS partner: a check that threw forever would pass the arm above and break every pooled dispatch.
		using var provider = Build();
		var factory = provider.GetRequiredService<IMessageContextFactory>();
		var first = factory.CreateContext();
		factory.Return(first);

		var second = factory.CreateContext();

		second.ShouldBeSameAs(first, "this arm is only meaningful if the pool handed the same instance back");
		second.Items["k"] = "v";
		second.Items["k"].ShouldBe("v");
		second.Features.Count.ShouldBe(0);
	}

	[Fact]
	public void NotRefuseAContextACallerOwnsAndResets()
	{
		// LIVENESS partner: Reset is public and a caller may reuse its own context. Only the pool's return
		// ends a context's lifetime.
		var context = new MessageContext();
		context.Items["k"] = "v";

		context.Reset();

		context.Items.Count.ShouldBe(0);
		context.Features.Count.ShouldBe(0);
	}

	[Fact]
	public async Task RefuseAReferenceAHandlerKeptAfterItsDispatchCompleted()
	{
		using var provider = Build();
		using var scope = provider.CreateScope();
		var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
		var kept = provider.GetRequiredService<Kept>();

		var result = await dispatcher.DispatchAsync(new Capture(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		kept.Context.ShouldNotBeNull();
		kept.ItemsWorkedInsideTheHandler.ShouldBeTrue();
		_ = Should.Throw<ObjectDisposedException>(() => kept.Context!.Items.Count);
	}

	/// <summary>
	/// The tree has three pools that take a context back. Each must end the lifetime on return and begin a new
	/// one on rent, or the check holds for one registration and silently not for the others.
	/// </summary>
	[Theory]
	[InlineData("thread-static factory")]
	[InlineData("pool")]
	[InlineData("pool adapter")]
	public void RefuseOnReturnAndWorkOnRentInEveryPool(string kind)
	{
		using var provider = new ServiceCollection().BuildServiceProvider();
		Func<IMessageContext> rent;
		Action<IMessageContext> giveBack;
		switch (kind)
		{
			case "thread-static factory":
				var factory = new MessageContextFactory(provider);
				rent = factory.CreateContext;
				giveBack = factory.Return;
				break;
			case "pool":
				var pool = new Excalibur.Dispatch.ZeroAlloc.MessageContextPool(provider);
				rent = pool.Rent;
				giveBack = pool.ReturnToPool;
				break;
			default:
				var adapter = new Excalibur.Dispatch.Pooling.MessageContextPoolAdapter(
					provider,
					Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.Pooling.ContextPoolingOptions()));
				rent = adapter.Rent;
				giveBack = adapter.ReturnToPool;
				break;
		}

		var context = rent();
		context.Items["k"] = "v";

		giveBack(context);

		_ = Should.Throw<ObjectDisposedException>(() => context.Items.Count);
		_ = Should.Throw<ObjectDisposedException>(() => context.Features.Count);

		// Rent until the same instance comes back: the liveness half, on the instance that was refused.
		var again = rent();
		for (var i = 0; i < 64 && !ReferenceEquals(again, context); i++)
		{
			again = rent();
		}

		again.ShouldBeSameAs(context, "the pool never handed the returned instance back, so liveness was not exercised");
		again.Items.Count.ShouldBe(0);
		again.Features.Count.ShouldBe(0);
	}

	/// <summary>
	/// Returning a context is its disposal, and disposal is safe to repeat. A second return of an instance the
	/// pool already holds must not put it in the pool twice: two renters would then be handed the same object
	/// and each would overwrite the other's message.
	/// </summary>
	[Theory]
	[InlineData("thread-static factory")]
	[InlineData("pool")]
	[InlineData("pool adapter")]
	public void NotHandOneInstanceToTwoRentersAfterADoubleReturn(string kind)
	{
		using var provider = new ServiceCollection().BuildServiceProvider();
		Func<IMessageContext> rent;
		Action<IMessageContext> giveBack;
		switch (kind)
		{
			case "thread-static factory":
				var factory = new MessageContextFactory(provider);
				rent = factory.CreateContext;
				giveBack = factory.Return;
				break;
			case "pool":
				var pool = new Excalibur.Dispatch.ZeroAlloc.MessageContextPool(provider);
				rent = pool.Rent;
				giveBack = pool.ReturnToPool;
				break;
			default:
				var adapter = new Excalibur.Dispatch.Pooling.MessageContextPoolAdapter(
					provider,
					Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.Pooling.ContextPoolingOptions()));
				rent = adapter.Rent;
				giveBack = adapter.ReturnToPool;
				break;
		}

		var context = rent();
		giveBack(context);
		giveBack(context);

		var first = rent();
		var second = rent();

		second.ShouldNotBeSameAs(first, "one instance was handed to two renters");
	}

	private static ServiceProvider Build()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch();
		_ = services.AddMessageContextAccessor();
		_ = services.AddSingleton<Kept>();
		_ = services.AddActionHandler<Capture, CaptureHandler>();
		HandlerCompositionIsolation.RetainHandlerContracts(services, typeof(IActionHandler<Capture>));
		return services.BuildServiceProvider();
	}

	internal sealed class Kept
	{
		public IMessageContext? Context { get; set; }

		public bool ItemsWorkedInsideTheHandler { get; set; }
	}

	internal sealed class Capture : IDispatchAction;

	internal sealed class CaptureHandler(IMessageContextAccessor accessor, Kept kept) : IActionHandler<Capture>
	{
		public ValueTask HandleAsync(Capture action, IMessageContext context, CancellationToken cancellationToken)
		{
			kept.Context = accessor.MessageContext;
			kept.Context!.Items["seen"] = true;
			kept.ItemsWorkedInsideTheHandler = kept.Context.Items.ContainsKey("seen");
			return ValueTask.CompletedTask;
		}
	}
}
