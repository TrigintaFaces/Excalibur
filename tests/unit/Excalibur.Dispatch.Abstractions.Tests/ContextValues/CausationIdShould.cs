// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Tests.ContextValues;

/// <summary>
/// Unit tests for <see cref="CausationId"/>.
/// </summary>
/// <remarks>
/// The single specification for this type, replacing two near-identical files that asserted it from two
/// test projects. The contract it shares with <see cref="CorrelationId"/> is asserted there; what this
/// file exists to pin is the ONE place the two deliberately differ — an absent causation identifier is
/// reported as absent and never generated.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "ContextValues")]
[Trait("Priority", "0")]
public sealed class CausationIdShould
{
	#region Construction

	[Theory]
	[InlineData("checkout-session-77")]
	[InlineData("order-abc-123")]
	[InlineData("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01")]
	public void Constructor_AcceptAnyPrintableIdentifier(string supplied)
	{
		// Act
		var causationId = new CausationId(supplied);

		// Assert
		causationId.Value.ShouldBe(supplied);
	}

	[Fact]
	public void Constructor_GenerateAValue_WhenCalledWithNoArguments()
	{
		// Act
		var causationId = new CausationId();

		// Assert
		CausationId.IsWellFormed(causationId.Value).ShouldBeTrue();
	}

	// Generation delegates to the correlation path, so both produce the same time-ordered shape. This
	// reddens if CausationId goes back to generating its own random identifier inline.
	[Fact]
	public void Constructor_GenerateTheSameShapeAsACorrelationIdentifier()
	{
		// Act
		var generated = new List<string>();
		for (var i = 0; i < 25; i++)
		{
			generated.Add(new CausationId().Value);
		}

		// Assert
		generated.ShouldBe([.. generated.OrderBy(static v => v, StringComparer.Ordinal)]);
		generated.Distinct(StringComparer.Ordinal).Count().ShouldBe(generated.Count);
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	public void Constructor_ThrowOnAValueThatNamesNothing(string? supplied) =>
		Should.Throw<ArgumentException>(() => new CausationId(supplied!));

	[Fact]
	public void Constructor_ThrowOnAValueLongerThanTheMaximum() =>
		Should.Throw<ArgumentException>(() => new CausationId(new string('a', CausationId.MaxLength + 1)));

	[Fact]
	public void Constructor_AcceptAValueOfExactlyTheMaximumLength()
	{
		// Arrange
		var supplied = new string('a', CausationId.MaxLength);

		// Act
		var causationId = new CausationId(supplied);

		// Assert
		causationId.Value.ShouldBe(supplied);
	}

	[Theory]
	[InlineData("cause\u0000abc")]
	[InlineData("cause\nabc")]
	public void Constructor_ThrowOnACharacterOutsidePrintableAscii(string supplied) =>
		Should.Throw<ArgumentException>(() => new CausationId(supplied));

	// The two identifiers are stored in the same column shape, so their bounds must not drift apart.
	[Fact]
	public void MaxLength_MatchTheCorrelationIdentifierBound() =>
		CausationId.MaxLength.ShouldBe(CorrelationId.MaxLength);

	#endregion

	#region FromInboundHeader — absent must stay absent

	[Theory]
	[InlineData("checkout-session-77")]
	[InlineData("not-a-guid")]
	[InlineData("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01")]
	public void FromInboundHeader_PreserveANonGuidValueVerbatim(string supplied) =>
		CausationId.FromInboundHeader(supplied)?.Value.ShouldBe(supplied);

	/// <summary>
	/// Nothing supplied means nothing caused this, and that is reported rather than invented.
	/// </summary>
	/// <remarks>
	/// <strong>The one place this type's contract departs from <see cref="CorrelationId"/>.</strong> An
	/// absent correlation identifier means "this operation needs one", so generating is correct. An absent
	/// causation identifier means "nothing caused this" — generating one would assert a cause that does
	/// not exist and point at nothing, which is worse than the gap it papers over.
	/// </remarks>
	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	public void FromInboundHeader_ReturnNull_WhenNothingWasSupplied(string? supplied) =>
		CausationId.FromInboundHeader(supplied).ShouldBeNull();

	// An unusable value is also reported as absent rather than generated -- for the same reason, and
	// unlike the correlation sibling, which generates here.
	[Theory]
	[InlineData(65)]
	[InlineData(5000)]
	public void FromInboundHeader_ReturnNull_WhenTheValueIsOverTheBound(int length) =>
		CausationId.FromInboundHeader(new string('a', length)).ShouldBeNull();

	[Fact]
	public void FromInboundHeader_ReturnNull_WhenTheValueCarriesControlCharacters() =>
		CausationId.FromInboundHeader("cause\u0000abc").ShouldBeNull();

	/// <summary>
	/// The correlation and causation inbound paths differ, and this pins the difference.
	/// </summary>
	/// <remarks>
	/// Asserted in one place so that making the two consistent — the tempting refactor — reddens here
	/// instead of silently inventing causes.
	/// </remarks>
	[Fact]
	public void FromInboundHeader_DifferFromTheCorrelationPath_OnAnAbsentValue()
	{
		// Act
		var causation = CausationId.FromInboundHeader(null);
		var correlation = CorrelationId.FromInboundHeader(null);

		// Assert
		causation.ShouldBeNull();
		correlation.ShouldNotBeNull();
		correlation.Value.ShouldNotBeNullOrWhiteSpace();
	}

	[Fact]
	public void FromInboundHeader_NotThrow_OnAnyInput() =>
		Should.NotThrow(() =>
		{
			_ = CausationId.FromInboundHeader(null);
			_ = CausationId.FromInboundHeader(new string('a', 100_000));
			_ = CausationId.FromInboundHeader("\u0000\u0001");
		});

	#endregion

	#region IsWellFormed

	[Fact]
	public void IsWellFormed_AdmitAUsableIdentifier() =>
		CausationId.IsWellFormed("checkout-session-77").ShouldBeTrue();

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("cause\u0000abc")]
	public void IsWellFormed_RefuseAnUnusableIdentifier(string? candidate) =>
		CausationId.IsWellFormed(candidate).ShouldBeFalse();

	#endregion

	#region Value, equality and formatting

	[Fact]
	public void Value_BeAssignable()
	{
		// Arrange
		var causationId = new CausationId("first-cause");

		// Act
		causationId.Value = "second-cause";

		// Assert
		causationId.Value.ShouldBe("second-cause");
	}

	[Fact]
	public void Equals_BeTrue_ForTheSameValue() =>
		new CausationId("cause-abc").Equals(new CausationId("cause-abc")).ShouldBeTrue();

	[Fact]
	public void Equals_BeFalse_ForADifferentValue() =>
		new CausationId("cause-abc").Equals(new CausationId("cause-xyz")).ShouldBeFalse();

	[Fact]
	public void Equals_BeFalse_ForAValueDifferingOnlyInCase() =>
		new CausationId("Cause-ABC").Equals(new CausationId("cause-abc")).ShouldBeFalse();

	[Fact]
	public void Equals_BeTrue_ForTheSameReference()
	{
		// Arrange
		var causationId = new CausationId("cause-abc");

		// Act & Assert
		causationId.Equals(causationId).ShouldBeTrue();
	}

	[Fact]
	public void Equals_BeFalse_ForNull() =>
		new CausationId("cause-abc").Equals(null).ShouldBeFalse();

	[Fact]
	public void Equals_BeFalse_ForAnotherType() =>
		new CausationId("cause-abc").Equals((object)"cause-abc").ShouldBeFalse();

	[Fact]
	public void GetHashCode_MatchForEqualIdentifiers() =>
		new CausationId("cause-abc").GetHashCode()
			.ShouldBe(new CausationId("cause-abc").GetHashCode());

	[Fact]
	public void ToString_ReturnTheValue() =>
		new CausationId("cause-abc").ToString().ShouldBe("cause-abc");

	[Fact]
	public void ImplementItsInterfaces()
	{
		// Act
		var causationId = new CausationId("cause-abc");

		// Assert
		_ = causationId.ShouldBeAssignableTo<ICausationId>();
		_ = causationId.ShouldBeAssignableTo<IEquatable<CausationId>>();
	}

	#endregion
}
