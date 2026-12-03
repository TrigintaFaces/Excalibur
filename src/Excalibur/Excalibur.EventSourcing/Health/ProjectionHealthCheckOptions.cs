// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Health;

/// <summary>
/// Configuration options for <see cref="ProjectionHealthCheck"/>.
/// </summary>
internal sealed class ProjectionHealthCheckOptions
{
	/// <summary>
	/// Gets or sets the maximum lag (in events) before the async projection
	/// is considered unhealthy. Default is 1000.
	/// </summary>
	public long UnhealthyLagThreshold { get; set; } = 1000;

	/// <summary>
	/// Gets or sets the maximum lag (in events) before the async projection
	/// is considered degraded. Default is 100.
	/// </summary>
	public long DegradedLagThreshold { get; set; } = 100;

	/// <summary>
	/// Gets or sets the maximum time window for projection apply errors.
	/// If any error occurred within this window, health is degraded.
	/// Default is 5 minutes.
	/// </summary>
	public TimeSpan InlineErrorWindow { get; set; } = TimeSpan.FromMinutes(5);

	/// <summary>
	/// Gets or sets how long a contiguity gap in the global stream must persist before health is
	/// degraded. Default is 1 minute.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>This window measures PERSISTENCE, not recency, and that is the opposite of
	/// <see cref="InlineErrorWindow"/>.</b> An apply error is an event that recedes: it happened, the
	/// host moved past it, and after the window it is no longer interesting. A gap is a STATE: the read
	/// stops at the same hole every poll until the hole is filled. So this window is a floor a gap must
	/// outlast to be reported, where the error window is a ceiling after which an error is forgotten.
	/// </para>
	/// <para>
	/// <b>Why a floor is needed at all.</b> A single gap is the healthy signature of an append that was
	/// in flight when the read ran — the position exists, the read stops short of it, and the next read
	/// passes straight through. Reporting that would degrade every busy deployment and teach an operator
	/// to ignore the signal. Raise this above your polling interval if your writers commit slowly; a
	/// value below one polling interval reports normal concurrent appends as a fault.
	/// </para>
	/// </remarks>
	public TimeSpan GlobalStreamGapWindow { get; set; } = TimeSpan.FromMinutes(1);
}
