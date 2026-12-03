// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A message dispatched from inside a handler is a child of the message that handler is processing,
/// whatever kind of handler it is and however it is registered.
/// </summary>
/// <remarks>
/// <para>
/// The property is over what the CHILD observes. Handlers that differ only in kind, return type or lifetime
/// must produce children with the same lineage; a consumer cannot be expected to know that returning an
/// <c>int</c>, or registering a handler <c>Singleton</c>, severs it.
/// </para>
/// <para>
/// A handler dispatches its follow-up through the context it was handed, with
/// <c>context.CreateChildContext()</c>. That works on every host, and the main theory runs on one that has
/// NOT registered the ambient accessor, so nothing but the passed context can be carrying the lineage. A
/// smaller theory keeps the other route honest: with the accessor registered, a dispatch that names no context
/// is still a child. A third states what that same call means without the accessor: a new root.
/// </para>
/// <para>
/// Each case asserts that the nested handler ran before asserting what it saw, so a case cannot pass
/// because the child was never dispatched. Each case asserts correlation, causation, tenant and user
/// separately: they travel on one context today, and an implementation that carried only some of them
/// would be a different defect with the same symptom.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class ANestedDispatchInheritsItsParentOnEveryHandlerShapeShould
{
	private const string ParentCorrelation = "parent-correlation";
	private const string ParentTenant = "tenant-a";
	private const string ParentUser = "user-1";

	public enum OuterShape
	{
		ActionWithResponse,
		ActionWithoutResponse,
		Event,

		/// <summary>
		/// An action that returns a value, dispatched through the overload that does not name the response
		/// type. Same handler as <see cref="ActionWithResponse"/>, different terminal paths.
		/// </summary>
		ActionWithResponseDispatchedUntyped,
	}

	public static TheoryData<OuterShape, ServiceLifetime, bool> EveryShapeLifetimeAndPipeline()
	{
		// The third axis matters as much as the first two: a host with any middleware seated dispatches
		// through a different terminal path from one with none, and each path publishes on its own.
		var data = new TheoryData<OuterShape, ServiceLifetime, bool>();
		foreach (var shape in Enum.GetValues<OuterShape>())
		{
			foreach (var lifetime in Enum.GetValues<ServiceLifetime>())
			{
				data.Add(shape, lifetime, false);
				data.Add(shape, lifetime, true);
			}
		}

		return data;
	}

	[Theory]
	[MemberData(nameof(EveryShapeLifetimeAndPipeline))]
	public async Task GiveTheChildItsParentsLineage(OuterShape shape, ServiceLifetime lifetime, bool throughMiddleware)
	{
		using var provider = Build(lifetime, throughMiddleware, withAccessor: false, throughThePassedContext: true);
		provider.GetService<IMessageContextAccessor>().ShouldBeNull("this theory must run on a host with no ambient context");

		await DispatchOuterAndAssertTheChildIsItsChild(provider, shape);
	}

	public static TheoryData<OuterShape, bool> EveryShapeAndPipeline()
	{
		var data = new TheoryData<OuterShape, bool>();
		foreach (var shape in Enum.GetValues<OuterShape>())
		{
			data.Add(shape, false);
			data.Add(shape, true);
		}

		return data;
	}

	[Theory]
	[MemberData(nameof(EveryShapeAndPipeline))]
	public async Task GiveAContextFreeNestedDispatchItsParentsLineageWhenTheAccessorIsRegistered(OuterShape shape, bool throughMiddleware)
	{
		using var provider = Build(ServiceLifetime.Transient, throughMiddleware, withAccessor: true, throughThePassedContext: false);

		await DispatchOuterAndAssertTheChildIsItsChild(provider, shape);
	}

	[Theory]
	[MemberData(nameof(EveryShapeAndPipeline))]
	public async Task StartANewRootForAContextFreeNestedDispatchWithoutTheAccessor(OuterShape shape, bool throughMiddleware)
	{
		// What the call means on a default host: there is no ambient context to consult, so it is a root,
		// exactly as the same call from a controller would be. The handler has to pass its context to get a child.
		using var provider = Build(ServiceLifetime.Transient, throughMiddleware, withAccessor: false, throughThePassedContext: false);

		(await DispatchOuter(provider, shape)).ShouldBeTrue();

		var probe = provider.GetRequiredService<Probe>();
		probe.ChildRan.ShouldBeTrue("the nested dispatch must reach its handler, or the assertions below are vacuous");
		probe.ChildCorrelation.ShouldNotBe(ParentCorrelation);
		probe.ChildCausation.ShouldNotBe(probe.OuterMessageId);
		probe.ChildTenant.ShouldBeNull();
		probe.ChildUser.ShouldBeNull();
	}

	private static async Task DispatchOuterAndAssertTheChildIsItsChild(ServiceProvider provider, OuterShape shape)
	{
		(await DispatchOuter(provider, shape)).ShouldBeTrue();

		var probe = provider.GetRequiredService<Probe>();
		probe.ChildRan.ShouldBeTrue("the nested dispatch must reach its handler, or the assertions below are vacuous");
		probe.OuterMessageId.ShouldNotBeNullOrEmpty("the outer handler must have observed its own message id");

		probe.ChildCorrelation.ShouldBe(ParentCorrelation);
		probe.ChildCausation.ShouldBe(probe.OuterMessageId, "a child is caused by the message whose handler dispatched it");
		probe.ChildMessageId.ShouldNotBe(probe.OuterMessageId, "a child is a new message, not the parent again");
		probe.ChildTenant.ShouldBe(ParentTenant);
		probe.ChildUser.ShouldBe(ParentUser);
	}

	private static async Task<bool> DispatchOuter(ServiceProvider provider, OuterShape shape)
	{
		using var scope = provider.CreateScope();
		var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();

		var parent = new MessageContext { CorrelationId = ParentCorrelation };
		var identity = parent.GetOrCreateIdentityFeature();
		identity.TenantId = ParentTenant;
		identity.UserId = ParentUser;

		return shape switch
		{
			OuterShape.ActionWithResponse =>
				(await dispatcher.DispatchAsync<OuterWithResponse, int>(new OuterWithResponse(), parent, CancellationToken.None)
					.ConfigureAwait(false)).Succeeded,
			OuterShape.ActionWithoutResponse =>
				(await dispatcher.DispatchAsync(new OuterWithoutResponse(), parent, CancellationToken.None)
					.ConfigureAwait(false)).Succeeded,
			OuterShape.Event =>
				(await dispatcher.DispatchAsync(new OuterEvent(), parent, CancellationToken.None)
					.ConfigureAwait(false)).Succeeded,
			OuterShape.ActionWithResponseDispatchedUntyped =>
				(await dispatcher.DispatchAsync(new OuterWithResponse(), parent, CancellationToken.None)
					.ConfigureAwait(false)).Succeeded,
			_ => throw new ArgumentOutOfRangeException(nameof(shape)),
		};

	}

	private static ServiceProvider Build(ServiceLifetime lifetime, bool throughMiddleware, bool withAccessor, bool throughThePassedContext)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(dispatch =>
		{
			if (throughMiddleware)
			{
				_ = dispatch.UseMiddleware<PassThroughMiddleware>();
			}
		});
		if (withAccessor)
		{
			_ = services.AddMessageContextAccessor();
		}

		_ = services.AddSingleton(new Probe { ThroughThePassedContext = throughThePassedContext });
		_ = services.AddActionHandler<OuterWithResponse, int, OuterWithResponseHandler>(lifetime);
		_ = services.AddActionHandler<OuterWithoutResponse, OuterWithoutResponseHandler>(lifetime);
		_ = services.AddEventHandler<OuterEvent, OuterEventHandler>(lifetime);
		_ = services.AddActionHandler<Child, ChildHandler>();
		return services.BuildServiceProvider();
	}

	// Does nothing but exist: its presence is what moves a dispatch onto the pipeline path.
	internal sealed class PassThroughMiddleware : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message,
			IMessageContext context,
			DispatchRequestDelegate nextDelegate,
			CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(nextDelegate);
			return nextDelegate(message, context, cancellationToken);
		}
	}

	internal sealed class Probe
	{
		internal bool ThroughThePassedContext { get; init; }

		// The follow-up dispatch every outer handler makes: through the context it was handed, or naming none.
		internal ValueTask<IMessageResult> DispatchChild(IDispatcher dispatcher, IMessageContext context, CancellationToken cancellationToken)
		{
			OuterMessageId = context.MessageId;
			return ThroughThePassedContext
				? dispatcher.DispatchAsync(new Child(), context.CreateChildContext(), cancellationToken)
				: dispatcher.DispatchAsync(new Child(), cancellationToken);
		}

		internal string? OuterMessageId { get; set; }

		internal bool ChildRan { get; set; }

		internal string? ChildMessageId { get; set; }

		internal string? ChildCorrelation { get; set; }

		internal string? ChildCausation { get; set; }

		internal string? ChildTenant { get; set; }

		internal string? ChildUser { get; set; }
	}

	internal sealed class OuterWithResponse : IDispatchAction<int>;

	internal sealed class OuterWithoutResponse : IDispatchAction;

	internal sealed class OuterEvent : IDispatchEvent;

	internal sealed class Child : IDispatchAction;

	internal sealed class OuterWithResponseHandler(IDispatcher dispatcher, Probe probe)
		: IActionHandler<OuterWithResponse, int>
	{
		public async ValueTask<int> HandleAsync(OuterWithResponse action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = await probe.DispatchChild(dispatcher, context, cancellationToken).ConfigureAwait(false);
			return 1;
		}
	}

	internal sealed class OuterWithoutResponseHandler(IDispatcher dispatcher, Probe probe)
		: IActionHandler<OuterWithoutResponse>
	{
		public async ValueTask HandleAsync(OuterWithoutResponse action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = await probe.DispatchChild(dispatcher, context, cancellationToken).ConfigureAwait(false);
		}
	}

	internal sealed class OuterEventHandler(IDispatcher dispatcher, Probe probe) : IEventHandler<OuterEvent>
	{
		public async ValueTask HandleAsync(OuterEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = await probe.DispatchChild(dispatcher, context, cancellationToken).ConfigureAwait(false);
		}
	}

	internal sealed class ChildHandler(Probe probe) : IActionHandler<Child>
	{
		public ValueTask HandleAsync(Child action, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.ChildRan = true;
			probe.ChildMessageId = context.MessageId;
			probe.ChildCorrelation = context.CorrelationId;
			probe.ChildCausation = context.CausationId;
			probe.ChildTenant = context.GetTenantId();
			probe.ChildUser = context.GetUserId();
			return ValueTask.CompletedTask;
		}
	}
}
