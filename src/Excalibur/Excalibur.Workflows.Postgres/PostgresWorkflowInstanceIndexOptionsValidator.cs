// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.Validation;

using Microsoft.Extensions.Options;

namespace Excalibur.Workflows.Postgres;

/// <summary>
/// Startup validator for <see cref="PostgresWorkflowInstanceIndexOptions"/>: the connection string must be
/// present and the schema/table identifiers must be safe to interpolate into SQL.
/// </summary>
internal sealed class PostgresWorkflowInstanceIndexOptionsValidator : IValidateOptions<PostgresWorkflowInstanceIndexOptions>
{
    public ValidateOptionsResult Validate(string? name, PostgresWorkflowInstanceIndexOptions options)
    {
        if (options is null)
        {
            return ValidateOptionsResult.Fail("PostgreSQL workflow instance-index options cannot be null.");
        }

        if (string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            return ValidateOptionsResult.Fail("ConnectionString is required.");
        }

        if (string.IsNullOrWhiteSpace(options.SchemaName) || !SqlIdentifierValidator.IsValid(options.SchemaName))
        {
            return ValidateOptionsResult.Fail("SchemaName is required and may contain only alphanumeric characters and underscores.");
        }

        if (string.IsNullOrWhiteSpace(options.TableName) || !SqlIdentifierValidator.IsValid(options.TableName))
        {
            return ValidateOptionsResult.Fail("TableName is required and may contain only alphanumeric characters and underscores.");
        }

        return options.CommandTimeoutSeconds < 1
            ? ValidateOptionsResult.Fail("CommandTimeoutSeconds must be at least 1.")
            : ValidateOptionsResult.Success;
    }
}
