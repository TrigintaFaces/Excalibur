// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Immutable;

using Excalibur.Dispatch.SourceGenerators.Saga;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Saga;

/// <summary>
/// What the saga generators emit for <c>[SagaStep]</c> and <c>[SagaCompensation]</c>: the
/// <c>DeclareSteps</c> override, the metadata, the diagnostics, and that all of it compiles.
/// </summary>
/// <remarks>
/// The framework types are declared in the test source with the shape the saga package gives them, so
/// this project keeps no reference to that package. The published probe and the sample compile the same
/// output against the real types.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "SourceGenerators")]
public sealed class SagaStepDeclarationGenerationShould
{
	private const string Framework = """
		namespace Excalibur.Saga.Attributes
		{
		    [System.AttributeUsage(System.AttributeTargets.Method)]
		    public sealed class SagaStepAttribute : System.Attribute
		    {
		        public string? StepName { get; set; }
		        public int Order { get; set; }
		        public int TimeoutSeconds { get; set; }
		        public Excalibur.Saga.Orchestration.SagaStepFailureEffect FailureEffect { get; set; }
		    }

		    [System.AttributeUsage(System.AttributeTargets.Method)]
		    public sealed class SagaCompensationAttribute : System.Attribute
		    {
		        public SagaCompensationAttribute(string forStep) { ForStep = forStep; }
		        public string ForStep { get; }
		    }
		}

		namespace Excalibur.Saga.Orchestration
		{
		    using System;
		    using System.Threading;
		    using System.Threading.Tasks;

		    public enum SagaStepFailureEffect
		    {
		        Unknown = 0,
		        None = 1,
		    }

		    public sealed class SagaStepDeclarations
		    {
		        public void Add(string stepName, Func<CancellationToken, Task> execute, Func<CancellationToken, Task>? compensate, TimeSpan timeout, SagaStepFailureEffect failureEffect) { }
		    }

		    public abstract class SagaBase<TSagaState>
		    {
		        protected virtual void DeclareSteps(SagaStepDeclarations steps) { }
		        protected void RegisterCompensation(string stepName, Func<CancellationToken, Task> compensate) { }
		    }
		}
		""";

	private const string Usings = """
		#nullable enable
		using System.Threading;
		using System.Threading.Tasks;
		using Excalibur.Saga.Attributes;
		using Excalibur.Saga.Orchestration;

		""";

	private const string ThreeStepSaga = Usings + """
		namespace Shop
		{
		    public sealed class OrderState { }

		    public sealed partial class OrderSaga : SagaBase<OrderState>
		    {
		        [SagaStep(Order = 3)]
		        private Task ShipAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		        [SagaStep(Order = 1)]
		        private Task ReserveAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		        [SagaCompensation("Reserve")]
		        private Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		        [SagaStep(StepName = "Charge", Order = 2, TimeoutSeconds = 30)]
		        private Task ChargeCardAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		        [SagaCompensation("Charge")]
		        private Task RefundAsync(CancellationToken cancellationToken) => Task.CompletedTask;
		    }
		}
		""";

	private const string EffectFreeStepSaga = Usings + """
		namespace Shop
		{
		    public sealed class OrderState { }

		    public sealed partial class OrderSaga : SagaBase<OrderState>
		    {
		        [SagaStep(Order = 1, FailureEffect = SagaStepFailureEffect.None)]
		        private Task ValidateAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		        [SagaStep(Order = 2)]
		        private Task ChargeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
		    }
		}
		""";

	/// <summary>
	/// The declaration a consumer writes on the attribute must reach the generated step, or the only way
	/// to say "a throw from this step leaves nothing behind" is silently inert and every such step is
	/// compensated instead of retried.
	/// </summary>
	[Fact]
	public void CarryTheDeclaredFailureEffectIntoTheGeneratedStep()
	{
		var run = Run<SagaMetadataGenerator>(EffectFreeStepSaga);

		run.Diagnostics.ShouldBeEmpty();
		var source = run.Source("Shop.OrderSaga.SagaSteps.g.cs");

		source.ShouldContain(
			"steps.Add(\"Validate\", this.ValidateAsync, null, global::System.TimeSpan.Zero, global::Excalibur.Saga.Orchestration.SagaStepFailureEffect.None);");

		// A step that declares nothing must get the default, which is the value that cannot lose an undo.
		source.ShouldContain(
			"steps.Add(\"Charge\", this.ChargeAsync, null, global::System.TimeSpan.Zero, global::Excalibur.Saga.Orchestration.SagaStepFailureEffect.Unknown);");
	}

	[Fact]
	public void EmitADeclareStepsOverrideThatBindsEachMethodAsADelegate()
	{
		var run = Run<SagaMetadataGenerator>(ThreeStepSaga);

		run.Diagnostics.ShouldBeEmpty();
		run.Source("Shop.OrderSaga.SagaSteps.g.cs").ShouldBe(
			"""
			// <auto-generated/>
			#nullable enable

			namespace Shop
			{
			    partial class OrderSaga
			    {
			        /// <inheritdoc/>
			        protected override void DeclareSteps(global::Excalibur.Saga.Orchestration.SagaStepDeclarations steps)
			        {
			            steps.Add("Reserve", this.ReserveAsync, this.ReleaseAsync, global::System.TimeSpan.Zero, global::Excalibur.Saga.Orchestration.SagaStepFailureEffect.Unknown);
			            steps.Add("Charge", this.ChargeCardAsync, this.RefundAsync, global::System.TimeSpan.FromSeconds(30), global::Excalibur.Saga.Orchestration.SagaStepFailureEffect.Unknown);
			            steps.Add("Ship", this.ShipAsync, null, global::System.TimeSpan.Zero, global::Excalibur.Saga.Orchestration.SagaStepFailureEffect.Unknown);
			        }
			    }
			}

			""",
			StringCompareShould.IgnoreLineEndings);
	}

	[Fact]
	public void EmitCodeThatCompiles()
	{
		var run = Run<SagaMetadataGenerator>(ThreeStepSaga);

		run.CompileErrors.ShouldBeEmpty();
	}

	[Fact]
	public void RecordEachCompensationInTheMetadata()
	{
		var metadata = Run<SagaMetadataGenerator>(ThreeStepSaga).Source("PrecompiledSagaMetadata.g.cs");

		metadata.ShouldContain("CompensationMethodName = \"ReleaseAsync\"");
		metadata.ShouldContain("CompensationMethodName = \"RefundAsync\"");
	}

	[Fact]
	public void ReopenEveryContainingType_ForANestedGenericSaga()
	{
		var run = Run<SagaMetadataGenerator>(Usings + """
			public static partial class Host
			{
			    public partial class Saga<T> : SagaBase<T>
			    {
			        [SagaStep] private Task OnlyAsync(CancellationToken cancellationToken) => Task.CompletedTask;
			    }
			}
			""");

		run.Diagnostics.ShouldBeEmpty();
		run.CompileErrors.ShouldBeEmpty();
		run.Source("Host.Saga_T_.SagaSteps.g.cs").ShouldContain("partial class Saga<T>");
	}

	[Fact]
	public void RefuseASagaThatIsNotPartial()
	{
		var run = Run<SagaMetadataGenerator>(ThreeStepSaga.Replace("sealed partial class", "sealed class"));

		run.Ids.ShouldBe(["SAGA002"]);
		run.Diagnostics[0].GetMessage().ShouldContain("is not declared partial");
		run.Sources.ShouldNotContain(static name => name.EndsWith("SagaSteps.g.cs", StringComparison.Ordinal));
	}

	[Fact]
	public void RefuseACompensationOnATypeThatIsNotASaga()
	{
		var run = Run<SagaMetadataGenerator>(Usings + """
			public partial class Plain
			{
			    [SagaStep] private Task OneAsync(CancellationToken cancellationToken) => Task.CompletedTask;
			    [SagaCompensation("One")] private Task UndoAsync(CancellationToken cancellationToken) => Task.CompletedTask;
			}
			""");

		run.Ids.ShouldBe(["SAGA002"]);
		run.Diagnostics[0].GetMessage().ShouldContain("does not derive from SagaBase<TSagaState>");
	}

	[Fact]
	public void KeepStepsOnATypeThatIsNotASagaAsMetadataOnly()
	{
		var run = Run<SagaMetadataGenerator>(Usings + """
			public class Plain
			{
			    [SagaStep] public Task OneAsync(string data, CancellationToken cancellationToken) => Task.CompletedTask;
			}
			""");

		run.Diagnostics.ShouldBeEmpty();
		run.Sources.ShouldBe(["PrecompiledSagaMetadata.g.cs"]);
	}

	[Fact]
	public void RefuseACompensationForAStepTheSagaDoesNotDeclare()
	{
		var run = Run<SagaMetadataGenerator>(ThreeStepSaga.Replace("[SagaCompensation(\"Reserve\")]", "[SagaCompensation(\"ReserveAsync\")]"));

		run.Ids.ShouldBe(["SAGA003"]);
		run.Diagnostics[0].GetMessage().ShouldContain("'ReserveAsync'");
	}

	[Fact]
	public void RefuseTwoCompensationsForOneStep()
	{
		var run = Run<SagaMetadataGenerator>(ThreeStepSaga.Replace("[SagaCompensation(\"Charge\")]", "[SagaCompensation(\"Reserve\")]"));

		run.Ids.ShouldBe(["SAGA004"]);
	}

	[Fact]
	public void RefuseTwoStepsWithOneName()
	{
		var run = Run<SagaMetadataGenerator>(ThreeStepSaga.Replace("[SagaStep(Order = 3)]", "[SagaStep(StepName = \"Reserve\", Order = 3)]"));

		run.Ids.ShouldBe(["SAGA004"]);
	}

	[Fact]
	public void RefuseAMethodWhoseSignatureCannotBeBound()
	{
		var run = Run<SagaMetadataGenerator>(ThreeStepSaga.Replace(
			"private Task ReleaseAsync(CancellationToken cancellationToken)",
			"private Task ReleaseAsync(string reason, CancellationToken cancellationToken)"));

		run.Ids.ShouldBe(["SAGA005"]);
		run.Diagnostics[0].GetMessage().ShouldContain("'ReleaseAsync'");
	}

	[Fact]
	public void RefuseAStepCompensatedByAttributeAndAlsoByRegisterCompensation()
	{
		var run = Run<SagaMetadataGenerator>(ThreeStepSaga.Replace(
			"[SagaStep(Order = 3)]",
			"public OrderSaga() { RegisterCompensation(\"Charge\", _ => Task.CompletedTask); }\n        [SagaStep(Order = 3)]"));

		run.Ids.ShouldBe(["SAGA006"]);
		run.Diagnostics[0].GetMessage().ShouldContain("'Charge'");
		run.Sources.ShouldNotContain(static name => name.EndsWith("SagaSteps.g.cs", StringComparison.Ordinal));
	}

	[Fact]
	public void AllowRegisterCompensationForAStepWithNoDeclaredCompensation()
	{
		var run = Run<SagaMetadataGenerator>(ThreeStepSaga.Replace(
			"[SagaStep(Order = 3)]",
			"public OrderSaga() { RegisterCompensation(\"Ship\", _ => Task.CompletedTask); }\n        [SagaStep(Order = 3)]"));

		run.Diagnostics.ShouldBeEmpty();
		run.CompileErrors.ShouldBeEmpty();
	}

	[Fact]
	public void EmitRegistrationCodeThatCompiles()
	{
		var run = Run<SagaRegistrationGenerator>(ThreeStepSaga);

		run.Sources.ShouldBe(["GeneratedSagaRegistrationExtensions.g.cs"]);
		run.CompileErrors.ShouldBeEmpty();
	}

	[Fact]
	public void EmitRegistrationCodeThatCompiles_ForTwoSagasWithTheSameClassName()
	{
		var run = Run<SagaRegistrationGenerator>(ThreeStepSaga + ThreeStepSaga.Replace(Usings, string.Empty).Replace("namespace Shop", "namespace Shop.Returns"));

		run.CompileErrors.ShouldBeEmpty();
		run.Source("GeneratedSagaRegistrationExtensions.g.cs").ShouldContain("AddExcaliburSaga_Shop_OrderSaga(");
		run.Source("GeneratedSagaRegistrationExtensions.g.cs").ShouldContain("AddExcaliburSaga_Shop_Returns_OrderSaga(");
	}

	[Fact]
	public void NameTheRegistrationAfterTheClass_WhenTheClassNameIsUnique()
	{
		Run<SagaRegistrationGenerator>(ThreeStepSaga).Source("GeneratedSagaRegistrationExtensions.g.cs")
			.ShouldContain("AddExcaliburSaga_OrderSaga(");
	}

	private static GeneratorRun Run<TGenerator>(string source)
		where TGenerator : IIncrementalGenerator, new()
	{
		var references = new List<MetadataReference>
		{
			MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
			MetadataReference.CreateFromFile(typeof(IServiceCollection).Assembly.Location),
		};
		var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
		foreach (var name in new[] { "System.Runtime.dll", "System.Collections.dll", "System.Collections.Immutable.dll", "System.ComponentModel.dll", "netstandard.dll" })
		{
			references.Add(MetadataReference.CreateFromFile(Path.Combine(runtime, name)));
		}

		var parse = new CSharpParseOptions(LanguageVersion.Latest);
		var compilation = CSharpCompilation.Create(
			"SagaGeneratorTests",
			[CSharpSyntaxTree.ParseText(Framework, parse, "Framework.cs"), CSharpSyntaxTree.ParseText(source, parse, "Saga.cs")],
			references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

		GeneratorDriver driver = CSharpGeneratorDriver.Create([new TGenerator().AsSourceGenerator()], parseOptions: parse);
		driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
		var result = driver.GetRunResult().Results.Single();

		return new GeneratorRun(
			result.Diagnostics.Where(static d => d.Severity != DiagnosticSeverity.Info).ToImmutableArray(),
			result.GeneratedSources.ToImmutableDictionary(static s => s.HintName, static s => s.SourceText.ToString()),
			output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).Select(static d => d.ToString()).ToImmutableArray());
	}

	private sealed record GeneratorRun(
		ImmutableArray<Diagnostic> Diagnostics,
		ImmutableDictionary<string, string> GeneratedSources,
		ImmutableArray<string> CompileErrors)
	{
		public IEnumerable<string> Ids => Diagnostics.Select(static d => d.Id);

		public IEnumerable<string> Sources => GeneratedSources.Keys.OrderBy(static name => name, StringComparer.Ordinal);

		public string Source(string hintName) => GeneratedSources[hintName];
	}
}
