// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Excalibur.Dispatch.SourceGenerators.Analyzers;

/// <summary>
/// Reports DISP001 for a handler class the source generator cannot register.
/// </summary>
/// <remarks>
/// <para>
/// The generator registers every non-abstract, non-generic class that implements a handler interface, with or
/// without <c>[AutoRegister]</c>. It cannot register an open generic handler class: the generated
/// registration names the type in a <c>typeof(...)</c>, which needs closed type arguments. Such a handler is
/// silently absent from <c>AddDiscoveredHandlers()</c>, so DISP001 names it.
/// </para>
/// <para>
/// Handler interfaces are resolved by metadata name in the <c>Excalibur.Dispatch</c> namespace; a compilation
/// that does not reference them is not analyzed.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class HandlerDiscoverabilityAnalyzer : DiagnosticAnalyzer
{
	/// <summary>
	/// The marker a handler implements to declare that it is invoked through an explicitly supplied
	/// plan rather than through discovery. A type carrying it is exempt from DISP001.
	/// </summary>
	private const string InvocableHandlerMetadataName = "Excalibur.Dispatch.IInvocableHandler";

	private static readonly string[] HandlerInterfaceMetadataNames =
	[
		"Excalibur.Dispatch.IActionHandler`1",
		"Excalibur.Dispatch.IActionHandler`2",
		"Excalibur.Dispatch.IEventHandler`1",
		"Excalibur.Dispatch.IDocumentHandler`1",
		"Excalibur.Dispatch.IStreamingDocumentHandler`2",
		"Excalibur.Dispatch.IStreamConsumerHandler`1",
		"Excalibur.Dispatch.IStreamTransformHandler`2",
		"Excalibur.Dispatch.IProgressDocumentHandler`1",
	];

	/// <summary>
	/// Gets the supported diagnostics for this analyzer.
	/// </summary>
	public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
		[DiagnosticDescriptors.HandlerNotDiscoverable];

	/// <summary>
	/// Initializes the analyzer context.
	/// </summary>
	/// <param name="context">The analysis context.</param>
	public override void Initialize(AnalysisContext context)
	{
		context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
		context.EnableConcurrentExecution();

		context.RegisterCompilationStartAction(static start =>
		{
			var handlerInterfaces = ImmutableHashSet.CreateBuilder<INamedTypeSymbol>(SymbolEqualityComparer.Default);
			foreach (var name in HandlerInterfaceMetadataNames)
			{
				if (start.Compilation.GetTypeByMetadataName(name) is { } symbol)
				{
					_ = handlerInterfaces.Add(symbol);
				}
			}

			if (handlerInterfaces.Count == 0)
			{
				return;
			}

			var known = handlerInterfaces.ToImmutable();

			// A handler that implements IInvocableHandler has already taken the framework's own
			// documented remedy: it supplies its invocation plan explicitly instead of relying on
			// discovery. Warning it that discovery cannot find it is advice it has already acted on,
			// and the only way to silence it would be a per-site suppression repeated forever.
			// Null when the escape hatch is not referenced, in which case no type can implement it.
			var invocable = start.Compilation.GetTypeByMetadataName(InvocableHandlerMetadataName);

			start.RegisterSymbolAction(
				symbolContext => AnalyzeNamedType(symbolContext, known, invocable),
				SymbolKind.NamedType);
		});
	}

	private static void AnalyzeNamedType(
		SymbolAnalysisContext context,
		ImmutableHashSet<INamedTypeSymbol> handlerInterfaces,
		INamedTypeSymbol? invocableHandler)
	{
		var namedType = (INamedTypeSymbol)context.Symbol;

		if (namedType.TypeKind != TypeKind.Class || namedType.IsAbstract || namedType.IsStatic || !IsOpenGeneric(namedType))
		{
			return;
		}

		// Already invocable without discovery, so the diagnostic has nothing to tell it.
		if (invocableHandler is not null && ImplementsInvocableHandler(namedType, invocableHandler))
		{
			return;
		}

		foreach (var iface in namedType.AllInterfaces)
		{
			if (handlerInterfaces.Contains(iface.OriginalDefinition))
			{
				context.ReportDiagnostic(Diagnostic.Create(
					DiagnosticDescriptors.HandlerNotDiscoverable,
					namedType.Locations[0],
					namedType.Name,
					iface.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
				return;
			}
		}
	}

	private static bool ImplementsInvocableHandler(INamedTypeSymbol type, INamedTypeSymbol invocableHandler)
	{
		foreach (var iface in type.AllInterfaces)
		{
			if (SymbolEqualityComparer.Default.Equals(iface.OriginalDefinition, invocableHandler))
			{
				return true;
			}
		}

		return false;
	}

	private static bool IsOpenGeneric(INamedTypeSymbol type)
	{
		for (var current = type; current is not null; current = current.ContainingType)
		{
			if (current.TypeParameters.Length > 0)
			{
				return true;
			}
		}

		return false;
	}
}
