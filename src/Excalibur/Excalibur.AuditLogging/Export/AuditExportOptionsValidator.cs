// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Options;

namespace Excalibur.AuditLogging;

/// <summary>
/// AOT-safe validator for <see cref="AuditExportOptions"/>.
/// </summary>
internal sealed class AuditExportOptionsValidator : IValidateOptions<AuditExportOptions>
{
	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, AuditExportOptions options)
	{
		var failures = new List<string>();
		if (options.TableName is not null
			&& (options.TableName.Length == 0 || !options.TableName.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')))
		{
			failures.Add($"{nameof(options.TableName)} must be a plain identifier (letters, digits, underscore).");
		}

		if (options.MaxAttempts < 1)
		{
			failures.Add($"{nameof(options.MaxAttempts)} must be at least 1.");
		}

		if (options.BatchSize < 1)
		{
			failures.Add($"{nameof(options.BatchSize)} must be at least 1.");
		}

		if (options.PollingInterval <= TimeSpan.Zero)
		{
			failures.Add($"{nameof(options.PollingInterval)} must be positive.");
		}

		// Zero would make a failed intent due again at once, spending every attempt within one outage.
		if (options.RetryBaseDelay <= TimeSpan.Zero)
		{
			failures.Add($"{nameof(options.RetryBaseDelay)} must be positive.");
		}

		if (options.LeaseDuration <= TimeSpan.Zero || options.LeaseDuration.TotalMilliseconds > int.MaxValue)
		{
			failures.Add($"{nameof(options.LeaseDuration)} must be positive and under 24 days.");
		}

		return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
	}
}
