// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Generators.Integration;

/// <summary>
/// The generated <c>AddDiscoveredHandlers()</c> must register every handler interface that the assembly-scanning
/// registration registers, so that replacing the scan with the generated call, as the trimming and Native AOT
/// guidance says to, cannot drop a handler. It must also stay incremental: an edit that touches no handler must not
/// make the generator redo its work.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "SourceGenerators")]
public sealed class HandlerRegistryDiscoveryParityShould
{
	private const string Usings = """
		using System;
		using System.Collections.Generic;
		using System.Threading;
		using System.Threading.Tasks;
		using Excalibur.Dispatch;
		using Excalibur.Dispatch.Delivery;

		""";

	/// <summary>
	/// One handler per interface the scanning registration recognises, keyed by the interface's generic name with
	/// arity, which is how <see cref="ScanningInterfaceNames"/> reports them.
	/// </summary>
	public static TheoryData<string, string, string> HandlerPerInterface => new()
	{
		{
			"IActionHandler`1",
			"public sealed class Cmd : IDispatchAction { } public sealed class H : IActionHandler<Cmd> { public ValueTask HandleAsync(Cmd m, IMessageContext context, CancellationToken c) => ValueTask.CompletedTask; }",
			"typeof(global::Excalibur.Dispatch.IActionHandler<global::TestApp.Cmd>), typeof(global::TestApp.H)"
		},
		{
			"IActionHandler`2",
			"public sealed class Q : IDispatchAction<int> { } public sealed class H : IActionHandler<Q, int> { public ValueTask<int> HandleAsync(Q m, IMessageContext context, CancellationToken c) => ValueTask.FromResult(1); }",
			"typeof(global::Excalibur.Dispatch.IActionHandler<global::TestApp.Q, int>), typeof(global::TestApp.H)"
		},
		{
			"IEventHandler`1",
			"public sealed class E : IDispatchEvent { } public sealed class H : IEventHandler<E> { public ValueTask HandleAsync(E m, IMessageContext context, CancellationToken c) => ValueTask.CompletedTask; }",
			"typeof(global::Excalibur.Dispatch.IEventHandler<global::TestApp.E>), typeof(global::TestApp.H)"
		},
		{
			"IDocumentHandler`1",
			"public sealed class D : IDispatchDocument { } public sealed class H : IDocumentHandler<D> { public Task HandleAsync(D m, IMessageContext context, CancellationToken c) => Task.CompletedTask; }",
			"typeof(global::Excalibur.Dispatch.IDocumentHandler<global::TestApp.D>), typeof(global::TestApp.H)"
		},
		{
			"IStreamingDocumentHandler`2",
			"public sealed class D : IDispatchDocument { } public sealed class H : IStreamingDocumentHandler<D, string> { public IAsyncEnumerable<string> HandleAsync(D d, IMessageContext context, CancellationToken c) => throw new NotSupportedException(); }",
			"typeof(global::Excalibur.Dispatch.IStreamingDocumentHandler<global::TestApp.D, string>), typeof(global::TestApp.H)"
		},
		{
			"IStreamConsumerHandler`1",
			"public sealed class D : IDispatchDocument { } public sealed class H : IStreamConsumerHandler<D> { public Task HandleAsync(IAsyncEnumerable<D> d, IMessageContext context, CancellationToken c) => Task.CompletedTask; }",
			"typeof(global::Excalibur.Dispatch.IStreamConsumerHandler<global::TestApp.D>), typeof(global::TestApp.H)"
		},
		{
			"IStreamTransformHandler`2",
			"public sealed class D : IDispatchDocument { } public sealed class H : IStreamTransformHandler<D, string> { public IAsyncEnumerable<string> HandleAsync(IAsyncEnumerable<D> d, IMessageContext context, CancellationToken c) => throw new NotSupportedException(); }",
			"typeof(global::Excalibur.Dispatch.IStreamTransformHandler<global::TestApp.D, string>), typeof(global::TestApp.H)"
		},
		{
			"IProgressDocumentHandler`1",
			"public sealed class D : IDispatchDocument { } public sealed class H : IProgressDocumentHandler<D> { public Task HandleAsync(D d, IProgress<DocumentProgress> p, IMessageContext context, CancellationToken c) => Task.CompletedTask; }",
			"typeof(global::Excalibur.Dispatch.IProgressDocumentHandler<global::TestApp.D>), typeof(global::TestApp.H)"
		},
	};

	[Fact]
	public void CoverEveryInterfaceTheScanningRegistrationRecognises()
	{
		// The theory below is the generator's coverage; this pins it to the scan's list, so an interface added to
		// the scan without a generator case fails here instead of silently dropping handlers after the switch.
		var covered = HandlerPerInterface.Select(row => row.Data.Item1).Order(StringComparer.Ordinal).ToArray();

		ScanningInterfaceNames().ShouldBe(covered);
	}

	[Theory]
	[MemberData(nameof(HandlerPerInterface))]
	public void RegisterTheHandlerInterfaceInAddDiscoveredHandlers(string interfaceName, string declarations, string expectedRegistration)
	{
		_ = interfaceName;
		var (text, errors) = RunAndCompile(Usings + "namespace TestApp { " + declarations + " }");

		text.ShouldContain($"ServiceDescriptor.Describe({expectedRegistration}, lifetime)");
		errors.Select(e => e.ToString()).ShouldBeEmpty();
	}

	[Fact]
	public void KeepStreamingHandlersOutOfTheDirectActionDispatchTable()
	{
		// A streaming handler is resolved from the container by the dispatcher's streaming entry points; giving it
		// a typed action invoker would emit a call whose constraints it cannot satisfy.
		var source = Usings + """
			namespace TestApp
			{
			    public sealed class D : IDispatchDocument { }
			    public sealed class H : IStreamConsumerHandler<D> { public Task HandleAsync(IAsyncEnumerable<D> d, IMessageContext context, CancellationToken c) => Task.CompletedTask; }
			}
			""";

		var driver = Run(CreateCompilation(source), trackSteps: false, out _);
		var table = driver.GetRunResult().GeneratedTrees
			.Single(t => t.FilePath.EndsWith("PrecompiledDirectActionDispatch.g.cs", StringComparison.Ordinal))
			.GetText().ToString();

		table.ShouldNotContain("global::TestApp.H");
	}

	[Fact]
	public void RootThePublicPropertiesOfEveryDiscoveredMessageType()
	{
		// Attribute validation reads a message's properties by reflection. Under trimming a property nothing else
		// reads can be removed with its [Required], and validation would then pass a message it should refuse.
		var source = Usings + """
			namespace TestApp
			{
			    public sealed class Cmd : IDispatchAction { public string? Name { get; set; } }
			    public sealed class H : IActionHandler<Cmd> { public ValueTask HandleAsync(Cmd m, IMessageContext context, CancellationToken c) => ValueTask.CompletedTask; }
			    public sealed class E : IDispatchEvent { }
			    public sealed class EH : IEventHandler<E> { public ValueTask HandleAsync(E m, IMessageContext context, CancellationToken c) => ValueTask.CompletedTask; }
			}
			""";

		var driver = Run(CreateCompilation(source), trackSteps: false, out var output);
		var tree = driver.GetRunResult().GeneratedTrees
			.Single(t => t.FilePath.EndsWith("GeneratedHandlerActivatorRegistrations.g.cs", StringComparison.Ordinal));
		var text = tree.GetText().ToString();

		text.ShouldContain("[DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(global::TestApp.Cmd))]");
		// A type with no public property is not rooted: the trimmer reports such a dependency as IL2037.
		text.ShouldNotContain("typeof(global::TestApp.E))]");
		output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error && d.Location.SourceTree == tree)
			.Select(d => d.ToString()).ShouldBeEmpty();
	}

	[Fact]
	public void ReuseEveryOutputWhenAnEditTouchesNoHandler()
	{
		var handlers = CSharpSyntaxTree.ParseText(Usings + """
			namespace TestApp
			{
			    public sealed class Cmd : IDispatchAction { }
			    public sealed class H : IActionHandler<Cmd> { public ValueTask HandleAsync(Cmd m, IMessageContext context, CancellationToken c) => ValueTask.CompletedTask; }
			}
			""", path: "Handlers.cs");
		var unrelated = CSharpSyntaxTree.ParseText("namespace TestApp { public class Other : System.Object { public int A; } }", path: "Other.cs");
		var compilation = CreateCompilation(handlers, unrelated);

		var driver = Run(compilation, trackSteps: true, out _);

		var edited = compilation.ReplaceSyntaxTree(
			unrelated,
			CSharpSyntaxTree.ParseText("namespace TestApp { public class Other : System.Object { public int A; public int B; } }", path: "Other.cs"));
		var second = driver.RunGenerators(edited).GetRunResult().Results.Single();

		second.TrackedOutputSteps.SelectMany(step => step.Value).SelectMany(run => run.Outputs)
			.ShouldAllBe(output => output.Reason == IncrementalStepRunReason.Cached);
		second.TrackedSteps["HandlerModels"].SelectMany(run => run.Outputs)
			.ShouldAllBe(output => output.Reason == IncrementalStepRunReason.Cached || output.Reason == IncrementalStepRunReason.Unchanged);
	}

	[Fact]
	public void RegenerateWhenAHandlerIsAdded()
	{
		// Liveness for the caching arm: an edit that adds a handler must reach the output.
		var handlers = CSharpSyntaxTree.ParseText(Usings + """
			namespace TestApp
			{
			    public sealed class Cmd : IDispatchAction { }
			    public sealed class H : IActionHandler<Cmd> { public ValueTask HandleAsync(Cmd m, IMessageContext context, CancellationToken c) => ValueTask.CompletedTask; }
			}
			""", path: "Handlers.cs");
		var compilation = CreateCompilation(handlers);
		var driver = Run(compilation, trackSteps: true, out _);

		var added = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(Usings + """
			namespace TestApp
			{
			    public sealed class Cmd2 : IDispatchAction { }
			    public sealed class H2 : IActionHandler<Cmd2> { public ValueTask HandleAsync(Cmd2 m, IMessageContext context, CancellationToken c) => ValueTask.CompletedTask; }
			}
			""", path: "More.cs"));
		var second = driver.RunGenerators(added).GetRunResult();

		second.GeneratedTrees
			.Single(t => t.FilePath.EndsWith("GeneratedHandlerRegistrationExtensions.g.cs", StringComparison.Ordinal))
			.GetText().ToString().ShouldContain("global::TestApp.H2");
	}

	private static string[] ScanningInterfaceNames()
	{
		var field = typeof(Microsoft.Extensions.DependencyInjection.DispatchBuilderExtensions)
			.GetField("HandlerInterfaceTypes", BindingFlags.NonPublic | BindingFlags.Static)
			?? throw new InvalidOperationException("the scanning registration's interface list was not found");

		return ((Type[])field.GetValue(null)!).Select(type => type.Name).Order(StringComparer.Ordinal).ToArray();
	}

	private static (string Text, Diagnostic[] Errors) RunAndCompile(string source)
	{
		var driver = Run(CreateCompilation(source), trackSteps: false, out var output);
		var tree = driver.GetRunResult().GeneratedTrees
			.Single(t => t.FilePath.EndsWith("GeneratedHandlerRegistrationExtensions.g.cs", StringComparison.Ordinal));

		var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
		return (tree.GetText().ToString(), errors);
	}

	private static GeneratorDriver Run(Compilation compilation, bool trackSteps, out Compilation output)
	{
		GeneratorDriver driver = CSharpGeneratorDriver.Create(
			[new HandlerRegistrySourceGenerator().AsSourceGenerator()],
			driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: trackSteps));
		return driver.RunGeneratorsAndUpdateCompilation(compilation, out output, out _);
	}

	private static CSharpCompilation CreateCompilation(string source) =>
		CreateCompilation(CSharpSyntaxTree.ParseText(source));

	private static CSharpCompilation CreateCompilation(params SyntaxTree[] trees)
	{
		var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
		var references = new List<MetadataReference>
		{
			MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
			MetadataReference.CreateFromFile(typeof(Excalibur.Dispatch.IDispatchMessage).Assembly.Location),
			MetadataReference.CreateFromFile(typeof(Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry).Assembly.Location),
			MetadataReference.CreateFromFile(typeof(Microsoft.Extensions.DependencyInjection.ServiceDescriptor).Assembly.Location),
		};

		foreach (var name in new[] { "System.Runtime.dll", "System.Collections.dll", "System.Threading.Tasks.dll", "System.ComponentModel.dll", "netstandard.dll" })
		{
			var path = Path.Combine(runtimeDir, name);
			if (File.Exists(path))
			{
				references.Add(MetadataReference.CreateFromFile(path));
			}
		}

		return CSharpCompilation.Create(
			"TestAssembly",
			trees,
			references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
	}
}
