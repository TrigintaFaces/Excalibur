// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A message context carries one dispatch at a time. A handler that tries to dispatch a second message ON
/// the context it is being handled with is refused, and its context still describes its own message.
/// </summary>
/// <remarks>
/// Before the refusal existed the second dispatch ran, and afterwards the outer handler's context held the
/// inner message: nothing reported it, and anything reading the context after the nested call acted on the
/// wrong message.
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class ADispatchOnAContextInUseShould
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task BeRefusedAndLeaveTheOuterContextDescribingTheOuterMessage(bool throughMiddleware)
	{
		using var provider = Build(throughMiddleware);
		using var scope = provider.CreateScope();
		var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
		var seen = provider.GetRequiredService<Seen>();
		var outer = new Outer();

		var result = await dispatcher.DispatchAsync(outer, new MessageContext { CorrelationId = "c-1" }, CancellationToken.None);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		seen.ShouldSatisfyAllConditions(
			() => seen.Refusal.ShouldBeOfType<InvalidOperationException>(),
			() => seen.Refusal!.Message.ShouldContain("CreateChildContext"),
			() => seen.InnerRan.ShouldBeFalse("the refused dispatch must not have run"),
			() => seen.MessageAfter.ShouldBeSameAs(outer, "the outer handler's context must still describe its own message"));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task AllowACallerToReuseItsOwnContextForOneDispatchAfterAnother(bool throughMiddleware)
	{
		// LIVENESS partner. A refusal that fired for every reuse would also pass the arm above. A caller that
		// owns a context and dispatches on it again once the first dispatch has finished is not refused.
		using var provider = Build(throughMiddleware);
		using var scope = provider.CreateScope();
		var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
		var seen = provider.GetRequiredService<Seen>();
		var context = new MessageContext { CorrelationId = "c-1" };

		var first = await dispatcher.DispatchAsync(new Inner(), context, CancellationToken.None);
		var second = await dispatcher.DispatchAsync(new Inner(), context, CancellationToken.None);

		first.Succeeded.ShouldBeTrue(first.ErrorMessage);
		second.Succeeded.ShouldBeTrue(second.ErrorMessage);
		seen.InnerRuns.ShouldBe(2);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task AllowAHandlerToDispatchAFollowUpOnAChildContext(bool throughMiddleware)
	{
		// LIVENESS partner: the alternative the refusal names must itself work from inside a handler.
		using var provider = Build(throughMiddleware);
		using var scope = provider.CreateScope();
		var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
		var seen = provider.GetRequiredService<Seen>();

		var result = await dispatcher.DispatchAsync(new OuterUsingAChild(), new MessageContext { CorrelationId = "c-1" }, CancellationToken.None);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		seen.Refusal.ShouldBeNull();
		seen.InnerRuns.ShouldBe(1);
	}

	private static ServiceProvider Build(bool throughMiddleware)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(dispatch =>
		{
			if (throughMiddleware)
			{
				_ = dispatch.UseMiddleware<ANestedDispatchInheritsItsParentOnEveryHandlerShapeShould.PassThroughMiddleware>();
			}
		});
		_ = services.AddMessageContextAccessor();
		_ = services.AddSingleton<Seen>();
		_ = services.AddActionHandler<Outer, OuterHandler>();
		_ = services.AddActionHandler<OuterUsingAChild, OuterUsingAChildHandler>();
		_ = services.AddActionHandler<Inner, InnerHandler>();
		return services.BuildServiceProvider();
	}

	internal sealed class Seen
	{
		public Exception? Refusal { get; set; }

		public object? MessageAfter { get; set; }

		public int InnerRuns { get; set; }

		public bool InnerRan => InnerRuns > 0;
	}

	internal sealed class Outer : IDispatchAction;

	internal sealed class OuterUsingAChild : IDispatchAction;

	internal sealed class Inner : IDispatchAction;

	internal sealed class OuterHandler(IDispatcher dispatcher, IMessageContextAccessor accessor, Seen seen) : IActionHandler<Outer>
	{
		public async ValueTask HandleAsync(Outer action, IMessageContext messageContext, CancellationToken cancellationToken)
		{
			var context = accessor.MessageContext!;
			try
			{
				_ = await dispatcher.DispatchAsync(new Inner(), context, cancellationToken).ConfigureAwait(false);
			}
			catch (InvalidOperationException refusal)
			{
				seen.Refusal = refusal;
			}

			seen.MessageAfter = context.Message;
		}
	}

	internal sealed class OuterUsingAChildHandler(IDispatcher dispatcher, IMessageContextAccessor accessor, Seen seen)
		: IActionHandler<OuterUsingAChild>
	{
		public async ValueTask HandleAsync(OuterUsingAChild action, IMessageContext context, CancellationToken cancellationToken)
		{
			try
			{
				_ = await dispatcher
					.DispatchAsync(new Inner(), accessor.MessageContext!.CreateChildContext(), cancellationToken)
					.ConfigureAwait(false);
			}
			catch (InvalidOperationException refusal)
			{
				seen.Refusal = refusal;
			}
		}
	}

	internal sealed class InnerHandler(Seen seen) : IActionHandler<Inner>
	{
		public ValueTask HandleAsync(Inner action, IMessageContext context, CancellationToken cancellationToken)
		{
			seen.InnerRuns++;
			return ValueTask.CompletedTask;
		}
	}
}
