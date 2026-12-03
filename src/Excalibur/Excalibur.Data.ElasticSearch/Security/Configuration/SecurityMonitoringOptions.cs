// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Data.ElasticSearch.Security;

/// <summary>
/// Configures security monitoring, threat detection, and alerting.
/// </summary>
public sealed class SecurityMonitoringOptions
{
	/// <summary>
	/// Gets a value indicating whether security monitoring is enabled.
	/// </summary>
	/// <value> True to enable real-time security monitoring, false otherwise. </value>
	public bool Enabled { get; init; } = true;

	/// <summary>
	/// Gets a value indicating whether automated responses to threats are enabled.
	/// </summary>
	/// <value> True to enable automated threat response, false otherwise. </value>
	public bool AutomatedResponseEnabled { get; init; }

	/// <summary>
	/// Gets the monitoring interval.
	/// </summary>
	/// <value> The time interval between monitoring checks. </value>
	public TimeSpan MonitoringInterval { get; init; } = TimeSpan.FromMinutes(5);

	/// <summary>
	/// Gets the failed login threshold.
	/// </summary>
	/// <value> The number of failed login attempts before triggering an alert. </value>
	public int FailedLoginThreshold { get; init; } = 5;

	/// <summary>
	/// Gets a value indicating whether to store alerts in Elasticsearch.
	/// </summary>
	/// <value> True to store generated alerts in Elasticsearch, false otherwise. </value>
	public bool StoreAlertsInElasticsearch { get; init; } = true;

	/// <summary>
	/// Gets how long a claim on a security alert is honoured before another pass may claim the alert again.
	/// </summary>
	/// <value>
	/// The lease, a whole number of seconds of at least one. The default is five minutes. It must be longer than
	/// the longest time an automated response takes: a host still running a response when its lease runs out can
	/// be joined by a second host running the same response.
	/// </value>
	public TimeSpan AlertClaimLeaseDuration { get; init; } = TimeSpan.FromMinutes(5);

	/// <summary>
	/// Gets how long a stored failed sign-in is kept before the monitoring loop deletes it.
	/// </summary>
	/// <value>
	/// The retention period, a whole number of seconds of at least one. The default is 30 days, which is the
	/// window failed sign-ins are counted over; a shorter period shortens that window to what is still stored.
	/// </value>
	public TimeSpan SignInRetentionPeriod { get; init; } = TimeSpan.FromDays(30);

	/// <summary>
	/// Gets the names of the indices the monitor stores its documents in and reads them from.
	/// </summary>
	/// <value> The index names. The default derives every name from the prefix <c>excalibur-security</c>. </value>
	public SecurityMonitoringIndexOptions Indices { get; init; } = new();
}
