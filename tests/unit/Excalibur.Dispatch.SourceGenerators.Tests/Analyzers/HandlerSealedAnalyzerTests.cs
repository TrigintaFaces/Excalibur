// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.SourceGenerators.Analyzers;

using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

using Xunit;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Analyzers;

/// <summary>
/// DISP005 reports an unsealed concrete handler of every handler kind and stays silent on a sealed one.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class HandlerSealedAnalyzerTests
{
	private const string Stubs = """
		namespace Excalibur.Dispatch
		{
		    public interface IDispatchMessage { }
		    public interface IDispatchAction : IDispatchMessage { }
		    public interface IDispatchDocument : IDispatchMessage { }
		    public interface IActionHandler<in TAction> where TAction : IDispatchAction
		    {
		        System.Threading.Tasks.Task HandleAsync(TAction action, System.Threading.CancellationToken cancellationToken);
		    }
		    public interface IStreamConsumerHandler<in TDocument> where TDocument : IDispatchDocument
		    {
		        System.Threading.Tasks.Task HandleAsync(System.Collections.Generic.IAsyncEnumerable<TDocument> documents, System.Threading.CancellationToken cancellationToken);
		    }
		}
		namespace TestNamespace
		{
		    public sealed class Cmd : Excalibur.Dispatch.IDispatchAction { }
		    public sealed class Doc : Excalibur.Dispatch.IDispatchDocument { }
		}
		""";

	[Fact]
	public async Task ReportAnUnsealedActionHandler() =>
		await Run(
			"public class {|#0:H|} : Excalibur.Dispatch.IActionHandler<Cmd> { public System.Threading.Tasks.Task HandleAsync(Cmd a, System.Threading.CancellationToken c) => System.Threading.Tasks.Task.CompletedTask; }",
			"H");

	[Fact]
	public async Task ReportAnUnsealedStreamConsumerHandler() =>
		await Run(
			"public class {|#0:S|} : Excalibur.Dispatch.IStreamConsumerHandler<Doc> { public System.Threading.Tasks.Task HandleAsync(System.Collections.Generic.IAsyncEnumerable<Doc> d, System.Threading.CancellationToken c) => System.Threading.Tasks.Task.CompletedTask; }",
			"S");

	[Fact]
	public async Task StaySilentOnASealedStreamConsumerHandler() =>
		await Run(
			"public sealed class S : Excalibur.Dispatch.IStreamConsumerHandler<Doc> { public System.Threading.Tasks.Task HandleAsync(System.Collections.Generic.IAsyncEnumerable<Doc> d, System.Threading.CancellationToken c) => System.Threading.Tasks.Task.CompletedTask; }",
			expected: null);

	private static async Task Run(string type, string? expected)
	{
		var test = new CSharpAnalyzerTest<HandlerSealedAnalyzer, DefaultVerifier>
		{
			ReferenceAssemblies = ReferenceAssemblies.Net.Net90,
		};
		test.TestState.Sources.Add(Stubs);
		test.TestState.Sources.Add("namespace TestNamespace { " + type + " }");
		if (expected is not null)
		{
			test.ExpectedDiagnostics.Add(
				new DiagnosticResult(DiagnosticDescriptors.HandlerShouldBeSealed).WithLocation(0).WithArguments(expected));
		}

		await test.RunAsync();
	}
}
