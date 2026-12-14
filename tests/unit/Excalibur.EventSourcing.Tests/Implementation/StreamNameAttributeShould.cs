// An aggregate's stream name is the address of its stored history, so these arms bind the two properties
// that make it safe to be that: it is DECLARED rather than derived, and it is REFUSED rather than guessed
// when it cannot be declared unambiguously.
//
// The generic-aggregate refusal is the arm with no predecessor. Resolving a MESSAGE name composes the
// declared name with its type arguments, which is right for a message: the construction is a distinct
// message type. For an aggregate it would be wrong in a way nothing reports -- a composed name changes
// when an argument type is RENAMED, which is a refactor, and changing a stream name orphans every event
// already written under the old one. Sharing the open definition's single name across constructions is
// worse still: Order<Customer> and Order<Government> would address one category.

using Excalibur.Dispatch;
using Excalibur.Domain.Model;

namespace Excalibur.EventSourcing.Tests.Implementation;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class StreamNameAttributeShould
{
	[Fact]
	public void ResolveTheDeclaredNameOfAConcreteAggregate()
	{
		// LIVENESS. Every refusal arm below is satisfied by a resolver that refuses everything, so this is
		// the arm that makes them discriminating.
		StreamNameAttribute.GetDeclaredName(typeof(Declared)).ShouldBe("declared-stream");
	}

	[Fact]
	public void ReturnNullForAnAggregateThatDeclaresNothing()
	{
		// Null rather than a thrown error, and rather than a derived name. The caller decides what an
		// absent declaration means: registration refuses it, while a tool enumerating types may not care.
		StreamNameAttribute.GetDeclaredName(typeof(Undeclared)).ShouldBeNull();
	}

	[Fact]
	public void RefuseAConstructedGenericAggregate()
	{
		// SAFETY, and the property is specifically that it is REFUSED rather than COMPOSED or SHARED.
		var thrown = Should.Throw<InvalidOperationException>(
			() => StreamNameAttribute.GetDeclaredName(typeof(GenericDeclared<string>)));

		thrown.Message.ShouldContain("constructed generic");
		thrown.Message.ShouldContain(
			"Declare a concrete aggregate per category",
			Case.Sensitive,
			"the refusal must say what to do instead, or a caller reaches for the override to defeat it");
	}

	[Fact]
	public void ResolveTheOpenGenericDefinitionWithoutRefusing()
	{
		// The open definition is not a thing anything addresses a stream with, so asking about it is not an
		// error -- only CONSTRUCTING one is. This arm exists so the refusal cannot be implemented as
		// "anything generic", which would break a reflection pass that walks open definitions.
		StreamNameAttribute.GetDeclaredName(typeof(GenericDeclared<>)).ShouldBe("generic-declared");
	}

	[Theory]
	// A separator at either boundary reads as an empty segment to a provider composing a document id.
	[InlineData("-leading")]
	[InlineData("trailing-")]
	[InlineData(".leading")]
	[InlineData("trailing:")]
	// Whitespace and path-ish characters reach storage verbatim.
	[InlineData("two words")]
	[InlineData("slash/name")]
	[InlineData("back\\slash")]
	[InlineData("brace{name}")]
	public void RefuseANameThatCannotAddressAStream(string name)
	{
		_ = Should.Throw<ArgumentException>(() => new StreamNameAttribute(name));
	}

	[Theory]
	[InlineData("")]
	[InlineData("   ")]
	public void RefuseAnEmptyName(string name) =>
		Should.Throw<ArgumentException>(() => new StreamNameAttribute(name));

	[Fact]
	public void RefuseANameLongerThanTheMaximum()
	{
		var thrown = Should.Throw<ArgumentException>(
			() => new StreamNameAttribute(new string('a', StreamNameAttribute.MaxLength + 1)));

		thrown.Message.ShouldContain("without being shortened");
	}

	[Theory]
	// LIVENESS for the character rule. A validator that refused these would be "safe" and useless: every
	// one is a shape a real consumer names a stream with.
	[InlineData("order")]
	[InlineData("Order")]
	[InlineData("customer-order")]
	[InlineData("customer_order")]
	[InlineData("acme.orders.v2")]
	[InlineData("acme:orders")]
	[InlineData("order2")]
	[InlineData("a")]
	public void AcceptANameThatCanAddressAStream(string name) =>
		new StreamNameAttribute(name).Name.ShouldBe(name);

	[Fact]
	public void AcceptANameOfExactlyTheMaximumLength()
	{
		// The boundary itself, because an off-by-one here rejects a name a consumer may already have
		// stored history under.
		var name = new string('a', StreamNameAttribute.MaxLength);

		new StreamNameAttribute(name).Name.ShouldBe(name);
	}

	[StreamName("declared-stream")]
	private sealed class Declared(string id) : AggregateRoot<string>(id)
	{
		protected override bool ApplyEventInternal(IDomainEvent @event) => false;
	}

	private sealed class Undeclared(string id) : AggregateRoot<string>(id)
	{
		protected override bool ApplyEventInternal(IDomainEvent @event) => false;
	}

	[StreamName("generic-declared")]
	private sealed class GenericDeclared<T>(string id) : AggregateRoot<string>(id)
	{
		protected override bool ApplyEventInternal(IDomainEvent @event) => false;
	}
}
