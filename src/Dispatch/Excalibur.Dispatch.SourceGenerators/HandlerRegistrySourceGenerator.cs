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
				predicate: static (s, _) => s is ClassDeclarationSyntax { BaseList: not null } or RecordDeclarationSyntax { BaseList: not null },
				transform: static (ctx, ct) => CollectHandlers(
					ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) as INamedTypeSymbol, ctx.SemanticModel.Compilation))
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

		ReportMutableInstanceState(context, handlers);

		// Generate handler activator
		GenerateHandlerActivator(context, handlers);

		// Generate direct action dispatch table
		GenerateDirectActionDispatch(context, handlers);

		// Generate AOT-safe IDispatchBuilder extension (consumer calls this directly)
		GenerateDiscoveredHandlersExtension(context, handlers, emitUseSourceGeneration);
	}

	/// <summary>
	///     Names each discovered handler that carries mutable instance state, so a consumer learns it at
	///     compile time rather than from a cross-tenant audit entry in production.
	/// </summary>
	/// <remarks>
	///     INFO, not warning, and the severity is the whole judgement here. The hazard is a shared handler,
	///     and sharing is decided by the consumer's service registration, which a generator cannot see: a
	///     handler with a mutable field registered Transient is correct and common. A warning would
	///     therefore fire on correct code, and under a consumer's TreatWarningsAsErrors it would fail their
	///     build for a composition that is sound -- which is how an analyzer earns a blanket suppression
	///     and stops reporting the real violations. So this states the TYPE's property, says plainly that
	///     it matters only if the handler is shared, and leaves the refusal to the runtime guard that can
	///     see the registration. It matches the severity of the sibling diagnostics on this generator.
	/// </remarks>
	private static void ReportMutableInstanceState(SourceProductionContext context, List<HandlerInfo> handlers)
	{
		var reported = new HashSet<string>(StringComparer.Ordinal);
		foreach (var handler in handlers)
		{
			if (handler.MutableInstanceState.Length == 0 || !reported.Add(handler.HandlerType))
			{
				continue;
			}

			context.ReportDiagnostic(Diagnostic.Create(
				new DiagnosticDescriptor(
					"HND004",
					"Handler carries mutable instance state",
					"Handler '{0}' declares mutable instance state ({1}). This is per-message state, so the handler "
					+ "is only safe when each dispatch gets its own instance. Register it Transient. Do NOT register "
					+ "it as a singleton or an instance, and note that Scoped is not sufficient either: two dispatches "
					+ "in one request or one worker loop share a scope, so they share the handler and overwrite each "
					+ "other's values. If the state is only a per-dispatch context, take IMessageContextAccessor and "
					+ "read it per call instead of copying it into a field.",
					"Excalibur.Dispatch.Messaging.Generators",
					DiagnosticSeverity.Info,
					isEnabledByDefault: true),
				Location.None,
				handler.HandlerType,
				handler.MutableInstanceState));
		}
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

	private static ImmutableArray<HandlerInfo> CollectHandlers(INamedTypeSymbol? classSymbol, Compilation compilation)
	{
		// Every generated form names these types in a typeof(...) or a cast, so an open generic
		// or an abstract base emits either a type parameter that does not exist at the generated
		// call site (CS0246) or an instantiation that cannot be constructed. A generic handler
		// base is resolved by the runtime path, not the precompiled one.
		if (classSymbol is null || classSymbol.TypeKind != TypeKind.Class || classSymbol.IsAbstract || classSymbol.IsStatic
			|| ContainsTypeParameter(classSymbol) || !CanNameType(classSymbol, compilation))
		{
			return [];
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

			if (ContainsTypeParameter(messageType) || !CanNameType(messageType, compilation)
				|| (responseType is not null && (ContainsTypeParameter(responseType) || !CanNameType(responseType, compilation))))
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
				PropertyRoots: PropertyRoots(messageType),
				InvalidActionResponses: iface.Name == "IActionHandler" && responseType is null
					? GetDeclaredActionResponses(messageType, compilation)
					: null,
				MutableInstanceState: MutableInstanceState(classSymbol, contextProperty)));
		}

		return builder.ToImmutable();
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

	/// <summary>
	///     Names the handler's mutable instance members, comma separated, or the empty string when it has
	///     none. A member named here is per-message state by definition: if the handler is resolved as a
	///     shared object, two concurrent dispatches write the same field, and the second one's value is
	///     what the first reads after its next await.
	/// </summary>
	/// <remarks>
	///     This is the lifetime-INDEPENDENT half of the framework's own statelessness predicate,
	///     <c>HandlerLifetimeAnalyzer.HasInstanceState</c>, and it is here because the runtime copy cannot
	///     be trusted where it matters most. That one reads fields by reflection, and under Native AOT a
	///     field carries reflection metadata only when something roots it -- nothing roots a handler's
	///     fields, so a handler WITH state reads as having none, and the analyzer declines to decide at
	///     all. A generator reads the compilation, so its answer is complete and identical in every
	///     publish mode.
	///     <para>
	///     The other half of that predicate is deliberately NOT ported: it asks whether a readonly field's
	///     TYPE is registered as a singleton, which is a property of the consumer's service collection and
	///     not of any compilation. A readonly field is therefore not reported here, so this is a lower
	///     bound on instance state rather than the whole of it.
	///     </para>
	/// </remarks>
	/// <param name="handlerType"> The handler being described. </param>
	/// <param name="contextPropertyName">
	///     The per-dispatch context property, when the handler uses the property convention. Its backing
	///     field is mutable by construction and is excluded: it is the supported way to receive a context,
	///     the framework assigns it per dispatch through a generated setter, and the runtime guard already
	///     refuses to share a handler that has one.
	/// </param>
	private static string MutableInstanceState(INamedTypeSymbol handlerType, string? contextPropertyName)
	{
		var named = new List<string>();

		for (var type = handlerType; type is not null && type.SpecialType != SpecialType.System_Object; type = type.BaseType)
		{
			foreach (var member in type.GetMembers())
			{
				if (member is not IFieldSymbol { IsStatic: false, IsConst: false, IsReadOnly: false } field)
				{
					continue;
				}

				// An auto-property with a setter is reported as the PROPERTY a consumer can see, not as
				// the backing field they cannot. Naming "<Tenant>k__BackingField" sends them looking for
				// a declaration that is not in their source.
				var name = field.AssociatedSymbol?.Name ?? field.Name;
				if (name == contextPropertyName)
				{
					continue;
				}

				named.Add(name);
			}
		}

		return named.Count == 0 ? string.Empty : string.Join(", ", named);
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
		var ambiguousPairs = new HashSet<(string Handler, string Message)>();
		foreach (var group in handlers.Where(static handler => handler.HandlerKind is "IActionHandler" or "IEventHandler" or "IDocumentHandler")
			.GroupBy(static handler => (Handler: handler.HandlerType, Message: handler.MessageTypeKey)))
		{
			var contracts = group.Select(static handler => handler.InterfaceType).Distinct(StringComparer.Ordinal).OrderBy(static name => name, StringComparer.Ordinal).ToArray();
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
		_ = sb.AppendLine("/// Complete compiled invocation registrations for supported, unambiguous handler/message pairs.");
		_ = sb.AppendLine("/// </summary>");
		_ = sb.AppendLine("internal static class PrecompiledDirectActionDispatch");
		_ = sb.AppendLine("{");
		_ = sb.AppendLine(" /// <summary>");
		_ = sb.AppendLine(" /// Publishes supported handler/message registrations through PrecompiledDirectDispatchRegistry at module load.");
		_ = sb.AppendLine(" /// Invalid or ambiguous pairs are omitted with diagnostics and require explicit consumer composition.");
		_ = sb.AppendLine(" /// </summary>");
		_ = sb.AppendLine(" [ModuleInitializer]");
		_ = sb.AppendLine(" [SuppressMessage(\"Usage\", \"CA2255:The 'ModuleInitializer' attribute should not be used in libraries\",");
		_ = sb.AppendLine("     Justification = \"Required for AOT-safe precompiled direct-action dispatch discovery\")]");
		_ = sb.AppendLine(" public static void Initialize()");
		_ = sb.AppendLine(" {");

		// Ambiguous pairs remain available to explicit manual registration after module initialization.
		// DI composition remains; framework-bus preflight requires compiled or supported capability metadata.
		var seenPairs = new HashSet<string>(StringComparer.Ordinal);
		foreach (var handler in handlers)
		{
			if (handler.HandlerKind is not ("IActionHandler" or "IEventHandler" or "IDocumentHandler"))
			{
				continue;
			}
			if (handler.InvalidActionResponses is { } declaredResponses)
			{
				context.ReportDiagnostic(Diagnostic.Create(new DiagnosticDescriptor(
					"HND003", "Response-less action handler for a response action",
					"Handler '{0}' uses a response-less action contract for message '{1}', which declares response type(s) '{2}'. Its invalid action bridge is omitted. Use a response-bearing handler contract or explicitly register a compiled adapter with a declared response type and compose that handler in DI before resolving the framework bus.",
					"Excalibur.Dispatch.Messaging.Generators", DiagnosticSeverity.Info, isEnabledByDefault: true),
					Location.None, handler.HandlerType, handler.MessageTypeKey, declaredResponses));
				continue;
			}
			if (ambiguousPairs.Contains((handler.HandlerType, handler.MessageTypeKey)))
			{
				continue;
			}

			var messageType = handler.MessageType;
			var handlerType = handler.HandlerType;
			if (!seenPairs.Add(handler.InterfaceType + "|" + handlerType))
			{
				continue;
			}

			if (handler.HandlerKind == "IDocumentHandler")
			{
				_ = sb.AppendLine($" PrecompiledDirectDispatchRegistry.RegisterDocumentHandler<{messageType}, {handlerType}>();");
			}
			else if (handler.HandlerKind == "IEventHandler")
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
		// Not emitted when nothing was discovered, and this is NOT the ideal shape. A consumer following
		// the getting-started page in order calls AddDiscoveredHandlers before writing their first
		// handler and gets a compile error on the call the page just told them to make. Emitting an
		// empty one would fix that -- except that the framework's own assemblies run this generator too
		// and declare no handlers, so an unconditional empty method lands in Excalibur.Dispatch itself;
		// every assembly holding an InternalsVisibleTo grant from it then sees that copy alongside the
		// one generated for itself, and the call becomes CS0121 ambiguous between two identical internal
		// signatures. Measured: 1 error in Excalibur.Dispatch.Tests. Closing this properly means not
		// running the generator over the framework assemblies, which is a build decision rather than a
		// generator one.
		if (handlers.Count == 0)
		{
			return;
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

		// Deliberately the GLOBAL namespace, and this is the whole point of the file's placement. The
		// method extends IDispatchBuilder, so the obvious home is that type's own namespace -- but a
		// consumer composing through a lambda, services.AddDispatch(d => d.AddDiscoveredHandlers()),
		// never names IDispatchBuilder and so has no using for it. Extension lookup needs the
		// CONTAINING namespace imported, so the method was invisible with no diagnostic saying why: a
		// discoverability cliff in front of the one registration path that is AOT-safe. In the global
		// namespace it is in scope wherever IDispatchBuilder is, which is the only place it applies.
		_ = sb.AppendLine("/// <summary>");
		_ = sb.AppendLine("/// Source-generated extension for AOT-safe handler registration.");
		_ = sb.AppendLine("/// Call <c>dispatch.AddDiscoveredHandlers()</c> instead of");
		_ = sb.AppendLine("/// <c>dispatch.AddHandlersFromAssembly(typeof(Program).Assembly)</c>");
		_ = sb.AppendLine("/// for zero-reflection, fully AOT-compatible handler registration.");
		_ = sb.AppendLine("/// </summary>");
		_ = sb.AppendLine("/// <remarks>");
		_ = sb.AppendLine("/// Generated per project and internal to it, so it registers the handlers THIS project");
		_ = sb.AppendLine("/// declares. Handlers in a referenced class library generate their own copy in that");
		_ = sb.AppendLine("/// library; have the library expose a registration method of its own that calls it, and");
		_ = sb.AppendLine("/// call that from the host.");
		_ = sb.AppendLine("/// </remarks>");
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
		string PropertyRoots,
		string? InvalidActionResponses,
		string MutableInstanceState);
}
