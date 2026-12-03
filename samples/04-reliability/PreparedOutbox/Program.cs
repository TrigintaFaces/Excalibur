// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Serialization;
using Excalibur.Dispatch;
using Excalibur.Outbox;
using Excalibur.Outbox.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Examples.PreparedOutbox;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        var useSql = args.Contains("--sql", StringComparer.Ordinal);
        var connectionString = useSql ? Environment.GetEnvironmentVariable("PREPARED_OUTBOX_SQL")
            ?? throw new InvalidOperationException("Set PREPARED_OUTBOX_SQL and apply the package's 001_CreateOutboxSchema.sql first.") : null;
        await using var provider = CreateProvider(connectionString);
        var store = provider.GetRequiredService<IOutboxStore>();
        var preparer = store.GetService(typeof(IOutboxPreparer)) as IOutboxPreparer
            ?? throw new NotSupportedException("The selected store cannot prepare immutable submissions.");
        var header = new SubmissionHeader { Correlation = Guid.NewGuid().ToString("N") };
        var originalCorrelation = header.Correlation;
        var originalPayload = JsonSerializer.SerializeToUtf8Bytes(new OrderAccepted("order-123"), SampleJson.Default.OrderAccepted);
        var message = new OutboundMessage("order-accepted", originalPayload, "orders")
        {
            TenantId = "sample-tenant",
            IsMultiTransport = true,
        };
        message.Headers["submission"] = header;
        message.TransportDeliveries.Add(new OutboundMessageTransport(message.Id, "primary"));
        message.TransportDeliveries.Add(new OutboundMessageTransport(message.Id, "audit"));

        // Choose once. A different deadline is a different submission, not a way to retry this one.
        var deadline = DateTimeOffset.UtcNow.AddHours(1);
        var prepared = await preparer.PrepareMessageAsync(message, deadline, CancellationToken.None);
        header.Correlation = "changed after preparation";
        message.Payload = [0];

        Require(await prepared.StageAsync(CancellationToken.None), OutboxStageResult.Staged);
        Require(await prepared.StageAsync(CancellationToken.None), OutboxStageResult.AlreadyStaged);

        // Re-preparing changed input with the same identity must not acknowledge it as the original.
        var different = await preparer.PrepareMessageAsync(message, deadline, CancellationToken.None);
        Require(await different.StageAsync(CancellationToken.None), OutboxStageResult.Conflict);
        var expired = await preparer.PrepareMessageAsync(new OutboundMessage("expired", [1], "orders"),
            DateTimeOffset.UnixEpoch, CancellationToken.None);
        Require(await expired.StageAsync(CancellationToken.None), OutboxStageResult.AdmissionExpired);

        if (connectionString is not null)
        {
            await VerifyRowsAsync(connectionString, prepared.MessageId, originalPayload, originalCorrelation);
        }
        else
        {
            await VerifyMemoryAsync(store, originalPayload, originalCorrelation);
            Require(await prepared.StageAsync(CancellationToken.None), OutboxStageResult.AlreadyStaged);
        }
        Console.WriteLine($"Verified {(useSql ? "SQL" : "in-memory")} prepared submission: Staged, AlreadyStaged, Conflict, AdmissionExpired; original payload, headers and two transports.");
    }

    private static ServiceProvider CreateProvider(string? connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var metadata = new OutboxMetadataSerialization(options => new SampleJson(options));
        if (connectionString is not null)
        {
            services.AddSqlServerOutboxStore(metadata, options => options.ConnectionString = connectionString);
        }
        else
        {
            services.AddSingleton(metadata);
            services.AddInMemoryOutboxStore(options => options.MaxPreparedSubmissions = 100);
        }
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task VerifyMemoryAsync(IOutboxStore store, byte[] originalPayload, string originalCorrelation)
    {
        var messages = (await store.GetUnsentMessagesAsync(10, CancellationToken.None)).ToArray();
        if (messages.Length != 1 || messages[0].TransportDeliveries.Count != 2
            || !originalPayload.AsSpan().SequenceEqual(messages[0].Payload)
            || ((JsonElement)messages[0].Headers["submission"]).GetProperty("correlation").GetString() != originalCorrelation)
        {
            throw new InvalidOperationException("The in-memory drain did not preserve the complete original submission.");
        }
    }

    private static async Task VerifyRowsAsync(string connectionString, string messageId, byte[] originalPayload, string originalCorrelation)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT (SELECT COUNT(*) FROM dbo.OutboxMessages WHERE Id=@id),
                   (SELECT COUNT(*) FROM dbo.OutboxMessageTransports WHERE MessageId=@id),
                   (SELECT COUNT(*) FROM dbo.OutboxSubmissions WHERE RecordKind=1 AND MessageId=@id);
            SELECT Payload, Headers FROM dbo.OutboxMessages WHERE Id=@id;
            """, connection);
        command.Parameters.Add("@id", System.Data.SqlDbType.NVarChar, 255).Value = messageId;
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync() || reader.GetInt32(0) != 1 || reader.GetInt32(1) != 2 || reader.GetInt32(2) != 1)
        {
            throw new InvalidOperationException("Expected one message, two transport rows and one atomic submission receipt.");
        }

        if (!await reader.NextResultAsync() || !await reader.ReadAsync()
            || !originalPayload.AsSpan().SequenceEqual((byte[])reader.GetValue(0)))
        {
            throw new InvalidOperationException("The persisted payload did not retain the original prepared value.");
        }
        using var headers = JsonDocument.Parse(reader.GetString(1));
        if (headers.RootElement.GetProperty("submission").GetProperty("correlation").GetString() != originalCorrelation)
        {
            throw new InvalidOperationException("The persisted header did not retain the original prepared value.");
        }

    }

    private static void Require(OutboxStageResult actual, OutboxStageResult expected)
    {
        if (actual != expected) { throw new InvalidOperationException($"Expected {expected}; received {actual}. Retain the original handle for reconciliation."); }
    }
}

internal sealed record OrderAccepted(string OrderId);
internal sealed class SubmissionHeader
{
    public string Correlation { get; set; } = string.Empty;
}

[JsonSerializable(typeof(OrderAccepted))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(SubmissionHeader))]
internal sealed partial class SampleJson : JsonSerializerContext;
