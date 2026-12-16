// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Excalibur.Dispatch.SourceGenerators.Analyzers;

/// <summary>
/// Reports a concrete aggregate that declares no <c>[StreamName]</c> in a project that can store events.
/// </summary>
/// <remarks>
/// <para>
/// An aggregate's events are stored under the stream category it declares, so registering a repository for
/// an undeclared one fails at startup. That refusal is correct and deliberate: a name derived from the
/// class would make renaming the class re-address the stream, leaving the events already written
/// unreachable while the aggregate loaded an empty history and began again at version zero. This
/// diagnostic reports the omission where it is cheapest to fix, which is the build rather than the first
/// run.
/// </para>
/// <para>
/// The diagnostic is reported only when the compilation can see <c>Excalibur.EventSourcing.IEventStore</c>,
/// matching the event-name diagnostic. A domain library whose aggregates are never event-sourced is not
/// asked for a name it does not need, and it does not reference event sourcing to be told so.
/// </para>
/// <para>
/// A constructed generic aggregate is not reported here. Declaring the attribute would not help it: the
/// resolver refuses the construction itself, because one declared name cannot address two categories and a
/// name composed from the type arguments would move when an argument type is renamed. The refusal names
/// the remedy, which is a concrete aggregate per category, and a diagnostic suggesting the attribute would
/// contradict it.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class AggregateStreamNameAnalyzer : DiagnosticAnalyzer
{
	/// <inheritdoc />
	public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
		[DiagnosticDescriptors.AggregateMissingStreamName];

	/// <inheritdoc />
	public override void Initialize(AnalysisContext context)
	{
		context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
		context.EnableConcurrentExecution();

		context.RegisterCompilationStartAction(static start =>
		{
			// AggregateRoot<TKey> is the root of the whole family, so one lookup covers all four bases a
			// consumer can derive from: AggregateRoot : AggregateRoot<string>,
			// AggregateRoot<TAggregate, TKey> : AggregateRoot<TKey>, and
			// KeyedAggregateRoot<TKey, TBusinessKey> : AggregateRoot<TKey>. Each is reached by the
			// base-type walk below, which compares against the ORIGINAL definition so a construction of
			// any of them matches this one symbol.
			var aggregateRoot = start.Compilation.GetTypeByMetadataName("Excalibur.Domain.Model.AggregateRoot`1");
			var streamName = start.Compilation.GetTypeByMetadataName("Excalibur.Domain.Model.StreamNameAttribute");
			var eventStore = start.Compilation.GetTypeByMetadataName("Excalibur.EventSourcing.IEventStore");
			if (aggregateRoot is null || streamName is null || eventStore is null)
			{
				return;
			}

			start.RegisterSymbolAction(
				symbol => Analyze(symbol, aggregateRoot, streamName),
				SymbolKind.NamedType);
		});
	}

	private static void Analyze(SymbolAnalysisContext context, INamedTypeSymbol aggregateRoot, INamedTypeSymbol streamName)
	{
		var type = (INamedTypeSymbol)context.Symbol;

		if (type.TypeKind is not TypeKind.Class
			|| type.IsAbstract
			|| type.IsImplicitlyDeclared
			|| type.IsUnboundGenericType
			|| !DerivesFrom(type, aggregateRoot))
		{
			return;
		}

		// The attribute is not inherited, so a name on a base type does not name the derived aggregate --
		// two aggregates sharing a base would otherwise address one stream category.
		foreach (var attribute in type.GetAttributes())
		{
			if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, streamName))
			{
				return;
			}
		}

		context.ReportDiagnostic(
			Diagnostic.Create(
				DiagnosticDescriptors.AggregateMissingStreamName,
				type.Locations[0],
				type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
	}

	private static bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol aggregateRoot)
	{
		// Compared against the ORIGINAL definition, so AggregateRoot<Guid> and the non-generic
		// AggregateRoot both match the one looked-up symbol.
		for (var current = type.BaseType; current is not null; current = current.BaseType)
		{
			if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, aggregateRoot))
			{
				return true;
			}
		}

		return false;
	}
}
