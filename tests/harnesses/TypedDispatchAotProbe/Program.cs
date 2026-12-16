// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Tests.Harnesses.TypedDispatch.Contracts;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Harnesses.TypedDispatch;

/// <summary>
/// Native AOT probe: messages live in a contracts library with no generator, handlers live here and are
/// registered through the generated AddDiscoveredHandlers. The untyped invoker is replaced by one that
/// throws, so every check below fails if any dispatch falls back to it instead of the generated typed plan.
/// </summary>
internal static class Program
{
	private const int Iterations = 10_000;
	private static int _checks;

	public static async Task<int> Main(string[] args)
	{
		var sinceStart = Stopwatch.StartNew();

		var services = new ServiceCollection();
		_ = services.AddLogging();
		// --measure-only keeps the shipped invoker, so allocations can be compared against a build without the typed plan.
		var measureOnly = args.Contains("--measure-only");
		Check(measureOnly || !RuntimeFeature.IsDynamicCodeSupported, "dynamic code must be disabled; run the published native executable");
		if (!measureOnly)
		{
			_ = services.AddSingleton<IHandlerInvoker, UntypedInvokerTrap>();
		}

		_ = services.AddScoped<RequestScope>();
		_ = services.AddAotEventSerializer(ProbeJsonContext.Default);
		_ = services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());
		_ = services.AddDispatchBehavior<WrappedQuery, int, AddTenBehavior>();
		var registeredAt = sinceStart.Elapsed;
		await using var provider = services.BuildServiceProvider();
		var builtAt = sinceStart.Elapsed;
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var resolvedAt = sinceStart.Elapsed;
		var query = new GetAnswer();
		var ping = new Ping();
		var happened = new Happened();
		var firstContext = new MessageContext();

		var dispatchStartedAt = sinceStart.Elapsed;
		var explicitTyped = await dispatcher.DispatchAsync<GetAnswer, int>(query, firstContext, CancellationToken.None);
		var firstDispatchAt = sinceStart.Elapsed;
		var coldStart = $"cold start: container built {builtAt.TotalMilliseconds:F2} ms after Main; first dispatch completed {firstDispatchAt.TotalMilliseconds:F2} ms after Main ({(firstDispatchAt - builtAt).TotalMilliseconds:F2} ms after the build)";
		Check(explicitTyped.Succeeded && explicitTyped.ReturnValue == 42, $"explicit typed query: {explicitTyped.ErrorMessage}");
		var runtime = RuntimeFeature.IsDynamicCodeSupported ? "JIT" : "native";
		Console.WriteLine(FormattableString.Invariant(
			$"FIRST_DISPATCH|runtime={runtime}|registration_ms={registeredAt.TotalMilliseconds:F6}|build_ms={(builtAt - registeredAt).TotalMilliseconds:F6}|resolve_ms={(resolvedAt - builtAt).TotalMilliseconds:F6}|dispatch_ms={(firstDispatchAt - dispatchStartedAt).TotalMilliseconds:F6}|main_to_result_ms={firstDispatchAt.TotalMilliseconds:F6}|value=42"));
		await Console.Out.FlushAsync().ConfigureAwait(false);
		if (args.Contains("--cold-only"))
		{
			Console.WriteLine("PASS: first typed result validated; cold-only run, full correctness suite not executed");
			return 0;
		}

		// Statically typed as the interface, the call binds to the framework's DispatchAsync<TResponse>(IDispatchAction<TResponse>);
		// GetAnswer is declared in another assembly, so no generated overload can shadow it.
		IDispatchAction<int> asInterface = query;
		var inferred = await dispatcher.DispatchAsync(asInterface, CancellationToken.None);
		Check(inferred.Succeeded && inferred.ReturnValue == 42, $"inferred query across assemblies: {inferred.ErrorMessage}");

		var command = await dispatcher.DispatchAsync(ping, new MessageContext(), CancellationToken.None);
		Check(command.Succeeded && PingHandler.Calls == 1, $"command: {command.ErrorMessage}");

		var published = await dispatcher.DispatchAsync(happened, new MessageContext(), CancellationToken.None);
		Check(published.Succeeded && FirstReaction.Calls == 1 && SecondReaction.Calls == 1, $"event fan-out: {published.ErrorMessage}");

		// A handler that depends on a scoped service is resolved from a DI scope; that path must use the generated
		// typed invoker too, with and without a caller-supplied context.
		var scoped = await dispatcher.DispatchAsync<ScopedQuery, int>(new ScopedQuery(), new MessageContext(), CancellationToken.None);
		Check(scoped.Succeeded && scoped.ReturnValue == 7, $"scoped query: {scoped.ErrorMessage}");
		var scopedNoContext = await dispatcher.DispatchAsync<ScopedQuery, int>(new ScopedQuery(), CancellationToken.None);
		Check(scopedNoContext.Succeeded && scopedNoContext.ReturnValue == 7, $"scoped query without a context: {scopedNoContext.ErrorMessage}");
		var scopedCommand = await dispatcher.DispatchAsync(new ScopedCommand(), new MessageContext(), CancellationToken.None);
		Check(scopedCommand.Succeeded && ScopedCommandHandler.Calls == 1, $"scoped command: {scopedCommand.ErrorMessage}");

		// A typed dispatch behaviour wraps the generated typed invoker, on the typed and the untyped path alike.
		var wrapped = await dispatcher.DispatchAsync<WrappedQuery, int>(new WrappedQuery(), new MessageContext(), CancellationToken.None);
		Check(wrapped.Succeeded && wrapped.ReturnValue == 11, $"typed query through a behaviour: {wrapped.ErrorMessage}");
		var wrappedContext = new MessageContext();
		var wrappedUntyped = await dispatcher.DispatchAsync(new WrappedQuery(), wrappedContext, CancellationToken.None);
		Check(wrappedUntyped.Succeeded && wrappedUntyped.UntypedReturnValue is 11, $"untyped query through a behaviour: {wrappedUntyped.ErrorMessage}");

		var context = new MessageContext();
		for (var i = 0; i < 1_000; i++)
		{
			_ = await dispatcher.DispatchAsync<GetAnswer, int>(query, context, CancellationToken.None);
		}

		var before = GC.GetAllocatedBytesForCurrentThread();
		var timed = Stopwatch.StartNew();
		for (var i = 0; i < Iterations; i++)
		{
			_ = await dispatcher.DispatchAsync<GetAnswer, int>(query, context, CancellationToken.None);
		}

		timed.Stop();
		var perDispatch = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)Iterations;
		var nanosecondsPerDispatch = timed.Elapsed.TotalNanoseconds / Iterations;
		Console.WriteLine(coldStart);
		Console.WriteLine($"{runtime} typed query: {perDispatch:F1} bytes allocated per dispatch over {Iterations} dispatches");
		Console.WriteLine($"{runtime} typed query: {nanosecondsPerDispatch:F1} ns per dispatch (mean of one timed loop of {Iterations}, after 1000 warm-up dispatches)");
		Console.WriteLine(measureOnly ? $"PASS: {_checks} checks (shipped invoker, measurement run)" : $"PASS: {_checks} checks; the untyped invoker was never reached");
		return 0;
	}

	private static void Check(bool condition, string what)
	{
		if (!condition)
		{
			throw new InvalidOperationException("FAILED: " + what);
		}

		_checks++;
	}

	private sealed class UntypedInvokerTrap : IHandlerInvoker
	{
		public Task<object?> InvokeAsync(object handler, IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
			=> throw new InvalidOperationException(
				$"untyped invoker reached for {handler.GetType().Name}: the generated typed plan was not used");
	}
}

internal sealed class GetAnswerHandler : IActionHandler<GetAnswer, int>
{
	public ValueTask<int> HandleAsync(GetAnswer action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(42);
}

internal sealed class PingHandler : IActionHandler<Ping>
{
	public static int Calls;

	public ValueTask HandleAsync(Ping action, IMessageContext context, CancellationToken cancellationToken)
	{
		_ = Interlocked.Increment(ref Calls);
		return ValueTask.CompletedTask;
	}
}

internal sealed class FirstReaction : IEventHandler<Happened>
{
	public static int Calls;

	public ValueTask HandleAsync(Happened eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		_ = Interlocked.Increment(ref Calls);
		return ValueTask.CompletedTask;
	}
}

internal sealed class SecondReaction : IEventHandler<Happened>
{
	public static int Calls;

	public ValueTask HandleAsync(Happened eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		_ = Interlocked.Increment(ref Calls);
		return ValueTask.CompletedTask;
	}
}

internal sealed class WrappedQueryHandler : IActionHandler<WrappedQuery, int>
{
	public ValueTask<int> HandleAsync(WrappedQuery action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(1);
}

internal sealed class AddTenBehavior : IDispatchBehavior<WrappedQuery, int>
{
	public async ValueTask<int> HandleAsync(
		WrappedQuery message,
		IMessageContext context,
		DispatchActionDelegate<WrappedQuery, int> next,
		CancellationToken cancellationToken) => await next(message, context, cancellationToken).ConfigureAwait(false) + 10;
}

internal sealed class RequestScope
{
	public int Value { get; } = 7;
}

internal sealed class ScopedQueryHandler(RequestScope scope) : IActionHandler<ScopedQuery, int>
{
	public ValueTask<int> HandleAsync(ScopedQuery action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(scope.Value);
}

internal sealed class ScopedCommandHandler(RequestScope scope) : IActionHandler<ScopedCommand>
{
	public static int Calls;

	public ValueTask HandleAsync(ScopedCommand action, IMessageContext context, CancellationToken cancellationToken)
	{
		_ = scope.Value;
		_ = Interlocked.Increment(ref Calls);
		return ValueTask.CompletedTask;
	}
}

[JsonSerializable(typeof(string))]
internal sealed partial class ProbeJsonContext : JsonSerializerContext;
