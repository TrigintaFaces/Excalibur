// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Messaging;

[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "Regression")]
public sealed class HandlerRegistryContextAwarenessShould
{
	[Theory]
	[InlineData("explicit")]
	[InlineData("inherited")]
	[InlineData("throwing-property")]
	[InlineData("property-only")]
	[InlineData("foreign-interface")]
	public void CompileConsistentContextMetadataAndSetters(string kind)
	{
		var declaration = kind switch
		{
			"inherited" => "public abstract class Base : IMessageContextAware { void IMessageContextAware.SetContext(IMessageContext context) { } } public sealed class Handler : Base, IActionHandler<Message>",
			"foreign-interface" => "public sealed class Handler : Foreign.IMessageContextAware, IActionHandler<Message>",
			"property-only" => "public sealed class Handler : IActionHandler<Message>",
			_ => "public sealed class Handler : IMessageContextAware, IActionHandler<Message>"
		};
		var contextMember = kind switch
		{
			"property-only" => "public IMessageContext? Context { get; set; }",
			"throwing-property" => "void IMessageContextAware.SetContext(IMessageContext context) { } public IMessageContext? Context { get => null; set => throw new System.InvalidOperationException(); }",
			"explicit" => "void IMessageContextAware.SetContext(IMessageContext context) { }",
			_ => string.Empty
		};
		var source = $$"""
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;
			using Excalibur.Dispatch.Delivery;
			namespace Foreign { public interface IMessageContextAware { } }
			namespace Consumer
			{
			    public sealed class Message : IDispatchAction;
			    {{declaration}}
			    {
			        {{contextMember}}
			        public ValueTask HandleAsync(Message message, IMessageContext context, CancellationToken token) => ValueTask.CompletedTask;
			    }
			}
			""";
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
			.Append(typeof(IDispatchMessage).Assembly.Location)
			.Append(typeof(Excalibur.Dispatch.Delivery.Handlers.HandlerActivator).Assembly.Location)
			.Distinct(StringComparer.Ordinal)
			.Select(static path => MetadataReference.CreateFromFile(path));
		var compilation = CSharpCompilation.Create("ContextAwareConsumer", [CSharpSyntaxTree.ParseText(source)], references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
		GeneratorDriver driver = CSharpGeneratorDriver.Create(new HandlerRegistrySourceGenerator());
		driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
		diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
		using var assembly = new MemoryStream();
		output.Emit(assembly).Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
		var generated = driver.GetRunResult().Results.Single().GeneratedSources;
		var setters = generated.Single(static source => source.HintName == "GeneratedHandlerActivatorRegistrations.g.cs").SourceText.ToString();
		if (kind == "foreign-interface")
		{
			setters.ShouldNotContain("RegisterContextSetter<");
		}
		else
		{
			setters.Split("RegisterContextSetter<", StringSplitOptions.None).Length.ShouldBe(2);
			if (kind == "property-only")
			{
				setters.ShouldContain("handler.Context = context");
			}
			else
			{
				setters.Split(".SetContext(context)", StringSplitOptions.None).Length.ShouldBe(2);
				setters.ShouldNotContain("handler.Context = context");
			}
		}
	}
}
