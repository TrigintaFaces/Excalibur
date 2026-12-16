// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Tests.Helpers;

using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Configuration;

/// <summary>
/// A handler that is shared across dispatches AND receives the message context is refused, however its
/// sharing was arranged.
/// </summary>
/// <remarks>
/// <para>
/// The context is per-message state. One instance shared by every dispatch holds whichever dispatch wrote
/// last, so concurrent dispatches read each other's tenant and correlation id — a cross-request data leak
/// that produces no error and no log line. Registration refuses the combination rather than letting it run.
/// </para>
/// <para>
/// THE REFUSAL HAS TO READ THE DESCRIPTOR THE DISPATCH PATH READS. It collected its candidates only from
/// descriptors whose service type is a handler INTERFACE, while activation resolves the CONCRETE type. So a
/// handler shared by a concrete registration — <c>AddSingleton&lt;THandler&gt;()</c> — was shared in fact and
/// invisible to the guard, which is the dangerous direction: a MISSED refusal is silent, where a spurious
/// one is loud and immediately obvious.
/// </para>
/// <para>
/// Both arms matter. The safety arm proves the forbidden arrangement is refused; the liveness arm proves a
/// legitimate one still starts, because a guard that refused everything would satisfy the first and ship a
/// framework nobody can configure.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class TheSharedContextRefusalSeesTheConcreteRegistrationShould
{
	[Fact]
	public void RefuseAHandlerSharedByItsConcreteRegistration()
	{
		// The sharing is arranged on the CONCRETE descriptor and the interface descriptor keeps the default
		// transient lifetime, so a guard reading only the interface sees nothing to refuse -- while the
		// dispatch path, which resolves the concrete type, gets one shared instance.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<ContextAwareHandler>();
		_ = services.AddDispatch();
		_ = services.AddActionHandler<Probe, int, ContextAwareHandler>();
		HandlerCompositionIsolation.RetainHandlerContracts(services, typeof(IActionHandler<Probe, int>));

		var failure = Should.Throw<InvalidOperationException>(() =>
		{
			using var provider = services.BuildServiceProvider();
			_ = provider.GetRequiredService<IDispatcher>();
		});

		// The refusal must NAME the handler whose arrangement is unsafe -- a consumer cannot act on a
		// message that does not say which registration to change.
		failure.Message.ShouldContain(nameof(ContextAwareHandler));
	}

	[Fact]
	public void RefuseAHandlerSharedByItsInterfaceRegistration()
	{
		// The arrangement the guard already caught. Kept so a fix that moved the check to the concrete
		// descriptor cannot quietly stop covering this one.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch();
		_ = services.AddActionHandler<Probe, int, ContextAwareHandler>(ServiceLifetime.Singleton);
		HandlerCompositionIsolation.RetainHandlerContracts(services, typeof(IActionHandler<Probe, int>));

		_ = Should.Throw<InvalidOperationException>(() =>
		{
			using var provider = services.BuildServiceProvider();
			_ = provider.GetRequiredService<IDispatcher>();
		});
	}

	[Fact]
	public void RefuseAHandlerSharedByASingletonFactory()
	{
		// A FACTORY has no implementation type, so a predicate keyed on "implementation type IS the service
		// type" excludes it -- while a Singleton factory yields exactly one instance per container, which is
		// the same sharing by a different route. AddSingleton<T>(sp => ...) is an ordinary registration shape
		// for a handler that needs something constructed by hand, so this is reachable, not exotic.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(_ => new ContextAwareHandler());
		_ = services.AddDispatch();
		_ = services.AddActionHandler<Probe, int, ContextAwareHandler>();
		HandlerCompositionIsolation.RetainHandlerContracts(services, typeof(IActionHandler<Probe, int>));

		var failure = Should.Throw<InvalidOperationException>(() =>
		{
			using var provider = services.BuildServiceProvider();
			_ = provider.GetRequiredService<IDispatcher>();
		});

		failure.Message.ShouldContain(nameof(ContextAwareHandler));
	}

	[Fact]
	public void RefuseAHandlerSharedUnderADifferentImplementationType()
	{
		// Resolving the handler type yields one shared instance of a DERIVED type. Sharing is a property of
		// the lifetime, not of whether the two type arguments happen to match.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<ContextAwareHandler, DerivedContextAwareHandler>();
		_ = services.AddDispatch();
		_ = services.AddActionHandler<Probe, int, ContextAwareHandler>();
		HandlerCompositionIsolation.RetainHandlerContracts(services, typeof(IActionHandler<Probe, int>));

		var failure = Should.Throw<InvalidOperationException>(() =>
		{
			using var provider = services.BuildServiceProvider();
			_ = provider.GetRequiredService<IDispatcher>();
		});

		failure.Message.ShouldContain(nameof(ContextAwareHandler));
	}

	[Fact]
	public void StartNormallyForAContextAwareHandlerThatIsNotShared()
	{
		// LIVENESS. Transient is the discovery default, so this is the ordinary case: a context-aware handler
		// gets a fresh instance per dispatch and nothing is unsafe about it.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch();
		_ = services.AddActionHandler<Probe, int, ContextAwareHandler>(ServiceLifetime.Transient);
		HandlerCompositionIsolation.RetainHandlerContracts(services, typeof(IActionHandler<Probe, int>));

		using var provider = services.BuildServiceProvider();
		provider.GetRequiredService<IDispatcher>().ShouldNotBeNull(
			"a context-aware handler that is not shared must start normally");
	}

	[Fact]
	public void StartNormallyForASharedHandlerThatNeverReceivesTheContext()
	{
		// LIVENESS, the other half. Sharing is only unsafe in combination with receiving the context, so a
		// plain shared handler must not be refused -- sharing a stateless handler is the thing promotion
		// exists to do.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<PlainHandler>();
		_ = services.AddDispatch();
		_ = services.AddActionHandler<Plain, int, PlainHandler>();
		HandlerCompositionIsolation.RetainHandlerContracts(services, typeof(IActionHandler<Plain, int>));

		using var provider = services.BuildServiceProvider();
		provider.GetRequiredService<IDispatcher>().ShouldNotBeNull(
			"a shared handler that never receives the context is a legitimate arrangement");
	}

	internal sealed class Probe(int value) : IDispatchAction<int>
	{
		internal int Value { get; } = value;
	}

	internal class ContextAwareHandler : IActionHandler<Probe, int>, IMessageContextAware
	{
		private IMessageContext? _context;

		// The context is written INTO the handler, once per dispatch. On one shared instance that is the
		// whole hazard: whichever dispatch wrote last is what every concurrent dispatch then reads.
		public void SetContext(IMessageContext context) => _context = context;

		internal IMessageContext? Received() => _context;

		public ValueTask<int> HandleAsync(Probe action, IMessageContext context, CancellationToken cancellationToken) =>
			new(action.Value * 2);
	}

	internal class DerivedContextAwareHandler : ContextAwareHandler;

	internal sealed class Counted(int value) : IDispatchAction<int>
	{
		internal int Value { get; } = value;
	}

	internal sealed class CountingHandler : IActionHandler<Counted, int>
	{
		internal static int Constructions;

		public CountingHandler() => Interlocked.Increment(ref Constructions);

		public ValueTask<int> HandleAsync(Counted action, IMessageContext context, CancellationToken cancellationToken) =>
			new(action.Value);
	}

	internal sealed class Plain(int seed) : IDispatchAction<int>
	{
		internal int Value { get; } = seed;
	}

	internal sealed class PlainHandler : IActionHandler<Plain, int>
	{
		public ValueTask<int> HandleAsync(Plain action, IMessageContext context, CancellationToken cancellationToken) =>
			new(action.Value);
	}
}
