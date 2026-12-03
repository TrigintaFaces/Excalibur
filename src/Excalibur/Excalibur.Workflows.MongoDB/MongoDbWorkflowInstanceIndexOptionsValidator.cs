// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Options;

namespace Excalibur.Workflows.MongoDB;

/// <summary>Startup validator for <see cref="MongoDbWorkflowInstanceIndexOptions"/>.</summary>
internal sealed class MongoDbWorkflowInstanceIndexOptionsValidator : IValidateOptions<MongoDbWorkflowInstanceIndexOptions>
{
    public ValidateOptionsResult Validate(string? name, MongoDbWorkflowInstanceIndexOptions options)
    {
        if (options is null)
        {
            return ValidateOptionsResult.Fail("MongoDB workflow instance-index options cannot be null.");
        }

        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            return ValidateOptionsResult.Fail("ConnectionString is required.");
        }

        if (string.IsNullOrWhiteSpace(options.DatabaseName))
        {
            return ValidateOptionsResult.Fail("DatabaseName is required.");
        }

        return string.IsNullOrWhiteSpace(options.CollectionName)
            ? ValidateOptionsResult.Fail("CollectionName is required.")
            : ValidateOptionsResult.Success;
    }
}
