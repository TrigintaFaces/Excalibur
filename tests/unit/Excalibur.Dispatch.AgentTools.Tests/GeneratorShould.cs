// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.AgentTools.SourceGenerators;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Excalibur.Dispatch.AgentTools.Tests;

/// <summary>
/// The generator emits registration only, and refuses at build time each tool shape that cannot be exposed.
/// </summary>
[Trait("Category", "Unit")]
public sealed class GeneratorShould
{
	private const string Usings = """
		using System;
		using System.Collections.Generic;
		using System.ComponentModel;
		using System.Text.Json;
		using System.Text.Json.Serialization;
		using Excalibur.Dispatch;
		using Excalibur.Dispatch.AgentTools;
		namespace App;

		""";

	private const string Valid = """
		public enum Kind { One, Two }
		public sealed record Receipt(string Number, Kind Kind);
		/// <summary>Moves money.</summary>
		/// <param name="From">Where the money comes from.</param>
		[AgentTool("transfer_funds", RequiresApproval = true)]
		public sealed record TransferFunds(string From, [Description("Where it goes.")] string To, Kind? Kind) : IDispatchAction<Receipt>;
		[JsonSerializable(typeof(TransferFunds))]
		[JsonSerializable(typeof(Receipt))]
		internal sealed partial class Json : JsonSerializerContext;
		""";

	[Fact]
	public void Emit_one_registration_call_that_compiles_and_carries_what_the_attribute_states()
	{
		var (diagnostics, source, compiled) = Run(Valid);

		diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
		compiled.Where(static d => d.Severity == DiagnosticSeverity.Error && !d.Id.StartsWith("SYSLIB", StringComparison.Ordinal))
			.Select(static d => d.ToString()).ShouldBeEmpty();
		source.ShouldNotBeNull();
		source.ShouldContain("internal static class GeneratedAgentToolRegistrationExtensions");
		source.ShouldContain("tools.AddTool<global::App.TransferFunds, global::App.Receipt>(static options =>");
		source.ShouldContain("options.Name = \"transfer_funds\";");
		source.ShouldContain("options.Description = \"Moves money.\";");
		source.ShouldContain("options.RequiresApproval = true;");
		source.ShouldContain("options.MemberDescriptions[\"From\"] = \"Where the money comes from.\";");
		source.ShouldContain("options.MemberDescriptions[\"To\"] = \"Where it goes.\";");
		source.ShouldContain("_ = options.UseEnum<global::App.Kind>();");

		// Registration only: no schema and no reader are generated.
		source.ShouldNotContain("\"properties\"");
		source.ShouldNotContain("Utf8JsonReader");
		source.ShouldNotContain("JsonSchema");

		// The one member with no description from any source is reported, as a warning.
		diagnostics.Single(static d => d.Id == "ATOOL006").GetMessage().ShouldContain("'Kind'");
	}

	[Fact]
	public void Emit_nothing_for_a_project_that_declares_no_tools()
	{
		var (diagnostics, source, _) = Run("public sealed record Plain(string Value) : IDispatchAction;");

		diagnostics.ShouldBeEmpty();
		source.ShouldBeNull();
	}

	[Theory]
	[InlineData("ATOOL001", """[AgentTool("t", Description = "d")] public sealed record T(string A) : IDispatchEvent;""")]
	[InlineData("ATOOL002", """[AgentTool("has space", Description = "d")] public sealed record T(string A) : IDispatchAction;""")]
	[InlineData("ATOOL003", """
		[AgentTool("same", Description = "d")] public sealed record T(string A) : IDispatchAction;
		[AgentTool("same", Description = "d")] public sealed record U(string A) : IDispatchAction;
		""")]
	[InlineData("ATOOL004", """[AgentTool("t", Description = "d")] public abstract record T(string A) : IDispatchAction;""")]
	[InlineData("ATOOL005", """[AgentTool("t")] public sealed record T(string A) : IDispatchAction;""")]
	[InlineData("ATOOL010", """[AgentTool("t", Description = "d")] public sealed record T(object A) : IDispatchAction;""")]
	[InlineData("ATOOL011", """
		public sealed class C : JsonConverter<int> { public override int Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => 0; public override void Write(Utf8JsonWriter w, int v, JsonSerializerOptions o) { } }
		[AgentTool("t", Description = "d")] public sealed record T([property: JsonConverter(typeof(C))] int A) : IDispatchAction;
		""")]
	[InlineData("ATOOL012", """
		[JsonPolymorphic] [JsonDerivedType(typeof(Cat))] public class Animal { } public sealed class Cat : Animal { }
		[AgentTool("t", Description = "d")] public sealed record T(Animal A) : IDispatchAction;
		""")]
	[InlineData("ATOOL013", """[AgentTool("t", Description = "d")] public sealed record T(Dictionary<int, string> A) : IDispatchAction;""")]
	[InlineData("ATOOL014", """
		public sealed class Node { public Node? Next { get; set; } }
		[AgentTool("t", Description = "d")] public sealed record T(Node A) : IDispatchAction;
		""")]
	[InlineData("ATOOL015", """
		[AgentTool("t", Description = "d")] public sealed record T(string A) : IDispatchAction { [JsonExtensionData] public Dictionary<string, JsonElement>? Rest { get; set; } }
		""")]
	public void Refuse_at_build_time(string id, string declaration)
	{
		var (diagnostics, source, _) = Run(declaration + "\n[JsonSerializable(typeof(T))] internal sealed partial class Json : JsonSerializerContext;");

		var diagnostic = diagnostics.FirstOrDefault(d => d.Id == id).ShouldNotBeNull($"expected {id}; got {string.Join(", ", diagnostics.Select(static d => d.Id))}");
		diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);

		// A refused tool is not registered.
		(source ?? string.Empty).ShouldNotContain("AddTool<global::App.T>");
	}

	[Fact]
	public void Name_all_three_fixes_when_a_tool_has_no_description()
	{
		var (diagnostics, _, _) = Run("""[AgentTool("t")] public sealed record T(string A) : IDispatchAction;""");

		var message = diagnostics.Single(static d => d.Id == "ATOOL005").GetMessage();
		message.ShouldContain("Description on [AgentTool]");
		message.ShouldContain("[Description]");
		message.ShouldContain("<summary>");
	}

	[Fact]
	public void Warn_when_a_tool_type_is_in_no_json_context_and_still_register_it()
	{
		var (diagnostics, source, _) = Run("""[AgentTool("t", Description = "d")] public sealed record T([property: Description("a")] string A) : IDispatchAction;""");

		diagnostics.Single(static d => d.Id == "ATOOL020").Severity.ShouldBe(DiagnosticSeverity.Warning);
		source.ShouldNotBeNull().ShouldContain("tools.AddTool<global::App.T>");
	}

	[Theory]
	[InlineData("build_property.PublishAot")]
	[InlineData("build_property.PublishTrimmed")]
	[InlineData("build_property.IsAotCompatible")]
	public void Make_a_missing_json_context_entry_an_error_in_a_trimmed_or_ahead_of_time_project(string property)
	{
		var (diagnostics, source, _) = Run(
			"""[AgentTool("t", Description = "d")] public sealed record T([property: Description("a")] string A) : IDispatchAction;""",
			new Dictionary<string, string> { [property] = "true" });

		diagnostics.Single(static d => d.Id == "ATOOL021").Severity.ShouldBe(DiagnosticSeverity.Error);
		diagnostics.ShouldNotContain(static d => d.Id == "ATOOL020");
		(source ?? string.Empty).ShouldNotContain("AddTool<global::App.T>");
	}

	private static (ImmutableArray<Diagnostic> Generator, string? Source, ImmutableArray<Diagnostic> Compiled) Run(
		string declarations, Dictionary<string, string>? buildProperties = null)
	{
		// Make sure the assemblies the source refers to are loaded before the references are collected.
		_ = typeof(AgentToolAttribute).Assembly;
		_ = typeof(IDispatchAction).Assembly;
		_ = typeof(System.ComponentModel.DescriptionAttribute).Assembly;
		_ = typeof(System.Text.Json.Serialization.JsonSerializerContext).Assembly;
		_ = typeof(Microsoft.Extensions.AI.AIFunction).Assembly;

		var references = AppDomain.CurrentDomain.GetAssemblies()
			.Where(static assembly => !assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
			.Select(static assembly => (MetadataReference)MetadataReference.CreateFromFile(assembly.Location));

		var compilation = CSharpCompilation.Create(
			"GeneratorInput",
			[CSharpSyntaxTree.ParseText(Usings + declarations, new CSharpParseOptions(LanguageVersion.Latest, DocumentationMode.Parse))],
			references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

		GeneratorDriver driver = CSharpGeneratorDriver.Create(
			generators: [new AgentToolRegistrationGenerator().AsSourceGenerator()],
			parseOptions: (CSharpParseOptions)compilation.SyntaxTrees[0].Options,
			optionsProvider: new BuildProperties(buildProperties ?? []));
		driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out _);

		var result = driver.GetRunResult().Results.Single();
		var source = result.GeneratedSources.Length == 0 ? null : result.GeneratedSources[0].SourceText.ToString();

		// Errors of the consumer's own source that no generator in this run would resolve (the JSON context's
		// generated half is missing) are not this generator's output.
		var compiled = updated.GetDiagnostics()
			.Where(static d => d.Location.SourceTree is { } tree && tree.FilePath.EndsWith(".g.cs", StringComparison.Ordinal))
			.ToImmutableArray();
		return (result.Diagnostics, source, compiled);
	}

	private sealed class BuildProperties(Dictionary<string, string> values) : AnalyzerConfigOptionsProvider
	{
		public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(values);

		public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

		public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;

		private sealed class Options(Dictionary<string, string> values) : AnalyzerConfigOptions
		{
			public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
		}
	}
}
