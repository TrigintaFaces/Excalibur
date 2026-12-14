// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Integration;

/// <summary>
/// A consumer declaring a private nested middleware, handler or result type -- an ordinary thing to do
/// for a type used in one place -- must still be able to build. A generator that names such a type in
/// generated source produces CS0122 in a file the consumer did not write and cannot fix except by
/// widening a type's visibility for a reason the compiler does not explain. The contract is therefore:
/// every generator in the package SKIPS a type it cannot name, and the consumer's build succeeds.
/// </summary>
/// <remarks>
/// The generators are discovered by reflection over the generator assembly rather than listed, so a
/// generator added later is covered on the day it ships instead of on the day someone remembers.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class PrivateNestedTypeGenerationShould
{
	/// <summary>
	///     Every shape that was measured emitting an inaccessible name, plus the siblings of each shape.
	///     Private nesting is the hostile part; the public outer type is what a consumer's test or
	///     composition class normally is.
	/// </summary>
	private const string PrivateNestedSource = """
		using System.Collections.Generic;
		using System.Threading;
		using System.Threading.Tasks;

		using Excalibur.Dispatch;

		namespace ConsumerApp
		{
		    public sealed class Composition
		    {
		        private sealed class NestedMiddleware : IDispatchMiddleware
		        {
		            public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

		            public MessageKinds ApplicableMessageKinds => MessageKinds.All;

		            public ValueTask<IMessageResult> InvokeAsync(
		                IDispatchMessage message,
		                IMessageContext context,
		                DispatchRequestDelegate nextDelegate,
		                CancellationToken cancellationToken) =>
		                nextDelegate(message, context, cancellationToken);
		        }

		        private interface INestedResult
		        {
		            string Name { get; }
		        }

		        private sealed class NestedResult : INestedResult
		        {
		            public string Name => "nested";
		        }

		        private sealed class NestedQuery : IDispatchAction<INestedResult>;

		        private sealed class NestedHandler : IActionHandler<NestedQuery, INestedResult>
		        {
		            public ValueTask<INestedResult> HandleAsync(
		                NestedQuery action,
		                IMessageContext context,
		                CancellationToken cancellationToken) =>
		                new ValueTask<INestedResult>(new NestedResult());
		        }

		        private sealed class NestedCommand : IDispatchAction;

		        private sealed class NestedCommandHandler : IActionHandler<NestedCommand>
		        {
		            public ValueTask HandleAsync(
		                NestedCommand action,
		                IMessageContext context,
		                CancellationToken cancellationToken) =>
		                ValueTask.CompletedTask;
		        }

		        // The result-factory registry reads result types from three places, not one: the action
		        // contract above, a handler's declared return type, and any IMessageResult<T>/
		        // MessageResult<T> written anywhere in the consumer's source. All three are shapes an
		        // ordinary test class produces, and each must skip a type it cannot name.
		        private IMessageResult<NestedResult>? _lastResult;

		        private ValueTask<IMessageResult<NestedResult>> ProduceAsync() =>
		            new ValueTask<IMessageResult<NestedResult>>(_lastResult!);
		    }
		}
		""";

	/// <summary>
	///     The same shapes declared PUBLIC. This is the positive control: it proves the harness drives
	///     the generators over these shapes at all, so the private-nesting result above is a property of
	///     the accessibility guard and not of a harness that generated nothing.
	/// </summary>
	private const string PublicSource = """
		using System.Threading;
		using System.Threading.Tasks;

		using Excalibur.Dispatch;

		namespace ConsumerApp
		{
		    public interface IPublicResult
		    {
		        string Name { get; }
		    }

		    public sealed class PublicResult : IPublicResult
		    {
		        public string Name => "public";
		    }

		    public sealed class PublicQuery : IDispatchAction<IPublicResult>;

		    public sealed class PublicMiddleware : IDispatchMiddleware
		    {
		        public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

		        public MessageKinds ApplicableMessageKinds => MessageKinds.All;

		        public ValueTask<IMessageResult> InvokeAsync(
		            IDispatchMessage message,
		            IMessageContext context,
		            DispatchRequestDelegate nextDelegate,
		            CancellationToken cancellationToken) =>
		            nextDelegate(message, context, cancellationToken);
		    }

		    public sealed class PublicHandler : IActionHandler<PublicQuery, IPublicResult>
		    {
		        public ValueTask<IPublicResult> HandleAsync(
		            PublicQuery action,
		            IMessageContext context,
		            CancellationToken cancellationToken) =>
		            new ValueTask<IPublicResult>(new PublicResult());
		    }

		    public sealed class PublicComposition
		    {
		        private IMessageResult<PublicResult>? _lastResult;

		        public ValueTask<IMessageResult<PublicResult>> ProduceAsync() =>
		            new ValueTask<IMessageResult<PublicResult>>(_lastResult!);
		    }
		}
		""";

	[Fact]
	public void NameNoPrivateNestedTypeInGeneratedSource()
	{
		var (diagnostics, generatedFileCount) = RunEveryGenerator(PrivateNestedSource);

		// CS0122 is the accessibility error: generated source naming a type it cannot see. It is the
		// error a consumer's build fails with, in a file they did not write.
		var inaccessible = diagnostics.Where(static d => d.Id is "CS0122" or "CS0051" or "CS0053").ToArray();
		inaccessible.ShouldBeEmpty(
			$"generated source named an inaccessible type: {string.Join("; ", inaccessible.Select(static d => d.ToString()))}");

		// Non-vacuity: the generators ran and emitted source over this compilation. Without this the
		// assertion above would pass on a harness that generated nothing at all.
		generatedFileCount.ShouldBeGreaterThan(0, "the generators must have emitted source for this compilation");
	}

	[Fact]
	public void IntroduceNoCompileErrorClassThatTheSameShapesDeclaredPublicDoNot()
	{
		// Differential, so that what this arm measures is PRIVATE NESTING rather than the harness.
		// Both runs drive the same generators over the same shapes and carry the same reference set, so
		// any error class present only in the private run was introduced by the accessibility of the
		// consumer's types -- which is the defect -- rather than by a reference this harness lacks.
		var (privateDiagnostics, privateGenerated) = RunEveryGenerator(PrivateNestedSource);
		var (publicDiagnostics, publicGenerated) = RunEveryGenerator(PublicSource);

		var publicErrorIds = publicDiagnostics.Select(static d => d.Id).ToHashSet(StringComparer.Ordinal);
		var introduced = privateDiagnostics
			.Where(d => !publicErrorIds.Contains(d.Id))
			.ToArray();

		introduced.ShouldBeEmpty(
			$"private nesting introduced error class(es) the public shapes do not produce: {string.Join("; ", introduced.Select(static d => d.ToString()))}");

		// The control, and it is the one that stops a guard that skips EVERYTHING from passing: the
		// public shapes must still reach the generated registries.
		privateGenerated.ShouldBeGreaterThan(0);
		publicGenerated.ShouldBeGreaterThan(0);
	}

	private static (ImmutableArray<Diagnostic> Diagnostics, int GeneratedFileCount) RunEveryGenerator(string sourceCode)
	{
		var compilation = CreateConsumerCompilation(sourceCode);

		var generators = typeof(HandlerRegistrySourceGenerator).Assembly
			.GetTypes()
			.Where(static type => type is { IsAbstract: false, IsGenericTypeDefinition: false }
				&& typeof(IIncrementalGenerator).IsAssignableFrom(type))
			.Select(static type => (IIncrementalGenerator)Activator.CreateInstance(type)!)
			.Select(GeneratorExtensions.AsSourceGenerator)
			.ToArray();

		generators.ShouldNotBeEmpty("the generator assembly must expose incremental generators");

		GeneratorDriver driver = CSharpGeneratorDriver.Create(generators);
		driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

		// Only errors: the consumer's own build is what this protects, and warnings in generated
		// source are a separate concern from a name the generated file cannot see.
		var errors = output.GetDiagnostics()
			.Where(static d => d.Severity == DiagnosticSeverity.Error)
			.ToImmutableArray();

		return (errors, driver.GetRunResult().GeneratedTrees.Length);
	}

	/// <summary>
	///     Computed ONCE and shared by every run in this class. Deriving it per call from
	///     <see cref="AppDomain.GetAssemblies" /> made the differential arm order-dependent: an
	///     assembly loaded lazily between two runs put a reference in one closure and not the other,
	///     so the second run lacked an error the first had and the subset check flipped on test
	///     ordering rather than on anything about the generators.
	/// </summary>
	private static readonly Lazy<IReadOnlyList<MetadataReference>> ConsumerReferences = new(static () =>
	{
		var byPath = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);

		void Add(string? location)
		{
			if (!string.IsNullOrEmpty(location) && !byPath.ContainsKey(location))
			{
				byPath[location] = MetadataReference.CreateFromFile(location);
			}
		}

		// Anchors first, so a lazily-loaded assembly is present regardless of what has run before.
		foreach (var anchor in new[]
			{
				typeof(object),
				typeof(Task),
				typeof(IServiceProvider),
				typeof(Excalibur.Dispatch.IDispatchMessage),
				typeof(System.Text.Json.JsonSerializer),
				typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection),
				typeof(Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions),
			})
		{
			Add(anchor.Assembly.Location);
		}

		foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies().Where(static a => !a.IsDynamic))
		{
			Add(assembly.Location);
		}

		return [.. byPath.Values];
	});

	/// <summary>
	///     A compilation shaped like a consumer's project: a DISTINCT assembly, which is what makes the
	///     accessibility question real, referencing the package closure a consumer would have.
	/// </summary>
	private static CSharpCompilation CreateConsumerCompilation(string sourceCode) =>
		CSharpCompilation.Create(
			"ConsumerAssembly",
			[CSharpSyntaxTree.ParseText(sourceCode)],
			ConsumerReferences.Value,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
}
