// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Compliance.Erasure;

/// <summary>
/// What the deployment-wide retention record permits this instance to do.
/// </summary>
/// <remarks>
/// <para>
/// <b>THREE OUTCOMES, BECAUSE TWO WAS THE DEFECT.</b> The gate used to answer with
/// <see langword="string"/>?: <see langword="null"/> meant proceed and anything else meant refuse with
/// this text. Two of the three things a caller needs to distinguish were therefore the same value, and
/// the one that could not be expressed at all is the one the ruled behaviour needs — "proceed no
/// further, and these are the pairs to name on the record".
/// </para>
/// <para>
/// <b>And the two refusals must NOT be collapsed, which the string shape forced.</b> A record that could
/// not be READ is a fault: transient, retried, and emphatically not a licence to destroy. A record read
/// successfully that holds declarations this instance lacks is not a fault at all — it is a known state
/// with a known residue. An implementer widening the type for the residue while keeping one refusal
/// shape would convert the unreadable-record case into a residue report, which is strictly a safety
/// regression: it would name a spare set computed from a read that FAILED.
/// </para>
/// </remarks>
internal enum RetentionViewOutcome
{
	/// <summary>The record is readable and holds nothing this instance does not hold.</summary>
	Proceed = 0,

	/// <summary>
	/// The record is readable and holds declarations this instance does not hold, so this instance may
	/// not destroy anything.
	/// </summary>
	WithholdStale = 1,

	/// <summary>
	/// The record could not be read, so containment could not be established either way.
	/// </summary>
	WithholdUnreadable = 2,
}

/// <summary>
/// The gate's answer, carrying the residue when there is one.
/// </summary>
/// <param name="Outcome">What this instance may do.</param>
/// <param name="Reason">
/// Why, in terms an operator can act on, or <see langword="null"/> for <c>Proceed</c>.
/// </param>
/// <param name="StaleTypes">
/// The aggregate types the record holds that this instance does not, ordered, and empty unless the
/// outcome is <c>WithholdStale</c>.
/// </param>
/// <remarks>
/// <para>
/// <b>The types are VALUES, not text parsed back out of the reason.</b> The reason exists for an
/// operator; the list exists for the erasure record. Smuggling the pairs through the message is the
/// shape this type was introduced to prevent, because somebody eventually parses it.
/// </para>
/// <para>
/// <b>No lawful basis is carried, deliberately.</b> The record's key is a tenant and an aggregate type
/// — a pair, with no basis and no justification in it — so this instance genuinely does not know on what
/// ground the other instance retains the type. A member for a basis here could only be filled by
/// fabricating one, and a fabricated basis on an auditor-facing record is worse than an absent one.
/// </para>
/// </remarks>
internal sealed record RetentionViewVerdict(
	RetentionViewOutcome Outcome,
	string? Reason,
	IReadOnlyList<string> StaleTypes)
{
	/// <summary>Nothing in the record contradicts this instance's view.</summary>
	internal static RetentionViewVerdict Proceed { get; } =
		new(RetentionViewOutcome.Proceed, Reason: null, StaleTypes: []);

	/// <summary>
	/// The record holds declarations this instance does not, named so the record can report them.
	/// </summary>
	/// <param name="staleTypes">The aggregate types this instance does not hold.</param>
	/// <param name="reason">Why this instance is withholding, for an operator.</param>
	/// <returns>The verdict.</returns>
	internal static RetentionViewVerdict Stale(IReadOnlyList<string> staleTypes, string reason) =>
		new(RetentionViewOutcome.WithholdStale, reason, staleTypes);

	/// <summary>
	/// The record could not be read, so nothing may be destroyed and nothing may be reported as residue.
	/// </summary>
	/// <param name="reason">Why the record could not be read.</param>
	/// <returns>The verdict.</returns>
	/// <remarks>
	/// It carries NO types, and that is the point of it being a separate outcome: a failed read yields no
	/// knowledge of what the record holds, so there is nothing honest to name.
	/// </remarks>
	internal static RetentionViewVerdict Unreadable(string reason) =>
		new(RetentionViewOutcome.WithholdUnreadable, reason, StaleTypes: []);

	/// <summary>
	/// Gets a value indicating whether this instance may proceed to destroy.
	/// </summary>
	internal bool MayProceed => Outcome == RetentionViewOutcome.Proceed;
}
