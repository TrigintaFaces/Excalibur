// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.ComponentModel.DataAnnotations;

namespace Excalibur.Compliance.KeyRotation;

/// <summary>
/// Retry configuration for key rotation operations.
/// </summary>
public sealed class KeyRotationRetryOptions
{
	/// <summary>
	/// Gets or sets a value indicating whether automatic rotation retries a key whose rotation failed.
	/// </summary>
	/// <value>
	/// <see langword="true"/> by default. When <see langword="false"/>, a key whose rotation failed is not
	/// attempted again by automatic rotation, whatever <see cref="MaxRetryAttempts"/> says.
	/// </value>
	public bool RetryFailedRotations { get; set; } = true;

	/// <summary>
	/// Gets or sets how many times automatic rotation retries a key after its first failed attempt.
	/// </summary>
	/// <value>
	/// 3 by default, so a key is attempted at most four times. Zero means no retries.
	/// </value>
	/// <remarks>
	/// Once retries are used up the key stays overdue. Every later rotation check reports it as failed and
	/// logs it, and does not attempt it again until the process restarts or the key is rotated with
	/// <see cref="IKeyRotationScheduler.ForceRotateAsync"/>, which is never held back by this limit.
	/// </remarks>
	[Range(0, int.MaxValue)]
	public int MaxRetryAttempts { get; set; } = 3;

	/// <summary>
	/// Gets or sets the delay between retry attempts.
	/// </summary>
	public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(5);
}
