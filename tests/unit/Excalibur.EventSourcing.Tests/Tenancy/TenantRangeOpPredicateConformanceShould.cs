// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using EsOra = Excalibur.EventSourcing.Oracle.Requests;
using EsPg = Excalibur.EventSourcing.Postgres.Requests;
using EsSql = Excalibur.EventSourcing.SqlServer.Requests;

namespace Excalibur.EventSourcing.Tests.Tenancy;

/// <summary>
/// Conformance detector for tenant-partitioned RANGE mutations (DELETE / UPDATE that can touch
/// more than one keyed row). Each such statement, when built with the unscoped
/// <see cref="TenantScope.Untenanted"/> omission, MUST isolate by tenant — otherwise it reaches another
/// tenant's rows, and on a destructive op that DESTROYS or exposes their data.
/// <para>
/// The request object is where the caller's declared intent becomes SQL, so asserting the emitted
/// <c>Command.CommandText</c> reads the ACTUAL predicate (reachability-aware by construction), not a
/// signature. The emitted tenant fragment must be exactly one of three sanctioned shapes:
/// </para>
/// <list type="number">
/// <item><description>a fail-closed predicate on a tenant-columned table:
/// <c>= @TenantId</c> (scoped), <c>IS NULL</c> (untenanted), <c>= COALESCE(@TenantId, '')</c>
/// (the empty-string-sentinel untenanted partition), or the NULL-safe sentinel-folding form
/// <c>COALESCE(col, @UntenantedSentinel) = @TenantId</c>, which isolates on the scoped AND the
/// unscoped path and therefore needs no omission case at all;</description></item>
/// <item><description>an explicit, declared estate-wide sweep (no tenant fragment, only when the
/// caller opted in — exercised by the saga purge liveness tests);</description></item>
/// <item><description>column-absent single-partition: an empty fragment, sanctioned ONLY when the
/// SAME store's unscoped INSERT path emits no tenant column (so any predicate would be a SQL error).
/// This is a paired structural check, not a trust-the-comment exception. The events-table erase no
/// longer claims this exception — it is column-present on both halves and lives in category 1; the
/// paired check is kept and inverted, so a regression that drops the column from either half is
/// still caught.</description></item>
/// </list>
/// The companion <c>RepositoryChecks --tenant-mutations</c> guarantees this set is COMPLETE, so a
/// newly added range op cannot escape the check by not being listed here.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Feature", "TenantIsolation")]
public sealed class TenantRangeOpPredicateConformanceShould
{
	private const string AggregateId = "agg-1";
	private const string AggregateType = "OrderAggregate";
	private static readonly TenantScope Scoped = TenantScope.Scoped("tenant-1");

	// A fail-closed tenant fragment on a column-present table is exactly one of these safe shapes.
	// Every alternative that names the column (e.g. `IS NOT NULL`, `<> @t`) leaks and is NOT here:
	// the whitelist enumerates the SAFE forms, because the leaks cannot be enumerated.
	private static bool IsFailClosedFragment(string sql, string column)
	{
		return sql.Contains($"{column} = @TenantId", StringComparison.Ordinal)
			|| sql.Contains($"{column} = :TenantId", StringComparison.Ordinal)
			|| sql.Contains($"{column} IS NULL", StringComparison.Ordinal)
			|| sql.Contains($"{column} = COALESCE(@TenantId, '')", StringComparison.Ordinal)
			// The sentinel-folding form: the column side is NULL-safe (a legacy NULL row folds to the
			// '__untenanted__' sentinel) and the bound term is always concrete, so it isolates on BOTH the
			// scoped and the unscoped path. It is strictly stronger than an omitted predicate, which is why
			// the events-table erase/load moved onto it.
			|| sql.Contains($"COALESCE({column}, @UntenantedSentinel) = @TenantId", StringComparison.Ordinal)
			|| sql.Contains($"COALESCE({column}, :UntenantedSentinel) = :TenantId", StringComparison.Ordinal);
	}

	// ---- Snapshot range deletes: column-present -> MUST emit a fail-closed predicate on None -------

	public static TheoryData<string, string> SnapshotDeletes()
	{
		var data = new TheoryData<string, string>();
		// (emitted-None-sql, tenant-column)
		data.Add(new EsSql.DeleteSnapshotsRequest(AggregateId, AggregateType, TenantScope.Untenanted, default).Command.CommandText, "TenantId");
		data.Add(new EsSql.DeleteSnapshotsOlderThanRequest(AggregateId, AggregateType, 5, TenantScope.Untenanted, default).Command.CommandText, "TenantId");
		data.Add(new EsPg.DeleteSnapshotsRequest(AggregateId, AggregateType, TenantScope.Untenanted, default).Command.CommandText, "tenant_id");
		data.Add(new EsPg.DeleteSnapshotsOlderThanRequest(AggregateId, AggregateType, 5, TenantScope.Untenanted, default).Command.CommandText, "tenant_id");
		data.Add(new EsOra.DeleteSnapshotsRequest(AggregateId, AggregateType, TenantScope.Untenanted, default).Command.CommandText, "TENANTID");
		data.Add(new EsOra.DeleteSnapshotsOlderThanRequest(AggregateId, AggregateType, 5, TenantScope.Untenanted, default).Command.CommandText, "TENANTID");
		return data;
	}

	[Theory]
	[MemberData(nameof(SnapshotDeletes))]
	public void SnapshotDelete_FailsClosed_OnUnscopedOmission(string emittedSql, string tenantColumn)
	{
		// SAFETY: the unscoped snapshot delete must isolate by tenant (fail-closed), never a bare range delete.
		IsFailClosedFragment(emittedSql, tenantColumn).ShouldBeTrue(
			$"unscoped snapshot delete must emit a fail-closed tenant predicate; got: {emittedSql}");
	}

	[Fact]
	public void SnapshotDelete_EmitsScopedPredicate_WhenScoped()
	{
		// LIVENESS: a scoped delete still isolates to the tenant's own rows.
		//
		// REBOUND to the converged contract. This arm previously asserted
		// `TenantId = COALESCE(@TenantId, '')` — the PRE-convergence shape. The snapshot delete now emits an
		// UNCONDITIONAL `AND TenantId = @TenantId` and routes the term through KeyedTenantPartition, which has
		// no empty inhabitant, so the empty-string sentinel the old assertion described is no longer emitted
		// anywhere and the arm was failing against correct code (a stale F-5 sibling, not a product defect).
		//
		// The rebind is STRICTLY STRONGER, not a relaxation to whatever passes: the predicate assertion is kept
		// AND the bound term is now asserted too. `ShouldContain("TenantId = @TenantId")` on its own would be
		// WEAKER than what it replaced, because the isolation of an unscoped delete lives entirely in the VALUE
		// bound to @TenantId — the SQL text is identical on both paths, so text alone can no longer tell a
		// tenant-isolated delete from one that sweeps the estate.
		var sqlServer = new EsSql.DeleteSnapshotsRequest(AggregateId, AggregateType, Scoped, default);
		sqlServer.Command.CommandText.ShouldContain("TenantId = @TenantId");
		BoundTenantTerm(sqlServer.Command, "@TenantId").ShouldBe(
			"tenant-1",
			"a scoped delete must bind the caller's own tenant term, so it reaches that tenant's rows and no others.");

		var oracle = new EsOra.DeleteSnapshotsRequest(AggregateId, AggregateType, Scoped, default);
		oracle.Command.CommandText.ShouldContain("TENANTID = :TenantId");
		BoundTenantTerm(oracle.Command, "TenantId").ShouldBe("tenant-1");

		// Postgres was covered only transitively by the None arm above. It emits the same unconditional
		// predicate as its siblings and routes the term through KeyedTenantPartition, so it is asserted on
		// the converged shape (`tenant_id = @TenantId` plus the bound term) — never the pre-convergence
		// `COALESCE(@TenantId, '')` form, which no longer exists and would red against correct code.
		var postgres = new EsPg.DeleteSnapshotsRequest(AggregateId, AggregateType, Scoped, default);
		postgres.Command.CommandText.ShouldContain("tenant_id = @TenantId");
		BoundTenantTerm(postgres.Command, "@TenantId").ShouldBe("tenant-1");
	}

	[Fact]
	public void SnapshotDelete_BindsTheUntenantedSentinel_OnTheUnscopedPath()
	{
		// The half the SQL text cannot express. Post-convergence the predicate is emitted UNCONDITIONALLY, so
		// `SnapshotDelete_FailsClosed_OnUnscopedOmission` — which reads CommandText only — now sees an
		// identical statement whether the term is isolated or not. It would pass against a delete that binds
		// an empty string and matches every row whose tenant column is '' across the estate.
		//
		// What actually fails this delete closed is the VALUE: KeyedTenantPartition has no empty inhabitant, so
		// the unscoped path binds the reserved '__untenanted__' sentinel. Asserting the literal (not the
		// internal constant) is deliberate — this term is written into and matched against persisted rows, so
		// it is a wire value, and a change to it must redden a lock rather than pass silently.
		var sqlServer = new EsSql.DeleteSnapshotsRequest(AggregateId, AggregateType, TenantScope.Untenanted, default);
		BoundTenantTerm(sqlServer.Command, "@TenantId").ShouldBe(
			"__untenanted__",
			"an unscoped delete must bind the reserved sentinel — never an empty term, which is how a destructive statement ends up matching every tenant's rows.");

		var oracle = new EsOra.DeleteSnapshotsRequest(AggregateId, AggregateType, TenantScope.Untenanted, default);
		BoundTenantTerm(oracle.Command, "TenantId").ShouldBe("__untenanted__");

		var postgres = new EsPg.DeleteSnapshotsRequest(AggregateId, AggregateType, TenantScope.Untenanted, default);
		BoundTenantTerm(postgres.Command, "@TenantId").ShouldBe("__untenanted__");

		// LIVENESS pair: the two paths must bind DIFFERENT terms. An implementation that bound the sentinel
		// unconditionally would satisfy the assertion above while isolating nothing.
		BoundTenantTerm(
			new EsSql.DeleteSnapshotsRequest(AggregateId, AggregateType, Scoped, default).Command,
			"@TenantId")
			.ShouldNotBe("__untenanted__", "a scoped delete must not collapse onto the untenanted partition.");
	}

	/// <summary>
	/// Reads the term actually bound to the tenant parameter. The emitted SQL is identical on the scoped and
	/// unscoped paths, so this value — not the statement text — is where tenant isolation is decided.
	/// </summary>
	private static string? BoundTenantTerm(Dapper.CommandDefinition command, string parameterName)
	{
		// ASSIGNABLE-TO, not OF-TYPE. The property under test is "the tenant term is BOUND as a
		// parameter rather than inlined into the statement" -- not which concrete bag carries it.
		// ShouldBeOfType pinned the exact runtime type, so introducing SqlServerParameterSet (which
		// DERIVES from DynamicParameters, and from which the bound term reads identically) failed three
		// arms for a reason that has nothing to do with tenant isolation. Pinning the bag type is the
		// mechanism; binding the term is the requirement.
		var parameters = command.Parameters.ShouldBeAssignableTo<Dapper.DynamicParameters>(
			"the request must bind its tenant term as a parameter, never inline it into the statement.");

		// A request that inlined the tenant into the SQL binds no such parameter, and Get<string> would
		// answer null -- which a ShouldNotBe(sentinel) assertion downstream would happily accept. Fail
		// here instead, so "no tenant parameter at all" can never read as "correctly scoped".
		return parameters!.Get<string>(parameterName).ShouldNotBeNull(
			$"no value is bound to {parameterName}: the tenant term was inlined or omitted, and an absent "
			+ "binding must never pass as a scoped predicate.");
	}

	// ---- EraseEvents: column-absent single-partition (category 3) -> paired structural check ------

	[Theory]
	[InlineData("SqlServer")]
	[InlineData("Postgres")]
	[InlineData("Oracle")]
	public void EraseEvents_FailsClosed_OnUnscopedOmission_PairedWithAColumnPresentInsert(string provider)
	{
		// The events table is now COLUMN-PRESENT on both halves, so this op moved from the category-3
		// (column-absent, empty-predicate) exception into category 1 (fail-closed predicate). The paired
		// structural rule still binds, just inverted: BOTH halves must name the tenant column on the None
		// path. An empty predicate here would tombstone every tenant's rows for this aggregate — a
		// destructive cross-tenant GDPR erase — so unscoped MUST bind the '__untenanted__' sentinel, not
		// omit the predicate.
		var (eraseNone, insertNone, column) = EmittedErasePair(provider);

		insertNone.ShouldContain(column, Case.Insensitive,
			$"{provider} unscoped INSERT must emit the tenant column — the erase predicate below references " +
			"it, so an absent column would make the erase an `Invalid column name` failure at runtime");
		IsFailClosedFragment(eraseNone, column).ShouldBeTrue(
			$"{provider} unscoped erase must isolate by the untenanted sentinel, never emit an empty " +
			$"predicate (that would erase across tenants); got: {eraseNone}");
	}

	[Theory]
	[InlineData("SqlServer", "TenantId")]
	[InlineData("Postgres", "tenant_id")]
	[InlineData("Oracle", "TENANTID")]
	public void EraseEvents_EmitsScopedPredicate_WhenScoped(string provider, string column)
	{
		// LIVENESS: when a tenant IS resolved, the erase isolates to that tenant's own rows. Paired with
		// the None arm above, this proves the predicate is UNCONDITIONAL — present and fail-closed on both
		// paths — rather than a predicate that only appears when someone remembered to scope the call.
		var scopedSql = EmittedEraseScoped(provider);

		IsFailClosedFragment(scopedSql, column).ShouldBeTrue(
			$"{provider} scoped erase must emit a fail-closed tenant predicate; got: {scopedSql}");
		scopedSql.ShouldContain(column, Case.Sensitive,
			$"{provider} scoped erase must name the tenant column exactly as the table declares it");
	}

	// ---- TombstoneArchivedEvents: archival tombstoning, keyed partition (category 1) --------------

	[Theory]
	[InlineData("SqlServer", "TenantId", "EventData = NULL")]
	[InlineData("Postgres", "tenant_id", "event_data = NULL")]
	public void TombstoneArchivedEvents_EmitsTheSanctionedPredicate_OnBothPaths(
		string provider, string column, string payloadNulling)
	{
		// ARCHIVAL TOMBSTONING is still a RANGE UPDATE across an aggregate's history: it matches every row
		// up to a version, so it must isolate by tenant exactly as the erase does. The row survives with its
		// identity and its global position — only the payload is nulled — but an omitted predicate would
		// null the payload of EVERY tenant's rows for this aggregate identifier, destroying events this
		// archive run never archived and leaving no trace that it did.
		var scoped = EmittedTombstone(provider, KeyedTenantPartition.Scoped("tenant-1")).CommandText;
		var untenanted = EmittedTombstone(provider, KeyedTenantPartition.Untenanted).CommandText;

		// LIVENESS on the SUBJECT, before the predicate. IsFailClosedFragment is already false over an empty
		// string, so a blank CommandText reddens on its own — but a fail-closed predicate on the WRONG
		// statement would pass, and this arm is worthless unless the text under assertion really is the
		// tombstone. Nulling the payload is the op's defining act, so it is what identifies it.
		scoped.ShouldContain(payloadNulling, Case.Sensitive,
			$"{provider} tombstone must null the payload — if this text is some other statement, every " +
			"predicate assertion below is about the wrong request");

		IsFailClosedFragment(scoped, column).ShouldBeTrue(
			$"{provider} scoped tombstone must emit a fail-closed tenant predicate; got: {scoped}");

		IsFailClosedFragment(untenanted, column).ShouldBeTrue(
			$"{provider} unscoped tombstone must emit the sanctioned predicate TOO, never drop it on the " +
			$"unscoped path; got: {untenanted}");

		scoped.ShouldContain(column, Case.Sensitive,
			$"{provider} tombstone must name the tenant column exactly as the table declares it");
	}

	[Theory]
	[InlineData("SqlServer")]
	[InlineData("Postgres")]
	public void TombstoneArchivedEvents_BindsTheUntenantedSentinel_OnTheUnscopedPath(string provider)
	{
		// The half the SQL text cannot express, for the same reason as the snapshot twin above: this
		// predicate is emitted UNCONDITIONALLY, so the statement is byte-identical on both paths and the
		// text-only arm above would pass against an implementation that bound an empty term and folded
		// every tenant's legacy-NULL rows onto it.
		//
		// What fails this closed is the VALUE. KeyedTenantPartition has no empty inhabitant, so the unscoped
		// path binds the reserved '__untenanted__' sentinel. The literal is asserted rather than the internal
		// constant deliberately: this term is written into and matched against persisted rows, so it is a
		// wire value and a change to it must redden a lock rather than pass silently.
		BoundTenantTerm(EmittedTombstone(provider, KeyedTenantPartition.Untenanted), "@TenantId").ShouldBe(
			"__untenanted__",
			$"{provider}: an unscoped tombstone must bind the reserved sentinel — never an empty term, " +
			"which is how a destructive statement ends up matching every tenant's rows.");

		// LIVENESS pair: the two paths must bind DIFFERENT terms. An implementation that bound the sentinel
		// unconditionally would satisfy the assertion above while isolating nothing.
		BoundTenantTerm(EmittedTombstone(provider, KeyedTenantPartition.Scoped("tenant-1")), "@TenantId")
			.ShouldBe(
				"tenant-1",
				$"{provider}: a scoped tombstone must bind the caller's own tenant term, so it reaches that " +
				"tenant's rows and no others.");

		// The COALESCE fold has TWO operands, and the whitelist above only reads the statement text. If the
		// sentinel bound here drifted from the one the erase and load siblings write, a legacy NULL tenant
		// row would fold to a term that matches nothing and its payload would survive the archive silently.
		BoundTenantTerm(EmittedTombstone(provider, KeyedTenantPartition.Untenanted), "@UntenantedSentinel")
			.ShouldBe(
				"__untenanted__",
				$"{provider}: the column-side fold must use the same reserved sentinel the rows are written " +
				"with, or a pre-migration NULL tenant row is never matched and keeps its payload.");
	}

	// ---- Non-vacuity: the whitelist rejects a leaky fragment --------------------------------------

	[Fact]
	public void Whitelist_Rejects_LeakyTenantFragments()
	{
		// A fragment that references the column but does not isolate (the classic leaks) is NOT whitelisted.
		IsFailClosedFragment("DELETE FROM t WHERE x = 1 AND TenantId IS NOT NULL", "TenantId").ShouldBeFalse();
		IsFailClosedFragment("DELETE FROM t WHERE x = 1 AND TenantId <> @TenantId", "TenantId").ShouldBeFalse();
		IsFailClosedFragment("DELETE FROM t WHERE x = 1", "TenantId").ShouldBeFalse();
		// And it accepts each sanctioned fail-closed shape.
		IsFailClosedFragment("... AND TenantId = @TenantId", "TenantId").ShouldBeTrue();
		IsFailClosedFragment("... AND TENANTID IS NULL", "TENANTID").ShouldBeTrue();
		IsFailClosedFragment("... AND tenant_id = COALESCE(@TenantId, '')", "tenant_id").ShouldBeTrue();
	}

	// ---- fixtures --------------------------------------------------------------------------------

	private static readonly Guid ErasureRequestId = new("00000000-0000-0000-0000-000000000042");

	private static (string erase, string insert, string column) EmittedErasePair(string provider) => provider switch
	{
		"SqlServer" => (
			new EsSql.EraseEventsRequest(AggregateId, AggregateType, ErasureRequestId, TenantScope.Untenanted, default).Command.CommandText,
			SqlServerInsertNone(), "TenantId"),
		"Postgres" => (
			new EsPg.EraseEventsRequest(AggregateId, AggregateType, ErasureRequestId, TenantScope.Untenanted, default).Command.CommandText,
			PostgresInsertNone(), "tenant_id"),
		"Oracle" => (
			new EsOra.EraseEventsRequest(AggregateId, AggregateType, ErasureRequestId, TenantScope.Untenanted, default).Command.CommandText,
			OracleInsertNone(), "TENANTID"),
		_ => throw new ArgumentOutOfRangeException(nameof(provider)),
	};

	private static string EmittedEraseScoped(string provider) => provider switch
	{
		"SqlServer" => new EsSql.EraseEventsRequest(AggregateId, AggregateType, ErasureRequestId, Scoped, default).Command.CommandText,
		"Postgres" => new EsPg.EraseEventsRequest(AggregateId, AggregateType, ErasureRequestId, Scoped, default).Command.CommandText,
		"Oracle" => new EsOra.EraseEventsRequest(AggregateId, AggregateType, ErasureRequestId, Scoped, default).Command.CommandText,
		_ => throw new ArgumentOutOfRangeException(nameof(provider)),
	};

	/// <summary>
	/// Builds the emitted tombstone command for a provider and tenant partition.
	/// </summary>
	/// <remarks>
	/// TWO providers, not three, and the omission is deliberate rather than an oversight: there is no
	/// Oracle <c>TombstoneArchivedEventsRequest</c> in the tree, so an Oracle case here could only throw.
	/// Verified against <c>src/Excalibur/Excalibur.EventSourcing.Oracle/Requests/</c>, which ships
	/// <c>EraseEventsRequest</c> and no tombstone. If one is added later, the coverage gate lists it as a
	/// range op and this switch is where it joins.
	/// </remarks>
	private static Dapper.CommandDefinition EmittedTombstone(string provider, KeyedTenantPartition tenant) =>
		provider switch
		{
			"SqlServer" => new EsSql.TombstoneArchivedEventsRequest(
				tenant, AggregateId, AggregateType, 5, default).Command,
			"Postgres" => new EsPg.TombstoneArchivedEventsRequest(
				tenant, AggregateId, AggregateType, 5, default).Command,
			_ => throw new ArgumentOutOfRangeException(nameof(provider)),
		};

	private static EsSql.EventInsertRow SqlRow() =>
		new("e1", AggregateId, AggregateType, "Created", [1], null, 0, DateTimeOffset.UnixEpoch);
	private static EsPg.EventInsertRow PgRow() =>
		new("e1", AggregateId, AggregateType, "Created", [1], null, 0, DateTimeOffset.UnixEpoch);
	private static EsOra.EventInsertRow OraRow() =>
		new("e1", AggregateId, AggregateType, "Created", [1], null, 0, DateTimeOffset.UnixEpoch);

	private static string SqlServerInsertNone() =>
		new EsSql.InsertEventsBatchRequest([SqlRow()], 1, 1, 0, null, TenantScope.Untenanted, default).Command.CommandText;
	private static string PostgresInsertNone() =>
		new EsPg.InsertEventsBatchRequest([PgRow()], null, TenantScope.Untenanted, default).Command.CommandText;
	private static string OracleInsertNone() =>
		new EsOra.InsertEventsBatchRequest([OraRow()], null, TenantScope.Untenanted, default).Command.CommandText;
}
