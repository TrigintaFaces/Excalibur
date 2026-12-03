// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Options;

namespace Excalibur.Saga;

/// <summary>
/// Validates <see cref="SagaOptions"/> at startup via the <c>ValidateOnStart</c> pipeline.
/// </summary>
/// <remarks>
/// Performs cross-property constraint checks that cannot be expressed via
/// <see cref="System.ComponentModel.DataAnnotations"/> attributes alone.
/// </remarks>
public sealed class SagaOptionsValidator : IValidateOptions<SagaOptions>
{
	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, SagaOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		var failures = new List<string>();

		// MaxAttempts must be non-negative
		if (options.MaxAttempts < 0)
		{
			failures.Add($"{nameof(SagaOptions.MaxAttempts)} must be >= 0 (was {options.MaxAttempts}).");
		}

		// MaxConcurrency must be positive
		if (options.MaxConcurrency < 1)
		{
			failures.Add($"{nameof(SagaOptions.MaxConcurrency)} must be >= 1 (was {options.MaxConcurrency}).");
		}

		// DefaultTimeout must be positive
		if (options.DefaultTimeout <= TimeSpan.Zero)
		{
			failures.Add($"{nameof(SagaOptions.DefaultTimeout)} must be positive (was {options.DefaultTimeout}).");
		}

		// RetryDelay must be non-negative
		if (options.RetryDelay < TimeSpan.Zero)
		{
			failures.Add($"{nameof(SagaOptions.RetryDelay)} must be non-negative (was {options.RetryDelay}).");
		}

		// Cross-property: RetryDelay should not exceed DefaultTimeout
		if (options.MaxAttempts > 0 && options.RetryDelay >= options.DefaultTimeout)
		{
			failures.Add(
				$"{nameof(SagaOptions.RetryDelay)} ({options.RetryDelay}) must be less than " +
				$"{nameof(SagaOptions.DefaultTimeout)} ({options.DefaultTimeout}) when retries are enabled.");
		}

		// SagaRetentionPeriod must be positive
		if (options.SagaRetentionPeriod <= TimeSpan.Zero)
		{
			failures.Add($"{nameof(SagaOptions.SagaRetentionPeriod)} must be positive (was {options.SagaRetentionPeriod}).");
		}

		if (options.CompletedSagaDedupWindow <= TimeSpan.Zero)
		{
			failures.Add($"{nameof(SagaOptions.CompletedSagaDedupWindow)} must be positive (was {options.CompletedSagaDedupWindow}).");
		}

		// A purged saga leaves no tombstone, so the automatic purge must not delete a completed saga while its
		// start event can still be redelivered: that delivery would start the completed process again.
		if (options.EnableAutomaticCleanup && options.SagaRetentionPeriod < options.CompletedSagaDedupWindow)
		{
			failures.Add(
				$"{nameof(SagaOptions.SagaRetentionPeriod)} ({options.SagaRetentionPeriod}) must be at least " +
				$"{nameof(SagaOptions.CompletedSagaDedupWindow)} ({options.CompletedSagaDedupWindow}) when " +
				$"{nameof(SagaOptions.EnableAutomaticCleanup)} is true: a start event redelivered after its completed " +
				"saga is purged starts the saga again.");
		}

		// CleanupInterval must be positive when cleanup is enabled
		if (options.EnableAutomaticCleanup && options.CleanupInterval <= TimeSpan.Zero)
		{
			failures.Add(
				$"{nameof(SagaOptions.CleanupInterval)} must be positive when " +
				$"{nameof(SagaOptions.EnableAutomaticCleanup)} is true (was {options.CleanupInterval}).");
		}

		return failures.Count > 0
			? ValidateOptionsResult.Fail(failures)
			: ValidateOptionsResult.Success;
	}
}
