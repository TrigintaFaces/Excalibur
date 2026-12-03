// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Compliance;

/// <summary>
/// One data subject's mint-ledger rows as they stood at a single instant, split by whether the key behind
/// each handle is known to have been created.
/// </summary>
/// <remarks>
/// <para>
/// <b>ONE READ, ONE INSTANT, and that is why the two sets arrive together rather than from two members.</b>
/// Reading "which handles exist" and "is anything in flight" separately opens a window between them, and
/// the whole purpose of the second set is to close a window. A caller holding this value holds a coherent
/// snapshot.
/// </para>
/// <para>
/// <b>Why PendingMint has to exist at all.</b> A mint-ledger row is written BEFORE the key is created, so
/// that a crash can never leave live key material that nothing enumerates. That ordering is correct and it
/// has a consequence: between the row and the key, a write is invisible to both observables an erasure has.
/// The ledger's handle set has not changed since the erasure read it, and the key material reads absent
/// because it genuinely has not been created yet. <b>That state is observationally identical to a writer
/// that crashed between its row and its mint</b> — which is safe, and which the erasure correctly ignores.
/// The two diverge only after the erasure has signed its certificate.
/// </para>
/// <para>
/// So no amount of re-reading the handle set, and no number of probes of the key material, can separate the
/// safe case from the unsafe one. The row itself has to say which side of the mint it is on. That
/// information already exists — the write-ahead ordering creates it — and recording it is what makes the
/// distinction observable.
/// </para>
/// <para>
/// <b>CORRECTED: "observationally identical" is true of THIS TYPE and false of the STORE, and the
/// difference matters because the paragraph above was read as a property of the data.</b> A pending row
/// carries its own instant in every shipped store — <c>intent_at timestamptz NOT NULL</c> on Postgres,
/// <c>IntentAt DATETIMEOFFSET NOT NULL</c> on SQL Server, <c>IntentAt</c> on the in-memory record — and
/// both SQL schema verifiers list it among the columns they require. This snapshot projects only the
/// HANDLES, two lists of strings, so the instant is dropped on the way out. The states are therefore
/// indistinguishable to a caller holding this value, and distinguishable in the table it came from.
/// </para>
/// <para>
/// <b>What follows, and what does not.</b> An instant does not prove a crash: a pending row is a write
/// in flight OR an abandoned one, and no observable settles which. But it BOUNDS it — a pending row
/// whose intent is hours old is not a write in flight, because no write takes hours. So an age bound a
/// consumer configures can separate "in flight" from "abandoned" to any confidence they choose, and
/// doing so needs no schema change and no change to the write path: one more field here, and one
/// predicate at the reader.
/// </para>
/// <para>
/// <b>A pending row is no longer permanent, and an age bound is not what resolves it.</b> An age bound
/// alone would declare a slow writer abandoned and let it confirm afterwards. What resolves a pending row is
/// a write to the row that the writer's own confirmation competes with: a writer whose validation is
/// refused abandons its own row, and an erasure holding the subject's seal abandons every row still pending
/// (see <see cref="IErasureSubjectSealStore"/>). Those rows are reported in <see cref="Abandoned"/>. With a
/// store that presents no seal, a row whose writer died is still pending for ever and every later erasure of
/// that subject reports completed-except-concurrent-writes.
/// </para>
/// <para>
/// <b>This snapshot DETECTS a concurrent write; it does not EXCLUDE one.</b> An erasure that finds a
/// pending row reports a completed-except-concurrent-writes outcome naming the handles, which is loud and
/// recoverable, instead of signing a clean completion over personal data that is about to become readable.
/// Excluding the write is what <see cref="IErasureSubjectSealStore"/> does: an erasure that seals its data
/// subject refuses key provisioning for it while it enumerates and destroys, and lists the handles through
/// that contract instead of this one.
/// </para>
/// </remarks>
public sealed class MintLedgerSnapshot
{
	/// <summary>
	/// Initializes a new instance of the <see cref="MintLedgerSnapshot"/> class.
	/// </summary>
	/// <param name="minted">Handles whose key creation was confirmed.</param>
	/// <param name="pendingMint">Handles whose key creation was NOT confirmed.</param>
	/// <exception cref="ArgumentNullException">Thrown when either argument is <see langword="null"/>.</exception>
	public MintLedgerSnapshot(IReadOnlyList<string> minted, IReadOnlyList<string> pendingMint)
		: this(minted, pendingMint, [])
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="MintLedgerSnapshot"/> class.
	/// </summary>
	/// <param name="minted">Handles whose key creation was confirmed.</param>
	/// <param name="pendingMint">Handles whose key creation was neither confirmed nor abandoned.</param>
	/// <param name="abandoned">Handles whose intent was abandoned before its key creation was confirmed.</param>
	/// <exception cref="ArgumentNullException">Thrown when an argument is <see langword="null"/>.</exception>
	public MintLedgerSnapshot(
		IReadOnlyList<string> minted,
		IReadOnlyList<string> pendingMint,
		IReadOnlyList<string> abandoned)
	{
		Minted = minted ?? throw new ArgumentNullException(nameof(minted));
		PendingMint = pendingMint ?? throw new ArgumentNullException(nameof(pendingMint));
		Abandoned = abandoned ?? throw new ArgumentNullException(nameof(abandoned));
	}

	/// <summary>
	/// Gets the handles whose key creation was confirmed.
	/// </summary>
	/// <value>
	/// An erasure must destroy or deliberately spare every one of these before it may attest a completed
	/// erasure.
	/// </value>
	public IReadOnlyList<string> Minted { get; }

	/// <summary>
	/// Gets the handles whose row exists but whose key creation was NOT confirmed.
	/// </summary>
	/// <value>
	/// A non-empty set means an erasure cannot honestly certify: a write is in flight and its key may come
	/// into existence after the erasure finishes.
	/// </value>
	public IReadOnlyList<string> PendingMint { get; }

	/// <summary>
	/// Gets the handles whose intent was abandoned before its key creation was confirmed.
	/// </summary>
	/// <value>
	/// An abandoned intent does not hold an erasure back, and it is still a handle an erasure attempts: the
	/// key store may have created a key behind it before the intent was abandoned. No writer was told it may
	/// use that key.
	/// </value>
	public IReadOnlyList<string> Abandoned { get; }

	/// <summary>
	/// Gets every handle in this snapshot, whether or not its key creation was confirmed.
	/// </summary>
	/// <value>
	/// The union of <see cref="Minted"/>, <see cref="PendingMint"/> and <see cref="Abandoned"/> — the set an erasure ATTEMPTS to
	/// destroy. A pending handle is attempted because the key may already exist: the confirmation write can
	/// be lost while the key behind it survives, so treating a pending row as "no key" would leave exactly
	/// the handle this contract exists to reach. Destroying a handle that holds nothing is harmless — the
	/// provider answers not-found and nothing is attested from the absence.
	/// </value>
	public IEnumerable<string> All => Minted.Concat(PendingMint).Concat(Abandoned);
}
