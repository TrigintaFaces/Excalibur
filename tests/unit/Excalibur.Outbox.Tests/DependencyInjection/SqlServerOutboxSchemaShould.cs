// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Outbox.SqlServer;

namespace Excalibur.Outbox.Tests.DependencyInjection;

/// <summary>
/// Binds the start-up check's column list to the DDL this package ships. The two are written by hand in
/// different files, and the whole value of the check is that they agree: a list naming a column the script
/// does not declare refuses a correctly provisioned database, which is a worse fault than the one the check
/// exists to catch.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class SqlServerOutboxSchemaShould
{
	// The EmbeddedResource Link alias in this test project, which already links the shipped script in for
	// the sibling suite that asserts its object naming. The file on disk is
	// src/Excalibur/Excalibur.Outbox.SqlServer/Scripts/001_CreateOutboxSchema.sql.
	private const string ScriptFileName = "001_CreateSqlServerOutboxSchema.sql";

	[Fact]
	public void Require_only_columns_the_shipped_script_declares()
	{
		var ddl = ReadCreateTableBody();

		foreach (var column in SqlServerOutboxSchema.MessageColumns)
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
			.Select(static line => line.Split(' ', 2, StringSplitOptions.TrimEntries)[0])
			.Where(static token => token.Length > 0 && token.All(char.IsLetter))
			.ToArray();

		declared.ShouldNotBeEmpty("the DDL body parsed to no columns, so this arm could not fail");
		declared.ShouldBeSubsetOf(
			SqlServerOutboxSchema.MessageColumns,
			"The shipped outbox DDL declares a column the start-up check does not require, so a database "
			+ "missing it would start and fail on a statement that binds it.");
	}

	private static string ReadCreateTableBody()
	{
		var assembly = typeof(SqlServerOutboxSchemaShould).Assembly;
		var resourceName = Array.Find(
			assembly.GetManifestResourceNames(),
			static name => name.EndsWith(ScriptFileName, StringComparison.Ordinal))
			?? throw new InvalidOperationException(
				$"The shipped script '{ScriptFileName}' is not embedded in {assembly.GetName().Name}. It is "
				+ "linked in by the test project's EmbeddedResource item; if that item was removed, this "
				+ "suite would silently stop looking at the script a consumer actually runs.");

		using var stream = assembly.GetManifestResourceStream(resourceName)!;
		using var text = new StreamReader(stream);
		var script = text.ReadToEnd().Replace("\r", string.Empty, StringComparison.Ordinal);

		var start = script.IndexOf("CREATE TABLE [dbo].[OutboxMessages] (", StringComparison.Ordinal);
		start.ShouldBeGreaterThanOrEqualTo(0, "the message-table statement was not found in the shipped script");
		var end = script.IndexOf("\n    );", start, StringComparison.Ordinal);
		end.ShouldBeGreaterThan(start, "the message-table statement was not terminated in the shipped script");

		return script[start..end];
	}
}
