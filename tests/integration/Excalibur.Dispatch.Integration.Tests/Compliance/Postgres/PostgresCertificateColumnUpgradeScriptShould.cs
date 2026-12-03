// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Npgsql;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.Postgres;

/// <summary>
/// The shipped PostgreSQL upgrade script brings an erasure-certificate table that predates the payload columns
/// up to the current shape, keeping the certificates already in it.
/// </summary>
/// <remarks>
/// The older shape is produced by dropping the three columns from a freshly provisioned table that already
/// holds a certificate, in a database of this suite's own so no other suite sees the altered table. The script
/// is then run twice. Real PostgreSQL, never skipped.
/// Mutant: remove a backfill UPDATE from the script and its SET NOT NULL step fails.
/// </remarks>
[Collection(ContainerCollections.Postgres)]
[Trait("Category", TestCategories.Integration)]
[Trait("Component", "Compliance")]
[Trait("Database", "Postgres")]
public sealed class PostgresCertificateColumnUpgradeScriptShould : IAsyncLifetime
{
	private static readonly string[] AddedColumns = ["exceptions", "generated_at", "version"];

	private readonly PostgresFixture _fixture;
	private readonly string _databaseName = $"cert_upgrade_{Guid.NewGuid():N}";
	private readonly Guid _certificateId = Guid.NewGuid();
	private readonly DateTimeOffset _createdAt = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
	private string _connectionString = string.Empty;
	private string? _scriptError;

	public PostgresCertificateColumnUpgradeScriptShould(PostgresFixture fixture) => _fixture = fixture;

	public async ValueTask InitializeAsync()
	{
		await using (var server = new NpgsqlConnection(_fixture.ConnectionString))
		{
			// The name is a GUID in "N" format; a database name cannot be a parameter.
			_ = await server.ExecuteAsync($"CREATE DATABASE \"{_databaseName}\"");
		}

		_connectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { Database = _databaseName }.ConnectionString;
		await ShippedCompliancePostgresSchema.EnsureCreatedAsync(_connectionString, CancellationToken.None);

		await using var connection = new NpgsqlConnection(_connectionString);
		await connection.OpenAsync(CancellationToken.None);

		_ = await connection.ExecuteAsync(
			"""
			INSERT INTO "compliance"."erasure_certificates"
				(certificate_id, request_id, data_subject_reference, request_received_at, completed_at, method, summary,
				 verification, legal_basis_v2, signature, retain_until, exceptions, generated_at, version, created_at, payload)
			VALUES
				(@Id, gen_random_uuid(), 'subject', @At, @At, 1, '{}'::jsonb, '{}'::jsonb, 1, 'sig', @At,
				 '[{"x":1}]'::jsonb, @At, '9.9', @At, '{}');
			""",
			new { Id = _certificateId, At = _createdAt });

		foreach (var column in AddedColumns)
		{
			_ = await connection.ExecuteAsync($"ALTER TABLE \"compliance\".\"erasure_certificates\" DROP COLUMN {column};");
		}

		(await ColumnsAsync(connection)).ShouldBeEmpty("the premise: the table no longer has any of the three columns");

		var script = ShippedCompliancePostgresSchema.ShippedScriptsInOrder()
			.Single(static s => s.Contains("ADD COLUMN IF NOT EXISTS exceptions", StringComparison.Ordinal));
		try
		{
			// Twice: a consumer may run the script again, and the second run must change nothing and fail nothing.
			_ = await connection.ExecuteAsync(script);
			_ = await connection.ExecuteAsync(script);
		}
		catch (PostgresException ex)
		{
			// Recorded, not thrown, so every arm reports what the script said.
			_scriptError = $"{ex.SqlState}: {ex.MessageText}";
		}
	}

	public async ValueTask DisposeAsync()
	{
		if (_connectionString.Length == 0)
		{
			return;
		}

		NpgsqlConnection.ClearAllPools();
		await using var server = new NpgsqlConnection(_fixture.ConnectionString);
		_ = await server.ExecuteAsync($"DROP DATABASE IF EXISTS \"{_databaseName}\" WITH (FORCE)");
	}

	[Fact]
	public void RunWithoutErrorOnATableThatPredatesTheColumnsAndAgainOnOneThatHasThem() =>
		_scriptError.ShouldBeNull("the upgrade script must apply cleanly, and a second run must be a no-op");

	[Fact]
	public async Task AddEveryColumnAsNotNull()
	{
		await using var connection = new NpgsqlConnection(_connectionString);

		var columns = await ColumnsAsync(connection);

		columns.Keys.ShouldBe(AddedColumns, ignoreOrder: true, Error());
		columns.Values.ShouldAllBe(static nullable => nullable == "NO", Error());
	}

	[Fact]
	public async Task KeepTheExistingCertificateAndBackfillItsNewColumns()
	{
		_scriptError.ShouldBeNull();
		await using var connection = new NpgsqlConnection(_connectionString);

		var row = await connection.QuerySingleAsync<(string Exceptions, DateTime GeneratedAt, string Version, DateTime CreatedAt)>(
			"""
			SELECT exceptions::text, generated_at, version, created_at
			FROM "compliance"."erasure_certificates" WHERE certificate_id = @Id
			""",
			new { Id = _certificateId });

		row.Exceptions.ShouldBe("[]");
		row.GeneratedAt.ShouldBe(row.CreatedAt, "the generation instant is backfilled from the row's creation instant");
		row.CreatedAt.ToUniversalTime().ShouldBe(_createdAt.UtcDateTime);
		row.Version.ShouldBe("1.0");
	}

	private static async Task<Dictionary<string, string>> ColumnsAsync(NpgsqlConnection connection) =>
		(await connection.QueryAsync<(string Name, string Nullable)>(
			"""
			SELECT column_name, is_nullable FROM information_schema.columns
			WHERE table_schema = 'compliance' AND table_name = 'erasure_certificates'
			  AND column_name IN ('exceptions', 'generated_at', 'version')
			""")).ToDictionary(static c => c.Name, static c => c.Nullable, StringComparer.Ordinal);

	private string Error() => _scriptError is null ? "after the upgrade script" : "the script reported " + _scriptError;
}
