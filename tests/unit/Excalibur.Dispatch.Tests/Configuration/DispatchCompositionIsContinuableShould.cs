// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Middleware;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Configuration;

/// <summary>
/// A dispatch composition must stay continuable after the call that started it returns.
/// </summary>
/// <remarks>
/// The configuration a builder accumulates used to live in that builder's own fields, while the pipeline
/// registered in the container read the fields of the FIRST builder. So configuration applied afterwards --
/// by a chained call, or by any code that obtained a builder over the same service collection a second time
/// -- accumulated into objects nothing resolved. It did not throw and it did not log; the middleware simply
/// never ran. These arms pin the fix and the fast path it must not cost.
/// </remarks>
public sealed class DispatchCompositionIsContinuableShould
{
	private static int ConfiguredMiddlewareCount(IDispatcher dispatcher)
	{
		var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
		var invoker = dispatcher.GetType().GetField("_concreteMiddlewareInvoker", flags)?.GetValue(dispatcher);
		var count = invoker?.GetType().GetField("_middlewareCount", flags)?.GetValue(invoker);

		count.ShouldNotBeNull("the invoker's middleware count is the observable this test reads; if the field "
			+ "was renamed the arms below would silently stop measuring anything");

		return (int)count;
	}

	[Fact]
	public void ApplyMiddlewareConfiguredAfterAddDispatchReturns()
	{
		// SAFETY. This is the arm that was RED: the count was 0 because the second builder accumulated
		// into its own list while the registered pipeline read the first builder's.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static _ => { });

		using (var continued = new DispatchBuilder(services))
		{
			_ = continued.UseMiddleware<ProbeMiddleware>();
		}

		using var provider = services.BuildServiceProvider();

		ConfiguredMiddlewareCount(provider.GetRequiredService<IDispatcher>()).ShouldBe(
			1,
			"middleware configured after AddDispatch returned must reach the pipeline; a 0 here means the "
			+ "composition was silently discarded, which is how this defect presented");
	}

	[Fact]
	public void ApplyMiddlewareChainedDirectlyOffTheReturnedBuilder()
	{
		// The point of the whole change: AddDispatch hands back the builder, so a component is configured by
		// chaining rather than by minting another top-level AddDispatchXxx extension on IServiceCollection.
		var services = new ServiceCollection();
		_ = services.AddLogging();

		_ = services.AddDispatch(static _ => { }).UseMiddleware<ProbeMiddleware>();

		using var provider = services.BuildServiceProvider();

		ConfiguredMiddlewareCount(provider.GetRequiredService<IDispatcher>()).ShouldBe(1);
	}

	[Fact]
	public void ApplyMiddlewareConfiguredInsideTheConfigureAction()
	{
		// The already-supported path. It shares the state plumbing, so it is pinned alongside.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static d => d.UseMiddleware<ProbeMiddleware>());

		using var provider = services.BuildServiceProvider();

		ConfiguredMiddlewareCount(provider.GetRequiredService<IDispatcher>()).ShouldBe(1);
	}

	[Fact]
	public void StillConfigureNoMiddlewareWhenTheConsumerConfiguredNone()
	{
		// LIVENESS. Without this arm, sharing state in a way that leaked middleware into every composition
		// would satisfy the safety arm above while destroying the no-middleware fast path.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static _ => { });

		using var provider = services.BuildServiceProvider();

		ConfiguredMiddlewareCount(provider.GetRequiredService<IDispatcher>()).ShouldBe(
			0,
			"a consumer who configured no middleware must still get the empty pipeline");
	}

	[Fact]
	public void ApplyBothConfiguresWhenTwoIndependentCallersEachConfigureDispatch()
	{
		// SAFETY, and the one a consumer cannot see going wrong. Two independently-authored libraries may
		// each call AddDispatch(configure) on one collection -- neither knows about the other -- and both
		// must take effect. Microsoft's equivalent accumulates: two calls to Configure<TOptions> both
		// apply. A dropped configure is frequently a security control, and it would be dropped with no
		// error and no log.
		var services = new ServiceCollection();
		_ = services.AddLogging();

		_ = services.AddDispatch(static d => d.UseMiddleware<ProbeMiddleware>());
		_ = services.AddDispatch(static d => d.UseMiddleware<SecondProbeMiddleware>());

		using var provider = services.BuildServiceProvider();

		ConfiguredMiddlewareCount(provider.GetRequiredService<IDispatcher>()).ShouldBe(
			2,
			"both AddDispatch(configure) calls must reach the materialised pipeline; a 1 here means the "
			+ "second caller's middleware was silently discarded");

		// The descriptors must exist too, or the pipeline names a middleware the container cannot build.
		_ = provider.GetRequiredService<ProbeMiddleware>();
		_ = provider.GetRequiredService<SecondProbeMiddleware>();
	}

	[Fact]
	public void SeatOneMiddlewareWhenTheSameConfigureActionRunsTwice()
	{
		// LIVENESS for the arm above, and the shape our own shipped conformance kit drives:
		// MinimalWiringConformanceTestKit<T>.ExecuteIdempotenceGate invokes a consumer's WHOLE
		// registration action twice to prove calling it twice is safe. An accumulate that is not
		// deduplicating satisfies the safety arm and doubles the pipeline here -- and a doubled
		// short-circuiting middleware is a defect, not a preference: a second inbox pass sees the message
		// its own first pass admitted, calls it a duplicate, and suppresses the handler.
		var services = new ServiceCollection();
		_ = services.AddLogging();

		static void Register(IServiceCollection s) =>
			_ = s.AddDispatch(static d => d.UseMiddleware<ProbeMiddleware>());

		Register(services);
		Register(services);

		using var provider = services.BuildServiceProvider();

		ConfiguredMiddlewareCount(provider.GetRequiredService<IDispatcher>()).ShouldBe(
			1,
			"replaying one registration action must seat the middleware once, not twice");
	}

	[Fact]
	public void PromoteStatelessHandlersWhenTheSecondConfigureIsTheOneThatOptsIn()
	{
		// The promotion reads the handler set and the options as they stand when it runs, so it is the
		// one Build() step that must run on a REPEAT call rather than be skipped with the rest. A
		// consumer whose second AddDispatch(configure) carries the opt-in -- or registers the handlers it
		// applies to -- otherwise gets no promotion and nothing says why.
		if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
		{
			// The analyzer declines to prove statelessness without complete reflection metadata, so under
			// AOT there is no promotion to observe and this arm would assert nothing. Say so rather than
			// passing: a not-exercised arm is not a pass.
			Assert.Skip("handler promotion is not attempted where reflection metadata is incomplete");
		}

		var services = new ServiceCollection();
		_ = services.AddLogging();

		_ = services.AddDispatch(static d =>
			d.Services.AddTransient<IActionHandler<ProbeAction>, ProbeActionHandler>());
		_ = services.AddDispatch(static d =>
			d.WithOptions(static o => o.CrossCutting.Performance.AutoPromoteStatelessHandlersToSingleton = true));

		var descriptor = services.LastOrDefault(static d => d.ServiceType == typeof(IActionHandler<ProbeAction>));
		_ = descriptor.ShouldNotBeNull("the handler registered by the first configure must still be present");

		descriptor.Lifetime.ShouldBe(
			ServiceLifetime.Singleton,
			"the opt-in arrived on the second AddDispatch(configure); promotion must still be applied");
	}

	[Fact]
	public void ResolveTheSameTransportBindingRegistryTheBuilderConfigures()
	{
		// The same root cause seen from the transport side, and it has to be measured on the REAL path.
		// AddDispatchPipeline TryAdd-registers TransportBindingRegistry as a TYPE, which makes the builder's
		// TryAddSingleton of its own instance a no-op, so the container activated a SECOND empty registry.
		// A binding registered through the builder then resolved from nothing -- and a binding that resolves
		// from nothing does not fail, it simply never matches.
		//
		// Note what this arm must NOT do: constructing a bare DispatchBuilder skips AddDispatchPipeline, so
		// no type registration exists, the instance registration succeeds, and the arm passes against the
		// defect. It has to go through AddDispatch.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static _ => { });

		var builderSide = DispatchBuilderState.GetOrAdd(services).BindingRegistry;
		builderSide.RegisterPendingTransportReference("probe-transport");

		using var provider = services.BuildServiceProvider();
		var resolved = provider.GetRequiredService<TransportBindingRegistry>();

		resolved.GetPendingTransportReferences().ShouldContain(
			"probe-transport",
			"the registry the container serves must be the one the builder configures; if it is a second "
			+ "instance every builder-registered binding is invisible to whatever resolves it");
	}

	private sealed class ProbeMiddleware : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => null;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message,
			IMessageContext context,
			DispatchRequestDelegate next,
			CancellationToken cancellationToken) => next(message, context, cancellationToken);
	}

	private sealed record ProbeAction : IDispatchAction;

	/// <summary>
	///     Stateless by construction -- no fields -- which is what makes it eligible for promotion.
	/// </summary>
	private sealed class ProbeActionHandler : IActionHandler<ProbeAction>
	{
		public ValueTask HandleAsync(ProbeAction action, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;
	}

	/// <summary>
	///     A distinct type, so that two configures contributing different middleware is distinguishable
	///     from one configure contributing the same middleware twice. One probe type cannot tell those
	///     apart, because the global set deduplicates by concrete type.
	/// </summary>
	private sealed class SecondProbeMiddleware : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => null;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message,
			IMessageContext context,
			DispatchRequestDelegate next,
			CancellationToken cancellationToken) => next(message, context, cancellationToken);
	}
}
