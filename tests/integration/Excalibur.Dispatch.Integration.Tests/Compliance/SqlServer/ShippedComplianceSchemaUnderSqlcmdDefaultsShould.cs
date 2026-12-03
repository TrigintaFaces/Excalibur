// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.RegularExpressions;

using Dapper;

using Excalibur.Dispatch.Integration.Tests.Compliance.Fixtures;

using Microsoft.Data.SqlClient;

using SqlServerContainerFixture = Excalibur.Dispatch.Integration.Tests.Compliance.Fixtures.SqlServerContainerFixture;

namespace Excalibur.Dispatch.Integration.Tests.Compliance.SqlServer;

/// <summary>
/// The shipped compliance scripts create the legal-hold table and its filtered index when run by a client
/// whose session starts as sqlcmd's does, with QUOTED_IDENTIFIER off.
/// </summary>
/// <remarks>
/// SQL Server refuses a filtered index unless QUOTED_IDENTIFIER is ON. The legal-hold table declares one
/// inline, so without the script's own SET lines the whole CREATE TABLE fails and the table is absent, while
/// a tool that does not stop on error carries on. SqlClient connects with the option ON, which would hide
/// that, so this suite turns it OFF first and runs each batch as sqlcmd would: errors collected, not thrown.
/// Mutant: remove <c>SET QUOTED_IDENTIFIER ON;</c> from the first script and both arms go red.
/// </remarks>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", TestCategories.Integration)]
[Trait("Component", "Compliance")]
[Trait("Database", "SqlServer")]
public sealed class ShippedComplianceSchemaUnderSqlcmdDefaultsShould : IAsyncLifetime
{
	private readonly SqlServerContainerFixture _fixture;
	private readonly string _databaseName = $"compliance_ddl_{Guid.NewGuid():N}";
	private readonly List<string> _provisioningErrors = [];
	private string _databaseConnectionString = string.Empty;

	public ShippedComplianceSchemaUnderSqlcmdDefaultsShould(SqlServerContainerFixture fixture) => _fixture = fixture;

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

		_databaseConnectionString = new SqlConnectionStringBuilder(_fixture.ConnectionString)
		{
			InitialCatalog = _databaseName,
		}.ConnectionString;

		await using var connection = new SqlConnection(_databaseConnectionString);
		await connection.OpenAsync(CancellationToken.None);

		// The one variable under test: hand the session options back to the shipped files.
		await using (var relax = new SqlCommand("SET QUOTED_IDENTIFIER OFF;", connection))
		{
			_ = await relax.ExecuteNonQueryAsync(CancellationToken.None);
		}

		foreach (var script in ShippedComplianceSchema.ShippedScriptsInOrder())
		{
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
					// Collected, not thrown: sqlcmd prints the message and continues.
					_provisioningErrors.Add($"Msg {ex.Number}: {ex.Message}");
				}
			}
		}
	}

	public async ValueTask DisposeAsync()
	{
		if (!_fixture.DockerAvailable || _databaseConnectionString.Length == 0)
		{
			return;
		}

		using (var pooled = new SqlConnection(_databaseConnectionString))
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
	public async Task CreateTheLegalHoldTable()
	{
		await using var connection = new SqlConnection(_databaseConnectionString);

		var columns = await connection.ExecuteScalarAsync<int>(
			"SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('[compliance].[LegalHolds]')");

		columns.ShouldBeGreaterThan(0, Errors("the shipped scripts must create compliance.LegalHolds"));
	}

	[Fact]
	public async Task CreateTheLegalHoldFilteredIndex()
	{
		await using var connection = new SqlConnection(_databaseConnectionString);

		var present = await connection.ExecuteScalarAsync<int>(
			"""
			SELECT COUNT(*) FROM sys.indexes
			WHERE name = 'IX_LegalHolds_ExpiresAt'
			  AND object_id = OBJECT_ID('[compliance].[LegalHolds]')
			  AND has_filter = 1
			""");

		present.ShouldBe(1, Errors("IX_LegalHolds_ExpiresAt must exist as a filtered index"));
	}

	private string Errors(string because) =>
		_provisioningErrors.Count == 0
			? because + ". The scripts reported no errors on this session."
			: because + ". The scripts reported: " + string.Join(" | ", _provisioningErrors);
}
