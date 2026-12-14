// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.SourceGenerators.Analyzers;

using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

using Xunit;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Analyzers;

/// <summary>
/// DISP010 reports a concrete aggregate with no declared stream name in a project that can store events,
/// and stays silent everywhere a name is not required.
/// </summary>
/// <remarks>
/// <para>
/// The four reporting arms cover the four bases a consumer can derive from, because the analyzer performs
/// ONE metadata lookup -- AggregateRoot`1 -- and relies on a base-type walk to reach it from the other
/// three. An arm for only the generic base would be green against a walk that stopped at the first level.
/// The silence arms are what make the reporting arms discriminating: an analyzer that reported every type
/// would satisfy all four of those and none of these.
/// </para>
/// <para>
/// There is deliberately no arm asserting that the framework's own four abstract bases are not reported.
/// They are declared in the stubs every arm compiles, and a silence arm expects NO diagnostic anywhere in
/// the compilation, so an analyzer that reported them fails each silence arm already. A separate arm would
/// have the same body as the one above it and assert nothing further.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class AggregateStreamNameAnalyzerTests
{
	private const string DomainStubs = """
		namespace Excalibur.Domain.Model
		{
		    public abstract class AggregateRoot<TKey> { }

		    public abstract class AggregateRoot : AggregateRoot<string> { }

		    public abstract class AggregateRoot<TAggregate, TKey> : AggregateRoot<TKey> { }

		    public abstract class KeyedAggregateRoot<TKey, TBusinessKey> : AggregateRoot<TKey> { }

		    [System.AttributeUsage(System.AttributeTargets.Class, Inherited = false)]
		    public sealed class StreamNameAttribute : System.Attribute
		    {
		        public StreamNameAttribute(string name) { }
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
	public async Task ReportAnAggregateOnTheGenericBase() =>
		await Run(
			"public sealed class {|#0:Order|} : Excalibur.Domain.Model.AggregateRoot<System.Guid> { }",
			"Order");

	[Fact]
	public async Task ReportAnAggregateOnTheNonGenericBase() =>
		// Reaches AggregateRoot`1 only through AggregateRoot : AggregateRoot<string>, so this arm fails if
		// the walk inspects just the immediate base type.
		await Run(
			"public sealed class {|#0:Order|} : Excalibur.Domain.Model.AggregateRoot { }",
			"Order");

	[Fact]
	public async Task ReportAnAggregateOnTheSelfTypedBase() =>
		await Run(
			"public sealed class {|#0:Order|} : Excalibur.Domain.Model.AggregateRoot<Order, System.Guid> { }",
			"Order");

	[Fact]
	public async Task ReportAnAggregateOnTheKeyedBase() =>
		await Run(
			"public sealed class {|#0:Order|} : Excalibur.Domain.Model.KeyedAggregateRoot<System.Guid, string> { }",
			"Order");

	[Fact]
	public async Task ReportADerivedAggregateWhoseOnlyNameIsOnItsBase() =>
		// The attribute is not inherited: two aggregates sharing a base would otherwise address one stream
		// category, and the second would silently read the first's events.
		await Run(
			"""
			[Excalibur.Domain.Model.StreamName("base")] public class Base : Excalibur.Domain.Model.AggregateRoot<System.Guid> { }
			public sealed class {|#0:Derived|} : Base { }
			""",
			"Derived");

	[Fact]
	public async Task StaySilentOnANamedAggregate() =>
		await Run(
			"""[Excalibur.Domain.Model.StreamName("order")] public sealed class Order : Excalibur.Domain.Model.AggregateRoot<System.Guid> { }""",
			expected: null);

	[Fact]
	public async Task StaySilentOnAnAbstractAggregate() =>
		// A base nobody stores is not asked for a category of its own.
		await Run(
			"public abstract class OrderBase : Excalibur.Domain.Model.AggregateRoot<System.Guid> { }",
			expected: null);

	[Fact]
	public async Task StaySilentOnATypeThatIsNotAnAggregate() =>
		await Run("public sealed class NotAnAggregate { }", expected: null);

	[Fact]
	public async Task StaySilentWhenTheProjectCannotStoreEvents() =>
		// The same unnamed aggregate reported above, in a compilation with no event store in sight: a
		// domain library whose aggregates are never event-sourced owes no stream name.
		await Run(
			"public sealed class Order : Excalibur.Domain.Model.AggregateRoot<System.Guid> { }",
			expected: null,
			referencesEventSourcing: false);

	private static async Task Run(string types, string? expected, bool referencesEventSourcing = true)
	{
		var test = new CSharpAnalyzerTest<AggregateStreamNameAnalyzer, DefaultVerifier>
		{
			ReferenceAssemblies = ReferenceAssemblies.Net.Net90,
		};
		test.TestState.Sources.Add(DomainStubs);
		if (referencesEventSourcing)
		{
			test.TestState.Sources.Add(EventSourcingStub);
		}

		test.TestState.Sources.Add("namespace TestNamespace { " + types + " }");
		if (expected is not null)
		{
			test.ExpectedDiagnostics.Add(
				new DiagnosticResult(DiagnosticDescriptors.AggregateMissingStreamName).WithLocation(0).WithArguments(expected));
		}

		await test.RunAsync();
	}
}
