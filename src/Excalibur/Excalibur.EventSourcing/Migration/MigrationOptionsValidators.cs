// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Migration;

/// <summary>
/// Validates <see cref="MigrationRunnerOptions"/> at startup so a misconfigured migration runner fails fast
/// instead of surfacing as a deep runtime error when migrations are executed.
/// </summary>
internal sealed class MigrationRunnerOptionsValidator : IValidateOptions<MigrationRunnerOptions>
{
	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, MigrationRunnerOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		if (options.ParallelStreams < 1)
		{
			return ValidateOptionsResult.Fail(
				$"{nameof(MigrationRunnerOptions.ParallelStreams)} must be greater than zero.");
		}

		if (options.BatchSize < 1)
		{
			return ValidateOptionsResult.Fail(
				$"{nameof(MigrationRunnerOptions.BatchSize)} must be greater than zero.");
		}

		if (options.MaxEvents < 0)
		{
			return ValidateOptionsResult.Fail(
				$"{nameof(MigrationRunnerOptions.MaxEvents)} must not be negative (0 means no limit).");
		}

		return ValidateOptionsResult.Success;
	}
}
