// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Outbox.Postgres;

namespace Excalibur.Data.Postgres.Tests.Postgres;

/// <summary>
/// Binds the start-up check's column list to the DDL this package ships. The two are written by hand in
/// different files, and the whole value of the check is that they agree: a list naming a column the script
/// does not declare refuses a correctly provisioned database, which is a worse fault than the one the check
/// exists to catch.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class PostgresOutboxSchemaShould
{
	// The package embeds its own scripts so its migrator can apply them, so the shipped DDL is readable by
	// name without the test project linking a copy.
	private const string ScriptResource = "Excalibur.Outbox.Postgres.Schema.001_CreateOutboxSchema.sql";

	[Fact]
	public void Require_only_columns_the_shipped_script_declares()
	{
		var ddl = ReadCreateTableBody();

		foreach (var column in PostgresOutboxSchema.MessageColumns)
		{
			ddl.ShouldContain(
				column,
				Case.Sensitive,
				$"The start-up check requires '{column}', which the shipped outbox DDL does not declare.");
		}
	}

	[Fact]
	public void Require_every_column_the_shipped_script_declares()
	{
		var declared = ReadCreateTableBody()
			.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
			.Skip(1) // The statement's own first line, whose first token is CREATE.
			.Where(static line => !line.StartsWith("--", StringComparison.Ordinal))
			.Select(static line => line.Split(' ', 2, StringSplitOptions.TrimEntries)[0])
			.Where(static token => token.Length > 0 && token.All(static c => char.IsLower(c) || c == '_'))
			.ToArray();

		declared.ShouldNotBeEmpty("the DDL body parsed to no columns, so this arm could not fail");
		declared.ShouldBeSubsetOf(
			PostgresOutboxSchema.MessageColumns,
			"The shipped outbox DDL declares a column the start-up check does not require, so a database "
			+ "missing it would start and fail on a statement that binds it.");
	}

	private static string ReadCreateTableBody()
	{
		using var stream = typeof(PostgresOutboxSchemaProbe).Assembly.GetManifestResourceStream(ScriptResource)
			?? throw new InvalidOperationException($"The embedded script {ScriptResource} was not found.");
		using var text = new StreamReader(stream);
		var script = text.ReadToEnd().Replace("\r", string.Empty, StringComparison.Ordinal);

		var start = script.IndexOf("CREATE TABLE IF NOT EXISTS public.outbox (", StringComparison.Ordinal);
		start.ShouldBeGreaterThanOrEqualTo(0, "the message-table statement was not found in the shipped script");
		var end = script.IndexOf("\n);", start, StringComparison.Ordinal);
		end.ShouldBeGreaterThan(start, "the message-table statement was not terminated in the shipped script");

		return script[start..end];
	}
}
