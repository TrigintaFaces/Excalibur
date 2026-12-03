// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.SourceGenerators.Analyzers;

using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

using Xunit;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Analyzers;

/// <summary>
/// DISP008 reports a concrete domain event with no declared name in a project that can store events, and
/// stays silent everywhere a name is not required.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class DomainEventNameAnalyzerTests
{
	private const string DispatchStubs = """
		namespace Excalibur.Dispatch
		{
		    public interface IDomainEvent { }

		    [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct, Inherited = false)]
		    public sealed class MessageNameAttribute : System.Attribute
		    {
		        public MessageNameAttribute(string name) { }
		    }
		}
		""";

	private const string EventSourcingStub = """
		namespace Excalibur.EventSourcing
		{
		    public interface IEventStore { }
		}
		""";

	[Fact]
	public async Task ReportAConcreteEventWithNoName() =>
		await Run("public sealed class {|#0:OrderPlaced|} : Excalibur.Dispatch.IDomainEvent { }", "OrderPlaced");

	[Fact]
	public async Task ReportAStructEventWithNoName() =>
		await Run("public readonly record struct {|#0:Tick|} : Excalibur.Dispatch.IDomainEvent;", "Tick");

	[Fact]
	public async Task ReportAGenericEventDefinitionWithNoName() =>
		await Run("public sealed class {|#0:Changed|}<T> : Excalibur.Dispatch.IDomainEvent { }", "Changed<T>");

	[Fact]
	public async Task ReportADerivedEventWhoseOnlyNameIsOnItsBase() =>
		// The attribute is not inherited, so the base type's name does not name the derived event.
		await Run(
			"""
			[Excalibur.Dispatch.MessageName("base")] public class Base : Excalibur.Dispatch.IDomainEvent { }
			public sealed class {|#0:Derived|} : Base { }
			""",
			"Derived");

	[Fact]
	public async Task StaySilentOnANamedEvent() =>
		await Run(
			"""[Excalibur.Dispatch.MessageName("order-placed")] public sealed class OrderPlaced : Excalibur.Dispatch.IDomainEvent { }""",
			expected: null);

	[Fact]
	public async Task StaySilentOnAnAbstractEvent() =>
		await Run("public abstract class EventBase : Excalibur.Dispatch.IDomainEvent { }", expected: null);

	[Fact]
	public async Task StaySilentOnATypeThatIsNotAnEvent() =>
		await Run("public sealed class NotAnEvent { }", expected: null);

	[Fact]
	public async Task StaySilentWhenTheProjectCannotStoreEvents() =>
		// The same unnamed event that is reported above, in a compilation with no event store in sight.
		await Run(
			"public sealed class OrderPlaced : Excalibur.Dispatch.IDomainEvent { }",
			expected: null,
			referencesEventSourcing: false);

	private static async Task Run(string types, string? expected, bool referencesEventSourcing = true)
	{
		var test = new CSharpAnalyzerTest<DomainEventNameAnalyzer, DefaultVerifier>
		{
			ReferenceAssemblies = ReferenceAssemblies.Net.Net90,
		};
		test.TestState.Sources.Add(DispatchStubs);
		if (referencesEventSourcing)
		{
			test.TestState.Sources.Add(EventSourcingStub);
		}

		test.TestState.Sources.Add("namespace TestNamespace { " + types + " }");
		if (expected is not null)
		{
			test.ExpectedDiagnostics.Add(
				new DiagnosticResult(DiagnosticDescriptors.DomainEventMissingMessageName).WithLocation(0).WithArguments(expected));
		}

		await test.RunAsync();
	}
}
