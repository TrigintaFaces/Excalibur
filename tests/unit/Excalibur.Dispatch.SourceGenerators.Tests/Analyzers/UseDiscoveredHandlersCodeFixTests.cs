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

		namespace Excalibur.Dispatch.Configuration
		{
		    using Microsoft.Extensions.DependencyInjection;

		    public static class GeneratedHandlerRegistrationExtensions
		    {
		        public static IDispatchBuilder AddDiscoveredHandlers(this IDispatchBuilder b) => b;
		    }
		}
		""";

	[Fact]
	public async Task ReplaceTheScanWithTheGeneratedRegistrationAndAddTheUsing()
	{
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
			using Excalibur.Dispatch.Configuration;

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
	public async Task NotDuplicateTheUsingWhenItIsAlreadyPresent()
	{
		const string before = """
			using Excalibur.Dispatch.Configuration;
			using Microsoft.Extensions.DependencyInjection;

			public static class Composition
			{
			    public static IDispatchBuilder Configure(IDispatchBuilder dispatch) => {|#0:dispatch.AddHandlersFromEntryAssembly()|};
			}
			""";

		const string after = """
			using Excalibur.Dispatch.Configuration;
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
