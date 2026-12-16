// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.Testing.Conformance;

/// <summary>
/// Abstract base class for <see cref="IOutboxPreparer"/> conformance testing.
/// </summary>
/// <remarks>
/// <para>
/// <b>THE GUARANTEE THIS KIT BINDS, in falsifiable terms.</b> Prepared admission is specified as a
/// receipt key K = (outbox table, tenant, message id), a fixed admission deadline E(K), and a
/// nondecreasing expiry register owned and compared by the store rather than by the caller's clock.
/// The contract has four parts, and each row below names the arm whose failure falsifies it.
/// </para>
/// <list type="table">
/// <item><term>W1 — provider-authorized and atomic</term><description>The message rows and the receipt
/// are accepted as one step, at most once, and admission is authorized by the <em>provider's</em> time
/// rather than the caller's.
/// <c>Stage_ShouldAcceptOnceAndRecogniseTheRetriedSubmission</c>,
/// <c>Stage_PastTheAdmissionDeadline_ShouldRefuseWithoutInserting</c>,
/// <c>Stage_ConcurrentAttemptsOnOneSubmission_ShouldInsertExactlyOneRow</c>.</description></item>
/// <item><term>W2 — evidence, never inferred</term><description>Acceptance of <em>this</em> submission is
/// reported only from retained evidence that matches it. A retained identity alone, a duplicate
/// identifier alone, or an exception alone never establishes equivalent acceptance.
/// <c>Stage_ADifferentSubmissionOnARetainedIdentity_ShouldNotReportAcceptance</c>, and the second half of
/// <c>Stage_ShouldAcceptOnceAndRecogniseTheRetriedSubmission</c>.</description></item>
/// <item><term>W3 — the handle freezes the bytes and retains the deadline</term><description>Preparation
/// copies and encodes caller-owned values; later caller mutation cannot reach the submission, the handle
/// hands back a caller-owned copy, the deadline is retained as UTC without losing tick precision, and the
/// deadline participates in canonical identity.
/// <c>PreparedSubmission_ShouldRetainTheAdmissionDeadlineAsUtcToTheTick</c>,
/// <c>PreparedSubmission_ShouldFreezeTheSubmissionAgainstLaterCallerMutation</c>,
/// <c>PreparedSubmission_ShouldHandBackACallerOwnedCopyOfTheCanonicalBytes</c>,
/// <c>PreparedSubmission_ShouldGiveTwoDeadlinesTwoCanonicalIdentities</c>.</description></item>
/// <item><term>W4 — expiry does not prove absence</term><description>Refusal on expiry is adjudicated
/// <em>after</em> retained evidence is read, so an expired deadline never overrides evidence that the
/// submission was accepted. <c>Stage_ADifferentSubmissionOnARetainedIdentity_ShouldNotReportAcceptance</c>
/// binds the ordering: it presents an identity whose receipt is retained and requires the answer to come
/// from that receipt.</description></item>
/// </list>
/// <para>
/// <b>WHAT THIS KIT DELIBERATELY DOES NOT BIND, AND WHY.</b> Omissions are stated because a reader cannot
/// otherwise tell a considered gap from a forgotten one.
/// </para>
/// <list type="bullet">
/// <item><description><b>No arm asserts a specific outcome value for a storage-level identifier
/// collision.</b> The contract constrains <em>state</em> and assigns no mapping from a provider condition
/// to an outcome, so two conformant providers can disagree there — and the shipped ones do. An arm
/// asserting either answer would make the other non-conformant on a point nothing has decided. The arms
/// above therefore assert the state property (how many rows exist, and whether acceptance was reported)
/// and never the enumeration member, except where the contract itself names the required
/// distinction.</description></item>
/// <item><description><b>Evidence durability — that a receipt exists for as long as a message row for its
/// key exists — is not bound here.</b> Receipt retention is driven by provider-specific cleanup, which is
/// not reachable through the preparation surface this kit holds. An arm would have to drive a provider's
/// own retention sweep, which is a different contract.</description></item>
/// <item><description><b>Register monotonicity relative to outstanding obligations is not bound
/// here.</b> It is a provisioning property — a store must refuse to start against an emptied receipt
/// estate beside a populated message estate — and start-up refusal is not observable from a prepared
/// handle.</description></item>
/// <item><description><b>Deterministic-abort reporting is not bound here.</b> Distinguishing "nothing
/// happened, and that is established" from "we cannot establish what happened" requires inducing a
/// substrate-specific abort, and there is no provider-independent way to induce one.</description></item>
/// <item><description><b>Crash durability of retained evidence is not bound here.</b> The contract
/// states durable providers retain evidence across restart while in-memory providers deliberately do
/// not, so the arm would need a per-provider declaration this kit does not yet take.</description></item>
/// </list>
/// <para>
/// <b>NO ARM IN THIS KIT IS CAPABILITY-GATED.</b> Deriving this kit is the declaration that the store
/// under test prepares, so a store that declines <see cref="IOutboxPreparer"/> fails loudly rather than
/// skipping: an arm that returns early at its own gate is indistinguishable in the output from one that
/// did the work.
/// </para>
/// <para>
/// Inherit from this class, implement <see cref="CreateStoreAsync"/>, and wire every arm for your test
/// runner — <see cref="ConformanceTestKit.ConformanceSuite_ShouldWireEveryArm"/> names any arm left
/// unwired.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class MyOutboxPreparerConformanceShould : OutboxPreparerConformanceTestKit
/// {
///     protected override Task&lt;IOutboxStore&gt; CreateStoreAsync() =&gt; /* the consumer-default surface */;
///
///     [Fact]
///     public Task RetainTheDeadline() =&gt; PreparedSubmission_ShouldRetainTheAdmissionDeadlineAsUtcToTheTick();
/// }
/// </code>
/// </example>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test method naming convention")]
public abstract class OutboxPreparerConformanceTestKit : ConformanceTestKit
{
	/// <summary>How many unsent messages an arm reads back when counting rows for one identity.</summary>
	private const int ReadBackBatchSize = 256;

	/// <summary>Creates the store under test, through its consumer-default registration surface.</summary>
	/// <returns>The outer store a consumer would resolve.</returns>
	/// <remarks>
	/// Return the <em>outer</em> store. Preparation is discovered on it, and a decorator must mediate or
	/// withhold the capability — resolving an inner concrete provider would bypass configured payload
	/// transforms and test a composition no consumer has.
	/// </remarks>
	protected abstract Task<IOutboxStore> CreateStoreAsync();

	/// <summary>Gets the tenant every arm's message is owned by.</summary>
	/// <value>A non-empty tenant identifier, with no surrounding whitespace.</value>
	/// <remarks>
	/// The receipt key includes the tenant, so the arms stage tenanted messages: a submission in the
	/// untenanted partition is the one input for which a defect in tenant composition cannot be observed.
	/// </remarks>
	protected virtual string TenantId => "conformance-tenant";

	/// <summary>Generates an identifier no other arm or run uses.</summary>
	/// <returns>A fresh message identifier.</returns>
	protected virtual string GenerateMessageId() => Guid.NewGuid().ToString("N");

	/// <summary>Creates the submission an arm prepares.</summary>
	/// <param name="messageId">The identifier the message carries.</param>
	/// <returns>A caller-owned message, mutable until it is prepared.</returns>
	protected virtual OutboundMessage CreateTestMessage(string messageId)
	{
		return new OutboundMessage(
			messageType: "ConformancePreparedSubmission",
			payload: System.Text.Encoding.UTF8.GetBytes("{\"conformance\":true}"),
			destination: "conformance-destination")
		{
			Id = messageId,
			TenantId = TenantId,
		};
	}

	/// <summary>Resolves the preparation capability from the outer store.</summary>
	/// <param name="store">The store under test.</param>
	/// <returns>The store's preparer.</returns>
	/// <exception cref="TestFixtureAssertionException">The store declines preparation.</exception>
	protected IOutboxPreparer GetPreparer(IOutboxStore store)
	{
		ArgumentNullException.ThrowIfNull(store);

		return ValidateCapability<IOutboxPreparer>(store, store.GetService(typeof(IOutboxPreparer)))
			?? throw new TestFixtureAssertionException(
				$"{GetType().Name} derives the prepared-admission conformance kit, which is the declaration that this "
				+ "store prepares, but the store declined IOutboxPreparer. Either expose the capability on the outer "
				+ "store or do not derive this kit — a store that cannot prepare has no prepared-admission contract to "
				+ "conform to, and silently passing every arm would certify one it does not have.");
	}

	/// <summary>Counts the rows one identity holds in the store's unsent set.</summary>
	/// <param name="store">The store under test.</param>
	/// <param name="messageId">The identity to count.</param>
	/// <returns>How many unsent messages carry that identity.</returns>
	/// <remarks>
	/// Read once per arm. On a store whose unsent read is a claim query, a second read can return nothing
	/// because the first leased the row, which would read as a lost message.
	/// </remarks>
	protected static async Task<int> CountUnsentAsync(IOutboxStore store, string messageId)
	{
		ArgumentNullException.ThrowIfNull(store);
		ArgumentNullException.ThrowIfNull(messageId);

		var unsent = await store.GetUnsentMessagesAsync(ReadBackBatchSize, CancellationToken.None).ConfigureAwait(false);

		return unsent.Count(message => string.Equals(message.Id, messageId, StringComparison.Ordinal));
	}

	// ---------- W3: the handle freezes the bytes and retains the deadline ----------

	/// <summary>
	/// Verifies the admission deadline is retained as UTC without losing tick precision.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The deadline participates in submission identity, so a provider that rounds it — to a second, to a
	/// millisecond, or by normalizing the offset away — changes the identity of the submission between the
	/// handle a caller retains and the receipt a retry compares against. The input carries a non-UTC
	/// offset and sub-second ticks precisely because both are routes to losing it.
	/// </remarks>
	public virtual async Task PreparedSubmission_ShouldRetainTheAdmissionDeadlineAsUtcToTheTick()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		var deadline = new DateTimeOffset(2099, 3, 4, 5, 6, 7, TimeSpan.FromHours(2)).AddTicks(1234567);

		var prepared = await GetPreparer(store)
			.PrepareMessageAsync(CreateTestMessage(GenerateMessageId()), deadline, CancellationToken.None)
			.ConfigureAwait(false);

		if (prepared.AdmissionExpiresAt != deadline.ToUniversalTime()
			|| prepared.AdmissionExpiresAt.UtcTicks != deadline.UtcTicks)
		{
			throw new TestFixtureAssertionException(
				$"The prepared deadline is {prepared.AdmissionExpiresAt:O} ({prepared.AdmissionExpiresAt.UtcTicks} ticks) "
				+ $"but the fixed deadline supplied was {deadline:O} ({deadline.UtcTicks} ticks normalized to UTC). The "
				+ "deadline is part of submission identity and must be retained to the tick.");
		}
	}

	/// <summary>
	/// Verifies the submission is frozen against mutation of the caller's message after preparation.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The caller still owns the message object it handed in. If the handle reads through to it, the bytes
	/// a retry presents are whatever the caller's object happens to hold at retry time, so the retry is a
	/// different submission wearing the same identity — and the receipt comparison that detects exactly
	/// that is the mechanism this contract rests on.
	/// </remarks>
	public virtual async Task PreparedSubmission_ShouldFreezeTheSubmissionAgainstLaterCallerMutation()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		var messageId = GenerateMessageId();
		var message = CreateTestMessage(messageId);

		var prepared = await GetPreparer(store)
			.PrepareMessageAsync(message, DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None)
			.ConfigureAwait(false);
		var frozen = prepared.GetCanonicalWireBytes();

		message.Id = "mutated-after-preparation";
		message.TenantId = "mutated-tenant";
		message.Destination = "mutated-destination";
		message.Payload[0] ^= 0xFF;

		if (!string.Equals(prepared.MessageId, messageId, StringComparison.Ordinal))
		{
			throw new TestFixtureAssertionException(
				$"The handle reports message id '{prepared.MessageId}' after the caller's object was mutated; the frozen "
				+ $"submission's id is '{messageId}'.");
		}

		if (!string.Equals(prepared.TenantId, TenantId, StringComparison.Ordinal))
		{
			throw new TestFixtureAssertionException(
				$"The handle reports tenant '{prepared.TenantId}' after the caller's object was mutated; the frozen "
				+ $"submission's tenant is '{TenantId}'. Tenant provenance is immutable and independent of later context.");
		}

		if (!prepared.GetCanonicalWireBytes().SequenceEqual(frozen))
		{
			throw new TestFixtureAssertionException(
				"The canonical wire bytes changed after the caller mutated the message it had already prepared, so the "
				+ "handle reads through to caller-owned state instead of a frozen copy.");
		}
	}

	/// <summary>
	/// Verifies the canonical bytes are handed back as a caller-owned copy.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// The contract states mutating the returned array cannot affect the handle. A handle that returns its
	/// own buffer lets any caller — a logger, a digest check, a retry — silently rewrite the submission
	/// identity the provider will compare a receipt against.
	/// </remarks>
	public virtual async Task PreparedSubmission_ShouldHandBackACallerOwnedCopyOfTheCanonicalBytes()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);

		var prepared = await GetPreparer(store)
			.PrepareMessageAsync(CreateTestMessage(GenerateMessageId()), DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None)
			.ConfigureAwait(false);

		// The snapshot is copied into an array THIS ARM owns. Holding the handle's own return value would
		// alias the very buffer the arm is about to mutate on a handle that leaks it, so the comparison
		// below would be against itself and could never fail — green for the one implementation the arm
		// exists to catch.
		var first = prepared.GetCanonicalWireBytes().ToArray();
		if (first.Length == 0)
		{
			throw new TestFixtureAssertionException(
				"The canonical wire representation is empty, so it cannot be the complete versioned encoding of the "
				+ "submission and nothing it is compared against can distinguish two submissions.");
		}

		var handedOut = prepared.GetCanonicalWireBytes();
		handedOut[0] ^= 0xFF;

		if (!prepared.GetCanonicalWireBytes().SequenceEqual(first))
		{
			throw new TestFixtureAssertionException(
				"Mutating the array returned by GetCanonicalWireBytes changed the handle's own canonical representation, "
				+ "so the handle hands out its private buffer rather than a caller-owned copy.");
		}
	}

	/// <summary>
	/// Verifies two deadlines over one message are two distinct canonical identities.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// This is the arm that makes the evidence arms mean anything. The contract states the deadline
	/// participates in canonical identity; if it does not, a provider comparing a retained receipt against
	/// a re-prepared submission cannot tell a genuine retry of the same submission from a fresh submission
	/// that merely reuses the identity, so "evidence matched this submission" degrades to "something was
	/// once accepted under this key".
	/// </remarks>
	public virtual async Task PreparedSubmission_ShouldGiveTwoDeadlinesTwoCanonicalIdentities()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		var preparer = GetPreparer(store);
		var first = DateTimeOffset.UtcNow.AddHours(1);

		// ONE message instance, prepared twice. Two instances would differ in their own creation instant,
		// which lands in the canonical encoding — so the arm would pass on that difference and could not
		// detect a provider that leaves the deadline out of identity entirely.
		var message = CreateTestMessage(GenerateMessageId());

		var earlier = await preparer
			.PrepareMessageAsync(message, first, CancellationToken.None)
			.ConfigureAwait(false);
		var later = await preparer
			.PrepareMessageAsync(message, first.AddHours(1), CancellationToken.None)
			.ConfigureAwait(false);

		if (earlier.GetCanonicalWireBytes().SequenceEqual(later.GetCanonicalWireBytes()))
		{
			throw new TestFixtureAssertionException(
				"Two submissions of the same message under two different admission deadlines produced identical "
				+ "canonical representations, so the deadline does not participate in submission identity and a "
				+ "receipt comparison cannot distinguish a retry from a new submission reusing the identity.");
		}
	}

	// ---------- W1 and W2: provider-authorized atomic admission, reported from evidence ----------

	/// <summary>
	/// Verifies a submission is accepted once and a retry of the same handle is recognised.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// Both halves are load-bearing. The first is liveness: a store that accepted nothing would satisfy
	/// every safety arm in this kit, so the permitted submission must actually reach the store's unsent
	/// set. The second is W2: retrying the retained handle must report acceptance <em>and</em> leave one
	/// row, not two.
	/// </para>
	/// </remarks>
	public virtual async Task Stage_ShouldAcceptOnceAndRecogniseTheRetriedSubmission()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		var messageId = GenerateMessageId();

		var prepared = await GetPreparer(store)
			.PrepareMessageAsync(CreateTestMessage(messageId), DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None)
			.ConfigureAwait(false);

		var accepted = await prepared.StageAsync(CancellationToken.None).ConfigureAwait(false);
		if (accepted != OutboxStageResult.Staged)
		{
			throw new TestFixtureAssertionException(
				$"A fresh submission with an unexpired deadline reported {accepted} instead of Staged. Nothing in this "
				+ "kit's safety arms can detect a store that accepts nothing, so this is the arm that does.");
		}

		var retried = await prepared.StageAsync(CancellationToken.None).ConfigureAwait(false);
		if (retried != OutboxStageResult.AlreadyStaged)
		{
			throw new TestFixtureAssertionException(
				$"Retrying the retained handle for an accepted submission reported {retried} instead of AlreadyStaged. "
				+ "The receipt matches this exact submission, so acceptance is established by retained evidence and the "
				+ "caller must be told it is done rather than left to reconcile.");
		}

		var rows = await CountUnsentAsync(store, messageId).ConfigureAwait(false);
		if (rows != 1)
		{
			throw new TestFixtureAssertionException(
				$"The store holds {rows} unsent rows for identity '{messageId}' after one acceptance and one retry; it "
				+ "must hold exactly one. Zero means the accepted submission was lost; more than one means the retry "
				+ "inserted again behind a receipt that already existed.");
		}
	}

	/// <summary>
	/// Verifies an admission whose deadline has already passed is refused without inserting.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// The deadline is fixed at preparation and adjudicated against the <em>provider's</em> time. This arm
	/// uses a deadline in the distant past, so it needs no control over the provider's clock: any
	/// authoritative clock has passed it.
	/// </para>
	/// <para>
	/// The no-insert half is the one that matters. A store that reports refusal and inserts anyway has
	/// published a message no caller believes was published, and nothing downstream ever learns otherwise.
	/// </para>
	/// </remarks>
	public virtual async Task Stage_PastTheAdmissionDeadline_ShouldRefuseWithoutInserting()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		var messageId = GenerateMessageId();

		var prepared = await GetPreparer(store)
			.PrepareMessageAsync(CreateTestMessage(messageId), new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), CancellationToken.None)
			.ConfigureAwait(false);

		var refused = await prepared.StageAsync(CancellationToken.None).ConfigureAwait(false);
		if (refused != OutboxStageResult.AdmissionExpired)
		{
			throw new TestFixtureAssertionException(
				$"A submission whose admission deadline passed long ago reported {refused} instead of AdmissionExpired. "
				+ "Admission is authorized by the provider's own clock, and an expired deadline with no retained "
				+ "evidence can never authorize a new insert.");
		}

		var rows = await CountUnsentAsync(store, messageId).ConfigureAwait(false);
		if (rows != 0)
		{
			throw new TestFixtureAssertionException(
				$"The store holds {rows} unsent rows for identity '{messageId}' after refusing its admission as expired. "
				+ "A refused admission must insert nothing: a row the caller was told was refused is a message nobody "
				+ "downstream can learn about.");
		}
	}

	/// <summary>
	/// Verifies concurrent attempts on one submission insert exactly one row.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// This binds the atomic step: one conditional write of the message rows together with the receipt.
	/// The assertions are deliberately about <em>state</em> and about the accepting outcome only — at most
	/// one attempt may report acceptance of a fresh insert, and the store must end with exactly one row.
	/// </para>
	/// <para>
	/// A refusing attempt's outcome value is <b>not</b> asserted. The contract constrains state and
	/// assigns no mapping from a provider's own conflict, abort or collision condition to an outcome, so a
	/// conformant provider may answer differently there; an exception from a losing attempt is likewise
	/// tolerated, because a substrate that aborts a transaction deterministically has written nothing.
	/// What may not differ is the number of rows.
	/// </para>
	/// <para>
	/// <b>THE LIMIT OF THIS ARM, STATED BECAUSE A READER WOULD OTHERWISE TAKE IT FOR THE PROOF OF
	/// ATOMICITY.</b> Where the message estate and the receipt estate each have one enforcing key, the
	/// "exactly one row" property is guaranteed by those keys and not by the conditional write, so
	/// removing the serialization from the preparation seam does not change the row count — it changes
	/// which outcome a losing attempt is told, and that is the thing this contract leaves unassigned.
	/// Measured on both shipped providers: removing the in-memory store's mutual exclusion entirely, and
	/// separately removing the relational store's key-range lock, left this arm green under 32
	/// simultaneously released attempts, because a keyed insert refuses the duplicate either way. The
	/// mutations that DO redden it are the ones that lose the submission, and those redden
	/// <c>Stage_ShouldAcceptOnceAndRecogniseTheRetriedSubmission</c> as well.
	/// </para>
	/// <para>
	/// So read this as a stress arm over the state invariant, valuable where a provider's receipt and
	/// message estates do <em>not</em> share one enforcing key — a document store, or a substrate whose
	/// conflict detection is optimistic rather than lock-based — and not as evidence that the conditional
	/// write is atomic. The atomicity a store-side kit can actually bind is the pairing in
	/// <c>Stage_ShouldAcceptOnceAndRecogniseTheRetriedSubmission</c> and
	/// <c>Stage_PastTheAdmissionDeadline_ShouldRefuseWithoutInserting</c>: after acceptance both the row
	/// and its receipt exist, and after refusal neither does.
	/// </para>
	/// </remarks>
	public virtual async Task Stage_ConcurrentAttemptsOnOneSubmission_ShouldInsertExactlyOneRow()
	{
		const int Attempts = 32;

		var store = await CreateStoreAsync().ConfigureAwait(false);
		var messageId = GenerateMessageId();

		var prepared = await GetPreparer(store)
			.PrepareMessageAsync(CreateTestMessage(messageId), DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None)
			.ConfigureAwait(false);

		// Every attempt is parked on one gate and released together, each on its own DEDICATED thread.
		// Starting the attempts and awaiting them is NOT enough: a provider whose staging completes
		// synchronously runs each attempt to completion as it is started, so the attempts never overlap
		// and the arm cannot observe a missing atomic step at all.
		//
		// LongRunning rather than a pool thread, and that is not a lint workaround. The thread pool
		// injects threads gradually, so parking this many attempts on pool threads lets the POOL decide
		// how many are running when the gate opens -- the barrier then serialises against the injection
		// rate instead of releasing a real crowd. LongRunning asks for a thread per attempt, so the gate
		// opens on all of them. Unwrap() is required because an async delegate here yields a Task<Task<T>>.
		using var release = new SemaphoreSlim(0, Attempts);
		using var arrived = new CountdownEvent(Attempts);

		var attempts = Enumerable.Range(0, Attempts).Select(attempt => Task.Factory.StartNew(
			async () =>
			{
				_ = attempt;
				_ = arrived.Signal();
				await release.WaitAsync(CancellationToken.None).ConfigureAwait(false);
				try
				{
					return await prepared.StageAsync(CancellationToken.None).ConfigureAwait(false);
				}
				catch (Exception)
				{
					// A losing attempt may fault: a deterministically aborted transaction has written
					// nothing, and the row count below is what establishes that. Only an outcome that
					// CLAIMS something is asserted on.
					return (OutboxStageResult?)null;
				}
			},
			CancellationToken.None,
			TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
			TaskScheduler.Default).Unwrap()).ToArray();

		arrived.Wait();
		release.Release(Attempts);

		var outcomes = await Task.WhenAll(attempts).ConfigureAwait(false);

		var staged = outcomes.Count(outcome => outcome == OutboxStageResult.Staged);
		if (staged > 1)
		{
			throw new TestFixtureAssertionException(
				$"{staged} of {Attempts} concurrent attempts on one submission each reported Staged. At most one "
				+ "conditional write can be accepted while a receipt for the key exists, so a second Staged means the "
				+ "admission and the insert are not one atomic step.");
		}

		var acknowledged = outcomes.Count(outcome =>
			outcome is OutboxStageResult.Staged or OutboxStageResult.AlreadyStaged);
		if (acknowledged == 0)
		{
			throw new TestFixtureAssertionException(
				$"None of {Attempts} concurrent attempts on one submission reported acceptance. A store that refuses "
				+ "every concurrent attempt satisfies the at-most-one property by doing nothing, which is why this "
				+ "liveness half is asserted alongside it.");
		}

		var rows = await CountUnsentAsync(store, messageId).ConfigureAwait(false);
		if (rows != 1)
		{
			throw new TestFixtureAssertionException(
				$"The store holds {rows} unsent rows for identity '{messageId}' after {Attempts} concurrent attempts on "
				+ "one submission; it must hold exactly one.");
		}
	}

	/// <summary>
	/// Verifies a different submission on a retained identity is not reported as accepted.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// This is the sharpest W2 arm, and it carries W4's ordering with it. The second submission differs
	/// from the accepted one only in its admission deadline, so a provider that reports acceptance here is
	/// inferring it from the retained <em>identity</em> rather than reading evidence that matches the
	/// submission in hand — and a caller told "already staged" stops reconciling a submission that was
	/// never accepted.
	/// </para>
	/// <para>
	/// The arm asserts what the submission must <em>not</em> be told — neither Staged nor AlreadyStaged —
	/// and that the store still holds exactly one row. It does not assert which refusing outcome is
	/// returned, because the contract does not say.
	/// </para>
	/// </remarks>
	public virtual async Task Stage_ADifferentSubmissionOnARetainedIdentity_ShouldNotReportAcceptance()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		var preparer = GetPreparer(store);
		var messageId = GenerateMessageId();
		var deadline = DateTimeOffset.UtcNow.AddHours(1);

		// ONE message instance for both submissions, so the deadline is the ONLY thing that differs. Two
		// instances would also differ in their creation instant, and the arm would then be satisfied by
		// that rather than by the deadline the contract says is part of identity.
		var message = CreateTestMessage(messageId);

		var accepted = await preparer
			.PrepareMessageAsync(message, deadline, CancellationToken.None)
			.ConfigureAwait(false);
		var first = await accepted.StageAsync(CancellationToken.None).ConfigureAwait(false);
		if (first != OutboxStageResult.Staged)
		{
			throw new TestFixtureAssertionException(
				$"This arm needs an accepted submission to retain evidence for, and staging it reported {first} instead "
				+ "of Staged, so the state the arm discriminates against was never constructed.");
		}

		var different = await preparer
			.PrepareMessageAsync(message, deadline.AddHours(1), CancellationToken.None)
			.ConfigureAwait(false);

		var reported = await different.StageAsync(CancellationToken.None).ConfigureAwait(false);
		if (reported is OutboxStageResult.Staged or OutboxStageResult.AlreadyStaged)
		{
			throw new TestFixtureAssertionException(
				$"A submission that differs from the accepted one reported {reported} on a retained identity. Staged "
				+ "would mean a second row behind an existing receipt; AlreadyStaged would mean acceptance inferred from "
				+ "the identity rather than read from evidence matching this submission.");
		}

		var rows = await CountUnsentAsync(store, messageId).ConfigureAwait(false);
		if (rows != 1)
		{
			throw new TestFixtureAssertionException(
				$"The store holds {rows} unsent rows for identity '{messageId}' after one accepted submission and one "
				+ "refused different submission on the same identity; it must hold exactly one.");
		}
	}
}
