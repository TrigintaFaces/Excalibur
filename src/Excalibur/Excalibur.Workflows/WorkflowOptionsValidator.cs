// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Options;

namespace Excalibur.Workflows;

/// <summary>
/// Validates <see cref="WorkflowOptions"/> at startup.
/// </summary>
internal sealed class WorkflowOptionsValidator : IValidateOptions<WorkflowOptions>
{
    /// <inheritdoc/>
    public ValidateOptionsResult Validate(string? name, WorkflowOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.MaxReplayEvents <= 0)
        {
            return ValidateOptionsResult.Fail($"{nameof(WorkflowOptions.MaxReplayEvents)} must be greater than zero.");
        }

        if (options.LeaseDuration <= TimeSpan.Zero)
        {
            return ValidateOptionsResult.Fail($"{nameof(WorkflowOptions.LeaseDuration)} must be greater than zero.");
        }

        if (options.PollInterval <= TimeSpan.Zero)
        {
            return ValidateOptionsResult.Fail($"{nameof(WorkflowOptions.PollInterval)} must be greater than zero.");
        }

        if (options.MaxConcurrentEpisodes <= 0)
        {
            return ValidateOptionsResult.Fail($"{nameof(WorkflowOptions.MaxConcurrentEpisodes)} must be greater than zero.");
        }

        return options.EngineErrorRetryDelay < TimeSpan.Zero
            ? ValidateOptionsResult.Fail($"{nameof(WorkflowOptions.EngineErrorRetryDelay)} must not be negative.")
            : ValidateOptionsResult.Success;
    }
}
