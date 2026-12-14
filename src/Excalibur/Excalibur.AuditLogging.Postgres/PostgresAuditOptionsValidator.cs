// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Options;

namespace Excalibur.AuditLogging.Postgres;

/// <summary>
/// AOT-safe validator for <see cref="PostgresAuditOptions"/>.
/// Replaces DataAnnotations validation with explicit checks.
/// </summary>
internal sealed class PostgresAuditOptionsValidator : IValidateOptions<PostgresAuditOptions>
{
	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, PostgresAuditOptions options)
	{
		var failures = new List<string>();

		if (string.IsNullOrWhiteSpace(options.ConnectionString))
		{
			failures.Add($"{nameof(options.ConnectionString)} is required.");
		}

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

		if (options.BatchSize is < 1 or > 100000)
		{
			failures.Add($"{nameof(options.BatchSize)} must be between 1 and 100000.");
		}

		if (options.Retention.CleanupBatchSize is < 1 or > 1000000)
		{
			failures.Add($"{nameof(options.Retention.CleanupBatchSize)} must be between 1 and 1000000.");
		}

		if (options.CommandTimeoutSeconds is < 1 or > 3600)
		{
			failures.Add($"{nameof(options.CommandTimeoutSeconds)} must be between 1 and 3600.");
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
	/// The schema and table names are settable and are interpolated into quoted identifier positions, so
	/// a quote-closing character in either would escape the quoting. Letters, digits and underscore is
	/// the same restriction the framework's shared identifier validator applies, reproduced here rather
	/// than referenced: the package holding it also carries Dapper and the domain model, and forcing
	/// those onto every audit-logging consumer to reach a two-line character check is the wrong trade.
	/// No regular expression, so this stays trimming- and Native-AOT-clean.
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
