// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.SourceGenerators.Analyzers;

using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

using Xunit;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Analyzers;

/// <summary>
/// DISP007 must fire on assembly-scanning handler registration in a project that publishes trimmed or
/// ahead-of-time, and stay silent everywhere else.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class ReflectionHandlerRegistrationAnalyzerTests
{
	// A stand-in for the real extension class: the analyzer keys on its full name and the two method names.
	private const string Stubs = """
		namespace Microsoft.Extensions.DependencyInjection
		{
		    public interface IDispatchBuilder { }

		    public static class DispatchBuilderExtensions
		    {
		        public static IDispatchBuilder AddHandlersFromAssembly(this IDispatchBuilder b, System.Reflection.Assembly a) => b;
		        public static IDispatchBuilder AddHandlersFromEntryAssembly(this IDispatchBuilder b) => b;
		    }

		    public static class GeneratedHandlerRegistrationExtensions
		    {
		        public static IDispatchBuilder AddDiscoveredHandlers(this IDispatchBuilder b) => b;
		    }
		}
		""";

	private const string ScanningCall = """
		using Microsoft.Extensions.DependencyInjection;

		public static class Composition
		{
		    public static void Configure(IDispatchBuilder dispatch)
		    {
		        {|#0:dispatch.AddHandlersFromAssembly(typeof(Composition).Assembly)|};
		        {|#1:dispatch.AddHandlersFromEntryAssembly()|};
		    }
		}
		""";

	[Theory]
	[InlineData("PublishAot")]
	[InlineData("PublishTrimmed")]
	[InlineData("IsAotCompatible")]
	public async Task ReportScanningRegistrationWhenTheProjectIsTrimmed(string property)
	{
		var test = CreateTest(ScanningCall, $"build_property.{property} = true");

		test.ExpectedDiagnostics.Add(new DiagnosticResult(DiagnosticDescriptors.ReflectionHandlerRegistrationInTrimmedProject)
			.WithLocation(0).WithArguments("AddHandlersFromAssembly", property));
		test.ExpectedDiagnostics.Add(new DiagnosticResult(DiagnosticDescriptors.ReflectionHandlerRegistrationInTrimmedProject)
			.WithLocation(1).WithArguments("AddHandlersFromEntryAssembly", property));

		await test.RunAsync();
	}

	[Fact]
	public async Task StaySilentWhenTheProjectIsNotTrimmed()
	{
		await CreateTest(ScanningCall.Replace("{|#0:", string.Empty).Replace("{|#1:", string.Empty).Replace(")|}", ")"),
			"build_property.PublishAot = false").RunAsync();
	}

	[Fact]
	public async Task StaySilentOnTheGeneratedRegistrationInATrimmedProject()
	{
		const string generated = """
			using Microsoft.Extensions.DependencyInjection;

			public static class Composition
			{
			    public static void Configure(IDispatchBuilder dispatch) => dispatch.AddDiscoveredHandlers();
			}
			""";

		await CreateTest(generated, "build_property.PublishAot = true").RunAsync();
	}

	// The other side of the guard. DISP007 advertises itself as IL2026's sibling -- the published
	// guidance disables them together -- so it owes IL2026's suppression contract: inside a method that
	// already declares [RequiresUnreferencedCode], the obligation has been propagated to the caller and
	// the trimming warning is not reported again at the call site.
	[Fact]
	public async Task StaySilentInsideAMethodThatDeclaresItRequiresUnreferencedCode()
	{
		const string annotated = """
			using System.Diagnostics.CodeAnalysis;
			using Microsoft.Extensions.DependencyInjection;

			public static class Composition
			{
			    [RequiresUnreferencedCode("The caller preserves the handler types itself.")]
			    public static void Configure(IDispatchBuilder dispatch) => dispatch.AddHandlersFromEntryAssembly();
			}
			""";

		await CreateTest(annotated, "build_property.IsAotCompatible = true").RunAsync();
	}

	// Mirrors the real shipped site, where the scanning call sits in a LAMBDA declared inside the
	// annotated method -- four of the five scanning call sites in the framework have this shape.
	// MEASURED MUTANTS, because the obvious one does not redden this arm:
	//   (a) taking the starting symbol from the semantic model instead of ContainingSymbol --
	//         context.ContainingSymbol
	//       -> context.Operation.SemanticModel!.GetEnclosingSymbol(context.Operation.Syntax.SpanStart)
	//       leaves all arms GREEN on its own. ContainingSymbol is already the enclosing ordinary method,
	//       GetEnclosingSymbol returns the lambda, and the walk then climbs from the lambda to that same
	//       method -- so the walk absorbs the substitution.
	//   (b) that substitution TOGETHER WITH truncating the walk at the first method reddens this arm and
	//       the containing-type arm, leaving the direct-call arm green. That pair is the discriminator.
	// So this arm guards the walk's continuation, not the choice of starting symbol.
	[Fact]
	public async Task StaySilentInsideALambdaDeclaredInAMethodThatRequiresUnreferencedCode()
	{
		const string annotated = """
			using System;
			using System.Diagnostics.CodeAnalysis;
			using Microsoft.Extensions.DependencyInjection;

			public static class Composition
			{
			    [RequiresUnreferencedCode("The caller preserves the handler types itself.")]
			    public static void Configure() =>
			        Register(static dispatch => dispatch.AddHandlersFromEntryAssembly());

			    private static void Register(Action<IDispatchBuilder> configure) { }
			}
			""";

		await CreateTest(annotated, "build_property.IsAotCompatible = true").RunAsync();
	}

	// The containing-type half of the walk. A type-level annotation covers its members, as the trimmer
	// treats it, and it is the ONLY way a field or property initializer can be covered at all. Mutant:
	// stop the walk at the member (drop `current = current.ContainingSymbol`) -> RED.
	[Fact]
	public async Task StaySilentWhenTheCONTAININGTYPEDeclaresItRequiresUnreferencedCode()
	{
		const string annotated = """
			using System.Diagnostics.CodeAnalysis;
			using Microsoft.Extensions.DependencyInjection;

			[RequiresUnreferencedCode("Everything in this composition root preserves its own handlers.")]
			public static class Composition
			{
			    public static void Configure(IDispatchBuilder dispatch) => dispatch.AddHandlersFromEntryAssembly();
			}
			""";

		await CreateTest(annotated, "build_property.IsAotCompatible = true").RunAsync();
	}

	// The escape hatch the published guidance names for the plugin-assembly case. Roslyn maps a plain
	// SuppressMessage and a pragma onto this diagnostic itself, but it cannot know that an
	// UnconditionalSuppressMessage naming the trim warning also covers this one. Mutant: drop the
	// UnconditionalSuppressMessage case from the walk -> RED.
	[Fact]
	public async Task StaySilentWhenTheMemberUnconditionallySuppressesTheTrimWarning()
	{
		const string suppressed = """
			using System.Diagnostics.CodeAnalysis;
			using Microsoft.Extensions.DependencyInjection;

			public static class Composition
			{
			    [UnconditionalSuppressMessage("Trimming", "IL2026:The plugin assembly is a trimmer root.")]
			    public static void Configure(IDispatchBuilder dispatch) => dispatch.AddHandlersFromEntryAssembly();
			}
			""";

		await CreateTest(suppressed, "build_property.IsAotCompatible = true").RunAsync();
	}

	// RequiresDynamicCode alone must NOT silence this: it disclaims dynamic code, not trimming, so the
	// caller still has an undischarged trimming obligation. This arm is what fails if the suppressor set
	// is widened to match the sibling AOT analyzer's, which accepts both.
	[Fact]
	public async Task StillReportWhenTheMemberOnlyDeclaresItRequiresDynamicCode()
	{
		const string dynamicOnly = """
			using System.Diagnostics.CodeAnalysis;
			using Microsoft.Extensions.DependencyInjection;

			public static class Composition
			{
			    [RequiresDynamicCode("Constructs typed invokers at run time.")]
			    public static void Configure(IDispatchBuilder dispatch) => {|#0:dispatch.AddHandlersFromEntryAssembly()|};
			}
			""";

		var test = CreateTest(dynamicOnly, "build_property.IsAotCompatible = true");
		test.ExpectedDiagnostics.Add(new DiagnosticResult(DiagnosticDescriptors.ReflectionHandlerRegistrationInTrimmedProject)
			.WithLocation(0).WithArguments("AddHandlersFromEntryAssembly", "IsAotCompatible"));

		await test.RunAsync();
	}

	private static CSharpAnalyzerTest<ReflectionHandlerRegistrationAnalyzer, DefaultVerifier> CreateTest(string code, string property)
	{
		var test = new CSharpAnalyzerTest<ReflectionHandlerRegistrationAnalyzer, DefaultVerifier>
		{
			TestCode = code,
			ReferenceAssemblies = ReferenceAssemblies.Net.Net90,
		};

		test.TestState.Sources.Add(Stubs);
		test.TestState.AnalyzerConfigFiles.Add(("/.globalconfig", $"is_global = true\n{property}\n"));
		return test;
	}
}
