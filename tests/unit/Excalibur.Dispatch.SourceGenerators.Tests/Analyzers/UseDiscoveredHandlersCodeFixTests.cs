// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.SourceGenerators.Analyzers;
using Excalibur.Dispatch.SourceGenerators.CodeFixes;

using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

using Xunit;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Analyzers;

/// <summary>
/// The DISP007 fix must turn the scanning registration into the generated one and leave a file that compiles.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class UseDiscoveredHandlersCodeFixTests
{
	private const string Stubs = """
		namespace Microsoft.Extensions.DependencyInjection
		{
		    public interface IDispatchBuilder { }

		    public static class DispatchBuilderExtensions
		    {
		        public static IDispatchBuilder AddHandlersFromAssembly(this IDispatchBuilder b, System.Reflection.Assembly a) => b;
		        public static IDispatchBuilder AddHandlersFromEntryAssembly(this IDispatchBuilder b) => b;
		    }
		}

		// NO namespace, mirroring what HandlerRegistrySourceGenerator actually emits. The stub has to
		// match the generator here or this whole file measures a shape that does not ship: while the
		// stub declared a namespace, the fix was verified against an import the real generated method
		// does not need.
		public static class GeneratedHandlerRegistrationExtensions
		{
		    public static global::Microsoft.Extensions.DependencyInjection.IDispatchBuilder AddDiscoveredHandlers(
		        this global::Microsoft.Extensions.DependencyInjection.IDispatchBuilder b) => b;
		}
		""";

	[Fact]
	public async Task ReplaceTheScanWithTheGeneratedRegistrationAndAddNoUsing()
	{
		// The fix adds NO using, and the file's imports come out unchanged. The generated registration
		// is emitted into the global namespace, so it is in scope wherever the dispatch builder is;
		// inserting an import the consumer does not need would leave an unused-using behind, which is a
		// build error in a project that treats warnings as errors.
		//
		// Superseded expectation, quoted so anyone who absorbed it recognises it: this arm was named
		// ...AndAddTheUsing and asserted "using Excalibur.Dispatch.Configuration;" was inserted. That
		// was correct while the method was emitted into that namespace, which is also what made it
		// invisible to a consumer composing through a lambda -- they never name IDispatchBuilder, so they
		// had no import for its namespace and the method did not exist for them.
		const string before = """
			using Microsoft.Extensions.DependencyInjection;

			public static class Composition
			{
			    public static void Configure(IDispatchBuilder dispatch)
			    {
			        {|#0:dispatch.AddHandlersFromAssembly(typeof(Composition).Assembly)|};
			    }
			}
			""";

		const string after = """
			using Microsoft.Extensions.DependencyInjection;

			public static class Composition
			{
			    public static void Configure(IDispatchBuilder dispatch)
			    {
			        dispatch.AddDiscoveredHandlers();
			    }
			}
			""";

		await RunAsync(before, after, "AddHandlersFromAssembly");
	}

	[Fact]
	public async Task FixAnExpressionBodiedRegistrationAndLeaveTheExistingImportsAlone()
	{
		// Covers the expression-bodied shape, and asserts the import list is untouched -- which is now
		// the whole of the fix's using behaviour.
		//
		// Superseded arm, quoted so anyone who absorbed it recognises it: this was
		// NotDuplicateTheUsingWhenItIsAlreadyPresent, and it opened with
		// "using Excalibur.Dispatch.Configuration;" to prove the fix did not add a second copy. The fix
		// adds none at all now, and that namespace no longer holds the generated method, so the property
		// it asserted no longer exists.
		const string before = """
			using Microsoft.Extensions.DependencyInjection;

			public static class Composition
			{
			    public static IDispatchBuilder Configure(IDispatchBuilder dispatch) => {|#0:dispatch.AddHandlersFromEntryAssembly()|};
			}
			""";

		const string after = """
			using Microsoft.Extensions.DependencyInjection;

			public static class Composition
			{
			    public static IDispatchBuilder Configure(IDispatchBuilder dispatch) => dispatch.AddDiscoveredHandlers();
			}
			""";

		await RunAsync(before, after, "AddHandlersFromEntryAssembly");
	}

	private static async Task RunAsync(string before, string after, string method)
	{
		var test = new CSharpCodeFixTest<ReflectionHandlerRegistrationAnalyzer, UseDiscoveredHandlersCodeFixProvider, DefaultVerifier>
		{
			TestCode = before,
			FixedCode = after,
			ReferenceAssemblies = ReferenceAssemblies.Net.Net90,
		};

		test.TestState.Sources.Add(Stubs);
		test.FixedState.Sources.Add(Stubs);
		const string config = "is_global = true\nbuild_property.PublishAot = true\n";
		test.TestState.AnalyzerConfigFiles.Add(("/.globalconfig", config));
		test.FixedState.AnalyzerConfigFiles.Add(("/.globalconfig", config));
		test.ExpectedDiagnostics.Add(new DiagnosticResult(DiagnosticDescriptors.ReflectionHandlerRegistrationInTrimmedProject)
			.WithLocation(0).WithArguments(method, "PublishAot"));

		await test.RunAsync();
	}
}
