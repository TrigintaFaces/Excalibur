// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Options;

namespace Excalibur.AuditLogging.SqlServer;

/// <summary>
/// AOT-safe validator for <see cref="SqlServerAuditAnnotationStoreOptions"/>.
/// </summary>
internal sealed class SqlServerAuditAnnotationStoreOptionsValidator
	: IValidateOptions<SqlServerAuditAnnotationStoreOptions>
{
	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, SqlServerAuditAnnotationStoreOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		var failures = new List<string>();

		if (string.IsNullOrWhiteSpace(options.ConnectionString))
		{
			failures.Add(
				$"{nameof(SqlServerAuditAnnotationStoreOptions)}.{nameof(options.ConnectionString)} is required. " +
				$"Configure it via services.Configure<{nameof(SqlServerAuditAnnotationStoreOptions)}>(o => o.ConnectionString = \"...\").");
		}

		if (options.CommandTimeoutSeconds < 1)
		{
			failures.Add(
				$"{nameof(SqlServerAuditAnnotationStoreOptions)}.{nameof(options.CommandTimeoutSeconds)} must be >= 1 (was {options.CommandTimeoutSeconds}).");
		}

		if (string.IsNullOrWhiteSpace(options.SchemaName))
		{
			failures.Add(
				$"{nameof(SqlServerAuditAnnotationStoreOptions)}.{nameof(options.SchemaName)} must not be empty.");
		}
		else if (!IsSafeSqlIdentifier(options.SchemaName))
		{
			failures.Add(
				$"{nameof(SqlServerAuditAnnotationStoreOptions)}.{nameof(options.SchemaName)} must contain only "
				+ "letters, digits and underscores.");
		}

		if (string.IsNullOrWhiteSpace(options.TableName))
		{
			failures.Add(
				$"{nameof(SqlServerAuditAnnotationStoreOptions)}.{nameof(options.TableName)} must not be empty.");
		}
		else if (!IsSafeSqlIdentifier(options.TableName))
		{
			failures.Add(
				$"{nameof(SqlServerAuditAnnotationStoreOptions)}.{nameof(options.TableName)} must contain only "
				+ "letters, digits and underscores.");
		}

		// Validated here and not only at construction, because an annotation's tenant is derived by joining
		// the events table: if this name is wrong the store does not fail loudly, it resolves a join against
		// a table that is not the audit log, and every tenancy predicate silently matches nothing.
		if (string.IsNullOrWhiteSpace(options.EventsTableName))
		{
			failures.Add(
				$"{nameof(SqlServerAuditAnnotationStoreOptions)}.{nameof(options.EventsTableName)} must not be empty. "
				+ "It names the audit events table that annotations derive their tenant from.");
		}
		else if (!IsSafeSqlIdentifier(options.EventsTableName))
		{
			failures.Add(
				$"{nameof(SqlServerAuditAnnotationStoreOptions)}.{nameof(options.EventsTableName)} must contain only "
				+ "letters, digits and underscores.");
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
	/// These names are settable and are interpolated into bracket-quoted identifier positions, so a
	/// closing bracket in any of them would escape the quoting. Letters, digits and underscore is the
	/// same restriction the framework's shared identifier validator applies, reproduced here rather than
	/// referenced: the package holding it also carries Dapper and the domain model, and forcing those
	/// onto every audit-logging consumer to reach a two-line character check is the wrong trade. No
	/// regular expression, so this stays trimming- and Native-AOT-clean.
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
