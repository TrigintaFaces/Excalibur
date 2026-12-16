// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Messaging;

/// <summary>
/// Unit and integration tests for <see cref="DispatchActionExtensionGenerator"/>.
/// Validates that typed dispatch extension methods are correctly generated for
/// concrete <c>IDispatchAction&lt;TResponse&gt;</c> types, enabling TResponse inference.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "SourceGenerators")]
[Trait("Pattern", "Regression")]
public sealed class DispatchActionExtensionGeneratorShould
{
	#region Structural Tests

	[Fact]
	public void ImplementIIncrementalGenerator()
	{
		typeof(DispatchActionExtensionGenerator).GetInterfaces()
			.ShouldContain(typeof(IIncrementalGenerator));
	}

	[Fact]
	public void HaveGeneratorAttribute()
	{
		var attributes = typeof(DispatchActionExtensionGenerator)
			.GetCustomAttributes(typeof(GeneratorAttribute), false);
		attributes.ShouldNotBeEmpty();
	}

	[Fact]
	public void BeInstantiable()
	{
		var generator = new DispatchActionExtensionGenerator();
		generator.ShouldNotBeNull();
	}

	[Fact]
	public void BeSealed()
	{
		typeof(DispatchActionExtensionGenerator).IsSealed.ShouldBeTrue();
	}

	#endregion

	#region Generator Driver Tests

	[Fact]
	public void GenerateTypedExtensions_ForConcreteActionType()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class CreateOrderCommand : IDispatchAction<Guid> { }
			}
			""";

		var result = RunGenerator(source);

		result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
		result.GeneratedTrees.ShouldNotBeEmpty();

		var generatedFiles = result.GeneratedTrees
			.Select(t => System.IO.Path.GetFileName(t.FilePath)).ToList();
		generatedFiles.ShouldContain("TypedDispatchExtensions.g.cs");
	}

	[Fact]
	public void GenerateDispatchAsyncOverload_ForConcreteActionType()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class CreateOrderCommand : IDispatchAction<Guid> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		text.ShouldContain("DispatchAsync");
		text.ShouldContain("global::TestApp.CreateOrderCommand");
		text.ShouldContain("global::System.Guid");
		// The generated overload returns the dispatcher's awaitable unchanged, typed response included.
		text.ShouldContain("public static ValueTask<MessageResult<global::System.Guid>> DispatchAsync(");
		text.ShouldNotContain("Task<IMessageResult<");
	}

	// NOTE: DispatchChildAsync generation was retired (yensbc / ADR-343) — the context-free DispatchAsync
	// auto-childs under an ambient context, so a separate generated child overload no longer exists.

	[Fact]
	public void GenerateContextOverload_ForConcreteActionType()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class CreateOrderCommand : IDispatchAction<Guid> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		// Should contain the IMessageContext overload
		text.ShouldContain("IMessageContext context");
	}

	[Fact]
	public void GenerateAggressiveInlining_OnAllMethods()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class CreateOrderCommand : IDispatchAction<Guid> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		// All generated methods should have AggressiveInlining
		text.ShouldContain("MethodImpl(MethodImplOptions.AggressiveInlining)");
	}

	[Fact]
	public void GenerateInCorrectNamespace()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class CreateOrderCommand : IDispatchAction<Guid> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		text.ShouldContain("namespace Excalibur.Dispatch;");
	}

	[Fact]
	public void GenerateGeneratedCodeAttribute()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class CreateOrderCommand : IDispatchAction<Guid> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		text.ShouldContain("[System.CodeDom.Compiler.GeneratedCode(\"Excalibur.Dispatch.SourceGenerators\"");
	}

	#endregion

	#region Exclusion Tests

	[Fact]
	public void CompileAccessibleExtensionsWithoutNamingInaccessibleOrOpenContainingTypes()
	{
		const string source = """
			using Excalibur.Dispatch;
			namespace Consumer;
			public class Host
			{
			    private sealed class PrivateAction : IDispatchAction<int>;
			    protected sealed class ProtectedAction : IDispatchAction<int>;
			    private protected sealed class PrivateProtectedAction : IDispatchAction<int>;
			    private class PrivateContainer { public sealed class HiddenNestedAction : IDispatchAction<int>; }
			    public sealed class PublicAction : IDispatchAction<int>;
			    internal sealed class InternalAction : IDispatchAction<int>;
			    protected internal sealed class ProtectedInternalAction : IDispatchAction<int>;
			}
			public class OpenContainer<T> { public sealed class OpenNestedAction : IDispatchAction<int>; }
			file sealed class FileAction : IDispatchAction<int>;
			file class FileContainer { public sealed class FileNestedAction : IDispatchAction<int>; }
			""";
		var generated = CompileGeneratedExtensions(CreateCompilation(source));
		generated.ShouldContain("global::Consumer.Host.PublicAction");
		generated.ShouldContain("global::Consumer.Host.InternalAction");
		generated.ShouldContain("global::Consumer.Host.ProtectedInternalAction");
		generated.ShouldNotContain("PrivateAction");
		generated.ShouldNotContain("ProtectedAction");
		generated.ShouldNotContain("PrivateProtectedAction");
		generated.ShouldNotContain("HiddenNestedAction");
		generated.ShouldNotContain("OpenNestedAction");
		generated.ShouldNotContain("FileAction");
		generated.ShouldNotContain("FileNestedAction");
	}

	[Fact]
	public void CompileExtensionsWithoutNamingPrivateQueryWithCrossAssemblyInheritedResponse()
	{
		const string contracts = """
			using Excalibur.Dispatch;
			namespace ReferencedContracts;
			public interface IResult;
			public abstract class QueryBase : IDispatchAction<IResult>;
			""";
		using var contractImage = new MemoryStream();
		CreateCompilation(contracts, "ReferencedContracts").Emit(contractImage).Diagnostics
			.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
		const string consumer = """
			namespace Consumer;
			public static class Host
			{
			    private sealed class PrivateDerivedQuery : ReferencedContracts.QueryBase;
			    internal sealed class VisibleDerivedQuery : ReferencedContracts.QueryBase;
			}
			""";
		var compilation = CreateCompilation(consumer, "ConsumerAssembly")
			.AddReferences(MetadataReference.CreateFromImage(contractImage.ToArray()));
		var generated = CompileGeneratedExtensions(compilation);
		generated.ShouldNotContain("PrivateDerivedQuery");
		generated.ShouldContain("global::Consumer.Host.VisibleDerivedQuery");
		generated.ShouldContain("global::ReferencedContracts.IResult");
	}

	[Fact]
	public void SkipAbstractTypes()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public abstract class AbstractCommand : IDispatchAction<Guid> { }
			}
			""";

		var result = RunGenerator(source);

		// Should either not generate the file, or not include the abstract type
		var tree = result.GeneratedTrees
			.FirstOrDefault(t => t.FilePath.EndsWith("TypedDispatchExtensions.g.cs"));

		if (tree is not null)
		{
			var text = tree.GetText().ToString();
			text.ShouldNotContain("AbstractCommand");
		}
	}

	[Fact]
	public void SkipOpenGenericTypes()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class GenericCommand<T> : IDispatchAction<T> { }
			}
			""";

		var result = RunGenerator(source);

		var tree = result.GeneratedTrees
			.FirstOrDefault(t => t.FilePath.EndsWith("TypedDispatchExtensions.g.cs"));

		if (tree is not null)
		{
			var text = tree.GetText().ToString();
			text.ShouldNotContain("GenericCommand");
		}
	}

	[Fact]
	public void NotGenerateForEmptyCompilation()
	{
		const string source = """
			namespace TestApp
			{
			    public class NotAnAction { }
			}
			""";

		var result = RunGenerator(source);

		var tree = result.GeneratedTrees
			.FirstOrDefault(t => t.FilePath.EndsWith("TypedDispatchExtensions.g.cs"));
		tree.ShouldBeNull();
	}

	#endregion

	#region Multiple Types Tests

	[Fact]
	public void GenerateForMultipleActionTypes()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class CreateOrderCommand : IDispatchAction<Guid> { }
			    public class GetOrderQuery : IDispatchAction<string> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		text.ShouldContain("global::TestApp.CreateOrderCommand");
		text.ShouldContain("global::TestApp.GetOrderQuery");
		text.ShouldContain("global::System.Guid");
		text.ShouldContain("string");
	}

	[Fact]
	public void DeduplicateTypesFromMultipleSyntaxNodes()
	{
		// A partial class can appear in multiple syntax trees
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class CreateOrderCommand : IDispatchAction<Guid> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		// Count method signatures for CreateOrderCommand — should be exactly 2
		// (DispatchAsync, DispatchAsync with context). DispatchChildAsync was retired (yensbc / ADR-343).
		var methodSignatures = text.Split('\n')
			.Where(l => l.Contains("global::TestApp.CreateOrderCommand") &&
			            l.Contains("DispatchAsync"))
			.ToList();
		methodSignatures.Count.ShouldBe(2);
	}

	[Fact]
	public void HandleTypesInDifferentNamespaces()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp.Orders
			{
			    public class CreateOrderCommand : IDispatchAction<Guid> { }
			}

			namespace TestApp.Inventory
			{
			    public class CreateOrderCommand : IDispatchAction<int> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		// Both should appear with fully qualified names — no collision
		text.ShouldContain("global::TestApp.Orders.CreateOrderCommand");
		text.ShouldContain("global::TestApp.Inventory.CreateOrderCommand");
	}

	[Fact]
	public void ReportDiscoveredActionCount()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class Command1 : IDispatchAction<Guid> { }
			    public class Command2 : IDispatchAction<int> { }
			    public class Command3 : IDispatchAction<string> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		text.ShouldContain("Action types discovered: 3");
	}

	#endregion

	#region Generated Code Structure Tests

	[Fact]
	public void GenerateForwardingToDispatcherContextExtensions()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class CreateOrderCommand : IDispatchAction<Guid> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		// Verify the generated methods forward to the correct existing methods.
		// (DispatchChildAsync forwarding was retired — yensbc / ADR-343.)
		text.ShouldContain("DispatcherContextExtensions.DispatchAsync<");
	}

	[Fact]
	public void GenerateNullableEnable()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class CreateOrderCommand : IDispatchAction<Guid> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		text.ShouldContain("#nullable enable");
	}

	[Fact]
	public void GenerateAutoGeneratedHeader()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class CreateOrderCommand : IDispatchAction<Guid> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		text.ShouldContain("// <auto-generated/>");
	}

	[Fact]
	public void GenerateXmlDocumentation()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class CreateOrderCommand : IDispatchAction<Guid> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		// Should contain XML docs for the class and methods
		text.ShouldContain("/// <summary>");
		text.ShouldContain("compile-time type inference");
	}

	#endregion

	#region Value Type Tests

	[Fact]
	public void HandleValueTypeResponseCorrectly()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class IncrementCounter : IDispatchAction<int> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		text.ShouldContain("global::TestApp.IncrementCounter");
		text.ShouldContain("int");
	}

	[Fact]
	public void HandleCustomResponseTypeCorrectly()
	{
		const string source = """
			using System;
			using System.Threading;
			using System.Threading.Tasks;
			using Excalibur.Dispatch;

			namespace TestApp
			{
			    public class OrderResult
			    {
			        public Guid OrderId { get; set; }
			    }

			    public class CreateOrderCommand : IDispatchAction<OrderResult> { }
			}
			""";

		var result = RunGenerator(source);
		var text = GetGeneratedText(result, "TypedDispatchExtensions.g.cs");

		text.ShouldContain("global::TestApp.CreateOrderCommand");
		text.ShouldContain("global::TestApp.OrderResult");
	}

	#endregion

	#region Helpers

	private static string CompileGeneratedExtensions(CSharpCompilation compilation)
	{
		compilation = compilation.AddReferences(MetadataReference.CreateFromFile(
			typeof(Excalibur.Dispatch.Delivery.Handlers.HandlerInvokerAot).Assembly.Location));
		compilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
		GeneratorDriver driver = CSharpGeneratorDriver.Create(new DispatchActionExtensionGenerator());
		driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
		diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
		output.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
		using var image = new MemoryStream();
		output.Emit(image).Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
		return GetGeneratedText(driver.GetRunResult(), "TypedDispatchExtensions.g.cs");
	}

	private static CSharpCompilation CreateCompilation(string sourceCode, string assemblyName = "TestAssembly")
	{
		var syntaxTree = CSharpSyntaxTree.ParseText(sourceCode);

		var references = new List<MetadataReference>
		{
			MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
			MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
			MetadataReference.CreateFromFile(typeof(IServiceProvider).Assembly.Location),
		};

		// Add Excalibur.Dispatch.Abstractions assembly for IDispatchAction<T>
		var abstractionsAssembly = typeof(Excalibur.Dispatch.IDispatchMessage).Assembly;
		references.Add(MetadataReference.CreateFromFile(abstractionsAssembly.Location));

		// Add system runtime references needed for compilation
		var runtimeDir = System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location);
		var runtimeAssemblies = new[]
		{
			"System.Runtime.dll",
			"System.Collections.dll",
			"System.Threading.Tasks.dll",
			"System.ComponentModel.dll",
			"netstandard.dll",
		};

		foreach (var asm in runtimeAssemblies)
		{
			var path = System.IO.Path.Combine(runtimeDir!, asm);
			if (System.IO.File.Exists(path))
			{
				references.Add(MetadataReference.CreateFromFile(path));
			}
		}

		return CSharpCompilation.Create(
			assemblyName,
			[syntaxTree],
			references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
	}

	private static GeneratorDriverRunResult RunGenerator(string sourceCode)
	{
		var compilation = CreateCompilation(sourceCode);
		var generator = new DispatchActionExtensionGenerator();

		GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
		driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
		return driver.GetRunResult();
	}

	private static string GetGeneratedText(GeneratorDriverRunResult result, string fileName)
	{
		var tree = result.GeneratedTrees
			.FirstOrDefault(t => t.FilePath.EndsWith(fileName));
		tree.ShouldNotBeNull($"Expected generated file '{fileName}' was not produced.");
		return tree.GetText().ToString();
	}

	#endregion
}
