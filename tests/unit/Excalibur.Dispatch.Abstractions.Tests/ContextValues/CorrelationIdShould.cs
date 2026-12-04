// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Tests.ContextValues;

/// <summary>
/// Unit tests for <see cref="CorrelationId"/>.
/// </summary>
/// <remarks>
/// The single specification for this type. Two near-identical files used to assert it — one here and one
/// in the core Dispatch test project — testing a type neither project owns, under two naming conventions,
/// with two different subsets of the contract. Both were replaced by this file, which lives beside the
/// package that declares the type.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "ContextValues")]
[Trait("Priority", "0")]
public sealed class CorrelationIdShould
{
	#region Construction

	[Fact]
	public void Constructor_PreserveTheValueItWasGiven()
	{
		// Arrange
		const string Supplied = "order-abc-123";

		// Act
		var correlationId = new CorrelationId(Supplied);

		// Assert
		correlationId.Value.ShouldBe(Supplied);
	}

	/// <summary>
	/// An identifier of any printable shape is accepted, not only a GUID.
	/// </summary>
	/// <remarks>
	/// This is the contract that changed, and the reason the type carries a <see cref="string"/>. It was a
	/// <see cref="Guid"/>, so a consumer's own identifier — an order number, a W3C <c>traceparent</c>, a
	/// gateway request id — could not be represented at all. Every tier that stores or forwards a
	/// correlation identifier is a string, so there was nothing a GUID bought and a whole class of
	/// identifiers it excluded.
	/// </remarks>
	[Theory]
	[InlineData("order-abc-123")]
	[InlineData("trace/segment:7")]
	[InlineData("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01")]
	[InlineData("7")]
	[InlineData("a")]
	public void Constructor_AcceptAnyPrintableIdentifier(string supplied)
	{
		// Act
		var correlationId = new CorrelationId(supplied);

		// Assert
		correlationId.Value.ShouldBe(supplied);
	}

	[Fact]
	public void Constructor_GenerateAValue_WhenCalledWithNoArguments()
	{
		// Act
		var correlationId = new CorrelationId();

		// Assert
		correlationId.Value.ShouldNotBeNullOrWhiteSpace();
		CorrelationId.IsWellFormed(correlationId.Value).ShouldBeTrue();
	}

	// A caller naming an identifier in code has made a mistake it can fix, so this throws. The inbound
	// path deliberately does not -- see FromInboundHeader below.
	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("\t")]
	public void Constructor_ThrowOnAValueThatNamesNothing(string? supplied)
	{
		// Act & Assert
		_ = Should.Throw<ArgumentException>(() => new CorrelationId(supplied!));
	}

	[Fact]
	public void Constructor_ThrowOnAValueLongerThanTheMaximum()
	{
		// Arrange
		var supplied = new string('a', CorrelationId.MaxLength + 1);

		// Act & Assert
		_ = Should.Throw<ArgumentException>(() => new CorrelationId(supplied));
	}

	// LIVENESS for the bound above: the cap is inclusive. Without this, an implementation that rejects
	// everything satisfies the two throwing arms.
	[Fact]
	public void Constructor_AcceptAValueOfExactlyTheMaximumLength()
	{
		// Arrange
		var supplied = new string('a', CorrelationId.MaxLength);

		// Act
		var correlationId = new CorrelationId(supplied);

		// Assert
		correlationId.Value.ShouldBe(supplied);
	}

	[Theory]
	[InlineData("order\u0000abc")]
	[InlineData("order\nabc")]
	[InlineData("order\u007fabc")]
	[InlineData("ordér-abc")]
	public void Constructor_ThrowOnACharacterOutsidePrintableAscii(string supplied)
	{
		// Act & Assert
		_ = Should.Throw<ArgumentException>(() => new CorrelationId(supplied));
	}

	#endregion

	#region IsWellFormed

	[Theory]
	[InlineData("order-abc-123")]
	[InlineData("a")]
	public void IsWellFormed_AdmitAUsableIdentifier(string candidate) =>
		CorrelationId.IsWellFormed(candidate).ShouldBeTrue();

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("order\u0000abc")]
	public void IsWellFormed_RefuseAnUnusableIdentifier(string? candidate) =>
		CorrelationId.IsWellFormed(candidate).ShouldBeFalse();

	[Fact]
	public void IsWellFormed_RefuseAValueOverTheMaximum() =>
		CorrelationId.IsWellFormed(new string('a', CorrelationId.MaxLength + 1)).ShouldBeFalse();

	[Fact]
	public void IsWellFormed_AdmitAValueAtExactlyTheMaximum() =>
		CorrelationId.IsWellFormed(new string('a', CorrelationId.MaxLength)).ShouldBeTrue();

	#endregion

	#region FromInboundHeader — the trust boundary

	/// <summary>
	/// The caller's identifier survives the trust boundary intact.
	/// </summary>
	/// <remarks>
	/// The defect this type was changed to fix: the inbound path parsed the header as a
	/// <see cref="Guid"/> and, when it did not parse, returned a freshly generated identifier. A consumer
	/// who sent <c>order-abc-123</c> and searched their logs for it found nothing, with no error and no
	/// log line to explain why. Every inbound producer now routes through this one method, so no entry
	/// point can reintroduce the behaviour on its own.
	/// </remarks>
	[Theory]
	[InlineData("order-abc-123")]
	[InlineData("trace/segment:7")]
	[InlineData("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01")]
	public void FromInboundHeader_PreserveANonGuidValueVerbatim(string supplied) =>
		CorrelationId.FromInboundHeader(supplied).Value.ShouldBe(supplied);

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	public void FromInboundHeader_GenerateOne_WhenNothingWasSupplied(string? supplied)
	{
		// Act
		var correlationId = CorrelationId.FromInboundHeader(supplied);

		// Assert — nothing was supplied, so there is nothing to preserve and generating is correct.
		CorrelationId.IsWellFormed(correlationId.Value).ShouldBeTrue();
	}

	/// <summary>
	/// An unusable inbound value is ignored, and the request is not failed.
	/// </summary>
	/// <remarks>
	/// Correlation is not a security decision, so throwing here would let any caller break an endpoint
	/// with a header. The value is not truncated either: a truncated identifier reads downstream as though
	/// it were whole, and nothing there can tell that it is not.
	/// </remarks>
	[Theory]
	[InlineData(65)]
	[InlineData(5000)]
	public void FromInboundHeader_IgnoreAnOverLongValueRatherThanTruncateIt(int length)
	{
		// Arrange
		var supplied = new string('a', length);

		// Act
		var correlationId = CorrelationId.FromInboundHeader(supplied);

		// Assert
		correlationId.Value.ShouldNotBe(supplied);
		correlationId.Value.ShouldNotStartWith(supplied[..10]);
		correlationId.Value.Length.ShouldBeLessThanOrEqualTo(CorrelationId.MaxLength);
	}

	[Fact]
	public void FromInboundHeader_IgnoreAValueCarryingControlCharacters()
	{
		// Act
		var correlationId = CorrelationId.FromInboundHeader("order\u0000abc");

		// Assert
		correlationId.Value.ShouldNotBe("order\u0000abc");
		CorrelationId.IsWellFormed(correlationId.Value).ShouldBeTrue();
	}

	[Fact]
	public void FromInboundHeader_NotThrow_OnAnyInput() =>
		Should.NotThrow(() =>
		{
			_ = CorrelationId.FromInboundHeader(null);
			_ = CorrelationId.FromInboundHeader("");
			_ = CorrelationId.FromInboundHeader(new string('a', 100_000));
			_ = CorrelationId.FromInboundHeader("\u0000\u0001\u0002");
		});

	#endregion

	#region NewValue

	[Fact]
	public void NewValue_ProduceAUsableIdentifier() =>
		CorrelationId.IsWellFormed(CorrelationId.NewValue()).ShouldBeTrue();

	[Fact]
	public void NewValue_ProduceADistinctValueEachTime()
	{
		// Act
		var values = Enumerable.Range(0, 100).Select(_ => CorrelationId.NewValue()).ToList();

		// Assert
		values.Distinct(StringComparer.Ordinal).Count().ShouldBe(values.Count);
	}

	// Time-ordered rather than random, so identifiers generated in sequence land near each other in an
	// index instead of scattering across it. Sorting them lexically must reproduce generation order.
	[Fact]
	public void NewValue_ProduceValuesThatSortInGenerationOrder()
	{
		// Act
		var generated = new List<string>();
		for (var i = 0; i < 25; i++)
		{
			generated.Add(CorrelationId.NewValue());
		}

		// Assert
		generated.ShouldBe([.. generated.OrderBy(static v => v, StringComparer.Ordinal)]);
	}

	#endregion

	#region Value, equality and formatting

	[Fact]
	public void Value_BeAssignable()
	{
		// Arrange
		var correlationId = new CorrelationId("first-value");

		// Act
		correlationId.Value = "second-value";

		// Assert
		correlationId.Value.ShouldBe("second-value");
	}

	[Fact]
	public void Equals_BeTrue_ForTheSameValue() =>
		new CorrelationId("order-abc").Equals(new CorrelationId("order-abc")).ShouldBeTrue();

	[Fact]
	public void Equals_BeFalse_ForADifferentValue() =>
		new CorrelationId("order-abc").Equals(new CorrelationId("order-xyz")).ShouldBeFalse();

	// Ordinal, not culture-aware: an identifier differing only in case is a different identifier.
	[Fact]
	public void Equals_BeFalse_ForAValueDifferingOnlyInCase() =>
		new CorrelationId("Order-ABC").Equals(new CorrelationId("order-abc")).ShouldBeFalse();

	[Fact]
	public void Equals_BeTrue_ForTheSameReference()
	{
		// Arrange
		var correlationId = new CorrelationId("order-abc");

		// Act & Assert
		correlationId.Equals(correlationId).ShouldBeTrue();
	}

	[Fact]
	public void Equals_BeFalse_ForNull() =>
		new CorrelationId("order-abc").Equals(null).ShouldBeFalse();

	[Fact]
	public void Equals_BeFalse_ForAnotherType() =>
		new CorrelationId("order-abc").Equals((object)"order-abc").ShouldBeFalse();

	[Fact]
	public void Equals_BeTrue_ForAnEqualBoxedIdentifier() =>
		new CorrelationId("order-abc").Equals((object)new CorrelationId("order-abc")).ShouldBeTrue();

	[Fact]
	public void GetHashCode_MatchForEqualIdentifiers() =>
		new CorrelationId("order-abc").GetHashCode()
			.ShouldBe(new CorrelationId("order-abc").GetHashCode());

	[Fact]
	public void ToString_ReturnTheValue() =>
		new CorrelationId("order-abc").ToString().ShouldBe("order-abc");

	[Fact]
	public void ImplementItsInterfaces()
	{
		// Act
		var correlationId = new CorrelationId("order-abc");

		// Assert
		_ = correlationId.ShouldBeAssignableTo<ICorrelationId>();
		_ = correlationId.ShouldBeAssignableTo<IEquatable<CorrelationId>>();
	}

	#endregion
}
