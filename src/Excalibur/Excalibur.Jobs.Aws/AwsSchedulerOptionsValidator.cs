// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Options;

namespace Excalibur.Jobs.Aws;

/// <summary>Validates <see cref="AwsSchedulerOptions"/> at startup. Reflection-free (AOT-safe).</summary>
internal sealed class AwsSchedulerOptionsValidator : IValidateOptions<AwsSchedulerOptions>
{
	/// <inheritdoc/>
	public ValidateOptionsResult Validate(string? name, AwsSchedulerOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		var failures = new List<string>();

		if (string.IsNullOrWhiteSpace(options.TargetArn))
		{
			failures.Add($"{nameof(AwsSchedulerOptions.TargetArn)} is required.");
		}

		if (string.IsNullOrWhiteSpace(options.ExecutionRoleArn))
		{
			failures.Add($"{nameof(AwsSchedulerOptions.ExecutionRoleArn)} is required.");
		}

		if (string.IsNullOrWhiteSpace(options.TimeZone))
		{
			failures.Add($"{nameof(AwsSchedulerOptions.TimeZone)} is required.");
		}

		if (string.IsNullOrWhiteSpace(options.ScheduleGroup))
		{
			failures.Add($"{nameof(AwsSchedulerOptions.ScheduleGroup)} is required.");
		}

		// The service's own limits for a schedule's retry policy. Checked here because both values are now sent
		// on every schedule, so one outside the range would otherwise fail on the first job scheduled.
		if (options.MaximumEventAgeInSeconds is < 60 or > 86400)
		{
			failures.Add($"{nameof(AwsSchedulerOptions.MaximumEventAgeInSeconds)} must be between 60 and 86400.");
		}

		if (options.RetryPolicyMaximumRetryAttempts is < 0 or > 185)
		{
			failures.Add($"{nameof(AwsSchedulerOptions.RetryPolicyMaximumRetryAttempts)} must be between 0 and 185.");
		}

		return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
	}
}
