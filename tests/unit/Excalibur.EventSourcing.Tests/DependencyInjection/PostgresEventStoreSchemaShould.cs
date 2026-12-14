// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.EventSourcing.Postgres;

namespace Excalibur.EventSourcing.Tests.DependencyInjection;

/// <summary>
/// Binds the start-up check's column list to the DDL this package ships. The two are written by hand in
/// different files, and the whole value of the check is that they agree: a list naming a column the script
/// does not declare refuses a correctly provisioned database, which is a worse fault than the one the check
/// exists to catch.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class PostgresEventStoreSchemaShould
{
	private const string ScriptResource = "Excalibur.EventSourcing.Postgres.Schema.002_CreateEventStoreSchema.sql";

	private const string SnapshotScriptResource = "Excalibur.EventSourcing.Postgres.Schema.001_CreateSnapshotSchema.sql";

	[Fact]
	public void Require_only_snapshot_columns_the_shipped_script_declares()
	{
		var ddl = ReadCreateTableBody(SnapshotScriptResource, "CREATE TABLE IF NOT EXISTS public.event_store_snapshots (");

		foreach (var column in PostgresSnapshotStoreSchema.SnapshotColumns)
		{
			ddl.ShouldContain(
				column,
				Case.Sensitive,
				$"The start-up check requires '{column}', which the shipped snapshot DDL does not declare.");
		}
	}

	[Fact]
	public void Require_every_snapshot_column_the_shipped_script_declares()
	{
		var declared = ParseColumns(
			ReadCreateTableBody(SnapshotScriptResource, "CREATE TABLE IF NOT EXISTS public.event_store_snapshots ("));

		declared.ShouldNotBeEmpty("the snapshot DDL body parsed to no columns, so this arm could not fail");
		declared.ShouldBeSubsetOf(
			PostgresSnapshotStoreSchema.SnapshotColumns,
			"The shipped snapshot DDL declares a column the start-up check does not require, so a database "
			+ "missing it would start and fail on a statement that binds it.");
	}

	[Fact]
	public void Require_only_columns_the_shipped_script_declares()
	{
		var ddl = ReadCreateTableBody();

		foreach (var column in PostgresEventStoreSchema.EventColumns)
		{
			ddl.ShouldContain(
				column,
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
			PostgresEventStoreSchema.EventColumns,
			"The shipped DDL declares a column the start-up check does not require, so a database missing "
			+ "it would start and fail on a statement that binds it.");
	}

	private static string[] ParseColumns(string ddlBody) => ddlBody
		.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
		.Where(static line => !line.StartsWith("--", StringComparison.Ordinal))
		.Select(static line => line.Split(' ', 2, StringSplitOptions.TrimEntries)[0])
		.Where(static token => token.Length > 0 && token.All(static c => char.IsLower(c) || c == '_'))
		.ToArray();

	private static string ReadCreateTableBody(
		string resource = ScriptResource,
		string statement = "CREATE TABLE IF NOT EXISTS public.events (")
	{
		using var stream = typeof(PostgresEventStore).Assembly.GetManifestResourceStream(resource)
			?? throw new InvalidOperationException($"The embedded script {resource} was not found.");
		using var text = new StreamReader(stream);
		var script = text.ReadToEnd();

		var start = script.IndexOf(statement, StringComparison.Ordinal);
		start.ShouldBeGreaterThanOrEqualTo(0, "the event-table statement was not found in the shipped script");
		var end = script.IndexOf("\n);", start, StringComparison.Ordinal);
		end.ShouldBeGreaterThan(start, "the event-table statement was not terminated in the shipped script");

		return script[start..end];
	}
}
