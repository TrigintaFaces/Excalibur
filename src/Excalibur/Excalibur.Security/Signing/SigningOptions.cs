// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.ComponentModel.DataAnnotations;

namespace Excalibur.Security;

/// <summary>
/// Configuration options for message signing.
/// </summary>
public sealed partial class SigningOptions
{
	/// <summary>
	/// Gets or sets a value indicating whether signing is enabled.
	/// </summary>
	/// <value>
	/// <see langword="true"/> if signing is enabled; otherwise, <see langword="false"/>. The default is <see langword="true"/>.
	/// </value>
	public bool Enabled { get; set; } = true;

	/// <summary>
	/// Gets or sets the default signing algorithm.
	/// </summary>
	/// <value>
	/// The default <see cref="SigningAlgorithm"/> to use for signing. The default is <see cref="SigningAlgorithm.HMACSHA256"/>.
	/// </value>
	public SigningAlgorithm DefaultAlgorithm { get; set; } = SigningAlgorithm.HMACSHA256;

	/// <summary>
	/// Gets or sets the default key identifier.
	/// </summary>
	/// <value>
	/// The default key identifier, or <see langword="null"/> if no default key is specified.
	/// </value>
	public string? DefaultKeyId { get; set; }

	/// <summary>
	/// Gets or sets the replay window, in minutes: how far a received signature's signing time may be from
	/// the receiver's clock, in either direction, and still be accepted.
	/// </summary>
	/// <value>
	/// The window in minutes. The default is 5 minutes.
	/// </value>
	/// <remarks>
	/// A received signature outside the window is refused. Inside it, a signature the process has already
	/// accepted is not handled a second time. Set it no smaller than the clock skew between senders and
	/// receivers, and no smaller than the longest time a message can wait in a transport before it is
	/// received: a message older than the window when it arrives is refused, permanently.
	/// </remarks>
	[Range(1, int.MaxValue)]
	public int MaxSignatureAgeMinutes { get; set; } = 5;

	/// <summary>
	/// Gets or sets how long a received message's claim on its signature lasts while its handler runs.
	/// </summary>
	/// <value>The claim lease. The default is 1 minute.</value>
	/// <remarks>
	/// While a claim is held, another copy of the same signed message is answered as in flight with a
	/// non-success result, so the transport redelivers it later. A claim whose holder never finishes (a crash)
	/// lapses after this lease, and a redelivery inside the replay window is then handled. Once a handler
	/// succeeds, the claim becomes a consumed mark that lasts for the rest of the replay window. Set it longer
	/// than a handler normally takes: a handler still running when its lease lapses can be run a second time
	/// by a redelivery. It must be positive and no longer than <see cref="MaxSignatureAgeMinutes"/>.
	/// </remarks>
	public TimeSpan ReplayClaimLease { get; set; } = TimeSpan.FromMinutes(1);

	/// <summary>
	/// Gets or sets the bound on clock skew between any receiver and the replay store.
	/// </summary>
	/// <value>The bound. The default is 1 minute.</value>
	/// <remarks>
	/// A consumed mark is kept until the signing time plus <see cref="MaxSignatureAgeMinutes"/> plus this bound,
	/// measured on the store's clock, so it outlives every instant at which a receiver whose clock is this far
	/// behind could still accept the signature. A receiver further out of step than this can accept a replay
	/// after the mark has expired. It must be at least one second.
	/// </remarks>
	public TimeSpan ReplayClockSkew { get; set; } = TimeSpan.FromMinutes(1);

	/// <summary>
	/// Gets or sets the key rotation interval in days.
	/// </summary>
	/// <value>
	/// The key rotation interval in days. The default is 30 days.
	/// </value>
	[Range(1, int.MaxValue)]
	public int KeyRotationIntervalDays { get; set; } = 30;

	/// <summary>
	/// Gets the per-tenant signing algorithm overrides.
	/// When a tenant ID is present in the message context and has an entry in this dictionary,
	/// the tenant-specific algorithm is used instead of <see cref="DefaultAlgorithm"/>.
	/// </summary>
	/// <value>
	/// A dictionary mapping tenant IDs to their signing algorithms. Empty by default.
	/// </value>
	public Dictionary<string, SigningAlgorithm> TenantAlgorithms { get; } = new(StringComparer.Ordinal);
}
