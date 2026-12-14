// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Integration;

/// <summary>
/// A handler carrying mutable instance state is only safe when every dispatch gets its own instance.
/// Shared, two concurrent dispatches write the same field and the second one's value is what the first
/// reads after its next await — a message handled under another message's tenant, with nothing
/// downstream ever learning. The generator names such a handler at compile time.
/// </summary>
/// <remarks>
/// <para>
/// The framework already computes this predicate at run time, in
/// <c>HandlerLifetimeAnalyzer.HasInstanceState</c>, and that copy cannot be trusted where it matters
/// most: it reads fields by reflection, and under Native AOT a field carries reflection metadata only
/// when something roots it. Nothing roots a handler's fields, so a handler WITH state reads as having
/// none — which is why the analyzer declines to decide at all when dynamic code is unsupported. The
/// generator reads the compilation, so its answer is complete and the same in every publish mode.
/// </para>
/// <para>
/// It is also the only form that reaches a CONSUMER-registered handler. The runtime predicate guards
/// whether the framework will PROMOTE a handler to singleton; it says nothing about one the consumer
/// registered as a singleton themselves.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class MutableHandlerStateIsReportedShould
{
	[Fact]
	public void NameAHandlerWithAMutableField()
	{
		const string source = """
			using System.Threading;
			using System.Threading.Tasks;

			using Excalibur.Dispatch;

			namespace ConsumerApp
			{
			    public sealed class PlaceOrder : IDispatchAction;

			    public sealed class PlaceOrderHandler : IActionHandler<PlaceOrder>
			    {
			        private string? _tenant;

			        public ValueTask HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken)
			        {
			            _tenant = "t";
			            return ValueTask.CompletedTask;
			        }
			    }
			}
			""";

		var report = StateDiagnostics(source).ShouldHaveSingleItem();

		report.GetMessage().ShouldContain("ConsumerApp.PlaceOrderHandler");
		report.GetMessage().ShouldContain("_tenant");

		// The remedy has to be correct, because the previous wording of the runtime guard's message sent
		// consumers from a refused composition into Scoped, which is itself one of the leaking
		// arrangements: two dispatches in one request share the scope and so share the handler.
		report.GetMessage().ShouldContain("Register it Transient");
		report.GetMessage().ShouldContain("Scoped is not sufficient");
	}

	[Fact]
	public void NameTheSettablePropertyRatherThanItsBackingField()
	{
		// A consumer cannot find "<Tenant>k__BackingField" in their source, so naming it sends them
		// looking for a declaration they never wrote.
		const string source = """
			using System.Threading;
			using System.Threading.Tasks;

			using Excalibur.Dispatch;

			namespace ConsumerApp
			{
			    public sealed class PlaceOrder : IDispatchAction;

			    public sealed class PlaceOrderHandler : IActionHandler<PlaceOrder>
			    {
			        public string? Tenant { get; set; }

			        public ValueTask HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken) =>
			            ValueTask.CompletedTask;
			    }
			}
			""";

		var report = StateDiagnostics(source).ShouldHaveSingleItem();

		report.GetMessage().ShouldContain("Tenant");
		report.GetMessage().ShouldNotContain("k__BackingField");
	}

	[Fact]
	public void NameAHandlerWhoseMutableFieldIsInheritedFromItsBase()
	{
		// HasInstanceState walks the hierarchy, so this one must too: a base class is where shared
		// handler state most often hides, because the derived type reads clean.
		const string source = """
			using System.Threading;
			using System.Threading.Tasks;

			using Excalibur.Dispatch;

			namespace ConsumerApp
			{
			    public sealed class PlaceOrder : IDispatchAction;

			    public abstract class AuditingHandlerBase
			    {
			        protected int Handled;
			    }

			    public sealed class PlaceOrderHandler : AuditingHandlerBase, IActionHandler<PlaceOrder>
			    {
			        public ValueTask HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken)
			        {
			            Handled++;
			            return ValueTask.CompletedTask;
			        }
			    }
			}
			""";

		StateDiagnostics(source).ShouldHaveSingleItem().GetMessage().ShouldContain("Handled");
	}

	// --- Liveness. Each of these is a correct, supported handler shape that must NOT be named. ---

	[Fact]
	public void NotNameAStatelessHandler()
	{
		const string source = """
			using System.Threading;
			using System.Threading.Tasks;

			using Excalibur.Dispatch;

			namespace ConsumerApp
			{
			    public sealed class PlaceOrder : IDispatchAction;

			    public sealed class PlaceOrderHandler : IActionHandler<PlaceOrder>
			    {
			        public ValueTask HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken) =>
			            ValueTask.CompletedTask;
			    }
			}
			""";

		StateDiagnostics(source).ShouldBeEmpty(
			"a stateless handler is the shape the framework itself promotes to singleton");
	}

	[Fact]
	public void NotNameAHandlerWhoseOnlyFieldsAreInjectedAndReadonly()
	{
		// The commonest correct handler in any codebase: constructor-injected collaborators held in
		// readonly fields. Naming this would make the diagnostic fire on nearly every handler, which is
		// how a diagnostic earns a blanket suppression and then reports nothing.
		const string source = """
			using System.Threading;
			using System.Threading.Tasks;

			using Excalibur.Dispatch;

			namespace ConsumerApp
			{
			    public interface IOrderStore;

			    public sealed class PlaceOrder : IDispatchAction;

			    public sealed class PlaceOrderHandler : IActionHandler<PlaceOrder>
			    {
			        private readonly IOrderStore _store;
			        private readonly int _retries;

			        public PlaceOrderHandler(IOrderStore store)
			        {
			            _store = store;
			            _retries = 3;
			        }

			        public ValueTask HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken) =>
			            ValueTask.CompletedTask;
			    }
			}
			""";

		StateDiagnostics(source).ShouldBeEmpty(
			"readonly injected collaborators are not per-message state; whether a readonly field's TYPE "
			+ "can hold state depends on how the consumer registered it, which no compilation knows");
	}

	[Fact]
	public void NotNameTheSupportedPerDispatchContextProperty()
	{
		// The property convention is how a handler is GIVEN its context: the framework assigns it per
		// dispatch through a generated setter, and the runtime guard already refuses to share a handler
		// that has one. Naming it would report the supported pattern as a defect.
		const string source = """
			using System.Threading;
			using System.Threading.Tasks;

			using Excalibur.Dispatch;

			namespace ConsumerApp
			{
			    public sealed class PlaceOrder : IDispatchAction;

			    public sealed class PlaceOrderHandler : IActionHandler<PlaceOrder>
			    {
			        public IMessageContext? Context { get; set; }

			        public ValueTask HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken) =>
			            ValueTask.CompletedTask;
			    }
			}
			""";

		StateDiagnostics(source).ShouldBeEmpty(
			"the per-dispatch context property is the supported way to receive a context");
	}

	[Fact]
	public void NotNameAHandlerForItsStaticOrConstMembers()
	{
		// Neither is instance state, so neither leaks between dispatches.
		const string source = """
			using System.Threading;
			using System.Threading.Tasks;

			using Excalibur.Dispatch;

			namespace ConsumerApp
			{
			    public sealed class PlaceOrder : IDispatchAction;

			    public sealed class PlaceOrderHandler : IActionHandler<PlaceOrder>
			    {
			        private const int Limit = 5;
			        private static int _total;

			        public ValueTask HandleAsync(PlaceOrder action, IMessageContext context, CancellationToken cancellationToken) =>
			            ValueTask.CompletedTask;
			    }
			}
			""";

		StateDiagnostics(source).ShouldBeEmpty("a static field is not instance state");
	}

	private static IReadOnlyList<Diagnostic> StateDiagnostics(string sourceCode)
	{
		var compilation = CreateConsumerCompilation(sourceCode);
		GeneratorDriver driver = CSharpGeneratorDriver.Create(new HandlerRegistrySourceGenerator());
		driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);

		var result = driver.GetRunResult();

		// A control on the harness: the generator always reports its discovery count, so an empty
		// diagnostic list would otherwise mean "the generator never ran" just as readily as "no mutable
		// state found", and every liveness arm above would pass vacuously.
		result.Diagnostics.ShouldContain(
			static d => d.Id == "HND001",
			customMessage: "the generator must have run over this compilation");

		return [.. result.Diagnostics.Where(static d => d.Id == "HND004")];
	}

	private static CSharpCompilation CreateConsumerCompilation(string sourceCode)
	{
		var references = new List<MetadataReference>
		{
			MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
			MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
			MetadataReference.CreateFromFile(typeof(Excalibur.Dispatch.IDispatchMessage).Assembly.Location),
		};

		var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
		foreach (var asm in new[] { "System.Runtime.dll", "System.Collections.dll", "netstandard.dll" })
		{
			var path = Path.Combine(runtimeDir, asm);
			if (File.Exists(path))
			{
				references.Add(MetadataReference.CreateFromFile(path));
			}
		}

		return CSharpCompilation.Create(
			"ConsumerAssembly",
			[CSharpSyntaxTree.ParseText(sourceCode)],
			references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
	}
}
