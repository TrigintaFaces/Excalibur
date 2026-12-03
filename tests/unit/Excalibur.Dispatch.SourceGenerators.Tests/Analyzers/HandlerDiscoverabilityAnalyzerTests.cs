// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.SourceGenerators.Analyzers;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

using Xunit;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Analyzers;

/// <summary>
/// DISP001 reports a handler the source generator cannot register — an open generic handler class — and stays
/// silent on a closed handler, which <c>AddDiscoveredHandlers()</c> registers with or without <c>[AutoRegister]</c>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class HandlerDiscoverabilityAnalyzerTests
{
	// Stubs carry the real metadata names (Excalibur.Dispatch.IActionHandler`1, ...); OneUsingReachesTheSurfaceShould
	// pins that the shipped interfaces live in that namespace, so the two together bind the analyzer to the real types.
	private const string Messages = """
		namespace Excalibur.Dispatch
		{
		    public interface IDispatchMessage { }
		    public interface IDispatchAction : IDispatchMessage { }
		    public interface IDispatchDocument : IDispatchMessage { }
		    public interface IActionHandler<in TAction> where TAction : IDispatchAction
		    {
		        System.Threading.Tasks.Task HandleAsync(TAction action, System.Threading.CancellationToken cancellationToken);
		    }
		    public interface IStreamingDocumentHandler<in TDocument, out TOutput> where TDocument : IDispatchDocument
		    {
		        System.Collections.Generic.IAsyncEnumerable<TOutput> HandleAsync(TDocument document, System.Threading.CancellationToken cancellationToken);
		    }
		}
		namespace TestNamespace
		{
		    public sealed class Cmd : Excalibur.Dispatch.IDispatchAction { }
		    public sealed class Doc : Excalibur.Dispatch.IDispatchDocument { }
		}
		""";

	[Fact]
	public async Task ReportAnOpenGenericActionHandler()
	{
		const string code = """
			namespace TestNamespace
			{
			    public sealed class {|#0:GenericHandler|}<T> : Excalibur.Dispatch.IActionHandler<Cmd>
			    {
			        public System.Threading.Tasks.Task HandleAsync(Cmd action, System.Threading.CancellationToken cancellationToken) =>
			            System.Threading.Tasks.Task.CompletedTask;
			    }
			}
			""";

		var test = CreateTest(code);
		test.ExpectedDiagnostics.Add(
			new DiagnosticResult(DiagnosticDescriptors.HandlerNotDiscoverable)
				.WithLocation(0)
				.WithArguments("GenericHandler", "IActionHandler<Cmd>"));

		await test.RunAsync();
	}

	[Fact]
	public async Task ReportAnOpenGenericStreamingHandler()
	{
		const string code = """
			namespace TestNamespace
			{
			    public sealed class {|#0:GenericStreamer|}<T> : Excalibur.Dispatch.IStreamingDocumentHandler<Doc, string>
			    {
			        public System.Collections.Generic.IAsyncEnumerable<string> HandleAsync(Doc document, System.Threading.CancellationToken cancellationToken) =>
			            throw new System.NotSupportedException();
			    }
			}
			""";

		var test = CreateTest(code);
		test.ExpectedDiagnostics.Add(
			new DiagnosticResult(DiagnosticDescriptors.HandlerNotDiscoverable)
				.WithLocation(0)
				.WithArguments("GenericStreamer", "IStreamingDocumentHandler<Doc, string>"));

		await test.RunAsync();
	}

	[Fact]
	public async Task StaySilentOnAClosedHandlerWithoutAutoRegister()
	{
		const string code = """
			namespace TestNamespace
			{
			    public sealed class CmdHandler : Excalibur.Dispatch.IActionHandler<Cmd>
			    {
			        public System.Threading.Tasks.Task HandleAsync(Cmd action, System.Threading.CancellationToken cancellationToken) =>
			            System.Threading.Tasks.Task.CompletedTask;
			    }
			}
			""";

		await CreateTest(code).RunAsync();
	}

	[Fact]
	public async Task StaySilentOnAnAbstractGenericHandlerBase()
	{
		const string code = """
			namespace TestNamespace
			{
			    public abstract class HandlerBase<T> : Excalibur.Dispatch.IActionHandler<Cmd>
			    {
			        public abstract System.Threading.Tasks.Task HandleAsync(Cmd action, System.Threading.CancellationToken cancellationToken);
			    }
			}
			""";

		await CreateTest(code).RunAsync();
	}

	private static CSharpAnalyzerTest<HandlerDiscoverabilityAnalyzer, DefaultVerifier> CreateTest(string code)
	{
		var test = new CSharpAnalyzerTest<HandlerDiscoverabilityAnalyzer, DefaultVerifier>
		{
			ReferenceAssemblies = ReferenceAssemblies.Net.Net90,
		};
		test.TestState.Sources.Add(Messages);
		test.TestState.Sources.Add(code);
		return test;
	}
}
