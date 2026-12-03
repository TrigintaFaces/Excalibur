// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;

namespace Excalibur.EventSourcing.Erasure;

/// <summary>
/// Answers, <b>before</b> an erasure runs, which registered projections it will not clear.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists as a separate question.</b> Erasure is whole-aggregate and irreversible: by the time
/// the result names a read model it could not clear, the event rows are tombstoned and the data subject's
/// key is destroyed. Nothing about that can be undone, and nothing about it was avoidable at that point.
/// The residue, however, is knowable in advance — which projections a key cannot be replayed into is a
/// property of what you <i>registered</i>, not of the subject being erased — so a controller can learn it
/// while the decision is still open.
/// </para>
/// <para>
/// <b>It answers the same question the erasure result answers, from the same computation.</b> A pre-flight
/// that could disagree with the execution would be worse than none, because a consumer uses it to decide
/// whether to proceed with an irreversible operation. The names this returns are the names the erasure
/// result will carry, including the case where it returns nothing because a consumer's own contributor has
/// taken responsibility for projections.
/// </para>
/// <para>
/// <b>What it does NOT do.</b> It is a report, not a gate: it refuses nothing and changes no behaviour. An
/// erasure with an uncovered projection still runs — the framework's position is to report rather than to
/// fail, because refusing up front would mean a consumer with any keyed projection could never erase
/// anything, which is not a compliant posture under a regime that requires action. It also cannot tell you
/// WHICH ROWS of a named projection held the subject; which subjects contributed to a derived row is a
/// property of the events that produced it, not of the row, so no store can be read to recover it.
/// </para>
/// <example>
/// Ask before you submit the request, and decide with the answer in hand:
/// <code>
/// var uncovered = preflight.GetUncoveredProjections(ErasureScope.Full);
///
/// if (uncovered.Count > 0)
/// {
///     // These read models will still hold the subject after the erasure completes.
///     // Plan the rebuild, or register your own contributor, BEFORE the key is destroyed.
/// }
/// </code>
/// </example>
/// </remarks>
public interface IErasureCoveragePreflight
{
	/// <summary>
	/// Names the registered projections an erasure at <paramref name="scope"/> will not clear.
	/// </summary>
	/// <param name="scope">The scope the erasure will be requested at.</param>
	/// <returns>
	/// The projection type names, or an empty list when nothing will be left holding the subject — which
	/// covers three cases that are indistinguishable to a caller and equally fine: no projection persists a
	/// row, every persisted one is cleared per aggregate as its events are tombstoned, or your own
	/// contributor declares coverage of projections and the framework stands down.
	/// </returns>
	IReadOnlyList<string> GetUncoveredProjections(ErasureScope scope);
}
