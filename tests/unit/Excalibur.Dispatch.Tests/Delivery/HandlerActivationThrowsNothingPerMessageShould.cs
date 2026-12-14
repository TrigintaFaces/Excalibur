// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Tests.Helpers;

using System.Runtime.ExceptionServices;

using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A context built without a service provider is activated from the root without throwing, and a context
/// that carries a provider of its own has that provider attempted first.
/// </summary>
/// <remarks>
/// <para>
/// A dispatch carries a context, and that context may carry its own <see cref="IServiceProvider"/> — a web
/// host's request services, for instance. The handler might be registered there, or only in the root. The
/// activation path goes straight to the root only for the placeholder provider a context built without one
/// is given, which it recognises by reference; it does not ask a provider to describe itself.
/// </para>
/// <para>
/// It used to be answered by attempting the activation and catching the failure. That made the common case —
/// a context whose provider holds no handlers — pay an exception object, an interpolated message naming the
/// handler type, and a stack-trace capture ON EVERY MESSAGE. Measured before the fix: 100 dispatches threw
/// exactly 100 <see cref="InvalidOperationException"/>, and the dispatch allocated 1200 B against 160 B.
/// </para>
/// <para>
/// THE COUNTER IS THE ASSERTION, not the byte count. A byte count cannot distinguish "we stopped throwing"
/// from "the exception got cheaper", and it moves for unrelated reasons.
/// <see cref="AppDomain.FirstChanceException"/> sees a throw even when a filter catches it, which is the only
/// way to observe this from outside.
/// </para>
/// <para>
/// THE HANDLER HERE IS TRANSIENT ON PURPOSE. A Singleton handler is activated once and cached, so it never
/// reaches the activation path at all and this arm would pass against the defect. Transient is also the
/// discovery default, so it is what a consumer who says nothing actually gets.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class HandlerActivationThrowsNothingPerMessageShould
{
	[Fact]
	public async Task ThrowNothingWhenTheContextProviderHoldsNoHandlers()
	{
		using var provider = Build(ServiceLifetime.Transient);
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		// The parameterless constructor supplies a shared provider that resolves nothing, which is exactly
		// the shape a consumer gets by default.
		var context = new MessageContext();
		await Warm(dispatcher, context).ConfigureAwait(false);

		var (thrown, kinds) = await CountThrowsAsync(
			() => dispatcher.DispatchAsync<Probe, int>(new Probe(1), context, CancellationToken.None), 100).ConfigureAwait(false);

		thrown.ShouldBe(
			0,
			$"a context built without a provider must be activated from the root without a throw; saw [{string.Join(",", kinds)}]");
	}

	[Fact]
	public async Task StillDispatchCorrectlyWhileThrowingNothing()
	{
		// The liveness half. An activation path that refused everything would also throw nothing.
		using var provider = Build(ServiceLifetime.Transient);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext();

		var result = await dispatcher
			.DispatchAsync<Probe, int>(new Probe(21), context, CancellationToken.None)
			.ConfigureAwait(false);

		result.Succeeded.ShouldBeTrue();
		result.ReturnValue.ShouldBe(42);
	}

	[Fact]
	public async Task ActivateFromTheContextProviderWhenItIsTheOneHoldingTheHandler()
	{
		// NON-INTERFERENCE, and the arm that keeps the fix honest: the cheap answer must not become "always
		// use the root". Two things make it bind. The container validates scopes, so the root REFUSES a
		// scoped handler ("Cannot resolve scoped service ... from root provider"); without validation the
		// root resolves it quietly and an always-the-root activation passes. And the handler's scoped
		// dependency must be the very instance the context's scope hands out, which no other provider has.
		using var provider = Build(ServiceLifetime.Scoped, validateScopes: true);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		using var scope = provider.CreateScope();
		var context = new MessageContext(new ScopedProbe(5), scope.ServiceProvider);

		var result = await dispatcher
			.DispatchAsync<ScopedProbe, int>(new ScopedProbe(5), context, CancellationToken.None)
			.ConfigureAwait(false);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		result.ReturnValue.ShouldBe(10);
		provider.GetRequiredService<Seen>().Dependency
			.ShouldBeSameAs(scope.ServiceProvider.GetRequiredService<ScopedDependency>());
	}

	[Fact]
	public async Task ActivateFromAProviderThatSaysServiceProviderIsNotAService()
	{
		// What a provider answers about IServiceProvider says nothing about whether it holds the handler. A
		// container is free to answer false and still own every registration; diverting it to the root would
		// activate the handler from the wrong container, with no error.
		//
		// The provider here hands out its OWN handler instance, which triples where the root's doubles, so the
		// response says which provider activated it.
		using var provider = Build(ServiceLifetime.Transient);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var custom = new AnswersFalseProvider(new ProbeHandler { Factor = 3 });
		var context = new MessageContext(new Probe(7), custom);

		var result = await dispatcher
			.DispatchAsync<Probe, int>(new Probe(7), context, CancellationToken.None)
			.ConfigureAwait(false);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		result.ReturnValue.ShouldBe(21, "the handler was activated from the root, not from the context's provider");
	}

	[Fact]
	public async Task ThrowNothingWhenARealScopeHoldsTheHandler()
	{
		// The other common shape: a host's request scope, which does hold the handler.
		using var provider = Build(ServiceLifetime.Scoped, validateScopes: true);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		using var scope = provider.CreateScope();
		var context = new MessageContext(new ScopedProbe(1), scope.ServiceProvider);
		ValueTask<MessageResult<int>> Dispatch() =>
			dispatcher.DispatchAsync<ScopedProbe, int>(new ScopedProbe(1), context, CancellationToken.None);
		for (var i = 0; i < 20; i++)
		{
			(await Dispatch().ConfigureAwait(false)).Succeeded.ShouldBeTrue();
		}

		var (thrown, kinds) = await CountThrowsAsync(Dispatch, 100).ConfigureAwait(false);

		thrown.ShouldBe(0, $"saw [{string.Join(",", kinds)}]");
	}

	[Fact]
	public async Task FallBackToTheRootForAProviderThatCannotBeAsked()
	{
		// A consumer's provider that holds nothing is attempted and the root is the fallback, so it must still
		// resolve. It is the only path left that may throw, and it is never the framework's own placeholder.
		using var provider = Build(ServiceLifetime.Transient);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext(new Probe(7), new UnaskableProvider());

		var result = await dispatcher
			.DispatchAsync<Probe, int>(new Probe(7), context, CancellationToken.None)
			.ConfigureAwait(false);

		result.Succeeded.ShouldBeTrue("an unaskable provider must still fall back to the root");
		result.ReturnValue.ShouldBe(14);
	}

	[Fact]
	public async Task ThrowNothingForAMessageReceivedThroughTheInMemoryTransport()
	{
		// The adapter builds the context itself. It has no provider to give it, so it must hand over the
		// placeholder activation recognises, not a look-alike that costs a throw and a catch per message.
		using var provider = Build(ServiceLifetime.Transient);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		await using var adapter = new Excalibur.Dispatch.Transport.InMemoryTransportAdapter(
			Microsoft.Extensions.Logging.Abstractions.NullLogger<Excalibur.Dispatch.Transport.InMemoryTransportAdapter>.Instance);
		await adapter.StartAsync(CancellationToken.None).ConfigureAwait(false);
		for (var i = 0; i < 20; i++)
		{
			(await adapter.ReceiveAsync(new Probe(1), dispatcher, CancellationToken.None).ConfigureAwait(false)).Succeeded.ShouldBeTrue();
		}

		var thrown = 0;
		var kinds = new HashSet<string>(StringComparer.Ordinal);
		void OnThrow(object? sender, FirstChanceExceptionEventArgs args)
		{
			_ = Interlocked.Increment(ref thrown);
			lock (kinds)
			{
				_ = kinds.Add(args.Exception.GetType().Name);
			}
		}

		AppDomain.CurrentDomain.FirstChanceException += OnThrow;
		try
		{
			for (var i = 0; i < 100; i++)
			{
				(await adapter.ReceiveAsync(new Probe(1), dispatcher, CancellationToken.None).ConfigureAwait(false)).Succeeded.ShouldBeTrue();
			}
		}
		finally
		{
			AppDomain.CurrentDomain.FirstChanceException -= OnThrow;
		}

		thrown.ShouldBe(0, $"saw [{string.Join(",", kinds)}]");
	}

	private static async Task Warm(IDispatcher dispatcher, IMessageContext context)
	{
		for (var i = 0; i < 20; i++)
		{
			_ = await dispatcher
				.DispatchAsync<Probe, int>(new Probe(1), context, CancellationToken.None)
				.ConfigureAwait(false);
		}
	}

	private static async Task<(int Thrown, HashSet<string> Kinds)> CountThrowsAsync(
		Func<ValueTask<MessageResult<int>>> dispatch, int dispatches)
	{
		var thrown = 0;
		var kinds = new HashSet<string>(StringComparer.Ordinal);
		void OnThrow(object? sender, FirstChanceExceptionEventArgs args)
		{
			_ = Interlocked.Increment(ref thrown);
			lock (kinds)
			{
				_ = kinds.Add(args.Exception.GetType().Name);
			}
		}

		AppDomain.CurrentDomain.FirstChanceException += OnThrow;
		try
		{
			for (var i = 0; i < dispatches; i++)
			{
				_ = await dispatch().ConfigureAwait(false);
			}
		}
		finally
		{
			AppDomain.CurrentDomain.FirstChanceException -= OnThrow;
		}

		return (thrown, kinds);
	}

	private static ServiceProvider Build(ServiceLifetime lifetime, bool validateScopes = false)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch();

		_ = services.AddActionHandler<Probe, int, ProbeHandler>(lifetime);

		// A BEHAVIOUR IS REQUIRED TO REACH THE PATH UNDER TEST, and leaving it out is how the first version
		// of these arms passed against the defect. A dispatch with no behaviour reaches the handler slot
		// with a NULL context, which takes the no-context activation route and never asks a context provider
		// anything. The behaviour wrapper substitutes the ambient context for that null and passes it
		// inward, which is what makes the activation context-bearing. The behaviour itself adds nothing and
		// is not what is being measured.
		_ = services.AddDispatchBehavior<Probe, int, PassThrough>();

		_ = services.AddSingleton<Seen>();
		_ = services.AddScoped<ScopedDependency>();
		_ = services.AddActionHandler<ScopedProbe, int, ScopedProbeHandler>(lifetime);
		_ = services.AddDispatchBehavior<ScopedProbe, int, ScopedPassThrough>();
		HandlerCompositionIsolation.RetainHandlerContracts(services, typeof(IActionHandler<Probe, int>), typeof(IActionHandler<ScopedProbe, int>));
		return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validateScopes });
	}

	internal sealed class Probe(int value) : IDispatchAction<int>
	{
		internal int Value { get; } = value;
	}

	internal sealed class ProbeHandler : IActionHandler<Probe, int>
	{
		internal int Factor { get; init; } = 2;

		public ValueTask<int> HandleAsync(Probe action, IMessageContext context, CancellationToken cancellationToken) =>
			new(action.Value * Factor);
	}

	internal sealed class PassThrough : IDispatchBehavior<Probe, int>
	{
		public ValueTask<int> HandleAsync(
			Probe message,
			IMessageContext context,
			DispatchActionDelegate<Probe, int> next,
			CancellationToken cancellationToken) => next(message, context, cancellationToken);
	}

	internal sealed class ScopedProbe(int value) : IDispatchAction<int>
	{
		internal int Value { get; } = value;
	}

	internal sealed class ScopedDependency;

	internal sealed class Seen
	{
		internal ScopedDependency? Dependency { get; set; }
	}

	internal sealed class ScopedProbeHandler(ScopedDependency dependency, Seen seen) : IActionHandler<ScopedProbe, int>
	{
		public ValueTask<int> HandleAsync(ScopedProbe action, IMessageContext context, CancellationToken cancellationToken)
		{
			seen.Dependency = dependency;
			return new(action.Value * 2);
		}
	}

	internal sealed class ScopedPassThrough : IDispatchBehavior<ScopedProbe, int>
	{
		public ValueTask<int> HandleAsync(
			ScopedProbe message,
			IMessageContext context,
			DispatchActionDelegate<ScopedProbe, int> next,
			CancellationToken cancellationToken) => next(message, context, cancellationToken);
	}

	private sealed class UnaskableProvider : IServiceProvider
	{
		public object? GetService(Type serviceType) => null;
	}

	/// <summary>
	/// Holds the handler, and answers that <see cref="IServiceProvider"/> is not a service.
	/// </summary>
	private sealed class AnswersFalseProvider(ProbeHandler handler) : IServiceProvider, IServiceProviderIsService
	{
		public object? GetService(Type serviceType) =>
			serviceType == typeof(IServiceProviderIsService) ? this
			: serviceType == typeof(ProbeHandler) ? handler
			: null;

		public bool IsService(Type serviceType) => serviceType == typeof(ProbeHandler);
	}
}
