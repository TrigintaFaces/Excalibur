// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Dispatch.Resilience;

/// <summary>
/// The rate-limiting algorithm a limiter applies.
/// </summary>
/// <remarks>
/// <para>
/// THE SINGLE DEFINITION FOR THE WHOLE FRAMEWORK, and it lives in the lowest package so every layer
/// above can name the same value. Two enums previously described these algorithms with DIFFERENT NUMERIC
/// ASSIGNMENTS — one starting at <c>TokenBucket = 0</c> and one at <c>Unknown = 0</c> — so a value
/// carried numerically between them selected a different algorithm with no error. Configuration binding
/// accepts a number as readily as a name, which is what made that reachable rather than theoretical.
/// </para>
/// <para>
/// <c>Unknown</c> is zero deliberately, and it is the reason this numbering was the one kept. A shared
/// value type needs a state meaning "nobody chose", so that a default-constructed options object cannot
/// silently assert an algorithm its owner never selected. The BCL does the same thing for the same reason
/// — <see cref="System.Diagnostics.ActivityStatusCode" /> reserves <c>Unset = 0</c>.
/// </para>
/// <para>
/// Every member names an algorithm supplied by <c>System.Threading.RateLimiting</c>. This enum selects
/// one; it does not reimplement any of them.
/// </para>
/// </remarks>
public enum RateLimitAlgorithm
{
	/// <summary>
	/// No algorithm has been selected. A limiter must not be built from this value — it means the
	/// configuration was never supplied, which is a different fact from any particular algorithm and is
	/// the one a validator should refuse.
	/// </summary>
	Unknown = 0,

	/// <summary>
	/// Token bucket. Permits a burst up to the bucket size and then refills at a fixed rate, so it
	/// smooths traffic rather than cutting it off at a boundary.
	/// </summary>
	TokenBucket = 1,

	/// <summary>
	/// Sliding window. Counts requests across a window that moves continuously, so it has no boundary a
	/// caller can exploit by timing a burst across it.
	/// </summary>
	SlidingWindow = 2,

	/// <summary>
	/// Fixed window. Counts requests per discrete interval and resets at each boundary — the cheapest
	/// option, and the one that permits a double-rate burst spanning a boundary.
	/// </summary>
	FixedWindow = 3,

	/// <summary>
	/// Concurrency. Limits how many operations run at once rather than how many start per interval, so
	/// it bounds in-flight work instead of arrival rate.
	/// </summary>
	Concurrency = 4,
}
