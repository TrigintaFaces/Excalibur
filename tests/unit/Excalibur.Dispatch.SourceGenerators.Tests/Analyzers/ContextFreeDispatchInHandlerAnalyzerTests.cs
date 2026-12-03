// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.SourceGenerators.Analyzers;
using Excalibur.Dispatch.SourceGenerators.CodeFixes;

using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

using Xunit;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Analyzers;

/// <summary>
/// DISP009 reports a dispatch that names no context inside a handler that was handed one, and its fix must
/// leave a file that compiles and dispatches a child of the handler's context.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class ContextFreeDispatchInHandlerAnalyzerTests
{
	// The shapes the analyzer binds to by symbol: the context type and the class that declares the
	// context-free overloads. The instance overloads that take a context live on the dispatcher itself.
	private const string Stubs = """
		namespace Excalibur.Dispatch
		{
		    using System.Threading;
		    using System.Threading.Tasks;

		    public interface IMessageContext { }
		    public interface IDispatchAction { }
		    public interface IDispatchAction<TResult> { }

		    public interface IDispatcher
		    {
		        ValueTask<int> DispatchAsync<TMessage>(TMessage message, IMessageContext context, CancellationToken cancellationToken);
		        ValueTask<TResponse> DispatchAsync<TMessage, TResponse>(TMessage message, IMessageContext context, CancellationToken cancellationToken);
		    }

		    public static class DispatcherContextExtensions
		    {
		        public static ValueTask<int> DispatchAsync<TMessage>(this IDispatcher dispatcher, TMessage message, CancellationToken cancellationToken) => default;
		        public static ValueTask<TResponse> DispatchAsync<TMessage, TResponse>(this IDispatcher dispatcher, TMessage message, CancellationToken cancellationToken) => default;

		        // The same class also declares a form that DOES take a context; it must not be reported.
		        public static ValueTask<TResponse> DispatchAsync<TResponse>(this IDispatcher dispatcher, IDispatchAction<TResponse> message, IMessageContext context, CancellationToken cancellationToken) => default;
		    }

		    public interface IActionHandler<in TAction>
		    {
		        ValueTask HandleAsync(TAction action, IMessageContext context, CancellationToken cancellationToken);
		    }

		    public sealed class First : IDispatchAction { }
		    public sealed class Second : IDispatchAction { }
		    public sealed class Ask : IDispatchAction<string> { }
		}

		namespace Excalibur.Dispatch.Features
		{
		    public static class MessageContextFeatureExtensions
		    {
		        public static IMessageContext CreateChildContext(this IMessageContext context) => context;
		    }
		}
		""";

	[Fact]
	public async Task RewriteAContextFreeDispatchToAChildOfTheHandlersContextAndAddTheUsing()
	{
		const string before = """
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			public sealed class Handler(IDispatcher dispatcher) : IActionHandler<First>
			{
			    public async ValueTask HandleAsync(First action, IMessageContext context, CancellationToken cancellationToken)
			    {
			        _ = await {|#0:dispatcher.DispatchAsync(new Second(), cancellationToken)|};
			    }
			}
			""";

		const string after = """
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;
			using Excalibur.Dispatch.Features;

			public sealed class Handler(IDispatcher dispatcher) : IActionHandler<First>
			{
			    public async ValueTask HandleAsync(First action, IMessageContext context, CancellationToken cancellationToken)
			    {
			        _ = await dispatcher.DispatchAsync(new Second(), context.CreateChildContext(), cancellationToken);
			    }
			}
			""";

		await RunFixAsync(before, after, "context");
	}

	[Fact]
	public async Task UseTheParametersOwnNameAndReachInsideALambdaForTheTypedForm()
	{
		// An explicit implementation, a parameter not called "context", the typed-result overload, and a call
		// written inside a lambda: the check is lexical, so all of it is the handler's.
		const string before = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;
			using Excalibur.Dispatch.Features;

			public sealed class Handler(IDispatcher dispatcher) : IActionHandler<First>
			{
			    async ValueTask IActionHandler<First>.HandleAsync(First action, IMessageContext ctx, CancellationToken token)
			    {
			        Func<ValueTask<string>> ask = () => {|#0:dispatcher.DispatchAsync<Ask, string>(new Ask(), token)|};
			        _ = await ask();
			    }
			}
			""";

		const string after = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;
			using Excalibur.Dispatch.Features;

			public sealed class Handler(IDispatcher dispatcher) : IActionHandler<First>
			{
			    async ValueTask IActionHandler<First>.HandleAsync(First action, IMessageContext ctx, CancellationToken token)
			    {
			        Func<ValueTask<string>> ask = () => dispatcher.DispatchAsync<Ask, string>(new Ask(), ctx.CreateChildContext(), token);
			        _ = await ask();
			    }
			}
			""";

		await RunFixAsync(before, after, "ctx");
	}

	[Fact]
	public async Task StaySilentWhereThereIsNothingToFix()
	{
		// Liveness partner of the two arms above: an analyzer that reported every DispatchAsync would pass them.
		const string source = """
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;
			using Excalibur.Dispatch.Features;

			// Already a child of the handler's context.
			public sealed class Explicit(IDispatcher dispatcher) : IActionHandler<First>
			{
			    public async ValueTask HandleAsync(First action, IMessageContext context, CancellationToken cancellationToken)
			    {
			        _ = await dispatcher.DispatchAsync(new Second(), context.CreateChildContext(), cancellationToken);
			        _ = await dispatcher.DispatchAsync<string>(new Ask(), context.CreateChildContext(), cancellationToken);
			    }
			}

			// Not a handler: a top-level caller has no context to pass, so a new root is what it means.
			public sealed class Caller(IDispatcher dispatcher)
			{
			    public async Task SendAsync(CancellationToken cancellationToken) =>
			        _ = await dispatcher.DispatchAsync(new Second(), cancellationToken);
			}

			// Named HandleAsync but handed no context, so there is none to dispatch through.
			public sealed class NoContext(IDispatcher dispatcher)
			{
			    public async Task HandleAsync(First action, CancellationToken cancellationToken) =>
			        _ = await dispatcher.DispatchAsync(new Second(), cancellationToken);
			}

			// Handed a context, but not a handler: only HandleAsync is the subject.
			public sealed class Middleware(IDispatcher dispatcher)
			{
			    public async ValueTask InvokeAsync(First message, IMessageContext context, CancellationToken cancellationToken) =>
			        _ = await dispatcher.DispatchAsync(new Second(), cancellationToken);
			}

			// A DispatchAsync that is not the dispatcher's context-free overload.
			public sealed class Other
			{
			    public ValueTask<int> DispatchAsync(Second message, CancellationToken cancellationToken) => default;

			    public async ValueTask HandleAsync(First action, IMessageContext context, CancellationToken cancellationToken) =>
			        _ = await DispatchAsync(new Second(), cancellationToken);
			}
			""";

		var test = new CSharpAnalyzerTest<ContextFreeDispatchInHandlerAnalyzer, DefaultVerifier>
		{
			TestCode = source,
			ReferenceAssemblies = ReferenceAssemblies.Net.Net90,
		};
		test.TestState.Sources.Add(Stubs);

		await test.RunAsync();
	}

	private static async Task RunFixAsync(string before, string after, string parameterName)
	{
		var test = new CSharpCodeFixTest<ContextFreeDispatchInHandlerAnalyzer, DispatchThroughHandlerContextCodeFixProvider, DefaultVerifier>
		{
			TestCode = before,
			FixedCode = after,
			ReferenceAssemblies = ReferenceAssemblies.Net.Net90,
		};

		test.TestState.Sources.Add(Stubs);
		test.FixedState.Sources.Add(Stubs);
		test.ExpectedDiagnostics.Add(new DiagnosticResult(DiagnosticDescriptors.ContextFreeDispatchInHandler)
			.WithLocation(0).WithArguments(parameterName));

		await test.RunAsync();
	}
}
