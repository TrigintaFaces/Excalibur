// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Abstractions.Tests.ContextValues;

/// <summary>
/// A tenant identifier carrying leading or trailing whitespace is refused at construction.
/// </summary>
/// <remarks>
/// <para>
/// THE DEFECT THIS CLOSES IS A DISAGREEMENT BETWEEN TWO COMPARISON RULES, not a formatting preference.
/// <see cref="TenantId"/> compares with <see cref="StringComparison.Ordinal"/>, so in .NET
/// <c>"acme"</c> and <c>"acme "</c> are two different tenants. Every shipped relational provider stores
/// the value in an <c>NVARCHAR</c> column, and SQL comparison PADS the shorter operand with spaces under
/// every collation — binary collations included — so to the database those two values are ONE.
/// </para>
/// <para>
/// The framework therefore believed it had two tenants while the store enforced uniqueness over one. The
/// consequence is a cross-tenant identity collision that no error surfaces: the second tenant's row
/// violates a unique constraint the first tenant already satisfied, or worse, resolves to it.
/// </para>
/// <para>
/// WHY THE GUARD BELONGS HERE AND NOT IN THE SCHEMA. The alternative, and what the shipped DDL did, is a
/// PERSISTED <c>DATALENGTH</c> computed column added to every unique constraint so SQL agrees with .NET.
/// That makes the invariant hold at the cost of stored bytes per row and a wider key in every unique
/// index, on the hottest tables in the system, paid by every consumer on every append forever. Rejecting
/// the non-canonical value at construction makes the collision INEXPRESSIBLE instead, for no runtime
/// cost at all, and it is the altitude ASP.NET Core Identity chose for the same problem — a normalized
/// identity column plus a constrained character set, rather than a disambiguator in the index.
/// </para>
/// <para>
/// Trimming silently would be the wrong remedy: it would coerce a caller's identifier into a different
/// one with no diagnostic, which is the reasoning this type already records for refusing an empty value
/// rather than substituting one.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Abstractions")]
public sealed class ATenantIdRefusesANonCanonicalValueShould
{
	[Theory]
	[InlineData("acme ")]
	[InlineData(" acme")]
	[InlineData(" acme ")]
	[InlineData("acme\t")]
	public void RefuseAValueWhoseWhitespaceWouldCollideWithItsTrimmedForm(string value)
	{
		// SAFETY. Each of these compares UNEQUAL to "acme" in .NET and EQUAL to it in SQL Server, which is
		// the divergence. The refusal must name the problem well enough to act on.
		var failure = Should.Throw<ArgumentException>(() => new TenantId(value));

		failure.Message.ShouldNotBeNullOrWhiteSpace();
	}

	[Fact]
	public void AcceptACanonicalValue()
	{
		// LIVENESS, and it is the arm that matters: a guard that refused every identifier would satisfy the
		// safety arm above and ship a framework nobody can use.
		var tenant = new TenantId("acme");

		tenant.Value.ShouldBe("acme");
	}

	[Fact]
	public void AcceptAValueWithInteriorWhitespace()
	{
		// LIVENESS, the narrower half. Only LEADING and TRAILING whitespace drive the SQL padding collision.
		// An interior space is preserved byte-for-byte by both comparison rules, so refusing it would be
		// scope the defect does not justify.
		var tenant = new TenantId("acme corp");

		tenant.Value.ShouldBe("acme corp");
	}

	[Fact]
	public void StillRefuseAnEmptyOrWhitespaceOnlyValue()
	{
		// The pre-existing guard must survive the new one.
		_ = Should.Throw<ArgumentException>(() => new TenantId("   "));
		_ = Should.Throw<ArgumentException>(() => new TenantId(""));
	}
}
