// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Cdc.MongoDB;
using Excalibur.Cdc.SqlServer;

namespace Excalibur.Cdc.Tests;

/// <summary>
/// Locks which driver errors the MongoDB and SQL Server CDC state stores classify as contention.
/// </summary>
/// <remarks>
/// <para>
/// <c>ICdcStateStore.SavePositionAsync</c> answers with <c>CdcPositionSaveOutcome</c>, so a declined
/// checkpoint is a RETURN VALUE and not an exception. These two stores used to let the driver's own type
/// escape instead, which meant a consumer had to reference the driver to handle a declined checkpoint --
/// and no two providers threw the same type, so there was no portable catch to write.
/// </para>
/// <para>
/// <b>The classification is the whole correctness of the fix, and it is asserted here directly rather
/// than by provoking a real race.</b> A wrong <c>Contended</c> is worse than a leaked exception: it tells
/// the processor the write merely lost a race, so it carries on and tries again next cycle, forever,
/// against a fault that will never clear on its own. That is why every arm below has a negative twin.
/// </para>
/// <para>
/// The predicates take the CODE rather than the exception because <c>SqlException</c> has no public
/// constructor, so the decision could not otherwise be checked without a real deadlock.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Cdc")]
public sealed class CdcContentionClassificationShould
{
	/// <summary>
	/// SAFETY: MongoDB's duplicate-key code is the concurrent-upsert race.
	/// </summary>
	[Fact]
	public void TreatMongoDuplicateKeyAsContention() =>
		MongoDbCdcStateStore.IsConcurrentWriteConflict(11000).ShouldBeTrue(
			"11000 is duplicate key, and it is reachable here only because this store creates "
			+ "(ProcessorId, Namespace) as a UNIQUE index: under that index two processors upserting the "
			+ "same key concurrently can surface it instead of one winning silently. Nothing was decided "
			+ "and the position did not move, which is what Contended means.");

	/// <summary>
	/// LIVENESS: MongoDB's write-conflict code is NOT contention here, because it cannot arise.
	/// </summary>
	/// <remarks>
	/// WriteConflict (112) needs a multi-document transaction. This store does a single-document upsert,
	/// which is atomic, and never opens a session. Mapping an error that cannot happen would be a guess
	/// dressed as a guarantee -- and if the code ever did arrive, calling it contention would retry
	/// forever.
	/// </remarks>
	[Fact]
	public void NotTreatMongoWriteConflictAsContention() =>
		MongoDbCdcStateStore.IsConcurrentWriteConflict(112).ShouldBeFalse(
			"WriteConflict needs a multi-document transaction. This store upserts one document, which is "
			+ "atomic, and never opens a session -- so 112 cannot arise, and claiming it as contention "
			+ "would be asserting something about a path that does not exist.");

	/// <summary>
	/// LIVENESS: an absent MongoDB error code is not contention.
	/// </summary>
	/// <remarks>
	/// <c>WriteError</c> can be null on the exception, so the predicate takes a nullable. An absent code
	/// says nothing at all, and treating silence as a lost race is the retry-forever failure.
	/// </remarks>
	[Fact]
	public void NotTreatAnAbsentMongoErrorCodeAsContention() =>
		MongoDbCdcStateStore.IsConcurrentWriteConflict(null).ShouldBeFalse(
			"an absent code establishes nothing. Reading silence as a lost race is how a permanent fault "
			+ "becomes an infinite retry.");

	/// <summary>
	/// SAFETY: SQL Server's deadlock-victim number is lock contention.
	/// </summary>
	[Fact]
	public void TreatSqlServerDeadlockVictimAsContention() =>
		CdcStateStore.IsConcurrentWriteConflict(1205).ShouldBeTrue(
			"1205 is the deadlock victim. A MERGE is a known deadlock source -- concurrent MERGEs taking "
			+ "range locks across different keys can deadlock even with UPDLOCK and HOLDLOCK -- and the "
			+ "statement did not apply, so nothing was decided.");

	/// <summary>
	/// SAFETY: SQL Server's lock-timeout number is also contention.
	/// </summary>
	[Fact]
	public void TreatSqlServerLockTimeoutAsContention() =>
		CdcStateStore.IsConcurrentWriteConflict(1222).ShouldBeTrue(
			"1222 is a lock request timing out. The statement waited and gave up, so it did not apply and "
			+ "nothing was decided -- the same outcome as a deadlock from the caller's point of view.");

	/// <summary>
	/// LIVENESS: a permission failure is NOT contention, and this is the arm that matters most.
	/// </summary>
	/// <remarks>
	/// 229 is a denied permission. It will never clear by retrying, so classifying it as contention would
	/// put the processor in a loop that never terminates and never reports -- strictly worse than the
	/// leaked exception this fix removed, because at least the exception reached someone.
	/// </remarks>
	[Fact]
	public void NotTreatASqlServerPermissionFailureAsContention() =>
		CdcStateStore.IsConcurrentWriteConflict(229).ShouldBeFalse(
			"229 is a denied permission. It never clears by retrying, so calling it contention would loop "
			+ "the processor forever against a fault nobody is told about -- worse than the leaked "
			+ "exception this replaced.");

	/// <summary>
	/// LIVENESS: a missing object is NOT contention.
	/// </summary>
	/// <remarks>
	/// 208 is an invalid object name -- the checkpoint table does not exist. That is a deployment fault
	/// and the consumer needs to see it, not have it reported as a lost race.
	/// </remarks>
	[Fact]
	public void NotTreatAMissingSqlServerTableAsContention() =>
		CdcStateStore.IsConcurrentWriteConflict(208).ShouldBeFalse(
			"208 is an invalid object name: the checkpoint table is not provisioned. A consumer needs that "
			+ "surfaced, not silently reported as contention while the position never advances.");
}
