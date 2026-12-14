// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Collections.Immutable;
using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;


namespace Excalibur.Dispatch.SourceGenerators;

/// <summary>
/// Source generator that creates compile-time handler invokers for AOT compatibility.
/// Generates static methods to invoke handlers without reflection.
/// </summary>
[Generator]
public sealed class HandlerInvokerSourceGenerator : IIncrementalGenerator
{
	private static readonly HashSet<string> HandlerInterfaces =
	[
		"Excalibur.Dispatch.IActionHandler`1", "Excalibur.Dispatch.IActionHandler`2",
		"Excalibur.Dispatch.IEventHandler`1", "Excalibur.Dispatch.IDocumentHandler`1"
	];

	/// <summary>
	/// Initializes the handler invoker source generator with the given context.
	/// Sets up syntax providers to find handler implementations and registers
	/// source output generation for compile-time handler invoker creation.
	/// </summary>
	/// <param name="context">The generator initialization context providing access to syntax providers and source output registration.</param>
	public void Initialize(IncrementalGeneratorInitializationContext context)
	{
		// Find all handler implementations
		var handlers = context.SyntaxProvider
			.CreateSyntaxProvider(
				predicate: static (node, _) => IsHandlerCandidate(node),
				transform: static (context, _) => GetHandlerInfo(context))
			.Where(static info => info != null)
			.Select(static (info, _) => info!);

		// Generate the handler invoker registry
		context.RegisterSourceOutput(handlers.Collect(), GenerateHandlerInvokerRegistry);
	}

	private static bool IsHandlerCandidate(SyntaxNode node) =>
		node is ClassDeclarationSyntax { BaseList: not null } or RecordDeclarationSyntax { BaseList: not null };

	private static HandlerInfo? GetHandlerInfo(GeneratorSyntaxContext context)
	{
		if (context.SemanticModel.GetDeclaredSymbol(context.Node) is not INamedTypeSymbol typeSymbol || typeSymbol.TypeKind != TypeKind.Class || typeSymbol.IsAbstract ||
			typeSymbol.IsGenericType || !CanNameType(typeSymbol, context.SemanticModel.Compilation))
		{
			return null;
		}

		// Find implemented handler interfaces
		var handlerInterfaces = new List<HandlerInterfaceInfo>();

		foreach (var @interface in typeSymbol.AllInterfaces)
		{
			if (!@interface.IsGenericType)
			{
				continue;
			}

			var compilation = context.SemanticModel.Compilation;
			if (!HandlerInterfaces.Any(name => SymbolEqualityComparer.Default.Equals(
				@interface.OriginalDefinition, compilation.GetTypeByMetadataName(name))))
			{
				continue;
			}

			var messageType = @interface.TypeArguments[0];
			var resultType = @interface.TypeArguments.Length > 1 ? @interface.TypeArguments[1] : null;
			if (!CanNameType(messageType, compilation) || (resultType is not null && !CanNameType(resultType, compilation)))
			{
				continue;
			}

			handlerInterfaces.Add(new HandlerInterfaceInfo
			{
				Kind = @interface.Name,
				InterfaceName = @interface.ToDisplayString(GeneratorDisplayFormats.TypeReference),
				MessageType = messageType,
				ResultType = resultType,
				HasResult = resultType != null,
				InvalidActionResponses = @interface.Name == "IActionHandler" && resultType is null
					? GetDeclaredActionResponses(messageType, compilation)
					: null
			});
		}

		if (handlerInterfaces.Count == 0)
		{
			return null;
		}

		return new HandlerInfo
		{
			HandlerType = typeSymbol,
			FullName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
			SimpleName = typeSymbol.Name,
			Interfaces = handlerInterfaces
		};
	}

	private static string? GetDeclaredActionResponses(ITypeSymbol messageType, Compilation compilation)
	{
		if (messageType is not INamedTypeSymbol named)
		{
			return null;
		}
		var contract = compilation.GetTypeByMetadataName("Excalibur.Dispatch.IDispatchAction`1");
		var responses = named.AllInterfaces.Prepend(named)
			.Where(type => SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, contract))
			.Select(static type => type.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
			.Distinct(StringComparer.Ordinal).OrderBy(static name => name, StringComparer.Ordinal).ToArray();
		return responses.Length == 0 ? null : string.Join(", ", responses);
	}

	private static bool CanNameType(ITypeSymbol type, Compilation compilation)
		=> GeneratorTypeNaming.CanNameType(type, compilation);

	private static void GenerateHandlerInvokerRegistry(SourceProductionContext context, ImmutableArray<HandlerInfo> handlers)
	{
		if (handlers.IsDefaultOrEmpty)
		{
			return;
		}

		var ambiguousPairs = new HashSet<(string Handler, string Message)>();
		foreach (var group in handlers.SelectMany(static handler => handler.Interfaces.Select(contract =>
			(Handler: handler.FullName, Message: contract.MessageType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), Contract: contract.InterfaceName)))
			.GroupBy(static item => (item.Handler, item.Message)))
		{
			var contracts = group.Select(static item => item.Contract).Distinct(StringComparer.Ordinal).OrderBy(static name => name, StringComparer.Ordinal).ToArray();
			if (contracts.Length < 2)
			{
				continue;
			}
			_ = ambiguousPairs.Add(group.Key);
			context.ReportDiagnostic(Diagnostic.Create(new DiagnosticDescriptor(
				"HND002", "Ambiguous generated invocation contract",
				"Handler '{0}' declares multiple invocation contracts for message '{1}': {2}. Automatic invocation registration is omitted for this pair. Register one explicit HandlerInvokerRegistry.RegisterInvoker and explicitly compose the chosen closed handler contract in DI before resolving the framework bus.",
				"Excalibur.Dispatch.Messaging.Generators", DiagnosticSeverity.Info, isEnabledByDefault: true),
				Location.None, group.Key.Handler, group.Key.Message, string.Join(", ", contracts)));
		}

		var sb = new StringBuilder();

		// File header
		_ = sb.AppendLine("// <auto-generated/>");
		_ = sb.AppendLine($"// Handler types discovered: {handlers.Length}");
		_ = sb.AppendLine();

		// Imports
		_ = sb.AppendLine("#nullable enable");
		_ = sb.AppendLine("using System.Diagnostics.CodeAnalysis;");
		_ = sb.AppendLine("using System.Runtime.CompilerServices;");
		_ = sb.AppendLine("using Excalibur.Dispatch.Delivery.Handlers;");
		_ = sb.AppendLine();

		_ = sb.AppendLine("namespace Excalibur.Dispatch.Generated;");
		_ = sb.AppendLine();

		// Generate a module initializer that registers invokers into the framework's
		// canonical registry via the complete generated-registration bridges.
		// This ensures HandlerInvokerAot (in the framework assembly) can find
		// the invokers at runtime — partial classes cannot span assemblies.
		_ = sb.AppendLine("/// <summary>");
		_ = sb.AppendLine("/// Generated module initializer that registers AOT-safe handler invokers");
		_ = sb.AppendLine("/// into the framework's <see cref=\"HandlerInvokerRegistry\"/>.");
		_ = sb.AppendLine("/// </summary>");
		_ = sb.AppendLine("internal static class GeneratedHandlerInvokerRegistrations");
		_ = sb.AppendLine("{");

		// Module initializer
		_ = sb.AppendLine("    [ModuleInitializer]");
		_ = sb.AppendLine("    [SuppressMessage(\"Usage\", \"CA2255:The 'ModuleInitializer' attribute should not be used in libraries\",");
		_ = sb.AppendLine("        Justification = \"Required for AOT handler invoker registration\")]");
		_ = sb.AppendLine("    public static void Initialize()");
		_ = sb.AppendLine("    {");

		foreach (var handler in handlers)
		{
			foreach (var @interface in handler.Interfaces)
			{
				if (@interface.InvalidActionResponses is { } declaredResponses)
				{
					context.ReportDiagnostic(Diagnostic.Create(new DiagnosticDescriptor(
						"HND003", "Response-less action handler for a response action",
						"Handler '{0}' uses a response-less action contract for message '{1}', which declares response type(s) '{2}'. Its invalid action bridge is omitted. Use a response-bearing handler contract or explicitly register a compiled adapter with a declared response type and compose that handler in DI before resolving the framework bus.",
						"Excalibur.Dispatch.Messaging.Generators", DiagnosticSeverity.Info, isEnabledByDefault: true),
						Location.None, handler.FullName, @interface.MessageType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), declaredResponses));
					continue;
				}
				if (ambiguousPairs.Contains((handler.FullName, @interface.MessageType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))))
				{
					continue;
				}
				var messageTypeName = @interface.MessageType.ToDisplayString(GeneratorDisplayFormats.TypeReference);

				if (@interface.Kind == "IEventHandler")
				{
					_ = sb.AppendLine($"        PrecompiledDirectDispatchRegistry.RegisterEventHandler<{messageTypeName}, {handler.FullName}>();");
				}
				else if (@interface.Kind == "IDocumentHandler")
				{
					_ = sb.AppendLine($"        PrecompiledDirectDispatchRegistry.RegisterDocumentHandler<{messageTypeName}, {handler.FullName}>();");
				}
				else if (@interface.HasResult)
				{
					var resultTypeName = @interface.ResultType!.ToDisplayString(GeneratorDisplayFormats.TypeReference);
					_ = sb.AppendLine($"        PrecompiledDirectDispatchRegistry.RegisterActionHandler<{messageTypeName}, {handler.FullName}, {resultTypeName}>();");
				}
				else
				{
					_ = sb.AppendLine($"        PrecompiledDirectDispatchRegistry.RegisterActionHandler<{messageTypeName}, {handler.FullName}>();");
				}
			}
		}

		_ = sb.AppendLine("    }");
		_ = sb.AppendLine("}");

		context.AddSource("HandlerInvokerRegistry.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
	}

	private sealed class HandlerInfo
	{
		public INamedTypeSymbol HandlerType { get; set; } = null!;
		public string FullName { get; set; } = string.Empty;
		public string SimpleName { get; set; } = string.Empty;
		public List<HandlerInterfaceInfo> Interfaces { get; set; } = [];
	}

	private sealed class HandlerInterfaceInfo
	{
		public string Kind { get; set; } = string.Empty;
		public string InterfaceName { get; set; } = string.Empty;
		public ITypeSymbol MessageType { get; set; } = null!;
		public ITypeSymbol? ResultType { get; set; }
		public bool HasResult { get; set; }
		public string? InvalidActionResponses { get; set; }
	}
}
