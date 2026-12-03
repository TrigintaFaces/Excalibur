// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.ComponentModel.DataAnnotations;

using Excalibur.Dispatch.LeaderElection;

namespace Excalibur.LeaderElection.Consul;

/// <summary>
/// Configuration options for Consul-based leader election.
/// </summary>
public sealed class ConsulLeaderElectionOptions : LeaderElectionOptions
{
	/// <summary>
	/// Gets or sets the Consul server address.
	/// </summary>
	/// <value>
	/// The Consul server address.
	/// </value>
	[Required]
	public string ConsulAddress { get; set; } = "http://localhost:8500";

	/// <summary>
	/// Gets or sets the Consul datacenter.
	/// </summary>
	/// <value>
	/// The Consul datacenter.
	/// </value>
	public string? Datacenter { get; set; }

	/// <summary>
	/// Gets or sets the Consul ACL token.
	/// </summary>
	/// <value>
	/// The Consul ACL token.
	/// </value>
	public string? Token { get; set; }

	/// <summary>
	/// Gets or sets the key prefix in Consul KV store.
	/// </summary>
	/// <value>
	/// The key prefix in Consul KV store.
	/// </value>
	[Required]
	public string KeyPrefix { get; set; } = "excalibur/leader-election";

	/// <summary>
	/// Gets or sets the session TTL.
	/// </summary>
	/// <value>
	/// The session TTL.
	/// </value>
	public TimeSpan SessionTTL { get; set; } = TimeSpan.FromSeconds(30);

	/// <summary>
	/// Gets or sets the lock delay (time before lock can be reacquired after release).
	/// </summary>
	/// <value>
	/// The lock delay (time before lock can be reacquired after release). Must be zero, which disables it, or at
	/// least <c>RenewInterval</c> + <c>GracePeriod</c>, the time an invalidated holder may still believe it leads.
	/// With zero, two candidates may both believe they lead for up to <c>RenewInterval</c> + <c>GracePeriod</c>
	/// after a session invalidation; the fencing token still refuses the superseded one at a fenced resource.
	/// </value>
	public TimeSpan LockDelay { get; set; } = TimeSpan.FromSeconds(15);

	/// <summary>
	/// Gets or sets how often a follower polls Consul to learn who currently holds leadership.
	/// </summary>
	/// <value>
	/// The follower poll interval. Defaults to two seconds.
	/// </value>
	/// <remarks>
	/// <para>
	/// This governs how quickly a follower NOTICES a leadership change, and therefore how much KV traffic
	/// every follower generates. It is deliberately separate from <c> RenewInterval </c>, which governs
	/// how often the LEADER renews its own session: the two answer different questions, and a deployment
	/// that wants a long renew interval does not necessarily want slow failover detection.
	/// </para>
	/// <para>
	/// It is NOT derived from <c> RenewInterval </c>. Deriving it would change the poll rate for every
	/// consumer who has ever set a renew interval, which is a behaviour change they did not ask for; the
	/// default here reproduces the interval that was previously hard-coded, so an unset value behaves
	/// exactly as before. Raise it to reduce Consul load on a large cluster, at the cost of a slower
	/// follower reacting to a new leader.
	/// </para>
	/// </remarks>
	public TimeSpan MonitorInterval { get; set; } = TimeSpan.FromSeconds(2);

	/// <summary>
	/// Gets or sets the health check ID to use for session.
	/// </summary>
	/// <value>
	/// The health check ID to use for session.
	/// </value>
	public string? HealthCheckId { get; set; }

	/// <summary>
	/// Gets or sets the maximum number of retry attempts.
	/// </summary>
	/// <value>
	/// The maximum number of retry attempts.
	/// </value>
	[Range(0, int.MaxValue)]
	public int MaxRetryAttempts { get; set; } = 3;
}
