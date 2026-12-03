// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Cdc.Postgres;

using Npgsql;

namespace Excalibur.Data.Tests.Postgres.Cdc;

/// <summary>
/// Locks which PostgreSQL error codes the CDC state store classifies as contention.
/// </summary>
/// <remarks>
/// <para>
/// <c>ICdcStateStore.SavePositionAsync</c> answers with <c>CdcPositionSaveOutcome</c>, so a declined
/// checkpoint is a RETURN VALUE and not an exception. This store used to let <c>NpgsqlException</c>
/// escape instead, which meant a consumer needed a reference to Npgsql to handle a declined checkpoint --
/// and no two providers threw the same type, so there was no portable catch to write.
/// </para>
/// <para>
/// <b>A wrong classification is worse than the leaked exception it replaced.</b> Reporting a permanent
/// fault as contention tells the processor the write merely lost a race, so it carries on and retries
/// next cycle, forever, against something that will never clear -- and nobody is told. Every arm below
/// therefore has a negative twin.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Core")]
public sealed class PostgresCdcContentionClassificationShould
{
	/// <summary>
	/// SAFETY: unique_violation is the concurrent-insert race.
	/// </summary>
	/// <remarks>
	/// PostgreSQL documents that <c>ON CONFLICT DO UPDATE</c> can still raise unique_violation under
	/// genuinely concurrent insertion of the same key, so this is two processors racing rather than a
	/// malformed write.
	/// </remarks>
	[Fact]
	public void TreatUniqueViolationAsContention() =>
		PostgresCdcStateStore.IsConcurrentWriteConflict(PostgresErrorCodes.UniqueViolation).ShouldBeTrue(
			"PostgreSQL documents that ON CONFLICT DO UPDATE can still raise unique_violation under "
			+ "genuinely concurrent insertion of the same key. The write did not apply and nothing was "
			+ "decided, which is what Contended means.");

	/// <summary>
	/// LIVENESS: serialization_failure is NOT contention here, because it cannot arise.
	/// </summary>
	/// <remarks>
	/// 40001 needs REPEATABLE READ or SERIALIZABLE. Nothing in this save path sets an isolation level, so
	/// the connection runs at READ COMMITTED. An earlier version of the bead that prompted this work
	/// listed 40001 as reachable; it was recalled rather than measured.
	/// </remarks>
	[Fact]
	public void NotTreatSerializationFailureAsContention() =>
		PostgresCdcStateStore.IsConcurrentWriteConflict(PostgresErrorCodes.SerializationFailure).ShouldBeFalse(
			"40001 needs REPEATABLE READ or SERIALIZABLE and nothing here sets an isolation level, so the "
			+ "connection runs at READ COMMITTED and it cannot arise. Mapping an unreachable code would be "
			+ "a guess dressed as a guarantee.");

	/// <summary>
	/// LIVENESS: deadlock_detected is NOT contention here either.
	/// </summary>
	/// <remarks>
	/// Each call opens its own connection and issues one single-row upsert in implicit autocommit, so
	/// there is no second statement to deadlock against.
	/// </remarks>
	[Fact]
	public void NotTreatDeadlockDetectedAsContention() =>
		PostgresCdcStateStore.IsConcurrentWriteConflict(PostgresErrorCodes.DeadlockDetected).ShouldBeFalse(
			"each call opens its own connection and issues one single-row upsert in implicit autocommit, "
			+ "so there is no second statement in the transaction to deadlock against.");

	/// <summary>
	/// LIVENESS: a missing table is NOT contention, and this is the arm that matters most.
	/// </summary>
	/// <remarks>
	/// undefined_table means the checkpoint table is not provisioned. That never clears by retrying, so
	/// classifying it as contention would loop the processor forever against a deployment fault nobody is
	/// told about -- strictly worse than the leaked exception this fix removed, because at least the
	/// exception reached someone.
	/// </remarks>
	[Fact]
	public void NotTreatAMissingTableAsContention() =>
		PostgresCdcStateStore.IsConcurrentWriteConflict(PostgresErrorCodes.UndefinedTable).ShouldBeFalse(
			"undefined_table means the checkpoint table is not provisioned. It never clears by retrying, "
			+ "so calling it contention would loop the processor forever against a deployment fault "
			+ "nobody is told about -- worse than the leaked exception this replaced.");

	/// <summary>
	/// LIVENESS: an absent SQLSTATE is not contention.
	/// </summary>
	[Fact]
	public void NotTreatAnAbsentSqlStateAsContention() =>
		PostgresCdcStateStore.IsConcurrentWriteConflict(null).ShouldBeFalse(
			"an absent SQLSTATE establishes nothing. Reading silence as a lost race is how a permanent "
			+ "fault becomes an infinite retry.");
}
