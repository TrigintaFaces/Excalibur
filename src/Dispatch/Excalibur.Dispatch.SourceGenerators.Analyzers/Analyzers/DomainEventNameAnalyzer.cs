// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Excalibur.Dispatch.SourceGenerators.Analyzers;

/// <summary>
/// Reports a concrete domain event that declares no <c>[MessageName]</c> in a project that can store events.
/// </summary>
/// <remarks>
/// <para>
/// An event is stored under the name it declares, so appending an unnamed one fails at run time. A startup
/// check finds these by enumerating the types of an assembly, which a trimmed or ahead-of-time compiled
/// application cannot do completely; this diagnostic reports the same condition at build time, where
/// trimming has no effect on it.
/// </para>
/// <para>
/// The diagnostic is reported only when the compilation can see <c>Excalibur.EventSourcing.IEventStore</c>.
/// A project that dispatches events in process and never stores them is not asked for a name it does not
/// need. A contracts library that declares events without referencing event sourcing is therefore not
/// analyzed here; the run-time check still covers it.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DomainEventNameAnalyzer : DiagnosticAnalyzer
{
	/// <inheritdoc />
	public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
		ImmutableArray.Create(DiagnosticDescriptors.DomainEventMissingMessageName);

	/// <inheritdoc />
	public override void Initialize(AnalysisContext context)
	{
		context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
		context.EnableConcurrentExecution();

		context.RegisterCompilationStartAction(static start =>
		{
			var domainEvent = start.Compilation.GetTypeByMetadataName("Excalibur.Dispatch.IDomainEvent");
			var messageName = start.Compilation.GetTypeByMetadataName("Excalibur.Dispatch.MessageNameAttribute");
			var eventStore = start.Compilation.GetTypeByMetadataName("Excalibur.EventSourcing.IEventStore");
			if (domainEvent is null || messageName is null || eventStore is null)
			{
				return;
			}

			start.RegisterSymbolAction(
				symbol => Analyze(symbol, domainEvent, messageName),
				SymbolKind.NamedType);
		});
	}

	private static void Analyze(SymbolAnalysisContext context, INamedTypeSymbol domainEvent, INamedTypeSymbol messageName)
	{
		var type = (INamedTypeSymbol)context.Symbol;

		if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct)
			|| type.IsAbstract
			|| type.IsImplicitlyDeclared
			|| !type.AllInterfaces.Contains(domainEvent, SymbolEqualityComparer.Default))
		{
			return;
		}

		// The attribute is not inherited, so a name on a base type does not name the derived event.
		foreach (var attribute in type.GetAttributes())
		{
			if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, messageName))
			{
				return;
			}
		}

		context.ReportDiagnostic(
			Diagnostic.Create(
				DiagnosticDescriptors.DomainEventMissingMessageName,
				type.Locations[0],
				type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
	}
}
