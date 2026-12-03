// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Excalibur.Dispatch.SourceGenerators.Analyzers;

/// <summary>
/// Reports a dispatch that names no context, made inside a handler that was handed one.
/// </summary>
/// <remarks>
/// <para>
/// Reports DISP009 for a call to <c>DispatchAsync(message, cancellationToken)</c>, in any of its forms, that
/// sits inside a method named <c>HandleAsync</c> with an <c>IMessageContext</c> parameter. Such a call starts a
/// new root message unless the host registered the ambient context accessor, so the follow-up message loses
/// the correlation, causation, tenant and user of the message being handled. The fix passes
/// <c>context.CreateChildContext()</c>.
/// </para>
/// <para>
/// The check is lexical: every such call written inside the handler method is reported, including one inside a
/// lambda or a local function. A call made by a method the handler calls is not seen.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ContextFreeDispatchInHandlerAnalyzer : DiagnosticAnalyzer
{
	/// <summary>
	/// The diagnostic property that carries the name of the handler's context parameter to the code fix.
	/// </summary>
	public const string ContextParameterProperty = "ContextParameter";

	private const string HandlerMethodName = "HandleAsync";
	private const string DispatchMethodName = "DispatchAsync";

	/// <inheritdoc />
	public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
		ImmutableArray.Create(DiagnosticDescriptors.ContextFreeDispatchInHandler);

	/// <inheritdoc />
	public override void Initialize(AnalysisContext context)
	{
		context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
		context.EnableConcurrentExecution();

		context.RegisterCompilationStartAction(static start =>
		{
			var contextType = start.Compilation.GetTypeByMetadataName("Excalibur.Dispatch.IMessageContext");
			var extensions = start.Compilation.GetTypeByMetadataName("Excalibur.Dispatch.DispatcherContextExtensions");
			if (contextType is null || extensions is null)
			{
				return;
			}

			start.RegisterOperationAction(
				operation => Analyze(operation, contextType, extensions),
				OperationKind.Invocation);
		});
	}

	private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol contextType, INamedTypeSymbol extensions)
	{
		var invocation = (IInvocationOperation)context.Operation;
		var target = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
		if (target.Name != DispatchMethodName ||
			!SymbolEqualityComparer.Default.Equals(target.ContainingType, extensions) ||
			HasParameterOfType(target, contextType))
		{
			return;
		}

		var handler = EnclosingMethod(context.ContainingSymbol);
		if (handler is null || !IsHandleAsync(handler))
		{
			return;
		}

		foreach (var parameter in handler.Parameters)
		{
			if (SymbolEqualityComparer.Default.Equals(parameter.Type, contextType))
			{
				context.ReportDiagnostic(Diagnostic.Create(
					DiagnosticDescriptors.ContextFreeDispatchInHandler,
					invocation.Syntax.GetLocation(),
					ImmutableDictionary<string, string?>.Empty.Add(ContextParameterProperty, parameter.Name),
					parameter.Name));
				return;
			}
		}
	}

	// A lambda or a local function is its own containing symbol; the handler is the method they are written in.
	private static IMethodSymbol? EnclosingMethod(ISymbol? symbol)
	{
		while (symbol is not null)
		{
			if (symbol is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation } method)
			{
				return method;
			}

			symbol = symbol.ContainingSymbol;
		}

		return null;
	}

	private static bool IsHandleAsync(IMethodSymbol method)
	{
		if (method.Name == HandlerMethodName)
		{
			return true;
		}

		foreach (var implemented in method.ExplicitInterfaceImplementations)
		{
			if (implemented.Name == HandlerMethodName)
			{
				return true;
			}
		}

		return false;
	}

	private static bool HasParameterOfType(IMethodSymbol method, INamedTypeSymbol type)
	{
		foreach (var parameter in method.Parameters)
		{
			if (SymbolEqualityComparer.Default.Equals(parameter.Type, type))
			{
				return true;
			}
		}

		return false;
	}
}
