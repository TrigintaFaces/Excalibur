// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Data.SqlClient;

namespace Excalibur.Dispatch.Integration.Tests.Authorization;

/// <summary>
/// Measures the PLATFORM fact that the tenant-identity guard's justification rests on, by asking a real
/// SQL Server instead of asserting it in prose.
/// </summary>
/// <remarks>
/// <para>
/// <c>TenantId.ThrowIfSurroundingWhitespace</c> refuses an identifier carrying surrounding whitespace, and
/// its stated reason is a claim about storage: that SQL comparison "pads the shorter operand with spaces
/// under every collation -- binary ones included -- so to the database they are ONE". That sentence is
/// load-bearing. It is the entire justification for a guard on shipped public API, and every reader
/// downstream inherits it without re-deriving it.
/// </para>
/// <para>
/// It is also checkable, and it had never been checked here. These arms exist so it cannot rot silently:
/// the database answers, and a failure names which half moved.
/// </para>
/// <para>
/// <b>What this does NOT establish.</b> Whether the guard should exist. Padding behaviour is one input to
/// that decision; the other is that establishing an ambient tenant from a padded identifier is almost
/// certainly a caller mistake, which holds however SQL compares. These arms settle the factual half only.
/// </para>
/// <para>
/// <b>SCOPE, and it is load-bearing: these arms compare LITERALS, not COLUMNS.</b> Measured 2026-12-02,
/// this suite reports that equality collapses a trailing space under <c>Latin1_General_BIN2</c> as well as
/// under the server default -- so the guard's justification is correct as stated. That sits in apparent
/// tension with the sibling arms in <c>SqlServerAuthorizationTenantIdentityShould</c>, which save a grant
/// under <c>"tenant "</c>, assert it is unreadable under <c>"tenant"</c>, and PASS against the same real
/// server. Both measurements stand; what is NOT established here is which of the two applies to a
/// <c>NVARCHAR … COLLATE Latin1_General_BIN2</c> <i>column</i> in a <c>WHERE</c> clause, because a literal
/// comparison with an explicit <c>COLLATE</c> is not the same operation. Do not cite this file as evidence
/// about column comparison, and do not "reconcile" the two by weakening either -- the disagreement is the
/// finding, and the next step is to probe a real column rather than a literal.
/// </para>
/// <para>
/// The query is a single compile-time constant with no interpolation and no parameters, so it carries no
/// injection surface -- which is also why CA2100 does not apply and no suppression is needed.
/// </para>
/// </remarks>
[Collection(ContainerCollections.SqlServer)]
[Trait("Database", "SqlServer")]
[Trait("Pattern", "STORE")]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Data)]
public sealed class SqlServerTenantPaddingSemanticsShould(SqlServerFixture fixture)
{
	/// <summary>
	/// Every comparison this file asserts, in one constant statement. The shipped DDL puts
	/// <c>Latin1_General_BIN2</c> on tenant identity columns, so that collation is the one that matters.
	/// </summary>
	private const string ProbeSql = """
		SELECT
		  CAST(CASE WHEN N'acme' = N'acme ' COLLATE Latin1_General_BIN2 THEN 1 ELSE 0 END AS int) AS EqBinary,
		  CAST(CASE WHEN N'acme' = N'acme '                            THEN 1 ELSE 0 END AS int) AS EqDefault,
		  CAST(CASE WHEN DATALENGTH(N'acme') = DATALENGTH(N'acme ')    THEN 1 ELSE 0 END AS int) AS SameLength,
		  CAST(CASE WHEN N'acme' LIKE N'acme '                         THEN 1 ELSE 0 END AS int) AS LikeMatches
		""";

	private static CancellationToken Ct => TestContext.Current.CancellationToken;

	private async Task<(bool EqBinary, bool EqDefault, bool SameLength, bool LikeMatches)> ProbeAsync()
	{
		await using var connection = new SqlConnection(fixture.ConnectionString);
		await connection.OpenAsync(Ct);
		await using var command = connection.CreateCommand();
		command.CommandText = ProbeSql;
		await using var reader = await command.ExecuteReaderAsync(Ct);
		Assert.True(await reader.ReadAsync(Ct), "The probe statement returned no row.");
		return (reader.GetInt32(0) == 1, reader.GetInt32(1) == 1, reader.GetInt32(2) == 1, reader.GetInt32(3) == 1);
	}

	/// <summary>
	/// The decisive arm: does a <c>WHERE TenantId = @tenant</c> against a real
	/// <c>NVARCHAR … COLLATE Latin1_General_BIN2</c> COLUMN treat a padded value as a match?
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the question the literal arm below cannot answer, and the one that matters: the shipped
	/// stores compare a COLUMN against a bound PARAMETER, not two literals.
	/// </para>
	/// <para>
	/// <b>Measured 2026-12-02, and the result is two-sided — which is the whole reason this arm exists.</b>
	/// A naive <c>TenantId = @tenant</c> DOES match a padded parameter against an unpadded row, even in a
	/// <c>Latin1_General_BIN2</c> column: trailing-blank padding in <c>=</c> is ANSI comparison semantics
	/// and a binary collation does not change it. The shipped stores therefore do NOT rely on <c>=</c>
	/// alone — they add <c>DATALENGTH</c> and <c>CONVERT(VARBINARY(…))</c> terms
	/// (<c>SqlServerGrantStore.cs:91</c>), and that conjunction isolates the two values. Both facts are
	/// asserted here: the hazard, so the extra terms are never mistaken for decoration, and the
	/// guarantee, so a store that drops them reddens.
	/// </para>
	/// <para>
	/// An earlier revision of this arm asserted that a padded match proved a cross-tenant read, and was
	/// RED. That was the wrong predicate, not a defect: it measured plain <c>=</c> while production uses
	/// the three-part form. Quoted so a reader who saw that failure recognises it.
	/// </para>
	/// <para>
	/// <b>The control arm is load-bearing and is checked first.</b> <c>#control</c> uses a
	/// case-insensitive, pad-sensitive collation where a padded match MUST occur. If the control reports
	/// no match, this probe cannot detect pad-equality at all and its verdict on the subject means
	/// nothing — so the control is asserted before the subject, and a control failure says so rather than
	/// letting a zero read as isolation.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task IsolateAPaddedTenantFromAnUnpaddedRowInARealBinaryCollationColumn()
	{
		// NAIVE is the predicate a reasonable author writes; SHIPPED is the three-part conjunction the
		// stores actually use (see SqlServerGrantStore.cs:91). Measuring both in one statement is the
		// point: it shows the extra terms are load-bearing rather than decorative.
		const string probe = """
			CREATE TABLE #subject (TenantId NVARCHAR(64) COLLATE Latin1_General_BIN2          NOT NULL);
			CREATE TABLE #control (TenantId NVARCHAR(64) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL);
			INSERT INTO #subject (TenantId) VALUES (N'tenant');
			INSERT INTO #control (TenantId) VALUES (N'tenant');
			SELECT
			  (SELECT COUNT(*) FROM #subject WHERE TenantId = @padded) AS NaivePadded,
			  (SELECT COUNT(*) FROM #control WHERE TenantId = @padded) AS ControlPadded,
			  (SELECT COUNT(*) FROM #subject
			    WHERE TenantId = @padded COLLATE Latin1_General_BIN2
			      AND DATALENGTH(TenantId) = DATALENGTH(@padded)
			      AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @padded)) AS ShippedPadded,
			  (SELECT COUNT(*) FROM #subject
			    WHERE TenantId = @exact COLLATE Latin1_General_BIN2
			      AND DATALENGTH(TenantId) = DATALENGTH(@exact)
			      AND CONVERT(VARBINARY(128), TenantId) = CONVERT(VARBINARY(128), @exact)) AS ShippedExact;
			""";

		await using var connection = new SqlConnection(fixture.ConnectionString);
		await connection.OpenAsync(Ct);
		await using var command = connection.CreateCommand();
		command.CommandText = probe;
		_ = command.Parameters.Add(new SqlParameter("@padded", System.Data.SqlDbType.NVarChar, 64) { Value = "tenant " });
		_ = command.Parameters.Add(new SqlParameter("@exact", System.Data.SqlDbType.NVarChar, 64) { Value = "tenant" });
		await using var reader = await command.ExecuteReaderAsync(Ct);
		Assert.True(await reader.ReadAsync(Ct), "The column probe returned no row.");
		var naivePadded = reader.GetInt32(0);
		var controlPadded = reader.GetInt32(1);
		var shippedPadded = reader.GetInt32(2);
		var shippedExact = reader.GetInt32(3);

		// CONTROL FIRST. A zero here means the probe cannot see pad-equality at all, so the shipped
		// predicate's zero would be indistinguishable from real isolation.
		Assert.True(
			controlPadded == 1,
			$"CONTROL FAILED: a padded parameter did not match an unpadded row under a pad-sensitive "
			+ $"collation (got {controlPadded}). This probe cannot detect pad-equality, so every other "
			+ "reading here proves nothing. Discard the result and fix the probe.");

		// LIVENESS. Without this, "isolation" is satisfied by a predicate that matches nothing ever.
		Assert.True(
			shippedExact == 1,
			$"LIVENESS FAILED: the shipped predicate matched {shippedExact} rows for the EXACT tenant "
			+ "value, not 1. A predicate that finds nothing would report perfect isolation while being "
			+ "entirely inert.");

		// THE HAZARD, recorded so the extra terms below are never mistaken for decoration. Plain '='
		// pads the shorter operand -- this is ANSI comparison semantics and a binary collation does NOT
		// change it, which is exactly what TenantId.ThrowIfSurroundingWhitespace's comment asserts.
		Assert.True(
			naivePadded == 1,
			$"A naive `TenantId = @tenant` did NOT match a padded parameter (got {naivePadded}). If this "
			+ "ever becomes 0, SQL Server's trailing-blank semantics have changed and both the guard's "
			+ "justification and the DATALENGTH/VARBINARY terms in every shipped tenant predicate need "
			+ "re-reading -- they exist solely to defeat this.");

		// THE GUARANTEE. The three-part conjunction the shipped stores use (SqlServerGrantStore.cs:91)
		// isolates a padded tenant from an unpadded row even though plain '=' above does not.
		Assert.True(
			shippedPadded == 0,
			$"CROSS-TENANT READ: the shipped tenant predicate matched {shippedPadded} unpadded row(s) for "
			+ $"a PADDED parameter (naive form matched {naivePadded}, control {controlPadded}, liveness "
			+ $"{shippedExact}). The DATALENGTH + VARBINARY terms are what make padded and unpadded "
			+ "distinct in storage; if this fails, a query addressed to one tenant reads another's rows "
			+ "with no error. ESCALATE as a data-isolation defect on a shipped surface.");
	}

	/// <summary>
	/// Records how SQL Server actually compares a trailing space, under the shipped binary collation and
	/// under the server default.
	/// </summary>
	/// <remarks>
	/// This arm is written to the TRUE measured behaviour, so it RED-detects a change in either direction.
	/// Its message carries the reasoning a future reader needs, because the interesting case is the one
	/// where it fails.
	/// </remarks>
	[Fact]
	public async Task AgreeWithTheJustificationGivenForRefusingAPaddedTenantIdentifier()
	{
		var (eqBinary, eqDefault, sameLength, likeMatches) = await ProbeAsync();

		// Equality: measured, reported together so a failure says WHICH half moved.
		Assert.True(
			eqDefault,
			$"Server default collation no longer collapses a trailing space in '=' (binary: {eqBinary}). "
			+ "ANSI comparison pads the shorter operand, so this was expected to hold.");

		Assert.True(
			eqBinary,
			$"Latin1_General_BIN2 equality did NOT collapse a trailing space (default collation did: "
			+ $"{eqDefault}). The guard's justification at TenantId.ThrowIfSurroundingWhitespace claims "
			+ "padding applies 'under every collation -- binary ones included'. The shipped DDL puts this "
			+ "collation on every tenant identity column, so a false value here means padded and unpadded "
			+ "tenants are DISTINCT in storage and the stated cross-tenant-collision reason does not apply "
			+ "there. Correct that comment to the true reason; do NOT simply delete the guard, which may "
			+ "still be right because an ambient padded tenant is a caller mistake regardless.");

		// Length is the discriminator equality hides, and it is why trimming was refused rather than
		// applied: the two values remain distinguishable, so coercing one into the other would silently
		// rename a tenant.
		Assert.False(
			sameLength,
			"A trailing space did not change DATALENGTH, so the two identifiers would be "
			+ "indistinguishable even by length.");

		Assert.False(
			likeMatches,
			"LIKE treated a trailing space as insignificant. LIKE is the comparison that preserves it, so "
			+ "this flipping means the server's string semantics changed more broadly than the collation.");
	}
}
