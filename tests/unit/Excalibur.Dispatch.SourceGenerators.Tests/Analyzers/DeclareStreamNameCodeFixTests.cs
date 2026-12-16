// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.SourceGenerators.CodeFixes;

using Xunit;

namespace Excalibur.Dispatch.SourceGenerators.Tests.Analyzers;

/// <summary>
/// The DISP010 fix suggests a stream name derived from the aggregate's class name, and declines to suggest
/// one it cannot derive validly.
/// </summary>
/// <remarks>
/// <para>
/// These arms bind the derivation, which is where the risk is. A suggestion the attribute's constructor
/// would REJECT turns one warning into a build error, so the arms that assert a null result matter more
/// than the ordinary case: a C# identifier may be entirely non-ASCII while the attribute admits ASCII
/// letters and digits only.
/// </para>
/// <para>
/// The arms assert the PROPERTIES the attribute enforces -- non-empty, within the length bound, letters
/// and digits at both boundaries -- rather than importing <c>StreamNameAttribute</c> to call its
/// validation. A code fix in a messaging package does not reference the domain package; an analyzer names
/// consumer types by metadata string. Restating the property here is the cost of that separation, and it
/// is cheaper than a cross-package reference in a test.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class DeclareStreamNameCodeFixTests
{
	[Theory]
	[InlineData("OrderAggregate", "order")]
	[InlineData("Order", "order")]
	[InlineData("CustomerOrder", "customerOrder")]
	[InlineData("Order2", "order2")]
	[InlineData("order", "order")]
	public void DeriveTheSuggestedNameFromTheClass(string className, string expected) =>
		DeclareStreamNameCodeFixProvider.DeriveName(className).ShouldBe(expected);

	[Fact]
	public void KeepTheNameOfAClassCalledExactlyAggregate() =>
		// Stripping the suffix would leave nothing, and an empty value is refused. The class keeps its
		// own name instead, lower-cased.
		DeclareStreamNameCodeFixProvider.DeriveName("Aggregate").ShouldBe("aggregate");

	[Fact]
	public void KeepASuffixThatOnlyCONTAINSAggregate() =>
		// Only a TRAILING "Aggregate" is a suffix. OrderAggregateRoot ends in Root, so nothing is
		// stripped -- a contains-check here would silently produce "orderRoot".
		DeclareStreamNameCodeFixProvider.DeriveName("OrderAggregateRoot").ShouldBe("orderAggregateRoot");

	[Fact]
	public void SuggestNothingForAnIdentifierWithNoAsciiLettersOrDigits() =>
		// A C# identifier may be entirely non-ASCII. The attribute would reject it, so no fix is offered
		// and the diagnostic stands: the author names the stream themselves.
		DeclareStreamNameCodeFixProvider.DeriveName("Заказ").ShouldBeNull();

	[Fact]
	public void SuggestNothingForAMixedScriptIdentifierRatherThanAMangledName() =>
		// The case that is valid and useless. Dropping the accented letters would derive "ncd" -- which
		// passes every rule the attribute has, means nothing, and looks plausible enough in a list of
		// fixes to be accepted without being read. The name is permanent, so none is offered.
		DeclareStreamNameCodeFixProvider.DeriveName("Ünïcödé").ShouldBeNull();

	[Fact]
	public void StillSuggestWhenONLYPunctuationIsDropped() =>
		// The liveness pair for the arm above: dropping an underscore is harmless, and refusing here
		// would withhold the name the author would have written anyway.
		DeclareStreamNameCodeFixProvider.DeriveName("Order_Line").ShouldBe("orderLine");

	[Fact]
	public void SuggestNothingForAnIdentifierLongerThanTheAttributeAdmits() =>
		// Truncating would satisfy the length rule and hand back a name cut off mid-word.
		DeclareStreamNameCodeFixProvider.DeriveName(new string('a', 257)).ShouldBeNull();

	[Fact]
	public void SuggestANameAtTheExactLengthBound() =>
		// The boundary itself, on the admitted side: an off-by-one here withholds a fix that is valid.
		DeclareStreamNameCodeFixProvider.DeriveName(new string('a', 256))!.Length.ShouldBe(256);

	[Theory]
	// LIVENESS for the whole derivation. Every arm above asserts one value; this asserts the invariant
	// that makes a suggestion SAFE to insert -- it is what the attribute's own validation requires. A
	// derivation that returned null for everything would satisfy the null arms and fail these.
	[InlineData("OrderAggregate")]
	[InlineData("Order")]
	[InlineData("Aggregate")]
	[InlineData("Order2")]
	[InlineData("Ünïcödé")]
	[InlineData("Order_Line")]
	[InlineData("Заказ")]
	public void SuggestOnlyNamesTheAttributeWouldAccept(string className)
	{
		var suggested = DeclareStreamNameCodeFixProvider.DeriveName(className);
		if (suggested is null)
		{
			return;
		}

		suggested.ShouldNotBeNullOrWhiteSpace();
		suggested.Length.ShouldBeLessThanOrEqualTo(256);
		IsAsciiLetterOrDigit(suggested[0]).ShouldBeTrue($"'{suggested}' must start with a letter or digit");
		IsAsciiLetterOrDigit(suggested[^1]).ShouldBeTrue($"'{suggested}' must end with a letter or digit");

		foreach (var character in suggested)
		{
			IsAsciiLetterOrDigit(character).ShouldBeTrue($"'{suggested}' may hold only letters and digits");
		}
	}

	private static bool IsAsciiLetterOrDigit(char value) =>
		value is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9');
}
