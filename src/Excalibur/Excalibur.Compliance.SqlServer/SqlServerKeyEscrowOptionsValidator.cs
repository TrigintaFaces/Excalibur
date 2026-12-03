// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.Validation;

using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.SqlServer;

internal sealed class SqlServerKeyEscrowOptionsValidator : IValidateOptions<SqlServerKeyEscrowOptions>
{
	public ValidateOptionsResult Validate(string? name, SqlServerKeyEscrowOptions options)
	{
		if (options is null)
		{
			return ValidateOptionsResult.Fail("SQL Server key escrow options cannot be null.");
		}

		var failures = new List<string>();

		if (string.IsNullOrWhiteSpace(options.ConnectionString))
		{
			failures.Add("ConnectionString is required.");
		}

		if (string.IsNullOrWhiteSpace(options.Schema))
		{
			failures.Add("Schema is required.");
		}
		else if (!SqlIdentifierValidator.IsValid(options.Schema))
		{
			failures.Add("Schema contains invalid characters. Only alphanumeric characters and underscores are allowed.");
		}

		if (string.IsNullOrWhiteSpace(options.TableName))
		{
			failures.Add("TableName is required.");
		}
		else if (!SqlIdentifierValidator.IsValid(options.TableName))
		{
			failures.Add("TableName contains invalid characters. Only alphanumeric characters and underscores are allowed.");
		}

		if (string.IsNullOrWhiteSpace(options.TokensTableName))
		{
			failures.Add("TokensTableName is required.");
		}
		else if (!SqlIdentifierValidator.IsValid(options.TokensTableName))
		{
			failures.Add("TokensTableName contains invalid characters. Only alphanumeric characters and underscores are allowed.");
		}

		if (string.IsNullOrWhiteSpace(options.WrapTableName))
		{
			failures.Add("WrapTableName is required.");
		}
		else if (!SqlIdentifierValidator.IsValid(options.WrapTableName))
		{
			failures.Add("WrapTableName contains invalid characters. Only alphanumeric characters and underscores are allowed.");
		}

		if (options.DefaultThreshold < 2)
		{
			failures.Add("DefaultThreshold must be at least 2.");
		}

		if (options.DefaultCustodianCount < options.DefaultThreshold)
		{
			failures.Add(
				$"DefaultCustodianCount ({options.DefaultCustodianCount}) must be greater than or equal to "
				+ $"DefaultThreshold ({options.DefaultThreshold}).");
		}

		if (options.DefaultCustodianCount > 255)
		{
			failures.Add(
				$"DefaultCustodianCount ({options.DefaultCustodianCount}) must not exceed 255, the most shares "
				+ "the secret-sharing scheme can produce.");
		}

		return failures.Count > 0
			? ValidateOptionsResult.Fail(failures)
			: ValidateOptionsResult.Success;
	}
}
