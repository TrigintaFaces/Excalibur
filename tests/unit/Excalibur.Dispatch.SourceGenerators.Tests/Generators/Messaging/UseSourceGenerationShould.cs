// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Messaging;

/// <summary>
/// The generator emits one call, <c>UseSourceGeneration(context)</c>, that states an application's whole
/// source-generation relationship: its handlers, and the JSON context that carries its event metadata.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class UseSourceGenerationShould
{
	private const string Consumer = """
		using System;
		using System.Text.Json;
		using System.Text.Json.Serialization;
		using System.Text.Json.Serialization.Metadata;
		using System.Threading;
		using System.Threading.Tasks;
		using Excalibur.Dispatch;
		using Excalibur.Dispatch.Configuration;
		using Excalibur.Dispatch.Delivery;
		using Microsoft.Extensions.DependencyInjection;
		namespace Consumer;
		public sealed class Message : IDispatchAction;
		public sealed class Handler : IActionHandler<Message>
		{
		    public ValueTask HandleAsync(Message action, IMessageContext context, CancellationToken token) => ValueTask.CompletedTask;
		}
		public sealed class AppContext : JsonSerializerContext
		{
		    public AppContext() : base(null) { }
		    protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
		    public override JsonTypeInfo? GetTypeInfo(Type type) => null;
		}
		public static class Startup
		{
		    public static void Configure(IServiceCollection services) =>
		        services.AddDispatch(dispatch => dispatch.UseSourceGeneration(new AppContext()));
		}
		""";

	[Fact]
	public void EmitACallThatRegistersHandlersAndTheEventContext()
	{
		var (output, generated) = Run(Consumer);

		var registration = generated.Single(static s => s.HintName == "GeneratedHandlerRegistrationExtensions.g.cs")
			.SourceText.ToString();
		registration.ShouldContain("UseSourceGeneration<");
		registration.ShouldContain("builder.AddDiscoveredHandlers(lifetime)");
		registration.ShouldContain("AddAotEventSerializer(jsonContext)");

		using var assembly = new MemoryStream();
		output.Emit(assembly).Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
	}

	private static (Compilation Output, IReadOnlyList<GeneratedSourceResult> Generated) Run(string source)
	{
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
			.Append(typeof(IDispatchMessage).Assembly.Location)
			.Append(typeof(Excalibur.Dispatch.Delivery.Handlers.HandlerActivator).Assembly.Location)
			.Distinct(StringComparer.Ordinal)
			.Select(static path => MetadataReference.CreateFromFile(path));
		var compilation = CSharpCompilation.Create("UseSourceGenerationConsumer", [CSharpSyntaxTree.ParseText(source)], references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
		GeneratorDriver driver = CSharpGeneratorDriver.Create(new HandlerRegistrySourceGenerator());
		driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
		return (output, driver.GetRunResult().Results.Single().GeneratedSources);
	}
}
