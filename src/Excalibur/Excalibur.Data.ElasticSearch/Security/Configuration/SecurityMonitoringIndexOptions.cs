// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Data.ElasticSearch.Security;

/// <summary>
/// Names the Elasticsearch index of each kind of document the security monitor stores or reads.
/// </summary>
/// <remarks>
/// The monitor addresses these indices by name on every request. The client's default index and its
/// per-type index mappings play no part, so the monitor's documents never share an index with anything
/// else the client is used for. A name left unset is derived from <see cref="Prefix"/>. The resolved
/// names must be valid Elasticsearch index names and must all differ; both are checked at start-up.
/// </remarks>
public sealed class SecurityMonitoringIndexOptions
{
	/// <summary>
	/// Gets the prefix the unset index names are derived from.
	/// </summary>
	/// <value> The prefix. The default is <c>excalibur-security</c>. </value>
	public string Prefix { get; init; } = "excalibur-security";

	/// <summary>
	/// Gets the index that holds security alerts.
	/// </summary>
	/// <value> The index name, or <see langword="null"/> for <c>{Prefix}-alerts</c>. </value>
	public string? Alerts { get; init; }

	/// <summary>
	/// Gets the index that holds detected threats.
	/// </summary>
	/// <value> The index name, or <see langword="null"/> for <c>{Prefix}-threats</c>. </value>
	public string? Threats { get; init; }

	/// <summary>
	/// Gets the index that holds the failed sign-ins the monitor stores when it analyzes them.
	/// </summary>
	/// <value> The index name, or <see langword="null"/> for <c>{Prefix}-signins</c>. </value>
	public string? SignIns { get; init; }

	/// <summary>
	/// Gets the index the risk calculation reads security events from.
	/// </summary>
	/// <value> The index name, or <see langword="null"/> for <c>{Prefix}-events</c>. </value>
	public string? SecurityEvents { get; init; }

	/// <summary>
	/// Gets the index that holds monitored security events.
	/// </summary>
	/// <value> The index name, or <see langword="null"/> for <c>{Prefix}-monitoring</c>. </value>
	public string? MonitoringEvents { get; init; }

	/// <summary>
	/// Gets the index that holds threat intelligence indicators.
	/// </summary>
	/// <value> The index name, or <see langword="null"/> for <c>{Prefix}-indicators</c>. </value>
	public string? ThreatIndicators { get; init; }

	internal string AlertIndex => Alerts ?? (Prefix + "-alerts");

	internal string ThreatIndex => Threats ?? (Prefix + "-threats");

	internal string SignInIndex => SignIns ?? (Prefix + "-signins");

	internal string SecurityEventIndex => SecurityEvents ?? (Prefix + "-events");

	internal string MonitoringEventIndex => MonitoringEvents ?? (Prefix + "-monitoring");

	internal string ThreatIndicatorIndex => ThreatIndicators ?? (Prefix + "-indicators");
}
