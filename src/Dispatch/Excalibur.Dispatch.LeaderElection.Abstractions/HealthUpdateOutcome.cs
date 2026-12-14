// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch.LeaderElection;

/// <summary>
/// Describes what a health report actually did, so a caller can tell a published record from a declined one.
/// </summary>
/// <remarks>
/// <para>
/// A health report can be declined for reasons that are not failures: the candidate may not be participating, or
/// the provider may require leadership to publish. Without an outcome, "declined" and "published" are the same
/// observation, and nothing downstream ever learns which happened.
/// </para>
/// <para>
/// A store or transport failure is <em>not</em> a member of this enum. It stays an exception, because the caller's
/// response differs in kind — retry, backoff, alert — and an exception carries the reason where an enum member
/// would discard it.
/// </para>
/// </remarks>
public enum HealthUpdateOutcome
{
	/// <summary>
	/// No outcome was reported. This value never indicates success.
	/// </summary>
	/// <remarks>
	/// Present deliberately as the zero value, because the carrier is a returned value and so the default is
	/// reachable — through a test double returning <c>Task.FromResult(default)</c>, an uninitialised field, or a
	/// cancelled continuation. If zero read as success, the first lazily-written test double would report a durable
	/// health record that never existed, rebuilding the defect this type exists to remove. Treat it as "nobody
	/// reported", never as "applied".
	/// </remarks>
	Unknown = 0,

	/// <summary>
	/// The health report was published and is observable by the candidates this provider can observe.
	/// </summary>
	/// <remarks>
	/// Test for this member BY NAME. Deciding success by excluding the known refusals means every member added
	/// later begins life as a false success.
	/// </remarks>
	Applied,

	/// <summary>
	/// The candidate is not participating in the election, so there was nothing to publish health against.
	/// </summary>
	/// <remarks>
	/// Covers never-started, stopped and disposed alike. These are deliberately one member: no caller acts
	/// differently between them, and at least one provider physically cannot distinguish them — its state check and
	/// its disposal check are one branch. A member no provider can produce reliably is a forced guess.
	/// </remarks>
	NotParticipating,

	/// <summary>
	/// The candidate is participating but does not hold leadership, and this provider can only publish health as the leader.
	/// </summary>
	/// <remarks>
	/// This is a provider capability limit, not a fault. Where health lives inside the leadership record itself,
	/// writing it requires ownership proof, so a healthy competing follower cannot publish at all. A caller that
	/// reads the fleet to decide whether to drain should treat its own health as unobservable on such a provider
	/// rather than assume it was recorded.
	/// </remarks>
	NotLeader,
}
