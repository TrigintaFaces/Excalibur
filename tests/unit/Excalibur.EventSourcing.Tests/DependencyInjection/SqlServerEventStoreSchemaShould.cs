// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.SqlServer;

namespace Excalibur.EventSourcing.Tests.DependencyInjection;

/// <summary>
/// Binds the start-up check's column list to the DDL this package ships. The two are written by hand in
/// different files, and the whole value of the check is that they agree: a list naming a column the script
/// does not declare refuses a correctly provisioned database, which is a worse fault than the one the check
/// exists to catch.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class SqlServerEventStoreSchemaShould
{
	// EmbeddedResource Link aliases in this test project, which already links the shipped scripts in. The
	// files on disk are src/Excalibur/Excalibur.EventSourcing.SqlServer/Scripts/*.sql.
	private const string ScriptResource = "BenchmarkSchema.001_CreateEventStoreSchema.sql";

	private const string SnapshotScriptResource = "BenchmarkSchema.002_CreateSnapshotSchema.sql";

	[Fact]
	public void Require_only_snapshot_columns_the_shipped_script_declares()
	{
		var ddl = ReadCreateTableBody(SnapshotScriptResource, "CREATE TABLE [dbo].[EventStoreSnapshots] (");

		foreach (var column in SqlServerSnapshotStoreSchema.SnapshotColumns)
		{
			ddl.ShouldContain(
				$"[{column}]",
				Case.Sensitive,
				$"The start-up check requires '{column}', which the shipped snapshot DDL does not declare.");
		}
	}

	[Fact]
	public void Require_every_snapshot_column_the_shipped_script_declares()
	{
		var declared = ParseColumns(
			ReadCreateTableBody(SnapshotScriptResource, "CREATE TABLE [dbo].[EventStoreSnapshots] ("));

		declared.ShouldNotBeEmpty("the snapshot DDL body parsed to no columns, so this arm could not fail");
		declared.ShouldBeSubsetOf(
			SqlServerSnapshotStoreSchema.SnapshotColumns,
			"The shipped snapshot DDL declares a column the start-up check does not require, so a database "
			+ "missing it would start and fail on a statement that binds it.");
	}

	[Fact]
	public void Require_only_columns_the_shipped_script_declares()
	{
		var ddl = ReadCreateTableBody();

		foreach (var column in SqlServerEventStoreSchema.EventColumns)
		{
			ddl.ShouldContain(
				$"[{column}]",
				Case.Sensitive,
				$"The start-up check requires '{column}', which the shipped event-store DDL does not declare.");
		}
	}

	[Fact]
	public void Require_every_column_the_shipped_script_declares()
	{
		var declared = ParseColumns(ReadCreateTableBody());

		declared.ShouldNotBeEmpty("the DDL body parsed to no columns, so this arm could not fail");
		declared.ShouldBeSubsetOf(
			SqlServerEventStoreSchema.EventColumns,
			"The shipped DDL declares a column the start-up check does not require, so a database missing "
			+ "it would start and fail on a statement that binds it.");
	}

	// Only the column declarations: a constraint line also names columns, in brackets, but is indented
	// differently and does not begin with one.
	private static string[] ParseColumns(string ddlBody) => ddlBody
		.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
		.Where(static line => line.StartsWith('['))
		.Select(static line => line[1..line.IndexOf(']', StringComparison.Ordinal)])
		.ToArray();

	private static string ReadCreateTableBody(
		string resource = ScriptResource,
		string statement = "CREATE TABLE [dbo].[EventStoreEvents] (")
	{
		using var stream = typeof(SqlServerEventStoreSchemaShould).Assembly.GetManifestResourceStream(resource)
			?? throw new InvalidOperationException(
				$"The shipped script '{resource}' is not embedded in this test assembly. It is linked in by "
				+ "the test project's EmbeddedResource item; if that item was removed, this suite would "
				+ "silently stop looking at the script a consumer actually runs.");
		using var text = new StreamReader(stream);
		var script = text.ReadToEnd();

		var start = script.IndexOf(statement, StringComparison.Ordinal);
		start.ShouldBeGreaterThanOrEqualTo(0, "the event-table statement was not found in the shipped script");
		var end = script.IndexOf("\n);", start, StringComparison.Ordinal);
		end.ShouldBeGreaterThan(start, "the event-table statement was not terminated in the shipped script");

		return script[start..end].Replace("\r", string.Empty, StringComparison.Ordinal);
	}
}
