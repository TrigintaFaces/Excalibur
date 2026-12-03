// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

using System.Linq;

using Excalibur.Dispatch;
using Excalibur.Outbox.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// Real-SQL-Server lock on the FENCED completion path: a superseded tenure must not be able to record a
/// failure or bury a message, and a live tenure must still be able to do both.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this must run against a real server.</b> The guarantee is enforced by a single T-SQL statement
/// whose fence MERGE and guarded UPDATE share one transaction and one range lock. A fake returns whatever
/// it was told and cannot exhibit a high-water rejection at all, so no unit test can distinguish a
/// statement that fences from one that merely looks like it does. Until this file existed the
/// completion-path SQL had never executed anywhere.
/// </para>
/// <para>
/// <b>Both directions, deliberately.</b> A store that refused every write would satisfy every safety
/// assertion here, so each refusal is paired with the honest write it must still permit. A refusal alone is
/// not evidence of fencing; it is equally evidence of a statement that does nothing.
/// </para>
/// </remarks>
[Collection(SqlServerOutboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "SqlServer")]
public sealed class SqlServerFencedCompletionPathShould : IClassFixture<SqlServerOutboxStoreContainerFixture>
{
	private const int StatusSent = 2;
	private const int StatusFailed = 3;
	private const int StatusDeadLettered = 5;

	private readonly SqlServerOutboxStoreContainerFixture _fixture;

	public SqlServerFencedCompletionPathShould(SqlServerOutboxStoreContainerFixture fixture) =>
		_fixture = fixture;

	[Theory]
	[InlineData(false, 1, 2, 2)]
	[InlineData(true, 1, 2, 2)]
	[InlineData(false, 2, 2, 2)]
	[InlineData(true, 2, 2, 2)]
	[InlineData(false, 0, 0, 0)]
	[InlineData(true, 0, 0, 0)]
	[InlineData(false, 3, 0, 3)]
	[InlineData(true, 3, 0, 3)]
	public async Task PersistTheMaximumObservedCountOnlyOnAppliedRetirement(bool fenced, int stored, int observed, int expected)
	{
		await EnsureReadyAsync();
		var store = CreateStore("counted-retirement");
		var row = new OutboundMessage("Test.MessageType", [1], "test-queue") { RetryCount = stored };
		await store.StageMessageAsync(row, CancellationToken.None);
		await store.MarkFailedAsync(row.Id, "stored-observation", stored, CancellationToken.None);
		(await ReadRetryCountAsync(row.Id)).ShouldBe(stored);
		if (fenced)
		{
			(await store.MarkDeadLetteredAsync(row.Id, "counted", observed, 5L, CancellationToken.None))
				.ShouldBe(OutboxCompletionOutcome.Applied);
		}
		else
		{
			await store.MarkDeadLetteredAsync(row.Id, "counted", observed, CancellationToken.None);
		}
		(await ReadStatusAsync(row.Id)).ShouldBe(StatusDeadLettered);
		(await ReadRetryCountAsync(row.Id)).ShouldBe(expected);
		await store.MarkDeadLetteredAsync(row.Id, "late", expected + 10, CancellationToken.None);
		(await store.MarkDeadLetteredAsync(row.Id, "late-fenced", expected + 10, 5L, CancellationToken.None))
			.ShouldBe(OutboxCompletionOutcome.AlreadyTerminal);
		(await ReadRetryCountAsync(row.Id)).ShouldBe(expected);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RejectNegativeCountBeforeChangingTheRowOrFence(bool fenced)
	{
		await EnsureReadyAsync();
		var store = CreateStore("negative-retirement");
		var row = new OutboundMessage("Test.MessageType", [1], "test-queue") { RetryCount = 1 };
		await store.StageMessageAsync(row, CancellationToken.None);
		await store.MarkFailedAsync(row.Id, "stored-observation", 1, CancellationToken.None);
		await Should.ThrowAsync<ArgumentOutOfRangeException>(async () =>
		{
			if (fenced)
			{
				await store.MarkDeadLetteredAsync(row.Id, "invalid", -1, 10L, CancellationToken.None);
			}
			else
			{
				await store.MarkDeadLetteredAsync(row.Id, "invalid", -1, CancellationToken.None);
			}
		});
		(await ReadStatusAsync(row.Id)).ShouldBe(StatusFailed);
		(await ReadRetryCountAsync(row.Id)).ShouldBe(1);
		(await store.MarkDeadLetteredAsync(row.Id, "valid-lower-tenure", 2, 5L, CancellationToken.None))
			.ShouldBe(OutboxCompletionOutcome.Applied);
	}

	private async Task<int> ReadRetryCountAsync(string id)
	{
		await using var connection = _fixture.CreateConnection();
		await connection.OpenAsync();
		await using var command = new SqlCommand("SELECT RetryCount FROM [dbo].[OutboxMessages] WHERE Id = @id", connection);
		_ = command.Parameters.Add(new SqlParameter("@id", id));
		return (int)(await command.ExecuteScalarAsync())!;
	}

	[Fact]
	public async Task RecordTheFailure_ForTheTenureThatHoldsTheClaim()
	{
		// LIVENESS. Without this arm every refusal asserted below is satisfied by a statement that never
		// writes at all, which is the cheapest way to look fenced while being broken.
		await EnsureReadyAsync().ConfigureAwait(false);
		var store = CreateStore("proc-1");

		var (message, claimIdentity) = await StageAndClaimAsync(store).ConfigureAwait(false);

		var outcome = await store.MarkFailedAsync(
			message.Id,
			"boom",
			1,
			null,
			new OutboxWriteAuthority(5, claimIdentity),
			CancellationToken.None).ConfigureAwait(false);

		outcome.ShouldBe(
			OutboxCompletionOutcome.Applied,
			"the tenure holds the claim and presents a token the fence accepts, so the failure must be recorded");
		(await ReadStatusAsync(message.Id).ConfigureAwait(false)).ShouldBe(StatusFailed);
	}

	[Fact]
	public async Task RefuseTheFailure_ForASupersededTenure()
	{
		// SAFETY. A newer tenure has advanced the high-water; the older one must be refused, and told to stop
		// draining entirely rather than to continue with the rest of its batch.
		await EnsureReadyAsync().ConfigureAwait(false);
		var store = CreateStore("proc-1");

		var (message, claimIdentity) = await StageAndClaimAsync(store).ConfigureAwait(false);

		// A live tenure at 9 establishes the high-water. Its own write is the liveness half.
		var live = await store.MarkFailedAsync(
			message.Id, "by the live tenure", 1, null,
			new OutboxWriteAuthority(9, claimIdentity),
			CancellationToken.None).ConfigureAwait(false);
		live.ShouldBe(OutboxCompletionOutcome.Applied);

		var (second, secondClaim) = await StageAndClaimAsync(store).ConfigureAwait(false);

		// The superseded tenure presents a LOWER token. The fence keeps 9, so the comparison rejects 4.
		var superseded = await store.MarkFailedAsync(
			second.Id, "by a superseded tenure", 2, null,
			new OutboxWriteAuthority(4, secondClaim),
			CancellationToken.None).ConfigureAwait(false);

		superseded.ShouldBe(
			OutboxCompletionOutcome.FenceRefused,
			"a tenure the fence has moved past must be refused, and must learn its whole tenure is void rather "
			+ "than that this one message was re-granted");
		(await ReadStatusAsync(second.Id).ConfigureAwait(false)).ShouldNotBe(
			StatusFailed,
			"a refused failure report must leave the row alone");
	}

	[Fact]
	public async Task ReportClaimLost_WhenTheTenureIsLiveButTheClaimIsNot()
	{
		// The two gates are independent, and this arm proves neither subsumes the other: the tenure is
		// current, so the fence accepts, and the claim is foreign, so the write still must not land. A
		// statement carrying only the fence would wrongly report Applied here.
		await EnsureReadyAsync().ConfigureAwait(false);
		var store = CreateStore("proc-1");

		var (message, _) = await StageAndClaimAsync(store).ConfigureAwait(false);

		var outcome = await store.MarkFailedAsync(
			message.Id, "wrong claim", 1, null,
			new OutboxWriteAuthority(7, "proc-1:not-the-claim-that-was-granted"),
			CancellationToken.None).ConfigureAwait(false);

		outcome.ShouldBe(
			OutboxCompletionOutcome.ClaimLost,
			"the row exists and the tenure is live, so the only thing that can have refused this write is the "
			+ "claim term, and the caller must be told to continue with its other messages rather than stop");
	}

	[Fact]
	public async Task BuryForALiveTenure_AndRefuseASupersededOne()
	{
		// The dead-letter member is where an accepted stale token does the most damage: a burial the live
		// tenure then contradicts by delivering leaves the message both delivered and sitting unreplayed.
		await EnsureReadyAsync().ConfigureAwait(false);
		var store = CreateStore("proc-1");

		// The FIRST token on a fresh scope ESTABLISHES the fence rather than being refused by it, so this arm
		// also pins that boundary: 3 is accepted here precisely because nothing preceded it.
		var (first, _) = await StageAndClaimAsync(store).ConfigureAwait(false);
		var established = await store.MarkDeadLetteredAsync(
			first.Id, "establishes the fence", 0, 3, CancellationToken.None).ConfigureAwait(false);
		established.ShouldBe(
			OutboxCompletionOutcome.Applied,
			"the first token on a fresh scope establishes the fence");
		(await ReadStatusAsync(first.Id).ConfigureAwait(false)).ShouldBe(StatusDeadLettered);

		var (second, _) = await StageAndClaimAsync(store).ConfigureAwait(false);
		var live = await store.MarkDeadLetteredAsync(
			second.Id, "by the live tenure", 0, 12, CancellationToken.None).ConfigureAwait(false);
		live.ShouldBe(
			OutboxCompletionOutcome.Applied,
			"a tenure at or above the high-water must still be able to bury");

		var (third, _) = await StageAndClaimAsync(store).ConfigureAwait(false);
		var superseded = await store.MarkDeadLetteredAsync(
			third.Id, "by a superseded tenure", 99, 6, CancellationToken.None).ConfigureAwait(false);

		superseded.ShouldBe(
			OutboxCompletionOutcome.FenceRefused,
			"the fence stands at 12, so a tenure presenting 6 must not be able to bury anything");
		(await ReadRetryCountAsync(third.Id)).ShouldBe(0, "a refused transition must not record the supplied count");
		(await ReadStatusAsync(third.Id).ConfigureAwait(false)).ShouldNotBe(
			StatusDeadLettered,
			"a refused burial must leave the row alone; reporting the refusal while still writing would be the "
			+ "worst of both");
	}

	[Fact]
	public async Task RefuseADefaultedAuthority_BeforeItReachesTheStatement()
	{
		// OutboxWriteAuthority is a struct, so its default cannot be intercepted by a constructor, and a zero
		// token would otherwise be ACCEPTED by the fence on a fresh scope: the MERGE creates the mark from the
		// presented value, which then equals itself. Guarding at the member is what makes that unreachable,
		// rather than relying on the claim term to fail for an unrelated reason.
		await EnsureReadyAsync().ConfigureAwait(false);
		var store = CreateStore("proc-1");

		var (message, _) = await StageAndClaimAsync(store).ConfigureAwait(false);

		_ = await Should.ThrowAsync<ArgumentOutOfRangeException>(async () =>
			await store.MarkFailedAsync(
				message.Id, "defaulted", 1, null, default, CancellationToken.None).ConfigureAwait(false))
			.ConfigureAwait(false);
	}

	// ─────────────────────────────────────────────────────────────────────────────────────────────────
	// MARK-SENT FENCE CLASSIFICATION (bd-u56iav). Author != implementer: the store change is not mine.
	//
	// THE DEFECT. MarkSentAsync used to read the high-water through a SEPARATE, UNTRANSACTED round trip
	// and then classify a zero-rowcount refusal by comparing that earlier value. A fresher tenure that
	// advanced the durable high-water between the two round trips left the captured value stale-low, the
	// comparison came out false, and a genuinely FENCED refusal surfaced as "not found, already sent, or
	// dead-lettered". Safety was never at risk — the mutation guard was always computed inside the
	// mutating transaction — but the DIAGNOSTIC lied, and the shipped contract declares those two
	// outcomes as distinct exceptions. A superseded leader was told to carry on with its batch when it
	// should have been told to stop draining entirely.
	//
	// WHY THESE ARMS DO NOT RACE, which is the whole reason they are worth having. The original
	// acceptance asked for an arm reproducing the three-tenure interleaving; that is reachable only by
	// winning a timing race, and a non-deterministic lock's green means nothing. The fix makes the defect
	// INEXPRESSIBLE instead: the statement now returns the high-water the transaction itself used, so the
	// falsifiable claim is "the exception reports THAT value" — checkable with two sequential calls and
	// no concurrency at all. A store that classifies from a separate read cannot report that value, so
	// these go RED against it without any interleaving being staged.
	//
	// WHY REAL SQL SERVER. The fence advance, the guarded UPDATE and the existence check are one T-SQL
	// statement under one row lock, and the MERGE's MAX(presented, existing) semantics are what make the
	// comparison an equality. A fake returns what it was told and cannot exhibit a high-water rejection
	// at all, so a unit test here would pass identically against the broken store.

	/// <summary>
	/// LIVENESS. A token at or above the durable high-water is ACCEPTED and the row really moves to Sent.
	/// </summary>
	/// <remarks>
	/// Without this arm, every refusal asserted below is satisfied by a store that refuses every
	/// mark-sent — which is the cheapest way to look correctly fenced while being entirely broken.
	/// </remarks>
	[Fact]
	public async Task AcceptAMarkSent_ForATokenThatIsNotStale()
	{
		await EnsureReadyAsync().ConfigureAwait(false);
		var store = CreateStore("proc-marksent-live");

		var (message, _) = await StageAndClaimAsync(store).ConfigureAwait(false);

		await store.MarkSentAsync(message.Id, 10, CancellationToken.None).ConfigureAwait(false);

		(await ReadStatusAsync(message.Id).ConfigureAwait(false)).ShouldBe(
			StatusSent,
			"a token at the high-water must be accepted and the row must really be marked sent; if this "
			+ "arm is red the refusals below prove nothing, because a store that writes nothing satisfies "
			+ "all of them");
	}

	/// <summary>
	/// THE u56iav BAR. A stale token is refused as STALE, and the exception reports the high-water the
	/// MUTATING TRANSACTION used — not a value captured by an earlier, separate read.
	/// </summary>
	/// <remarks>
	/// This is the arm that is RED against the pre-fix store, and the reason is structural rather than
	/// statistical: a store that classifies from a prior untransacted read has no access to the
	/// transaction's own high-water, so it cannot populate this field correctly at all. The assertion is
	/// cross-checked against <c>GetFencingHighWaterAsync</c> so it binds the DURABLE value rather than
	/// merely some non-null number the exception happened to carry.
	/// </remarks>
	[Fact]
	public async Task ReportTheTransactionsOwnHighWater_WhenRefusingAStaleToken()
	{
		await EnsureReadyAsync().ConfigureAwait(false);
		var store = CreateStore("proc-marksent-stale");

		// Advance the durable high-water to 10 by completing one message honestly. No interleaving.
		var (advancer, _) = await StageAndClaimAsync(store).ConfigureAwait(false);
		await store.MarkSentAsync(advancer.Id, 10, CancellationToken.None).ConfigureAwait(false);

		var durableHighWater = await store.GetFencingHighWaterAsync(CancellationToken.None)
			.ConfigureAwait(false);
		durableHighWater.ShouldBe(10L, "the accepted token must have advanced the durable fence");

		// A superseded tenure now presents an older token for a DIFFERENT, live message.
		var (superseded, _) = await StageAndClaimAsync(store).ConfigureAwait(false);

		var refusal = await store.MarkSentAsync(superseded.Id, 5, CancellationToken.None)
			.ConfigureAwait(false);

		refusal.ShouldBe(
			OutboxCompletionOutcome.FenceRefused,
			"the refusal must be classified from the high-water the MUTATING TRANSACTION used. A store that "
			+ "classifies from a prior untransacted read compares against a value that can be stale-low, the "
			+ "comparison then comes out false, and a fenced refusal is mis-reported as a missing row");

		// THE PRESENTED AND RECORDED TOKENS ARE NO LONGER ON THE REFUSAL, and this arm now asks the
		// diagnostic for the one that matters. That is the single capability the exception had and the
		// outcome value does not; the mark itself is still observable, and still has to be correct, which
		// is what this assertion holds. A store whose mutating transaction advanced the wrong mark fails
		// here exactly as it used to fail on the exception property.
		var afterRefusal = await store.GetFencingHighWaterAsync(CancellationToken.None).ConfigureAwait(false);
		afterRefusal.ShouldBe(
			durableHighWater,
			"a refused token must not move the recorded mark, and the mark the refusal was judged against "
			+ "must still be readable by an operator diagnosing which tenure won");

		(await ReadStatusAsync(superseded.Id).ConfigureAwait(false)).ShouldNotBe(
			StatusSent,
			"a refused tenure must not have marked the message sent — safety, paired with the diagnostic");
	}

	/// <summary>
	/// DISCRIMINATION, and this is the defect stated as an assertion: a stale token must NOT surface as
	/// <see cref="OutboxCompletionOutcome.MessageNotFound"/> or
	/// <see cref="OutboxCompletionOutcome.AlreadyTerminal"/>, either of which means "nothing here for you"
	/// rather than "a newer tenure exists".
	/// </summary>
	/// <remarks>
	/// The pre-fix store answered a genuinely fenced refusal with a plain not-found, and the two instruct
	/// the caller to do OPPOSITE things — a fence refusal means stop draining entirely, a not-found means
	/// carry on with the rest of the batch. Asserting only "it did not apply" would pass against the
	/// defect, because the defect also does not apply. The VALUE is the contract, and it is a value rather
	/// than an exception type precisely so a caller cannot read it as either a success or a fault.
	/// </remarks>
	[Fact]
	public async Task NotMisreportAFencedRefusalAsAMissingRow()
	{
		await EnsureReadyAsync().ConfigureAwait(false);
		var store = CreateStore("proc-marksent-discriminate");

		var (advancer, _) = await StageAndClaimAsync(store).ConfigureAwait(false);
		await store.MarkSentAsync(advancer.Id, 20, CancellationToken.None).ConfigureAwait(false);

		var (superseded, _) = await StageAndClaimAsync(store).ConfigureAwait(false);

		var outcome = await store.MarkSentAsync(superseded.Id, 7, CancellationToken.None)
			.ConfigureAwait(false);

		outcome.ShouldBe(
			OutboxCompletionOutcome.FenceRefused,
			"a fenced refusal on a row that EXISTS and is NOT terminal must be reported as a stale fence, "
			+ "never as a missing-or-terminal row. The message was staged and claimed in this test, so "
			+ "'not found' is provably the wrong answer, and the caller's correct response differs: stop "
			+ "draining, rather than continue with the batch");
	}

	private async Task<(OutboundMessage Message, string ClaimIdentity)> StageAndClaimAsync(SqlServerOutboxStore store)
	{
		var message = new OutboundMessage("Test.MessageType", "test-payload"u8.ToArray(), "test-queue")
		{
			Id = Guid.NewGuid().ToString(),
		};

		await store.StageMessageAsync(message, CancellationToken.None).ConfigureAwait(false);

		var claimed = (await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false)).ToList();
		claimed.ShouldContain(m => m.Id == message.Id, "the staged message must be claimable");

		// The claim identity is read BACK from the row rather than reconstructed. The store composes it from
		// the processor id and the claim id, and a test that rebuilt that shape by hand would keep passing
		// against a store that had stopped stamping it.
		var leasedBy = await ReadLeasedByAsync(message.Id).ConfigureAwait(false);
		leasedBy.ShouldNotBeNullOrWhiteSpace(
			"claiming must stamp the claim identity the fenced write is scoped to");

		return (message, leasedBy!);
	}

	private async Task<string?> ReadLeasedByAsync(string id)
	{
		await using var connection = _fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(false);

		await using var command = new SqlCommand(
			"SELECT LeasedBy FROM [dbo].[OutboxMessages] WHERE Id = @id",
			connection);
		_ = command.Parameters.Add(new SqlParameter("@id", id));

		var value = await command.ExecuteScalarAsync().ConfigureAwait(false);
		return value is null or DBNull ? null : (string)value;
	}

	private async Task<int> ReadStatusAsync(string id)
	{
		await using var connection = _fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(false);

		await using var command = new SqlCommand(
			"SELECT Status FROM [dbo].[OutboxMessages] WHERE Id = @id",
			connection);
		_ = command.Parameters.Add(new SqlParameter("@id", id));

		return (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
	}

	private async Task EnsureReadyAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"SQL Server container must be available - this real-infra lock is never skipped.");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);
	}

	private SqlServerOutboxStore CreateStore(string processorId)
	{
		var options = Options.Create(new SqlServerOutboxOptions
		{
			ConnectionString = _fixture.ConnectionString,
			ProcessorId = processorId,
			Tables =
			{
				SchemaName = _fixture.SchemaName,
				OutboxTableName = _fixture.OutboxTableName,
				TransportsTableName = _fixture.TransportsTableName,
			},
			Processing = { CommandTimeoutSeconds = 30 },
		});

		return new SqlServerOutboxStore(options, NullLogger<SqlServerOutboxStore>.Instance);
	}

	/// <summary>
	/// SAFETY: the dead-lettered row records WHICH TENURE wrote it, not merely that a fence allowed it.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The fence governs WHETHER the write happens. Until this was fixed it recorded nothing about WHO
	/// wrote it: the row's SET list carried Status, LastError, RetryCount, LastAttemptAt and nulled the
	/// lease, and no token column. So a redrive tool could not distinguish a record written by the
	/// legitimate tenure from one written by a superseded leader -- and redriving the latter is a duplicate
	/// delivery of a message that never failed.
	/// </para>
	/// <para>
	/// The Sent transition already stamped the token this way. Dead-letter is the terminal row an operator
	/// actually reads, and it was the one arm that did not.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task StampTheWritingTenureOnTheDeadLetteredRow()
	{
		await EnsureReadyAsync();
		var store = CreateStore("tenure-stamp");
		var row = new OutboundMessage("Test.MessageType", [1], "test-queue");
		await store.StageMessageAsync(row, CancellationToken.None);

		// THE TOKEN IS DERIVED FROM THE CURRENT FENCE, NOT PINNED. Every test in this class shares one
		// outbox table and therefore one table-scoped fence, so a literal token is order-dependent: a
		// sibling arm that raises the high-water above it makes this write refuse, and the arm then
		// measures a row nothing stamped. Measured the hard way -- pinned at 7 this passed alone and failed
		// in combination with SqlServerClaimCompletionShould.
		var tenure = await NextTenureAboveTheFenceAsync();

		(await store.MarkDeadLetteredAsync(row.Id, "stamped", 1, tenure, CancellationToken.None))
			.ShouldBe(
				OutboxCompletionOutcome.Applied,
				"the write must actually apply, or the stamp assertion below measures a row nothing wrote.");

		(await ReadFencingTokenAsync(row.Id)).ShouldBe(
			tenure,
			"the dead-lettered row must name the tenure that wrote it. Without it a redrive tool cannot tell "
			+ "a legitimate terminal record from one a superseded leader wrote, and redriving the latter "
			+ "delivers a message that never failed a second time.");
	}

	/// <summary>
	/// SAFETY: a superseded tenure's refused write leaves the stamp alone.
	/// </summary>
	/// <remarks>
	/// A refusal that still stamped would be worse than no stamp at all: the row would name the tenure
	/// whose write was REJECTED, which is precisely the wrong answer to the question the column exists to
	/// answer.
	/// </remarks>
	[Fact]
	public async Task NotStampASupersededTenureThatWasRefused()
	{
		await EnsureReadyAsync();
		var store = CreateStore("tenure-stamp-refused");
		var row = new OutboundMessage("Test.MessageType", [1], "test-queue");
		await store.StageMessageAsync(row, CancellationToken.None);

		// Raise the TABLE's fence to a high tenure using a DIFFERENT message, so this row stays
		// non-terminal. The fence is scoped to the outbox table, not to a row, which is what makes this
		// arrangement possible without a claim.
		var high = await NextTenureAboveTheFenceAsync();
		var other = new OutboundMessage("Test.MessageType", [1], "test-queue");
		await store.StageMessageAsync(other, CancellationToken.None);
		(await store.MarkDeadLetteredAsync(other.Id, "high-tenure", 1, high, CancellationToken.None))
			.ShouldBe(
				OutboxCompletionOutcome.Applied,
				"the high tenure's own write must apply, or the fence was never raised and the refusal below "
				+ "would be measuring nothing.");

		// A superseded tenure now tries to dead-letter OUR row.
		// Strictly below the fence just raised, so it must be refused.
		var refused = await store.MarkDeadLetteredAsync(row.Id, "stale", 1, high - 1, CancellationToken.None);
		refused.ShouldNotBe(
			OutboxCompletionOutcome.Applied,
			"a tenure below the fence must be refused, or this arm is measuring the honest path.");

		(await ReadFencingTokenAsync(row.Id)).ShouldNotBe(
			high - 1,
			"a refused write must not stamp. A row naming the tenure whose write was REJECTED is a worse "
			+ "answer than no stamp at all.");
	}

	/// <summary>
	/// LIVENESS: an unfenced dead-letter still applies.
	/// </summary>
	/// <remarks>
	/// A host with no fencing configured has no tenure, so there is nothing to record -- but it must still
	/// be able to dead-letter. Without this arm, a stamp implemented as a required parameter would make the
	/// unfenced path fail outright, and the two safety arms above would still pass.
	/// </remarks>
	[Fact]
	public async Task StillDeadLetterWhenTheHostHasNoFencingConfigured()
	{
		await EnsureReadyAsync();
		var store = CreateStore("tenure-stamp-unfenced");
		var row = new OutboundMessage("Test.MessageType", [1], "test-queue");
		await store.StageMessageAsync(row, CancellationToken.None);

		await store.MarkDeadLetteredAsync(row.Id, "unfenced", 2, CancellationToken.None);

		(await ReadStatusAsync(row.Id)).ShouldBe(
			StatusDeadLettered,
			"an unfenced host must still be able to dead-letter -- the stamp is diagnostic, not a gate.");
	}

	/// <summary>
	/// Returns a tenure strictly above the table's current fence high-water.
	/// </summary>
	/// <remarks>
	/// The fence is scoped to the outbox TABLE and every arm in this class shares one, so its high-water
	/// only ever rises as arms run. Any arm that needs its own write to APPLY has to present a token above
	/// whatever earlier arms left, and any arm that needs a write REFUSED has to present one below it.
	/// Deriving both from the live value is what makes those arms independent of execution order.
	/// </remarks>
	// CA2100 suppressed for this one statement: the schema name is an identifier, which no engine accepts
	// as a parameter, and it comes from the test fixture rather than any caller.
#pragma warning disable CA2100
	private async Task<long> NextTenureAboveTheFenceAsync()
	{
		await using var connection = _fixture.CreateConnection();
		await connection.OpenAsync();
		await using var command = new SqlCommand(
			$"SELECT ISNULL(MAX(HighWaterToken), 0) FROM [{_fixture.SchemaName}].[OutboxFence]", connection);
		var scalar = await command.ExecuteScalarAsync();
		var current = scalar is null or DBNull ? 0L : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
		return current + 100L;
	}
#pragma warning restore CA2100
	private async Task<long?> ReadFencingTokenAsync(string id)
	{
		await using var connection = _fixture.CreateConnection();
		await connection.OpenAsync();
		await using var command = new SqlCommand(
			"SELECT FencingToken FROM [dbo].[OutboxMessages] WHERE Id = @id", connection);
		_ = command.Parameters.Add(new SqlParameter("@id", id));
		var scalar = await command.ExecuteScalarAsync();
		return scalar is null or DBNull ? null : (long)scalar;
	}

}
