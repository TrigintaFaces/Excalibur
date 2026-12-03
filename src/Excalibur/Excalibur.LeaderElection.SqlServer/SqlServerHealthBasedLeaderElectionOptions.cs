// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.ComponentModel.DataAnnotations;

namespace Excalibur.LeaderElection.SqlServer;

/// <summary>
/// Configuration options for the SQL Server health-based leader election.
/// </summary>
public sealed class SqlServerHealthBasedLeaderElectionOptions
{
	/// <summary>
	/// Gets or sets the SQL Server connection string the election uses to acquire and renew the lock.
	/// </summary>
	/// <value>The connection string. Required; has no default.</value>
	[Required]
	public string ConnectionString { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the lock resource name passed to <c>sp_getapplock</c> to scope the election.
	/// </summary>
	/// <value>The lock resource name. Required; has no default.</value>
	[Required]
	public string LockResource { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the schema name for the health tracking table.
	/// </summary>
	/// <value>Defaults to <c>"dbo"</c>.</value>
	[Required]
	public string SchemaName { get; set; } = "dbo";

	/// <summary>
	/// Gets or sets the table name for candidate health tracking.
	/// </summary>
	/// <value>Defaults to <c>"LeaderElectionHealth"</c>.</value>
	[Required]
	public string TableName { get; set; } = "LeaderElectionHealth";

	/// <summary>
	/// Gets or sets a value indicating whether to automatically create the health table.
	/// </summary>
	/// <value>Defaults to <see langword="true"/>.</value>
	public bool AutoCreateTable { get; set; } = true;

	/// <summary>
	/// Gets or sets a value indicating whether the leader should step down when unhealthy.
	/// </summary>
	/// <remarks>
	/// When enabled, a leader that reports itself unhealthy releases leadership and stops competing until it next
	/// reports healthy. A candidate that is not the leader when it reports unhealthy keeps competing.
	/// </remarks>
	/// <value>Defaults to <see langword="true"/>.</value>
	public bool StepDownWhenUnhealthy { get; set; } = true;

	/// <summary>
	/// Gets or sets the health data expiration in seconds.
	/// </summary>
	/// <remarks>
	/// Candidate health records older than this value are considered stale.
	/// </remarks>
	/// <value>Defaults to <c>60</c> seconds.</value>
	[Range(5, 3600)]
	public int HealthExpirationSeconds { get; set; } = 60;

	/// <summary>
	/// Gets or sets the command timeout in seconds.
	/// </summary>
	/// <value>Defaults to <c>5</c> seconds.</value>
	[Range(1, 300)]
	public int CommandTimeoutSeconds { get; set; } = 5;
}
