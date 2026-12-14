// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Integration;

/// <summary>
/// <c>AddDiscoveredHandlers()</c> is the registration path that makes a composition trim-safe and
/// publishable under Native AOT, so a consumer who is told to call it must be able to. These arms lock
/// the two ways it was unreachable, each of which failed the consumer's build with no explanation of why.
/// </summary>
/// <remarks>
/// <para>
/// It was emitted into <c>Excalibur.Dispatch.Configuration</c>, the namespace of the interface it
/// extends. Extension-method lookup requires the CONTAINING namespace to be imported, and a consumer
/// composing through a lambda never names <c>IDispatchBuilder</c>, so they had no such import and the
/// method simply did not exist for them. It is now emitted into the global namespace.
/// </para>
/// <para>
/// It was also emitted only once a project declared its first handler, so a consumer following the
/// getting-started page in order got a compile error on the call the page had just told them to make.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class DiscoveredHandlersIsReachableShould
{
	/// <summary>
	///     Names <c>IDispatchBuilder</c> fully qualified and imports nothing, which is the position a
	///     consumer composing through a lambda is in: the type is reachable, its namespace is not
	///     imported, and so an extension living in that namespace is invisible to them.
	/// </summary>
	private const string ConsumerWithoutTheConfigurationImport = """
		using System.Threading;
		using System.Threading.Tasks;

		namespace ConsumerApp
		{
		    public sealed class PlaceOrder : global::Excalibur.Dispatch.IDispatchAction;

		    public sealed class PlaceOrderHandler : global::Excalibur.Dispatch.IActionHandler<PlaceOrder>
		    {
		        public ValueTask HandleAsync(
		            PlaceOrder action,
		            global::Excalibur.Dispatch.IMessageContext context,
		            CancellationToken cancellationToken) => ValueTask.CompletedTask;
		    }

		    public static class Composition
		    {
		        public static void Compose(global::Excalibur.Dispatch.Configuration.IDispatchBuilder dispatch) =>
		            dispatch.AddDiscoveredHandlers();
		    }
		}
		""";

	/// <summary>
	///     The same call from a project that has not written its first handler yet.
	/// </summary>
	private const string ConsumerWithNoHandlersAtAll = """
		namespace ConsumerApp
		{
		    public static class Composition
		    {
		        public static void Compose(global::Excalibur.Dispatch.Configuration.IDispatchBuilder dispatch) =>
		            dispatch.AddDiscoveredHandlers();
		    }
		}
		""";

	[Fact]
	public void ResolveWithoutTheConsumerImportingTheInterfaceNamespace()
	{
		var errors = CompileWithGenerators(ConsumerWithoutTheConfigurationImport);

		errors.ShouldBeEmpty(
			"a consumer who never imports Excalibur.Dispatch.Configuration must still see "
			+ $"AddDiscoveredHandlers: {string.Join("; ", errors.Select(static d => d.ToString()))}");
	}

	[Fact]
	public void NotYetExistBeforeTheConsumerHasWrittenTheirFirstHandler()
	{
		// KNOWN GAP, pinned rather than asserted away, because the obvious fix is not available here.
		// A consumer following the getting-started page in order hits this: the method does not exist
		// until the project declares a handler, so the call the page told them to make does not compile.
		//
		// Emitting an empty method unconditionally was tried and MEASURED to break our own build: the
		// framework assemblies run this generator and declare no handlers, so the empty copy lands in
		// Excalibur.Dispatch, and every assembly with an InternalsVisibleTo grant from it then sees two
		// identical internal signatures -- CS0121, 1 error in Excalibur.Dispatch.Tests. Closing it means
		// not running the generator over the framework assemblies, which is a build decision.
		//
		// This arm exists so the gap is visible and so the day it is closed, it fails and is updated
		// deliberately rather than the behaviour changing unnoticed.
		var errors = CompileWithGenerators(ConsumerWithNoHandlersAtAll);

		errors.ShouldContain(
			static d => d.Id == "CS1061",
			customMessage: "if AddDiscoveredHandlers now resolves with zero handlers declared, the gap is "
				+ "closed: delete this arm, assert the absence instead, and confirm Excalibur.Dispatch.Tests "
				+ "still builds -- an ambiguous internal copy is how the first attempt failed");
	}

	[Fact]
	public void StillRegisterTheHandlersItDiscovers()
	{
		// LIVENESS. Both arms above are satisfied by a method that exists and does nothing, which is
		// exactly what the zero-handler case emits. This asserts the non-empty case still registers, so
		// "make it always compile" cannot be met by making it always empty.
		var compilation = CreateConsumerCompilation(ConsumerWithoutTheConfigurationImport);
		GeneratorDriver driver = CSharpGeneratorDriver.Create(new HandlerRegistrySourceGenerator());
		driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);

		var generated = driver.GetRunResult().GeneratedTrees
			.Single(static t => Path.GetFileName(t.FilePath) == "GeneratedHandlerRegistrationExtensions.g.cs")
			.ToString();

		generated.ShouldContain("global::ConsumerApp.PlaceOrderHandler");
		generated.ShouldNotContain(
			"namespace Excalibur.Dispatch.Configuration",
			customMessage: "declaring a namespace puts the extension back behind an import the consumer does not have");
	}

	/// <summary>
	///     Errors reported against the CONSUMER'S OWN source file, which is the predicate these arms
	///     need: an extension method that does not resolve is an error at the consumer's call site.
	///     Scoped deliberately -- the generated registries name types from the Dispatch runtime assembly
	///     that this harness does not reference, and those missing-reference errors in generated files
	///     would otherwise be indistinguishable, in the assertion, from the unreachability being measured.
	/// </summary>
	private static IReadOnlyList<Diagnostic> CompileWithGenerators(string sourceCode)
	{
		var compilation = CreateConsumerCompilation(sourceCode);
		var consumerTree = compilation.SyntaxTrees.Single();

		GeneratorDriver driver = CSharpGeneratorDriver.Create(new HandlerRegistrySourceGenerator());
		driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

		return
		[
			.. output.GetDiagnostics()
				.Where(static d => d.Severity == DiagnosticSeverity.Error)
				.Where(d => d.Location.SourceTree?.FilePath == consumerTree.FilePath)
		];
	}

	private static CSharpCompilation CreateConsumerCompilation(string sourceCode)
	{
		// Only the abstractions, because that is all a consumer needs to reach IDispatchBuilder and it
		// keeps the generated registration's own dependencies out of the measurement.
		var references = new List<MetadataReference>
		{
			MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
			MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
			MetadataReference.CreateFromFile(typeof(Excalibur.Dispatch.IDispatchMessage).Assembly.Location),
			MetadataReference.CreateFromFile(typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection).Assembly.Location),
			MetadataReference.CreateFromFile(
				typeof(Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions).Assembly.Location),
		};

		var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
		foreach (var asm in new[] { "System.Runtime.dll", "System.Collections.dll", "System.Linq.dll", "netstandard.dll" })
		{
			var path = Path.Combine(runtimeDir, asm);
			if (File.Exists(path))
			{
				references.Add(MetadataReference.CreateFromFile(path));
			}
		}

		return CSharpCompilation.Create(
			"ConsumerAssembly",
			[CSharpSyntaxTree.ParseText(sourceCode)],
			references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
	}
}
