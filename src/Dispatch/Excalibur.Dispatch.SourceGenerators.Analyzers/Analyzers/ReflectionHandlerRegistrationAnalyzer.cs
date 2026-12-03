// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Excalibur.Dispatch.SourceGenerators.Analyzers;

/// <summary>
/// Reports DISP007 when a project that publishes ahead-of-time or trimmed registers handlers by
/// scanning an assembly with reflection.
/// </summary>
/// <remarks>
/// The project is treated as trimmed when any of <c>PublishAot</c>, <c>PublishTrimmed</c> or
/// <c>IsAotCompatible</c> is <c>true</c>. The package exposes those properties to the compiler, so the
/// diagnostic needs no configuration. In such a project a handler reached only by the scan can be
/// trimmed away and its messages then go unhandled at run time; the generated
/// <c>AddDiscoveredHandlers()</c> registration names every handler at compile time instead.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ReflectionHandlerRegistrationAnalyzer : DiagnosticAnalyzer
{
	private const string ExtensionsTypeName = "Microsoft.Extensions.DependencyInjection.DispatchBuilderExtensions";
	private const string RequiresUnreferencedCodeAttribute = "RequiresUnreferencedCodeAttribute";
	private const string UnconditionalSuppressMessageAttribute = "UnconditionalSuppressMessageAttribute";
	private const string TrimWarningId = "IL2026";

	private static readonly string[] TrimmingProperties =
	[
		"build_property.PublishAot",
		"build_property.PublishTrimmed",
		"build_property.IsAotCompatible",
	];

	/// <inheritdoc />
	public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
		ImmutableArray.Create(DiagnosticDescriptors.ReflectionHandlerRegistrationInTrimmedProject);

	/// <inheritdoc />
	public override void Initialize(AnalysisContext context)
	{
		context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
		context.EnableConcurrentExecution();

		context.RegisterCompilationStartAction(static start =>
		{
			var options = start.Options.AnalyzerConfigOptionsProvider.GlobalOptions;
			string? trimmingProperty = null;
			foreach (var property in TrimmingProperties)
			{
				if (options.TryGetValue(property, out var value)
					&& string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
				{
					trimmingProperty = property.Substring("build_property.".Length);
					break;
				}
			}

			if (trimmingProperty is null)
			{
				return;
			}

			start.RegisterOperationAction(
				operation => AnalyzeInvocation(operation, trimmingProperty),
				OperationKind.Invocation);
		});
	}

	private static void AnalyzeInvocation(OperationAnalysisContext context, string trimmingProperty)
	{
		var method = ((IInvocationOperation)context.Operation).TargetMethod;
		if (method.Name is not ("AddHandlersFromAssembly" or "AddHandlersFromEntryAssembly")
			|| method.ContainingType?.ToDisplayString() != ExtensionsTypeName)
		{
			return;
		}

		// The call site has already declared the trimming obligation and propagated it to its caller, so
		// reporting here would duplicate a warning the consumer has been told about one level up. This is
		// the contract IL2026 keeps: inside a member annotated RequiresUnreferencedCode, a call to another
		// unsafe member is not warned again, because the annotation IS the propagation. DISP007 is
		// documented as IL2026's sibling and is suppressed alongside it, so it owes the same behaviour.
		if (HasTakenOnTheTrimmingObligation(context.ContainingSymbol))
		{
			return;
		}

		context.ReportDiagnostic(Diagnostic.Create(
			DiagnosticDescriptors.ReflectionHandlerRegistrationInTrimmedProject,
			context.Operation.Syntax.GetLocation(),
			method.Name,
			trimmingProperty));
	}

	/// <summary>
	/// Reports whether the invocation's own member, or a type enclosing it, has already taken on the
	/// trimming obligation this diagnostic is about -- by declaring RequiresUnreferencedCode, or by
	/// unconditionally suppressing IL2026, which is the escape hatch the published guidance names.
	/// </summary>
	/// <remarks>
	/// The chain is walked rather than read once because the containing type may carry the annotation on
	/// behalf of its members, as the trimmer treats it, and because a field or property initializer cannot
	/// carry the attribute itself and can only be covered by its type. The walk is LEXICAL: a lambda is
	/// covered by the method it is written in, never by the method it is passed to, which is what keeps the
	/// diagnostic alive for a consumer's own unannotated composition root.
	/// RequiresDynamicCode is deliberately NOT accepted. It disclaims dynamic code, not trimming, so a
	/// caller carrying it alone still has an undischarged trimming obligation -- and still gets IL2026 in
	/// its own body, because the scanning method it calls is itself RequiresUnreferencedCode. Accepting it
	/// would make this diagnostic quieter than the trim warning it is documented alongside.
	/// </remarks>
	private static bool HasTakenOnTheTrimmingObligation(ISymbol? symbol)
	{
		for (var current = symbol; current is not null and not INamespaceSymbol; current = current.ContainingSymbol)
		{
			foreach (var attribute in current.GetAttributes())
			{
				switch (attribute.AttributeClass?.Name)
				{
					case RequiresUnreferencedCodeAttribute:
						return true;

					// Roslyn applies SuppressMessage and #pragma to this diagnostic itself, but it cannot
					// know that an UnconditionalSuppressMessage naming IL2026 also covers this one.
					case UnconditionalSuppressMessageAttribute when SuppressesTrimWarning(attribute):
						return true;

					default:
						break;
				}
			}
		}

		return false;
	}

	/// <summary>
	/// Reports whether an UnconditionalSuppressMessage names IL2026. The check id carries an optional
	/// justification after a colon, so it is matched by prefix.
	/// </summary>
	private static bool SuppressesTrimWarning(AttributeData attribute)
	{
		if (attribute.ConstructorArguments.Length < 2)
		{
			return false;
		}

		return attribute.ConstructorArguments[1].Value is string checkId
			&& checkId.StartsWith(TrimWarningId, StringComparison.Ordinal);
	}
}
