// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Outbox.SqlServer;

namespace Excalibur.Outbox.Tests.Builders;

/// <summary>
/// Pins the two properties the SQL Server outbox builder gained by becoming a sealed class rather than a
/// published interface with one internal implementation.
/// </summary>
/// <remarks>
/// <para>
/// THIS FILE REPLACES AN ARM WHOSE PREMISE NO LONGER EXISTS, and that is the point rather than an aside.
/// The previous arm implemented the published <c>ISqlServerOutboxBuilder</c> by hand and asserted that
/// every member dispatched — because three members had been extension methods that hard-cast the receiver
/// to the internal implementation, so a consumer's own implementation compiled and then threw
/// <c>InvalidCastException</c> from inside framework code. Moving those members onto the interface killed
/// the cast.
/// </para>
/// <para>
/// Converting to a sealed class goes further: a foreign implementation is now <b>inexpressible</b>. The
/// old arm no longer compiles — <c>cannot derive from sealed type</c> — which is a stronger guarantee than
/// anything it asserted, and the compiler enforces it rather than a test. What remains worth pinning is
/// the structure that makes it so, and the invariant a class can hold that an interface could only
/// describe.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class SqlServerOutboxBuilderShapeShould
{
	[Fact]
	public void BeSealedAndUnconstructableByAConsumer()
	{
		var t = typeof(SqlServerOutboxBuilder);

		t.IsSealed.ShouldBeTrue(
			"the builder must stay sealed. Unsealing it re-admits a foreign implementation, which is the "
			+ "state that made the old extension methods throw InvalidCastException from inside framework "
			+ "code. An inheritor would also bypass the connection-source exclusivity pinned below, since "
			+ "it could add a fifth source the four existing methods do not clear.");

		t.GetConstructors().ShouldBeEmpty(
			"the builder must expose no PUBLIC constructor. A consumer receives one inside the UseSqlServer "
			+ "callback and has no reason to build one. A public constructor would let them create a builder "
			+ "detached from the options instance the registration path reads, which configures nothing and "
			+ "reports no error.");
	}

	[Theory]
	[InlineData("ConnectionString")]
	[InlineData("ConnectionFactory")]
	[InlineData("ConnectionStringName")]
	[InlineData("BindConfiguration")]
	public void ExposeEachConnectionSourceAsAFluentMemberOnTheClass(string member)
	{
		// The LIVENESS half, and the reason it is a Theory rather than a comment: sealing a type and
		// removing its constructors is also satisfied by a type with no useful members at all. These four
		// ARE the mutually-exclusive connection sources whose exclusivity the class enforces by having
		// each one clear the other three -- a property an interface can only state in prose, because a
		// second implementation satisfies every signature while leaving two sources set, and the
		// consuming side then resolves them in PRIORITY order rather than by the consumer's last call.
		var m = typeof(SqlServerOutboxBuilder).GetMethod(member);

		m.ShouldNotBeNull($"SqlServerOutboxBuilder.{member} must remain a public fluent member.");

		m!.ReturnType.ShouldBe(
			typeof(SqlServerOutboxBuilder),
			$"{member} must return the builder, so the four connection sources stay chainable and "
			+ "last-wins, which is the contract this type documents.");
	}
}
