// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.RegularExpressions;

using Dapper;

using Excalibur.Dispatch.Integration.Tests.Compliance.Fixtures;

using Microsoft.Data.SqlClient;

using SqlServerContainerFixture = Excalibur.Dispatch.Integration.Tests.Compliance.Fixtures.SqlServerContainerFixture;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.SqlServer;

/// <summary>
/// The shipped upgrade script brings an erasure-certificate table that predates the payload columns up to the
/// current shape, keeping the certificates already in it.
/// </summary>
/// <remarks>
/// A consumer who provisioned before the certificate gained its exceptions, unreached-data, generated-at and
/// version columns has rows the current store cannot write beside or read. The script adds the columns,
/// backfills the existing rows and then makes the required ones NOT NULL. Nothing ran it against such a table.
/// The older shape is produced here by dropping the four columns from a freshly provisioned table that already
/// holds a certificate. Real SQL Server, never skipped.
/// Mutant: remove a backfill UPDATE from the script and the NOT NULL step fails, which this suite reports.
/// </remarks>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", TestCategories.Integration)]
[Trait("Component", "Compliance")]
[Trait("Database", "SqlServer")]
public sealed class CertificateColumnUpgradeScriptShould : IAsyncLifetime
{
	private static readonly string[] AddedColumns = ["Exceptions", "UnreachedData", "GeneratedAt", "Version"];

	private readonly SqlServerContainerFixture _fixture;
	private readonly string _databaseName = $"cert_upgrade_{Guid.NewGuid():N}";
	private readonly Guid _certificateId = Guid.NewGuid();
	private readonly DateTimeOffset _createdAt = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
	private readonly List<string> _scriptErrors = [];
	private string _connectionString = string.Empty;

	public CertificateColumnUpgradeScriptShould(SqlServerContainerFixture fixture) => _fixture = fixture;

	public async ValueTask InitializeAsync()
	{
		_fixture.EnsureAvailable();

		await using (var master = new SqlConnection(_fixture.ConnectionString))
		{
			await master.OpenAsync(CancellationToken.None);

			// CA2100: the only interpolated value is a GUID in "N" format; a database name cannot be a parameter.
#pragma warning disable CA2100 // Review SQL queries for security vulnerabilities
			await using var create = new SqlCommand($"CREATE DATABASE [{_databaseName}]", master);
#pragma warning restore CA2100
			_ = await create.ExecuteNonQueryAsync(CancellationToken.None);
		}

		_connectionString = new SqlConnectionStringBuilder(_fixture.ConnectionString) { InitialCatalog = _databaseName }.ConnectionString;
		await ShippedComplianceSchema.EnsureCreatedAsync(_connectionString, CancellationToken.None);

		await using var connection = new SqlConnection(_connectionString);
		await connection.OpenAsync(CancellationToken.None);

		_ = await connection.ExecuteAsync(
			"""
			INSERT INTO [compliance].[ErasureCertificates]
				(CertificateId, RequestId, DataSubjectReference, RequestReceivedAt, CompletedAt, Method, Summary,
				 Verification, LegalBasisV2, Signature, RetainUntil, Exceptions, UnreachedData, GeneratedAt, Version, CreatedAt)
			VALUES
				(@Id, NEWID(), N'subject', @At, @At, 1, N'{}', N'{}', 1, N'sig', @At, N'[{"x":1}]', N'{}', @At, N'9.9', @At);
			""",
			new { Id = _certificateId, At = _createdAt });

		// Back to the shape that predates the payload columns, with the certificate still in the table.
		foreach (var column in AddedColumns)
		{
			_ = await connection.ExecuteAsync($"ALTER TABLE [compliance].[ErasureCertificates] DROP COLUMN [{column}];");
		}

		(await ColumnCountAsync(connection)).ShouldBe(0, "the premise: the table no longer has any of the four columns");

		// Twice: a consumer may run the script again, and the second run must change nothing and fail nothing.
		await RunUpgradeScriptAsync(connection);
		await RunUpgradeScriptAsync(connection);
	}

	public async ValueTask DisposeAsync()
	{
		if (!_fixture.DockerAvailable || _connectionString.Length == 0)
		{
			return;
		}

		using (var pooled = new SqlConnection(_connectionString))
		{
			SqlConnection.ClearPool(pooled);
		}

		await using var master = new SqlConnection(_fixture.ConnectionString);
		await master.OpenAsync(CancellationToken.None);
#pragma warning disable CA2100 // Review SQL queries for security vulnerabilities
		await using var drop = new SqlCommand(
			$"ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_databaseName}]",
			master);
#pragma warning restore CA2100
		_ = await drop.ExecuteNonQueryAsync(CancellationToken.None);
	}

	[Fact]
	public void RunWithoutErrorOnATableThatPredatesTheColumnsAndAgainOnOneThatHasThem() =>
		_scriptErrors.ShouldBeEmpty("the upgrade script must apply cleanly, and a second run must be a no-op");

	[Fact]
	public async Task AddEveryColumnWithTheNullabilityTheCurrentSchemaDeclares()
	{
		await using var connection = new SqlConnection(_connectionString);

		var columns = (await connection.QueryAsync<(string Name, bool IsNullable)>(
			"""
			SELECT name, is_nullable FROM sys.columns
			WHERE object_id = OBJECT_ID('compliance.ErasureCertificates')
			  AND name IN ('Exceptions', 'UnreachedData', 'GeneratedAt', 'Version')
			""")).ToDictionary(static c => c.Name, static c => c.IsNullable, StringComparer.Ordinal);

		columns.Keys.ShouldBe(AddedColumns, ignoreOrder: true, Errors());
		columns["Exceptions"].ShouldBeFalse(Errors());
		columns["GeneratedAt"].ShouldBeFalse(Errors());
		columns["Version"].ShouldBeFalse(Errors());
		columns["UnreachedData"].ShouldBeTrue(Errors());
	}

	[Fact]
	public async Task KeepTheExistingCertificateAndBackfillItsNewColumns()
	{
		await using var connection = new SqlConnection(_connectionString);

		var row = await connection.QuerySingleOrDefaultAsync<(string Exceptions, string? UnreachedData, DateTimeOffset GeneratedAt, string Version, DateTimeOffset CreatedAt)>(
			"""
			SELECT Exceptions, UnreachedData, GeneratedAt, Version, CreatedAt
			FROM [compliance].[ErasureCertificates] WHERE CertificateId = @Id
			""",
			new { Id = _certificateId });

		row.Version.ShouldNotBeNull(Errors("the certificate that was in the table before the upgrade must still be there"));
		row.Exceptions.ShouldBe("[]");
		row.UnreachedData.ShouldBeNull();
		row.GeneratedAt.ShouldBe(row.CreatedAt, "the generation instant is backfilled from the row's creation instant");
		row.CreatedAt.ShouldBe(_createdAt);
		row.Version.ShouldBe("1.0");
	}

	private static Task<int> ColumnCountAsync(SqlConnection connection) =>
		connection.ExecuteScalarAsync<int>(
			"""
			SELECT COUNT(*) FROM sys.columns
			WHERE object_id = OBJECT_ID('compliance.ErasureCertificates')
			  AND name IN ('Exceptions', 'UnreachedData', 'GeneratedAt', 'Version')
			""");

	private async Task RunUpgradeScriptAsync(SqlConnection connection)
	{
		var script = ShippedComplianceSchema.ShippedScriptsInOrder()
			.Single(static s => s.Contains("ADD [Exceptions]", StringComparison.Ordinal));

		foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
		{
			if (batch.Trim().Length == 0)
			{
				continue;
			}

			try
			{
				// CA2100: the command text is the package's own DDL, embedded at compile time.
#pragma warning disable CA2100 // Review SQL queries for security vulnerabilities
				await using var command = new SqlCommand(batch, connection);
#pragma warning restore CA2100
				_ = await command.ExecuteNonQueryAsync(CancellationToken.None);
			}
			catch (SqlException ex)
			{
				// Collected, not thrown: the tool a consumer runs prints the message and continues.
				_scriptErrors.Add($"Msg {ex.Number}: {ex.Message}");
			}
		}
	}

	private string Errors(string because = "after the upgrade script") =>
		_scriptErrors.Count == 0 ? because : because + ". The script reported: " + string.Join(" | ", _scriptErrors);
}
