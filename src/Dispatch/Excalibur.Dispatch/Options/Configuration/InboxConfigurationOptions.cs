// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.ComponentModel.DataAnnotations;

namespace Excalibur.Dispatch.Options.Configuration;

/// <summary>
/// Configuration options for the inbox pattern.
/// </summary>
public sealed class InboxConfigurationOptions
{
	/// <summary>
	/// Gets or sets a value indicating whether inbox processing is enabled. When true, uses full inbox mode with persistent storage. When
	/// false, uses light mode with in-memory deduplication.
	/// </summary>
	/// <value>The current <see cref="Enabled"/> value.</value>
	public bool Enabled { get; set; }

	/// <summary>
	/// Gets or sets the expiry time in hours for deduplication entries in light mode.
	/// </summary>
	/// <value> Default is 24 hours. </value>
	[Range(1, int.MaxValue)]
	public int DeduplicationExpiryHours { get; set; } = 24;

	/// <summary>
	/// Gets or sets a value indicating whether to automatically acknowledge messages after successful processing.
	/// </summary>
	/// <value> Default is true. </value>
	public bool AckAfterHandle { get; set; } = true;

	/// <summary>
	/// Gets or sets the maximum number of retry attempts for failed messages.
	/// </summary>
	/// <value> Default is 3. </value>
	[Range(0, int.MaxValue)]
	public int MaxRetries { get; set; } = 3;

	/// <summary>
	/// Gets or sets the delay between retry attempts in minutes.
	/// </summary>
	/// <value> Default is 5 minutes. </value>
	[Range(1, int.MaxValue)]
	public int RetryDelayMinutes { get; set; } = 5;

	/// <summary>
	/// Gets or sets the lease duration requested from a store that supports the lease protocol: once it
	/// elapses on the store's own clock, another processor may reclaim an entry whose holder crashed. Stores
	/// that offer only the claim protocol take no lease, so a crashed holder's entry stays <c>Processing</c>
	/// and its redeliveries are refused as in flight until an operator clears it.
	/// </summary>
	/// <value>Default is 5 minutes.</value>
	public TimeSpan ProcessingTimeout { get; set; } = TimeSpan.FromMinutes(5);

}
