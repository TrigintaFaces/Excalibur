// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.RegularExpressions;

using Microsoft.Extensions.Options;

namespace Excalibur.Security.SqlServer;

/// <summary>
/// Options for the SQL Server signature replay store.
/// </summary>
public sealed class SqlServerSignatureReplayStoreOptions
{
	/// <summary>
	/// Gets or sets the connection string of the database holding the replay table.
	/// </summary>
	/// <value>The connection string. Required.</value>
	public string ConnectionString { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the schema of the replay table.
	/// </summary>
	/// <value>The schema name. The default is <c>dbo</c>.</value>
	public string SchemaName { get; set; } = "dbo";

	/// <summary>
	/// Gets or sets the name of the replay table, created by the script the package ships.
	/// </summary>
	/// <value>The table name. The default is <c>signature_replay</c>.</value>
	public string TableName { get; set; } = "signature_replay";

	/// <summary>
	/// Gets or sets the command timeout, in seconds.
	/// </summary>
	/// <value>The timeout. The default is 30.</value>
	public int CommandTimeoutSeconds { get; set; } = 30;
}

/// <summary>
/// Validates <see cref="SqlServerSignatureReplayStoreOptions"/> at startup.
/// </summary>
internal sealed partial class SqlServerSignatureReplayStoreOptionsValidator : IValidateOptions<SqlServerSignatureReplayStoreOptions>
{
	public ValidateOptionsResult Validate(string? name, SqlServerSignatureReplayStoreOptions options)
	{
		var failures = new List<string>();
		if (string.IsNullOrWhiteSpace(options.ConnectionString))
		{
			failures.Add($"{nameof(options.ConnectionString)} is required.");
		}

		// The names are composed into the SQL text, so only plain identifiers are accepted.
		if (!Identifier().IsMatch(options.SchemaName ?? string.Empty))
		{
			failures.Add($"{nameof(options.SchemaName)} must be a plain identifier (letters, digits, underscore).");
		}

		if (!Identifier().IsMatch(options.TableName ?? string.Empty))
		{
			failures.Add($"{nameof(options.TableName)} must be a plain identifier (letters, digits, underscore).");
		}

		if (options.CommandTimeoutSeconds < 1)
		{
			failures.Add($"{nameof(options.CommandTimeoutSeconds)} must be at least 1.");
		}

		return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
	}

	[GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
	private static partial Regex Identifier();
}
