// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Caching;

/// <summary>
/// A consumer project that declares an <c>ICacheable&lt;T&gt;</c> message still compiles once every generator the
/// <c>Excalibur.Dispatch</c> package ships has run over it.
/// </summary>
/// <remarks>
/// The arm compiles the GENERATED output, not just the generators' own diagnostics: a generator that emits code
/// referring to members that do not exist reports nothing about it, and only the consumer's compiler does.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class CacheableConsumerCompilesShould
{
	// What <ImplicitUsings>enable</ImplicitUsings> adds to an SDK project.
	private const string ImplicitUsings = """
		global using System;
		global using System.Collections.Generic;
		global using System.IO;
		global using System.Linq;
		global using System.Net.Http;
		global using System.Threading;
		global using System.Threading.Tasks;
		""";

	private const string ConsumerSource = """
		using Excalibur.Dispatch;
		using Excalibur.Dispatch.Caching;

		namespace Consumer;

		public sealed record ParcelView(string Id);

		public sealed record ParcelQuery(string Id) : ICacheable<ParcelView>
		{
			public int ExpirationSeconds => 60;

			public string GetCacheKey() => $"parcel:{Id}";

			public bool ShouldCache(object? result) => true;
		}
		""";

	[Fact]
	public void Compile_a_cacheable_message_after_every_shipped_generator_has_run()
	{
		var (errors, generatedTrees) = CompileThroughShippedGenerators(ConsumerSource);

		generatedTrees.ShouldBeGreaterThan(0, "control: the shipped generators must have run over the consumer");
		errors.ShouldBeEmpty();
	}

	[Fact]
	public void Report_an_error_the_consumer_wrote_so_the_compile_check_can_fail()
	{
		var (errors, _) = CompileThroughShippedGenerators(ConsumerSource + "\npublic sealed class Broken { int X => \"no\"; }\n");

		errors.ShouldContain(static e => e.Contains("CS0029", StringComparison.Ordinal));
	}

	private static (string[] Errors, int GeneratedTrees) CompileThroughShippedGenerators(string source)
	{
		var compilation = CSharpCompilation.Create(
			"Consumer",
			[
				CSharpSyntaxTree.ParseText(ImplicitUsings, new CSharpParseOptions(LanguageVersion.Preview)),
				CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)),
			],
			References(),
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

		var generators = typeof(ProjectionTagResolverGenerator).Assembly.GetTypes()
			.Where(static t => t.GetCustomAttribute<GeneratorAttribute>() is not null && typeof(IIncrementalGenerator).IsAssignableFrom(t))
			.Select(static t => ((IIncrementalGenerator)Activator.CreateInstance(t)!).AsSourceGenerator())
			.ToArray();

		_ = CSharpGeneratorDriver.Create(generators, parseOptions: new CSharpParseOptions(LanguageVersion.Preview))
			.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

		var errors = output.GetDiagnostics()
			.Where(static d => d.Severity == DiagnosticSeverity.Error)
			.Select(static d => $"{d.Id}: {d.GetMessage()} @ {d.Location.SourceTree?.FilePath}")
			.ToArray();

		return (errors, output.SyntaxTrees.Count() - compilation.SyntaxTrees.Length);
	}

	private static List<MetadataReference> References()
	{
		var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
			.Split(Path.PathSeparator)
			.Concat(Directory.GetFiles(AppContext.BaseDirectory, "*.dll"))
			.GroupBy(static p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
			.Select(static g => g.First());

		var references = new List<MetadataReference>();
		foreach (var path in paths)
		{
			try
			{
				using var stream = File.OpenRead(path);
				if (new System.Reflection.PortableExecutable.PEReader(stream).HasMetadata)
				{
					references.Add(MetadataReference.CreateFromFile(path));
				}
			}
			catch (BadImageFormatException)
			{
				// A native library in the output folder; it carries no metadata to reference.
			}
		}

		return references;
	}
}
