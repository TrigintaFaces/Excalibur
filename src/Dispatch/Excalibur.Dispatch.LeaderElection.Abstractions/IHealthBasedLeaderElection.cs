// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch.LeaderElection;

/// <summary>
/// Provides leader election capabilities with health checks.
/// </summary>
public interface IHealthBasedLeaderElection : ILeaderElection
{
	/// <summary>
	/// Updates the health status of this candidate.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Reporting <see langword="false"/> can surrender leadership: a provider configured to step down when unhealthy
	/// releases it and suspends this candidate. The suspension ends at the next report of <see langword="true"/>,
	/// when the candidate competes again; starting the election again does not end it. Stopping the election ends
	/// the candidacy, and a later healthy report does not restart it.
	/// </para>
	/// <para>
	/// A report can be declined without anything having gone wrong — the candidate may not be participating, or the
	/// provider may be able to publish health only as the leader. The returned outcome is how the caller tells a
	/// published record from a declined one; a store or transport failure throws instead, because the caller's
	/// response differs in kind and an exception carries the reason.
	/// </para>
	/// </remarks>
	/// <param name="isHealthy"> Whether the candidate is healthy. </param>
	/// <param name="metadata"> Optional health metadata. The provider copies what it needs and does not retain the instance. </param>
	/// <param name="cancellationToken"> Cancellation token. </param>
	/// <returns>
	/// What the report did. Test for <see cref="HealthUpdateOutcome.Applied"/> by name — never by excluding the
	/// refusals, or a member added later begins life as a false success.
	/// </returns>
	Task<HealthUpdateOutcome> UpdateHealthAsync(bool isHealthy, IReadOnlyDictionary<string, string>? metadata, CancellationToken cancellationToken);

	/// <summary>
	/// Gets the health status of the candidates whose health this provider can observe.
	/// </summary>
	/// <remarks>
	/// Deliberately narrower than "all candidates". Where a provider stores health inside the leadership record,
	/// only a candidate that has held leadership can have published any, so a healthy competing follower is absent
	/// from this result — including when the caller IS that follower. A caller that reads the fleet to decide
	/// whether to drain must treat an absent candidate as unobservable, never as unhealthy or absent from the
	/// election. Check the outcome of your own <see cref="UpdateHealthAsync"/> call to learn whether this provider
	/// could publish your health at all.
	/// </remarks>
	/// <param name="cancellationToken"> Cancellation token. </param>
	/// <returns> Health status of the observable candidates. </returns>
	Task<IEnumerable<CandidateHealth>> GetCandidateHealthAsync(CancellationToken cancellationToken);
}
