// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Options;

namespace Excalibur.Security;

/// <summary>
/// AOT-safe validator for <see cref="SigningOptions"/>.
/// Replaces DataAnnotations validation with explicit checks.
/// </summary>
internal sealed class SigningOptionsValidator : IValidateOptions<SigningOptions>
{
	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, SigningOptions options)
	{
		var failures = new List<string>();

		if (options.MaxSignatureAgeMinutes < 1)
		{
			failures.Add($"{nameof(options.MaxSignatureAgeMinutes)} must be at least 1.");
		}

		if (options.ReplayClaimLease <= TimeSpan.Zero ||
			options.ReplayClaimLease > TimeSpan.FromMinutes(options.MaxSignatureAgeMinutes))
		{
			failures.Add($"{nameof(options.ReplayClaimLease)} must be positive and no longer than {nameof(options.MaxSignatureAgeMinutes)}.");
		}

		if (options.ReplayClockSkew < TimeSpan.FromSeconds(1))
		{
			failures.Add($"{nameof(options.ReplayClockSkew)} must be at least one second.");
		}

		if (options.KeyRotationIntervalDays < 1)
		{
			failures.Add($"{nameof(options.KeyRotationIntervalDays)} must be at least 1.");
		}

		return failures.Count > 0
			? ValidateOptionsResult.Fail(failures)
			: ValidateOptionsResult.Success;
	}
}
