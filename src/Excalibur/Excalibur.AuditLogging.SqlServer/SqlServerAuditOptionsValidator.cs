// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Options;

namespace Excalibur.AuditLogging.SqlServer;

/// <summary>
/// AOT-safe validator for <see cref="SqlServerAuditOptions"/>.
/// Replaces DataAnnotations validation with explicit checks.
/// </summary>
internal sealed class SqlServerAuditOptionsValidator : IValidateOptions<SqlServerAuditOptions>
{
	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, SqlServerAuditOptions options)
	{
		var failures = new List<string>();

		if (string.IsNullOrWhiteSpace(options.ConnectionString))
		{
			failures.Add($"{nameof(options.ConnectionString)} is required.");
		}

		// SchemaName and TableName were not validated here at all, while FullyQualifiedTableName
		// interpolates both into [{SchemaName}].[{TableName}] -- so a closing bracket in either escaped
		// the quoting on roughly thirty statements against the store whose integrity is the product.
		if (string.IsNullOrWhiteSpace(options.SchemaName))
		{
			failures.Add($"{nameof(options.SchemaName)} is required.");
		}
		else if (!IsSafeSqlIdentifier(options.SchemaName))
		{
			failures.Add(
				$"{nameof(options.SchemaName)} must contain only letters, digits and underscores.");
		}

		if (string.IsNullOrWhiteSpace(options.TableName))
		{
			failures.Add($"{nameof(options.TableName)} is required.");
		}
		else if (!IsSafeSqlIdentifier(options.TableName))
		{
			failures.Add(
				$"{nameof(options.TableName)} must contain only letters, digits and underscores.");
		}

		return failures.Count > 0
			? ValidateOptionsResult.Fail(failures)
			: ValidateOptionsResult.Success;
	}

	/// <summary>
	/// Returns <see langword="true"/> when the identifier is safe to interpolate into a quoted SQL
	/// identifier position.
	/// </summary>
	/// <remarks>
	/// Letters, digits and underscore is the same restriction the framework's shared identifier validator
	/// applies, reproduced here rather than referenced: the package holding it also carries Dapper and
	/// the domain model, and forcing those onto every audit-logging consumer to reach a two-line
	/// character check is the wrong trade. No regular expression, so this stays trimming- and
	/// Native-AOT-clean.
	/// </remarks>
	private static bool IsSafeSqlIdentifier(string identifier)
	{
		foreach (var character in identifier)
		{
			if (!char.IsAsciiLetterOrDigit(character) && character != '_')
			{
				return false;
			}
		}

		return true;
	}
}
