// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project

using System.Text;

using Microsoft.Data.SqlClient;

namespace Excalibur.Benchmarks.EventSourcing;

/// <summary>Executes embedded provider DDL for benchmark-owned provisioning.</summary>
internal static class SqlServerBenchmarkSchema
{
    // Callers supply only internal constants or generated schema identifiers, never external SQL names.
    internal static async Task ExecuteAsync(SqlConnection connection, SqlTransaction transaction,
        string schema, string eventTable, string[] resources)
    {
        const string Options = """
            SET ANSI_NULLS ON;
            SET ANSI_PADDING ON;
            SET ANSI_WARNINGS ON;
            SET ARITHABORT ON;
            SET CONCAT_NULL_YIELDS_NULL ON;
            SET QUOTED_IDENTIFIER ON;
            SET NUMERIC_ROUNDABORT OFF;
            """;
        await ExecuteBatchAsync(Options).ConfigureAwait(false);
        foreach (var name in resources)
        {
            await using var stream = typeof(SqlServerBenchmarkSchema).Assembly.GetManifestResourceStream($"BenchmarkSchema.{name}")
                ?? throw new InvalidOperationException($"Missing shipped benchmark schema resource: {name}");
            using var reader = new StreamReader(stream);
            var batch = new StringBuilder();
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (string.Equals(line.Trim(), "GO", StringComparison.OrdinalIgnoreCase))
                {
                    await ExecuteBatchAsync(batch.ToString()).ConfigureAwait(false);
                    batch.Clear();
                }
                else
                {
                    batch.AppendLine(line);
                }
            }

            if (batch.Length > 0)
            {
                await ExecuteBatchAsync(batch.ToString()).ConfigureAwait(false);
            }
        }

        async Task ExecuteBatchAsync(string sql)
        {
            var mapped = sql.Replace("[dbo]", $"[{schema}]", StringComparison.Ordinal)
                .Replace("EventStoreEvents", eventTable, StringComparison.Ordinal);
#pragma warning disable CA2100 // Embedded provider DDL with internal constant/generated identifiers only.
            await using var command = new SqlCommand(mapped, connection, transaction);
#pragma warning restore CA2100
            _ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }
}
