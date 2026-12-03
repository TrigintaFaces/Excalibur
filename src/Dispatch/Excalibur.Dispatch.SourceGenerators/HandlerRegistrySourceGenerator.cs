// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Immutable;
using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Excalibur.Dispatch.SourceGenerators;

/// <summary>
/// Source generator that discovers all message handlers at compile time and generates
/// registration code for AOT-friendly handler discovery.
/// </summary>
[Generator]
public sealed class HandlerRegistrySourceGenerator : IIncrementalGenerator
{
	/// <summary>
	/// Initializes the handler registry source generator with the given context.
	/// Sets up syntax providers to find handler class declarations and registers
	/// source output generation for compile-time handler registry creation.
	/// </summary>
	/// <param name="context">The generator initialization context providing access to syntax providers and source output registration.</param>
	public void Initialize(IncrementalGeneratorInitializationContext context)
	{
		// Only equatable value models leave the transform, and the output reads nothing else, so an edit that
		// changes no handler leaves every step cached and the generator does no work.
		var handlers = context.SyntaxProvider
			.CreateSyntaxProvider(
				predicate: static (s, _) => s is ClassDeclarationSyntax { BaseList: not null },
				transform: static (ctx, ct) => CollectHandlers(
					ctx.SemanticModel.GetDeclaredSymbol((ClassDeclarationSyntax)ctx.Node, ct) as INamedTypeSymbol))
			.SelectMany(static (models, _) => models)
			.WithTrackingName("HandlerModels")
			.Collect()
			.WithTrackingName("CollectedHandlerModels");

		// UseSourceGeneration names JsonSerializerContext and AddAotEventSerializer, so it is emitted only where the
		// compilation can see both; a bool keeps the pipeline's equality cheap.
		var canUseSourceGeneration = context.CompilationProvider
			.Select(static (compilation, _) =>
				compilation.GetTypeByMetadataName("System.Text.Json.Serialization.JsonSerializerContext") is not null
				&& compilation.GetTypeByMetadataName("Microsoft.Extensions.DependencyInjection.AotEventSerializerServiceCollectionExtensions") is not null);

		context.RegisterSourceOutput(
			handlers.Combine(canUseSourceGeneration),
			static (productionContext, input) => GenerateHandlerCode(productionContext, input.Left, input.Right));
	}

	private static void GenerateHandlerCode(SourceProductionContext context, ImmutableArray<HandlerInfo> models, bool emitUseSourceGeneration)
	{
		// A partial class contributes one model set per declaration; keep the first of each.
		var seen = new HashSet<HandlerInfo>();
		var handlers = new List<HandlerInfo>();
		foreach (var model in models)
		{
			if (seen.Add(model))
			{
				handlers.Add(model);
			}
		}

		context.ReportDiagnostic(Diagnostic.Create(
			new DiagnosticDescriptor(
				"HND001",
				"Handler Discovery Complete",
				$"Discovered {handlers.Count} handler(s) for registration",
				"Excalibur.Dispatch.Messaging.Generators",
				DiagnosticSeverity.Info,
				isEnabledByDefault: true),
			Location.None));

		// Generate handler activator
		GenerateHandlerActivator(context, handlers);

		// Generate direct action dispatch table
		GenerateDirectActionDispatch(context, handlers);

		// Generate AOT-safe IDispatchBuilder extension (consumer calls this directly)
		GenerateDiscoveredHandlersExtension(context, handlers, emitUseSourceGeneration);
	}

	/// <summary>
	///     The handler interfaces the generated registration covers, by name and arity. It is the same set the
	///     assembly-scanning registration recognises, so replacing one with the other drops no handler.
	/// </summary>
	private static bool IsHandlerInterface(string name, int arity) => name switch
	{
		"IActionHandler" => arity is 1 or 2,
		"IEventHandler" or "IDocumentHandler" or "IStreamConsumerHandler" or "IProgressDocumentHandler" => arity == 1,
		"IStreamingDocumentHandler" or "IStreamTransformHandler" => arity == 2,
		_ => false,
	};

	private static ImmutableArray<HandlerInfo> CollectHandlers(INamedTypeSymbol? classSymbol)
	{
		// Every generated form names these types in a typeof(...) or a cast, so an open generic
		// or an abstract base emits either a type parameter that does not exist at the generated
		// call site (CS0246) or an instantiation that cannot be constructed. A generic handler
		// base is resolved by the runtime path, not the precompiled one.
		if (classSymbol is null || classSymbol.IsAbstract || classSymbol.IsStatic || ContainsTypeParameter(classSymbol))
		{
			return ImmutableArray<HandlerInfo>.Empty;
		}

		var builder = ImmutableArray.CreateBuilder<HandlerInfo>();
		string? contextProperty = null;
		bool? usesInterface = null;

		foreach (var iface in classSymbol.AllInterfaces)
		{
			if (!iface.IsGenericType
				|| iface.ContainingNamespace.ToDisplayString() != "Excalibur.Dispatch"
				|| !IsHandlerInterface(iface.Name, iface.TypeArguments.Length))
			{
				continue;
			}

			var messageType = iface.TypeArguments[0];
			var responseType = iface.TypeArguments.Length > 1 ? iface.TypeArguments[1] : null;

			if (ContainsTypeParameter(messageType) || (responseType is not null && ContainsTypeParameter(responseType)))
			{
				continue;
			}

			if (usesInterface is null)
			{
				usesInterface = ImplementsContextAware(classSymbol);
				contextProperty = usesInterface.Value ? null : FindMessageContextProperty(classSymbol)?.Name;
			}

			builder.Add(new HandlerInfo(
				HandlerType: classSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
				InterfaceType: iface.ToDisplayString(GeneratorDisplayFormats.TypeReference),
				MessageTypeKey: messageType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
				MessageType: messageType.ToDisplayString(GeneratorDisplayFormats.TypeReference),
				ResponseType: responseType?.ToDisplayString(GeneratorDisplayFormats.TypeReference),
				HandlerKind: iface.Name,
				UsesContextInterface: usesInterface.Value,
				ContextPropertyName: contextProperty,
				PropertyRoots: PropertyRoots(messageType)));
		}

		return builder.ToImmutable();
	}

	/// <summary>
	///     Names, one per line, the message type and each of its base types that declares a public property, so
	///     the generated registration can root exactly those. Rooting a type that declares none is reported by the
	///     trimmer as a dependency that resolved nothing.
	/// </summary>
	private static string PropertyRoots(ITypeSymbol messageType)
	{
		var roots = new StringBuilder();
		for (var type = messageType as INamedTypeSymbol; type is not null && type.SpecialType != SpecialType.System_Object; type = type.BaseType)
		{
			if (type.GetMembers().Any(static m => m is IPropertySymbol { DeclaredAccessibility: Accessibility.Public }))
			{
				_ = roots.Append(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).Append('\n');
			}
		}

		return roots.ToString();
	}

	/// <summary>
	///     Determines whether a symbol is, or is constructed over, an unsubstituted type parameter.
	/// </summary>
	/// <param name="type">The type to inspect.</param>
	/// <returns><see langword="true" /> when the type cannot be named at a generated call site.</returns>
	private static bool ContainsTypeParameter(ITypeSymbol type)
	{
		switch (type)
		{
			case ITypeParameterSymbol:
				return true;

			case IArrayTypeSymbol array:
				return ContainsTypeParameter(array.ElementType);

			case INamedTypeSymbol named:
				foreach (var argument in named.TypeArguments)
				{
					if (ContainsTypeParameter(argument))
					{
						return true;
					}
				}

				return false;

			default:
				return false;
		}
	}

	private static void GenerateHandlerActivator(SourceProductionContext context, List<HandlerInfo> handlers)
	{
		// Prefer the actual interface symbol over the legacy property convention.
		var handlersWithContext = new List<(HandlerInfo handler, string? propertyName, bool usesInterface)>();

		var seenHandlers = new HashSet<string>(StringComparer.Ordinal);
		foreach (var handler in handlers)
		{
			if (seenHandlers.Add(handler.HandlerType)
				&& (handler.UsesContextInterface || handler.ContextPropertyName is not null))
			{
				handlersWithContext.Add((handler, handler.ContextPropertyName, handler.UsesContextInterface));
			}
		}

		var sb = new StringBuilder();

		// File header
		_ = sb.AppendLine("// <auto-generated/>");
		_ = sb.AppendLine($"// Handlers with context injection: {handlersWithContext.Count}");
		_ = sb.AppendLine();
		_ = sb.AppendLine("#nullable enable");
		_ = sb.AppendLine("using System.Diagnostics.CodeAnalysis;");
		_ = sb.AppendLine("using System.Runtime.CompilerServices;");
		_ = sb.AppendLine("using Excalibur.Dispatch;");
		_ = sb.AppendLine("using Excalibur.Dispatch.Delivery.Handlers;");
		_ = sb.AppendLine();
		_ = sb.AppendLine("namespace Excalibur.Dispatch.Generated;");
		_ = sb.AppendLine();
		_ = sb.AppendLine("/// <summary>");
		_ = sb.AppendLine("/// Generated module initializer that registers AOT-safe handler context setters");
		_ = sb.AppendLine("/// into the framework's <see cref=\"HandlerActivatorRegistry\"/>.");
		_ = sb.AppendLine("/// </summary>");
		_ = sb.AppendLine("[UnconditionalSuppressMessage(\"AOT\", \"IL2026:RequiresUnreferencedCode\",");
		_ = sb.AppendLine("    Justification = \"Generated code registers typed context setters, no reflection.\")]");
		_ = sb.AppendLine("[UnconditionalSuppressMessage(\"AOT\", \"IL3050:RequiresDynamicCode\",");
		_ = sb.AppendLine("    Justification = \"Generated code registers typed context setters, no runtime code generation.\")]");
		_ = sb.AppendLine("internal static class GeneratedHandlerActivatorRegistrations");
		_ = sb.AppendLine("{");
		_ = sb.AppendLine("    [ModuleInitializer]");
		_ = sb.AppendLine("    [SuppressMessage(\"Usage\", \"CA2255:The 'ModuleInitializer' attribute should not be used in libraries\",");
		_ = sb.AppendLine("        Justification = \"Required for AOT handler context setter registration\")]");

		// Root every dispatched message type's public properties. Attribute validation reads them by reflection,
		// and under trimming a property nothing else reads would otherwise be removed together with its
		// validation attribute, so a message that should be refused would pass.
		var rootedMessageTypes = new HashSet<string>(StringComparer.Ordinal);
		foreach (var handler in handlers)
		{
			foreach (var root in handler.PropertyRoots.Split(['\n'], StringSplitOptions.RemoveEmptyEntries))
			{
				if (rootedMessageTypes.Add(root))
				{
					_ = sb.AppendLine($"    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof({root}))]");
				}
			}
		}
		_ = sb.AppendLine("    public static void Initialize()");
		_ = sb.AppendLine("    {");

		foreach (var (handler, propertyName, usesInterface) in handlersWithContext)
		{
			var handlerType = handler.HandlerType;
			_ = sb.AppendLine($"        HandlerActivatorRegistry.RegisterContextSetter<{handlerType}>(");
			_ = sb.AppendLine(usesInterface
				? "            static (handler, context) => ((global::Excalibur.Dispatch.IMessageContextAware)handler).SetContext(context));"
				: $"            static (handler, context) => handler.{propertyName} = context);");
		}

		_ = sb.AppendLine("    }");
		_ = sb.AppendLine("}");

		context.AddSource("GeneratedHandlerActivatorRegistrations.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
	}

	private static void GenerateDirectActionDispatch(SourceProductionContext context, List<HandlerInfo> handlers)
	{
		var sb = new StringBuilder();

		_ = sb.AppendLine("// <auto-generated/>");
		_ = sb.AppendLine("#nullable enable");
		_ = sb.AppendLine();
		_ = sb.AppendLine("using System;");
		_ = sb.AppendLine("using System.Diagnostics.CodeAnalysis;");
		_ = sb.AppendLine("using System.Runtime.CompilerServices;");
		_ = sb.AppendLine("using System.Threading;");
		_ = sb.AppendLine("using System.Threading.Tasks;");
		_ = sb.AppendLine("using Excalibur.Dispatch;");
		_ = sb.AppendLine("using Excalibur.Dispatch.Delivery.Handlers;");
		_ = sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
		_ = sb.AppendLine();
		_ = sb.AppendLine("namespace Excalibur.Dispatch.Generated;");
		_ = sb.AppendLine();
		_ = sb.AppendLine("/// <summary>");
		_ = sb.AppendLine("/// Compile-time generated registrations of the typed invoker for every discovered handler.");
		_ = sb.AppendLine("/// </summary>");
		_ = sb.AppendLine("internal static class PrecompiledDirectActionDispatch");
		_ = sb.AppendLine("{");
		_ = sb.AppendLine(" /// <summary>");
		_ = sb.AppendLine(" /// Registers each discovered handler's typed invoker with the framework's PrecompiledDirectDispatchRegistry");
		_ = sb.AppendLine(" /// at module load, so LocalMessageBus can discover it without reflecting over loaded assemblies.");
		_ = sb.AppendLine(" /// </summary>");
		_ = sb.AppendLine(" [ModuleInitializer]");
		_ = sb.AppendLine(" [SuppressMessage(\"Usage\", \"CA2255:The 'ModuleInitializer' attribute should not be used in libraries\",");
		_ = sb.AppendLine("     Justification = \"Required for AOT-safe precompiled direct-action dispatch discovery\")]");
		_ = sb.AppendLine(" public static void Initialize()");
		_ = sb.AppendLine(" {");

		// One typed invoker per discovered (message, handler) pair. The local bus builds its dispatch plan
		// from these on every runtime, so a discovered handler never needs runtime code generation.
		var seenPairs = new HashSet<string>(StringComparer.Ordinal);
		foreach (var handler in handlers)
		{
			// Only actions and events reach the local bus; document and streaming handlers are resolved from
			// the container by the dispatcher's own entry points.
			if (handler.HandlerKind is not ("IActionHandler" or "IEventHandler"))
			{
				continue;
			}

			var messageType = handler.MessageType;
			var handlerType = handler.HandlerType;
			if (!seenPairs.Add(messageType + "|" + handlerType))
			{
				continue;
			}

			if (handler.HandlerKind == "IEventHandler")
			{
				_ = sb.AppendLine($" PrecompiledDirectDispatchRegistry.RegisterEventHandler<{messageType}, {handlerType}>();");
			}
			else if (handler.ResponseType is null)
			{
				_ = sb.AppendLine($" PrecompiledDirectDispatchRegistry.RegisterActionHandler<{messageType}, {handlerType}>();");
			}
			else
			{
				_ = sb.AppendLine($" PrecompiledDirectDispatchRegistry.RegisterActionHandler<{messageType}, {handlerType}, {handler.ResponseType}>();");
			}
		}
		_ = sb.AppendLine(" }");
		_ = sb.AppendLine("}");

		context.AddSource("PrecompiledDirectActionDispatch.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
	}

	/// <summary>
	/// Generates a public IDispatchBuilder.AddDiscoveredHandlers() extension method that performs
	/// explicit, AOT-safe DI registration of all discovered handlers. No reflection, no assembly scanning.
	/// The consumer calls this directly: dispatch.AddDiscoveredHandlers()
	/// </summary>
	private static void GenerateDiscoveredHandlersExtension(SourceProductionContext context, List<HandlerInfo> handlers, bool emitUseSourceGeneration)
	{
		if (handlers.Count == 0)
		{
			return; // No handlers discovered — don't emit an empty extension
		}

		var sb = new StringBuilder();

		_ = sb.AppendLine("// <auto-generated/>");
		_ = sb.AppendLine("#nullable enable");
		_ = sb.AppendLine();
		_ = sb.AppendLine("using System;");
		_ = sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
		_ = sb.AppendLine("using Microsoft.Extensions.DependencyInjection.Extensions;");
		_ = sb.AppendLine("using Excalibur.Dispatch.Configuration;");
		_ = sb.AppendLine();
		_ = sb.AppendLine("namespace Excalibur.Dispatch.Configuration;");
		_ = sb.AppendLine();
		_ = sb.AppendLine("/// <summary>");
		_ = sb.AppendLine("/// Source-generated extension for AOT-safe handler registration.");
		_ = sb.AppendLine("/// Call <c>dispatch.AddDiscoveredHandlers()</c> instead of");
		_ = sb.AppendLine("/// <c>dispatch.AddHandlersFromAssembly(typeof(Program).Assembly)</c>");
		_ = sb.AppendLine("/// for zero-reflection, fully AOT-compatible handler registration.");
		_ = sb.AppendLine("/// </summary>");
		_ = sb.AppendLine("internal static class GeneratedHandlerRegistrationExtensions");
		_ = sb.AppendLine("{");
		_ = sb.AppendLine("    /// <summary>");
		_ = sb.AppendLine($"    /// Registers {handlers.Count} compile-time discovered handler(s) with the DI container (AOT-safe, zero reflection).");
		_ = sb.AppendLine("    /// </summary>");
		_ = sb.AppendLine("    /// <param name=\"builder\">The dispatch builder.</param>");
		_ = sb.AppendLine("    /// <param name=\"lifetime\">Service lifetime for registered handlers. Default is <see cref=\"ServiceLifetime.Transient\"/>.</param>");
		_ = sb.AppendLine("    /// <returns>The dispatch builder for chaining.</returns>");
		_ = sb.AppendLine("    public static IDispatchBuilder AddDiscoveredHandlers(");
		_ = sb.AppendLine("        this IDispatchBuilder builder,");
		_ = sb.AppendLine("        ServiceLifetime lifetime = ServiceLifetime.Transient)");
		_ = sb.AppendLine("    {");
		_ = sb.AppendLine("        ArgumentNullException.ThrowIfNull(builder);");
		_ = sb.AppendLine();

		// Deduplicate handler types (a handler may implement multiple interfaces)
		var seenHandlerTypes = new HashSet<string>();

		foreach (var handler in handlers)
		{
			var handlerType = handler.HandlerType;
			var interfaceType = handler.InterfaceType;

			// Register concrete type once
			if (seenHandlerTypes.Add(handlerType))
			{
				_ = sb.AppendLine($"        builder.Services.TryAdd(ServiceDescriptor.Describe(typeof({handlerType}), typeof({handlerType}), lifetime));");
			}

			// Register interface → concrete mapping
			_ = sb.AppendLine($"        builder.Services.Add(ServiceDescriptor.Describe(typeof({interfaceType}), typeof({handlerType}), lifetime));");
		}

		_ = sb.AppendLine();
		_ = sb.AppendLine("        return builder;");
		_ = sb.AppendLine("    }");

		if (emitUseSourceGeneration)
		{
			_ = sb.AppendLine();
			_ = sb.AppendLine("    /// <summary>");
			_ = sb.AppendLine("    /// Declares this application's source-generation relationship in one call: registers its");
			_ = sb.AppendLine("    /// compile-time discovered handlers, selects the source-generated event serializer over");
			_ = sb.AppendLine("    /// <paramref name=\"jsonContext\"/>, registers every domain event type the context declares,");
			_ = sb.AppendLine("    /// and gives event stores whose own resolver is unset the same context.");
			_ = sb.AppendLine("    /// </summary>");
			_ = sb.AppendLine("    /// <typeparam name=\"TContext\">The source-generated JSON context type.</typeparam>");
			_ = sb.AppendLine("    /// <param name=\"builder\">The dispatch builder.</param>");
			_ = sb.AppendLine("    /// <param name=\"jsonContext\">The source-generated JSON context; pass its <c>Default</c> instance.</param>");
			_ = sb.AppendLine("    /// <param name=\"lifetime\">Service lifetime for registered handlers. Default is <see cref=\"ServiceLifetime.Transient\"/>.</param>");
			_ = sb.AppendLine("    /// <returns>The dispatch builder for chaining.</returns>");
			_ = sb.AppendLine("    public static IDispatchBuilder UseSourceGeneration<[global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties)] TContext>(");
			_ = sb.AppendLine("        this IDispatchBuilder builder,");
			_ = sb.AppendLine("        TContext jsonContext,");
			_ = sb.AppendLine("        ServiceLifetime lifetime = ServiceLifetime.Transient)");
			_ = sb.AppendLine("        where TContext : global::System.Text.Json.Serialization.JsonSerializerContext");
			_ = sb.AppendLine("    {");
			_ = sb.AppendLine("        ArgumentNullException.ThrowIfNull(builder);");
			_ = sb.AppendLine("        _ = builder.AddDiscoveredHandlers(lifetime);");
			_ = sb.AppendLine("        _ = builder.Services.AddAotEventSerializer(jsonContext);");
			_ = sb.AppendLine("        return builder;");
			_ = sb.AppendLine("    }");
		}

		_ = sb.AppendLine("}");

		context.AddSource("GeneratedHandlerRegistrationExtensions.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
	}

	private static string SanitizeIdentifier(string typeName)
	{
		var sb = new StringBuilder(typeName.Length);
		for (var i = 0; i < typeName.Length; i++)
		{
			var c = typeName[i];
			if (char.IsLetterOrDigit(c))
			{
				_ = sb.Append(c);
			}
			else
			{
				_ = sb.Append('_');
			}
		}

		if (sb.Length == 0 || char.IsDigit(sb[0]))
		{
			_ = sb.Insert(0, '_');
		}

		return sb.ToString();
	}

	private static bool ImplementsContextAware(INamedTypeSymbol handlerType) =>
		handlerType.AllInterfaces.Any(
			static implemented => implemented.ToDisplayString() == "Excalibur.Dispatch.IMessageContextAware");

	private static IPropertySymbol? FindMessageContextProperty(INamedTypeSymbol handlerType)
	{
		var contextType = "Excalibur.Dispatch.IMessageContext";
		var nullableContextType = $"{contextType}?";

		foreach (var member in handlerType.GetMembers())
		{
			if (member is IPropertySymbol property &&
				(property.Type.ToDisplayString() == contextType || property.Type.ToDisplayString() == nullableContextType) &&
				property.SetMethod is { IsStatic: false } &&
				property.SetMethod.DeclaredAccessibility != Accessibility.Private)
			{
				return property;
			}
		}

		// Check base types
		var baseType = handlerType.BaseType;
		while (baseType != null)
		{
			foreach (var member in baseType.GetMembers())
			{
				if (member is IPropertySymbol property &&
					(property.Type.ToDisplayString() == contextType || property.Type.ToDisplayString() == nullableContextType) &&
					property.SetMethod is { IsStatic: false } &&
					property.SetMethod.DeclaredAccessibility != Accessibility.Private)
				{
					return property;
				}
			}

			baseType = baseType.BaseType;
		}

		return null;
	}

	/// <summary>
	///     One (handler, handler interface) pair, held as display strings so the pipeline can compare it by value.
	/// </summary>
	private sealed record HandlerInfo(
		string HandlerType,
		string InterfaceType,
		string MessageTypeKey,
		string MessageType,
		string? ResponseType,
		string HandlerKind,
		bool UsesContextInterface,
		string? ContextPropertyName,
		string PropertyRoots);
}
