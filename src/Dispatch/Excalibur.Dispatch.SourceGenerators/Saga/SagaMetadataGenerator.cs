// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Immutable;
using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Excalibur.Dispatch.SourceGenerators.Saga;

/// <summary>
/// Incremental source generator for sagas whose methods carry <c>[SagaStep]</c> and
/// <c>[SagaCompensation]</c>. It produces static metadata describing each saga's steps and their
/// compensations and, for a partial saga class deriving from <c>SagaBase&lt;TSagaState&gt;</c>, the
/// <c>DeclareSteps</c> override that binds every step and compensating method as a delegate, so the
/// declarations execute without any run-time lookup by name.
/// </summary>
[Generator]
public sealed class SagaMetadataGenerator : IIncrementalGenerator
{
	private const string SagaStepAttributeName = "Excalibur.Saga.Attributes.SagaStepAttribute";
	private const string SagaCompensationAttributeName = "Excalibur.Saga.Attributes.SagaCompensationAttribute";
	private const string SagaBaseName = "Excalibur.Saga.Orchestration.SagaBase<TSagaState>";
	private const string Category = "Excalibur.Saga.Generators";

	private static readonly DiagnosticDescriptor NotExecutable = new(
		"SAGA002",
		"Attribute-declared saga steps cannot be executed",
		"Saga '{0}' declares steps or compensations by attribute but {1}, so no code can be generated to run them",
		Category,
		DiagnosticSeverity.Error,
		isEnabledByDefault: true);

	private static readonly DiagnosticDescriptor UnknownStep = new(
		"SAGA003",
		"Compensation names a step the saga does not declare",
		"[SagaCompensation] on '{0}' names step '{1}', which saga '{2}' does not declare",
		Category,
		DiagnosticSeverity.Error,
		isEnabledByDefault: true);

	private static readonly DiagnosticDescriptor Duplicate = new(
		"SAGA004",
		"Saga step or compensation declared more than once",
		"Saga '{0}' declares {1} '{2}' more than once",
		Category,
		DiagnosticSeverity.Error,
		isEnabledByDefault: true);

	private static readonly DiagnosticDescriptor BadSignature = new(
		"SAGA005",
		"Saga step or compensation method has an unsupported signature",
		"'{0}' must be a non-generic instance method returning Task and taking a single CancellationToken to be a saga step or compensation",
		Category,
		DiagnosticSeverity.Error,
		isEnabledByDefault: true);

	private static readonly DiagnosticDescriptor DeclaredBothWays = new(
		"SAGA006",
		"Step compensation is declared by attribute and also registered",
		"Step '{0}' of saga '{1}' has a compensation declared by [SagaCompensation] and also registered with RegisterCompensation; declare it one way",
		Category,
		DiagnosticSeverity.Error,
		isEnabledByDefault: true);

	/// <inheritdoc/>
	public void Initialize(IncrementalGeneratorInitializationContext context)
	{
		// Collect all methods with [SagaStep] or [SagaCompensation]
		var sagaMethods = context.SyntaxProvider
			.CreateSyntaxProvider(
				predicate: static (node, _) => node is MethodDeclarationSyntax { AttributeLists.Count: > 0 },
				transform: static (ctx, _) => GetSagaMethodInfo(ctx))
			.Where(static info => info is not null)
			.Collect();

		// Collect RegisterCompensation("<constant>", ...) calls, to refuse a step declared both ways.
		var registrations = context.SyntaxProvider
			.CreateSyntaxProvider(
				predicate: static (node, _) => node is InvocationExpressionSyntax invocation && IsRegisterCompensation(invocation),
				transform: static (ctx, _) => GetRegistrationInfo(ctx))
			.Where(static info => info is not null)
			.Collect();

		context.RegisterSourceOutput(sagaMethods.Combine(registrations), static (ctx, pair) => Generate(ctx, pair.Left, pair.Right));
	}

	private static bool IsRegisterCompensation(InvocationExpressionSyntax invocation) =>
		invocation.Expression switch
		{
			IdentifierNameSyntax name => name.Identifier.ValueText == "RegisterCompensation",
			MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText == "RegisterCompensation",
			_ => false,
		};

	private static RegistrationInfo? GetRegistrationInfo(GeneratorSyntaxContext context)
	{
		var invocation = (InvocationExpressionSyntax)context.Node;
		if (invocation.ArgumentList.Arguments.Count == 0)
		{
			return null;
		}

		var constant = context.SemanticModel.GetConstantValue(invocation.ArgumentList.Arguments[0].Expression);
		var containingType = context.SemanticModel.GetEnclosingSymbol(invocation.SpanStart)?.ContainingType;
		if (!constant.HasValue || constant.Value is not string stepName || containingType is null)
		{
			return null;
		}

		return new RegistrationInfo
		{
			StepName = stepName,
			ContainingTypeFullName = containingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
			Location = invocation.GetLocation(),
		};
	}

	private static SagaMethodInfo? GetSagaMethodInfo(GeneratorSyntaxContext context)
	{
		var methodSyntax = (MethodDeclarationSyntax)context.Node;
		var methodSymbol = context.SemanticModel.GetDeclaredSymbol(methodSyntax);

		if (methodSymbol is null)
		{
			return null;
		}

		// Check for [SagaStep] or [SagaCompensation] attributes
		var stepName = (string?)null;
		var forStep = (string?)null;
		var order = 0;
		var timeoutSeconds = 0;
		var failureEffect = 0;
		var isStep = false;
		var isCompensation = false;

		foreach (var attr in methodSymbol.GetAttributes())
		{
			var attrName = attr.AttributeClass?.ToDisplayString();

			if (attrName == SagaStepAttributeName)
			{
				isStep = true;
				foreach (var kvp in attr.NamedArguments)
				{
					switch (kvp.Key)
					{
						case "StepName":
							stepName = kvp.Value.Value as string;
							break;
						case "Order":
							if (kvp.Value.Value is int orderVal)
							{
								order = orderVal;
							}
							break;
						case "TimeoutSeconds":
							if (kvp.Value.Value is int timeoutVal)
							{
								timeoutSeconds = timeoutVal;
							}
							break;
						case "FailureEffect":
							// The enum arrives as its underlying int. Anything other than the declared
							// None is left at the default, which is the value that cannot lose an undo.
							if (kvp.Value.Value is int effectVal)
							{
								failureEffect = effectVal;
							}
							break;
					}
				}
			}
			else if (attrName == SagaCompensationAttributeName)
			{
				isCompensation = true;
				if (attr.ConstructorArguments.Length == 1)
				{
					forStep = attr.ConstructorArguments[0].Value as string;
				}
			}
		}

		if (!isStep && !isCompensation)
		{
			return null;
		}

		// Default step name to method name (minus "Async" suffix)
		if (isStep && string.IsNullOrEmpty(stepName))
		{
			stepName = methodSymbol.Name;
			if (stepName.EndsWith("Async", StringComparison.Ordinal))
			{
				stepName = stepName.Substring(0, stepName.Length - 5);
			}
		}

		var containingType = methodSymbol.ContainingType;
		if (containingType is null)
		{
			return null;
		}

		return new SagaMethodInfo
		{
			IsStep = isStep,
			IsCompensation = isCompensation,
			StepName = stepName ?? string.Empty,
			ForStep = forStep ?? string.Empty,
			MethodName = methodSymbol.Name,
			Order = order,
			TimeoutSeconds = timeoutSeconds,
			FailureEffect = failureEffect,
			ContainingTypeFullName = containingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
			ContainingTypeName = containingType.Name,
			ContainingNamespace = containingType.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty,
			TypeChain = GetTypeChain(containingType),
			WhyNotExecutable = GetWhyNotExecutable(containingType),
			DerivesFromSagaBase = DerivesFromSagaBase(containingType),
			SignatureSupported = HasSupportedSignature(methodSymbol),
			Location = methodSyntax.Identifier.GetLocation(),
			FilePath = methodSyntax.SyntaxTree.FilePath,
			Position = methodSyntax.SpanStart,
		};
	}

	private static bool HasSupportedSignature(IMethodSymbol method) =>
		!method.IsStatic
		&& !method.IsGenericMethod
		&& method.Parameters.Length == 1
		&& method.Parameters[0].RefKind == RefKind.None
		&& method.Parameters[0].Type.ToDisplayString() == "System.Threading.CancellationToken"
		&& method.ReturnType.ToDisplayString() == "System.Threading.Tasks.Task";

	private static bool DerivesFromSagaBase(INamedTypeSymbol type)
	{
		for (var current = type.BaseType; current is not null; current = current.BaseType)
		{
			if (current.OriginalDefinition.ToDisplayString() == SagaBaseName)
			{
				return true;
			}
		}

		return false;
	}

	private static bool IsPartial(INamedTypeSymbol type)
	{
		foreach (var reference in type.DeclaringSyntaxReferences)
		{
			if (reference.GetSyntax() is TypeDeclarationSyntax declaration
				&& declaration.Modifiers.Any(SyntaxKind.PartialKeyword))
			{
				return true;
			}
		}

		return false;
	}

	// Null when a DeclareSteps override can be generated into the type; otherwise the reason it cannot.
	private static string? GetWhyNotExecutable(INamedTypeSymbol type)
	{
		if (!DerivesFromSagaBase(type))
		{
			return "does not derive from SagaBase<TSagaState>";
		}

		for (var current = type; current is not null; current = current.ContainingType)
		{
			if (!IsPartial(current))
			{
				return ReferenceEquals(current, type)
					? "is not declared partial"
					: $"is nested in '{current.Name}', which is not declared partial";
			}
		}

		return null;
	}

	// The declarations to reopen, outermost first: "partial class Outer", "partial class Saga<T>".
	private static ImmutableArray<string> GetTypeChain(INamedTypeSymbol type)
	{
		var chain = ImmutableArray.CreateBuilder<string>();
		for (var current = type; current is not null; current = current.ContainingType)
		{
			var keyword = current.TypeKind switch
			{
				TypeKind.Struct => current.IsRecord ? "record struct" : "struct",
				TypeKind.Interface => "interface",
				_ => current.IsRecord ? "record" : "class",
			};
			chain.Insert(0, $"partial {keyword} {current.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}");
		}

		return chain.ToImmutable();
	}

	private static void Generate(
		SourceProductionContext context,
		ImmutableArray<SagaMethodInfo?> methods,
		ImmutableArray<RegistrationInfo?> registrations)
	{
		var validMethods = methods.Where(static m => m is not null).Cast<SagaMethodInfo>().ToList();

		if (validMethods.Count == 0)
		{
			return;
		}

		// Group by saga class
		var sagaGroups = validMethods
			.GroupBy(static m => m.ContainingTypeFullName)
			.ToList();

		foreach (var group in sagaGroups)
		{
			GenerateStepDeclarations(
				context,
				[.. group],
				[.. registrations.Where(r => r is not null && r.ContainingTypeFullName == group.Key).Cast<RegistrationInfo>()]);
		}

		GenerateMetadata(context, sagaGroups);
	}

	private static void GenerateStepDeclarations(
		SourceProductionContext context,
		List<SagaMethodInfo> methods,
		List<RegistrationInfo> registrations)
	{
		var first = methods[0];
		var steps = OrderedSteps(methods);
		var compensations = methods.Where(static m => m.IsCompensation).ToList();

		// Steps alone on a type that is not a SagaBase saga remain metadata only, as they always were.
		// A compensation anywhere, or steps on a SagaBase saga, is a declaration that must execute.
		if (compensations.Count == 0 && !first.DerivesFromSagaBase)
		{
			return;
		}

		var valid = true;

		if (first.WhyNotExecutable is { } reason)
		{
			context.ReportDiagnostic(Diagnostic.Create(NotExecutable, first.Location, first.ContainingTypeName, reason));
			valid = false;
		}

		foreach (var method in methods)
		{
			if (!method.SignatureSupported)
			{
				context.ReportDiagnostic(Diagnostic.Create(BadSignature, method.Location, method.MethodName));
				valid = false;
			}
		}

		var stepNames = new HashSet<string>(StringComparer.Ordinal);
		foreach (var step in steps)
		{
			if (!stepNames.Add(step.StepName))
			{
				context.ReportDiagnostic(Diagnostic.Create(Duplicate, step.Location, first.ContainingTypeName, "step", step.StepName));
				valid = false;
			}
		}

		var compensationByStep = new Dictionary<string, SagaMethodInfo>(StringComparer.Ordinal);
		foreach (var compensation in compensations)
		{
			if (!stepNames.Contains(compensation.ForStep))
			{
				context.ReportDiagnostic(Diagnostic.Create(
					UnknownStep, compensation.Location, compensation.MethodName, compensation.ForStep, first.ContainingTypeName));
				valid = false;
			}
			else if (compensationByStep.ContainsKey(compensation.ForStep))
			{
				context.ReportDiagnostic(Diagnostic.Create(
					Duplicate, compensation.Location, first.ContainingTypeName, "the compensation for step", compensation.ForStep));
				valid = false;
			}
			else
			{
				compensationByStep.Add(compensation.ForStep, compensation);
			}
		}

		foreach (var registration in registrations)
		{
			if (compensationByStep.ContainsKey(registration.StepName))
			{
				context.ReportDiagnostic(Diagnostic.Create(
					DeclaredBothWays, registration.Location, registration.StepName, first.ContainingTypeName));
				valid = false;
			}
		}

		if (!valid || steps.Count == 0)
		{
			return;
		}

		var sb = new StringBuilder();
		sb.AppendLine("// <auto-generated/>");
		sb.AppendLine("#nullable enable");
		sb.AppendLine();

		var indent = string.Empty;
		if (first.ContainingNamespace.Length != 0)
		{
			sb.AppendLine($"namespace {first.ContainingNamespace}");
			sb.AppendLine("{");
			indent = "    ";
		}

		foreach (var declaration in first.TypeChain)
		{
			sb.AppendLine($"{indent}{declaration}");
			sb.AppendLine($"{indent}{{");
			indent += "    ";
		}

		sb.AppendLine($"{indent}/// <inheritdoc/>");
		sb.AppendLine($"{indent}protected override void DeclareSteps(global::Excalibur.Saga.Orchestration.SagaStepDeclarations steps)");
		sb.AppendLine($"{indent}{{");

		foreach (var step in steps)
		{
			var compensate = compensationByStep.TryGetValue(step.StepName, out var compensation)
				? $"this.{compensation.MethodName}"
				: "null";
			var timeout = step.TimeoutSeconds > 0
				? $"global::System.TimeSpan.FromSeconds({step.TimeoutSeconds})"
				: "global::System.TimeSpan.Zero";
			var failureEffect = step.FailureEffect == 1
				? "global::Excalibur.Saga.Orchestration.SagaStepFailureEffect.None"
				: "global::Excalibur.Saga.Orchestration.SagaStepFailureEffect.Unknown";
			sb.AppendLine($"{indent}    steps.Add(\"{EscapeString(step.StepName)}\", this.{step.MethodName}, {compensate}, {timeout}, {failureEffect});");
		}

		sb.AppendLine($"{indent}}}");

		for (var i = 0; i < first.TypeChain.Length; i++)
		{
			indent = indent.Substring(4);
			sb.AppendLine($"{indent}}}");
		}

		if (first.ContainingNamespace.Length != 0)
		{
			sb.AppendLine("}");
		}

		context.AddSource(HintName(first.ContainingTypeFullName), SourceText.From(sb.ToString(), Encoding.UTF8));
	}

	// Ascending Order; steps with the same Order keep the order they are written in.
	private static List<SagaMethodInfo> OrderedSteps(IEnumerable<SagaMethodInfo> methods) =>
		[.. methods.Where(static m => m.IsStep)
			.OrderBy(static m => m.Order)
			.ThenBy(static m => m.FilePath, StringComparer.Ordinal)
			.ThenBy(static m => m.Position)];

	private static string HintName(string fullyQualifiedTypeName)
	{
		var sb = new StringBuilder(fullyQualifiedTypeName.Length + 16);
		foreach (var c in fullyQualifiedTypeName.StartsWith("global::", StringComparison.Ordinal)
			? fullyQualifiedTypeName.Substring(8)
			: fullyQualifiedTypeName)
		{
			_ = sb.Append(char.IsLetterOrDigit(c) || c == '.' ? c : '_');
		}

		return sb.Append(".SagaSteps.g.cs").ToString();
	}

	private static void GenerateMetadata(
		SourceProductionContext context,
		List<IGrouping<string, SagaMethodInfo>> sagaGroups)
	{
		var sb = new StringBuilder();

		sb.AppendLine("// <auto-generated/>");
		sb.AppendLine("#nullable enable");
		sb.AppendLine();
		sb.AppendLine("using System;");
		sb.AppendLine("using System.Collections.Generic;");
		sb.AppendLine("using System.Collections.Immutable;");
		sb.AppendLine();
		sb.AppendLine("namespace Excalibur.Saga.Generated;");
		sb.AppendLine();
		sb.AppendLine("/// <summary>");
		sb.AppendLine("/// Compile-time metadata describing discovered saga structures.");
		sb.AppendLine("/// </summary>");
		sb.AppendLine("internal static class PrecompiledSagaMetadata");
		sb.AppendLine("{");

		// Generate step metadata record
		sb.AppendLine("    /// <summary>");
		sb.AppendLine("    /// Describes a single saga step discovered at compile time.");
		sb.AppendLine("    /// </summary>");
		sb.AppendLine("    public sealed class StepMetadata");
		sb.AppendLine("    {");
		sb.AppendLine("        /// <summary>Gets the step name.</summary>");
		sb.AppendLine("        public required string Name { get; init; }");
		sb.AppendLine("        /// <summary>Gets the method name implementing the step.</summary>");
		sb.AppendLine("        public required string MethodName { get; init; }");
		sb.AppendLine("        /// <summary>Gets the step execution order.</summary>");
		sb.AppendLine("        public required int Order { get; init; }");
		sb.AppendLine("        /// <summary>Gets the per-step timeout in seconds (0 = no per-step limit).</summary>");
		sb.AppendLine("        public required int TimeoutSeconds { get; init; }");
		sb.AppendLine("        /// <summary>Gets the compensation method name, or null if none. Descriptive only: the method is invoked through a delegate, never by this name.</summary>");
		sb.AppendLine("        public string? CompensationMethodName { get; init; }");
		sb.AppendLine("        /// <summary>Gets a value indicating whether this step has a compensation handler.</summary>");
		sb.AppendLine("        public bool HasCompensation => CompensationMethodName is not null;");
		sb.AppendLine("    }");
		sb.AppendLine();

		// Generate saga metadata record
		sb.AppendLine("    /// <summary>");
		sb.AppendLine("    /// Describes a saga and its steps discovered at compile time.");
		sb.AppendLine("    /// </summary>");
		sb.AppendLine("    public sealed class SagaInfo");
		sb.AppendLine("    {");
		sb.AppendLine("        /// <summary>Gets the saga class name.</summary>");
		sb.AppendLine("        public required string Name { get; init; }");
		sb.AppendLine("        /// <summary>Gets the fully qualified type name.</summary>");
		sb.AppendLine("        public required string FullTypeName { get; init; }");
		sb.AppendLine("        /// <summary>Gets the ordered steps in this saga.</summary>");
		sb.AppendLine("        public required ImmutableArray<StepMetadata> Steps { get; init; }");
		sb.AppendLine("    }");
		sb.AppendLine();

		// Generate static metadata
		sb.AppendLine("    private static readonly ImmutableArray<SagaInfo> _sagas;");
		sb.AppendLine();
		sb.AppendLine("    static PrecompiledSagaMetadata()");
		sb.AppendLine("    {");
		sb.AppendLine("        var builder = ImmutableArray.CreateBuilder<SagaInfo>();");

		foreach (var group in sagaGroups)
		{
			var sagaType = group.Key;
			var sagaName = group.First().ContainingTypeName;

			var steps = OrderedSteps(group);

			// First declaration wins; a second one for the same step is reported as SAGA004.
			var compensations = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var compensation in group.Where(static m => m.IsCompensation))
			{
				if (!compensations.ContainsKey(compensation.ForStep))
				{
					compensations.Add(compensation.ForStep, compensation.MethodName);
				}
			}

			sb.AppendLine();
			sb.AppendLine($"        // Saga: {sagaName}");
			sb.AppendLine($"        builder.Add(new SagaInfo");
			sb.AppendLine("        {");
			sb.AppendLine($"            Name = \"{EscapeString(sagaName)}\",");
			sb.AppendLine($"            FullTypeName = \"{EscapeString(sagaType)}\",");
			sb.AppendLine("            Steps = ImmutableArray.Create(new StepMetadata[]");
			sb.AppendLine("            {");

			foreach (var step in steps)
			{
				compensations.TryGetValue(step.StepName, out var compMethod);

				sb.AppendLine("                new StepMetadata");
				sb.AppendLine("                {");
				sb.AppendLine($"                    Name = \"{EscapeString(step.StepName)}\",");
				sb.AppendLine($"                    MethodName = \"{EscapeString(step.MethodName)}\",");
				sb.AppendLine($"                    Order = {step.Order},");
				sb.AppendLine($"                    TimeoutSeconds = {step.TimeoutSeconds},");
				if (compMethod is not null)
				{
					sb.AppendLine($"                    CompensationMethodName = \"{EscapeString(compMethod)}\",");
				}
				sb.AppendLine("                },");
			}

			sb.AppendLine("            }),");
			sb.AppendLine("        });");
		}

		sb.AppendLine();
		sb.AppendLine("        _sagas = builder.ToImmutable();");
		sb.AppendLine("    }");
		sb.AppendLine();

		// Public API
		sb.AppendLine("    /// <summary>");
		sb.AppendLine("    /// Gets all discovered sagas and their metadata.");
		sb.AppendLine("    /// </summary>");
		sb.AppendLine("    public static ImmutableArray<SagaInfo> GetAllSagas() => _sagas;");
		sb.AppendLine();
		sb.AppendLine("    /// <summary>");
		sb.AppendLine("    /// Gets saga metadata by class name.");
		sb.AppendLine("    /// </summary>");
		sb.AppendLine("    /// <param name=\"sagaName\">The saga class name.</param>");
		sb.AppendLine("    /// <returns>The saga info, or null if not found.</returns>");
		sb.AppendLine("    public static SagaInfo? GetSaga(string sagaName)");
		sb.AppendLine("    {");
		sb.AppendLine("        foreach (var saga in _sagas)");
		sb.AppendLine("        {");
		sb.AppendLine("            if (string.Equals(saga.Name, sagaName, StringComparison.Ordinal))");
		sb.AppendLine("            {");
		sb.AppendLine("                return saga;");
		sb.AppendLine("            }");
		sb.AppendLine("        }");
		sb.AppendLine("        return null;");
		sb.AppendLine("    }");

		sb.AppendLine("}");

		context.AddSource("PrecompiledSagaMetadata.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
	}

	private static string EscapeString(string value) =>
		value.Replace("\\", "\\\\").Replace("\"", "\\\"");

	private sealed class RegistrationInfo
	{
		public string StepName { get; set; } = string.Empty;
		public string ContainingTypeFullName { get; set; } = string.Empty;
		public Location Location { get; set; } = Location.None;
	}

	private sealed class SagaMethodInfo
	{
		public bool IsStep { get; set; }
		public bool IsCompensation { get; set; }
		public string StepName { get; set; } = string.Empty;
		public string ForStep { get; set; } = string.Empty;
		public string MethodName { get; set; } = string.Empty;
		public int Order { get; set; }
		public int TimeoutSeconds { get; set; }
		public int FailureEffect { get; set; }
		public string ContainingTypeFullName { get; set; } = string.Empty;
		public string ContainingTypeName { get; set; } = string.Empty;
		public string ContainingNamespace { get; set; } = string.Empty;
		public ImmutableArray<string> TypeChain { get; set; } = [];
		public string? WhyNotExecutable { get; set; }
		public bool DerivesFromSagaBase { get; set; }
		public bool SignatureSupported { get; set; }
		public Location Location { get; set; } = Location.None;
		public string FilePath { get; set; } = string.Empty;
		public int Position { get; set; }
	}
}
