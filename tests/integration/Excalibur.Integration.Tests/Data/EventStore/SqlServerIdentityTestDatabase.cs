// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Data.SqlClient;
using Tests.Shared.Helpers;

namespace Excalibur.Integration.Tests.Data.EventStore;

/// <summary>Owns an isolated CI/AI database provisioned from the shipped SQL scripts.</summary>
internal sealed class SqlServerIdentityTestDatabase(string masterConnection, string name) : IAsyncDisposable
{
    internal static async Task<SqlServerIdentityTestDatabase> CreateAsync(string connectionString)
    {
        var name = "StreamIdentity_" + Guid.NewGuid().ToString("N");
        var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString;
        await using var connection = new SqlConnection(master);
        await connection.OpenAsync();
#pragma warning disable CA2100 // Identifier is a fixed prefix plus locally generated hex GUID, never caller input.
        await using (var create = new SqlCommand($"CREATE DATABASE [{name}] COLLATE Latin1_General_100_CI_AI", connection))
        {
            await create.ExecuteNonQueryAsync();
        }
#pragma warning restore CA2100
        var database = new SqlServerIdentityTestDatabase(master, name);
        try
        {
            await using var target = new SqlConnection(database.ConnectionString);
            await target.OpenAsync();
            await using (var collation = new SqlCommand("SELECT CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation'))", target))
            {
                (await collation.ExecuteScalarAsync()).ShouldBe("Latin1_General_100_CI_AI");
            }
            foreach (var path in new[]
            {
                "src/Excalibur/Excalibur.EventSourcing.SqlServer/Scripts/001_CreateEventStoreSchema.sql",
                "src/Excalibur/Excalibur.EventSourcing.SqlServer/Scripts/002_CreateSnapshotSchema.sql",
                "src/Excalibur/Excalibur.EventSourcing.SqlServer/Scripts/003_CreateCursorMapSchema.sql"
            })
            {
                foreach (var batch in ShippedSchemaScript.ReadSqlCmdBatches(path))
                {
#pragma warning disable CA2100 // Execute the exact shipped provisioning scripts in an owned test database.
                    await using var command = new SqlCommand(batch, target);
#pragma warning restore CA2100
                    await command.ExecuteNonQueryAsync();
                }
            }
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    public string ConnectionString { get; } = new SqlConnectionStringBuilder(masterConnection) { InitialCatalog = name }.ConnectionString;
    public async ValueTask DisposeAsync()
    {
        // The only accepted name is the database created by this test, never a configured catalog.
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^StreamIdentity_[0-9a-f]{32}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
        {
            throw new InvalidOperationException("Refusing to drop a database outside the test's owned naming scope.");
        }
        await using var connection = new SqlConnection(masterConnection);
        await connection.OpenAsync();
#pragma warning disable CA2100 // Owned generated identifier validated immediately above.
        await using var command = new SqlCommand($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]", connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }
}
