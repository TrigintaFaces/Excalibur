// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using System.Text;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Options.Delivery;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace AtLeastOnceWithInbox;

internal static class InboxDemo
{
    private const string Handler = "AtLeastOnceWithInbox.OrderHandler.v1";
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(5);

    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        var messageId = $"inbox-sample-{Guid.NewGuid():N}";
        await using var provider = CreateProvider(connectionString, "sample-tenant");
        var store = provider.GetRequiredService<IInboxStore>();
        var leased = (ILeasedInboxStore)store;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var effects = 0;
        var deliveries = Enumerable.Range(0, 16).Select(async _ =>
        {
            await start.Task.WaitAsync(cancellationToken);
            var lease = await leased.TryAcquireLeaseAsync(messageId, Handler, LeaseDuration, cancellationToken);
            if (Interlocked.Increment(ref attempts) == 16)
            {
                allAcquired.TrySetResult();
            }

            if (lease is null)
            {
                // Busy and already processed are both possible; this is not a broker ACK decision.
                return false;
            }

            // Hold the winner until all competing acquisition calls have returned.
            await allAcquired.Task.WaitAsync(cancellationToken);
            Interlocked.Increment(ref effects); // The demonstration handler's observable effect.
            Require(await leased.CompleteAsync(messageId, Handler, lease.Value, cancellationToken), "Lease completion was rejected.");
            return true;
        }).ToArray();
        start.SetResult();
        var outcomes = await Task.WhenAll(deliveries);
        Require(outcomes.Count(completed => completed) == 1 && effects == 1, "Concurrent delivery did not produce one completed effect.");
        Require(await store.IsProcessedAsync(messageId, Handler, cancellationToken), "Completed entry was not persisted.");
        Require(await leased.TryAcquireLeaseAsync(messageId, Handler, LeaseDuration, cancellationToken) is null, "Processed duplicate was admitted.");

        await using var freshProvider = CreateProvider(connectionString, "sample-tenant");
        Require(await freshProvider.GetRequiredService<IInboxStore>().IsProcessedAsync(messageId, Handler, cancellationToken),
            "Fresh provider did not observe completion.");

        await using var neighborProvider = CreateProvider(connectionString, "neighbor-tenant");
        var neighbor = neighborProvider.GetRequiredService<IInboxStore>();
        Require(!await neighbor.IsProcessedAsync(messageId, Handler, cancellationToken), "Tenant neighbor observed another tenant's completion.");
        var neighborLeased = (ILeasedInboxStore)neighbor;
        var neighborLease = await neighborLeased.TryAcquireLeaseAsync(messageId, Handler, LeaseDuration, cancellationToken)
            ?? throw new InvalidOperationException("Neighbor tenant was not independently admitted.");
        Require(await neighborLeased.CompleteAsync(messageId, Handler, neighborLease, cancellationToken), "Neighbor completion failed.");

        var retryId = messageId + "-retry";
        var failedLease = await leased.TryAcquireLeaseAsync(retryId, Handler, LeaseDuration, cancellationToken)
            ?? throw new InvalidOperationException("Initial retry scenario was not admitted.");
        // Simulate a handler rejection BEFORE any effect. Never fail a claim because completion is uncertain.
        Require(await leased.FailAsync(retryId, Handler, failedLease, "Simulated handler failure before effect", cancellationToken),
            "Failure could not be recorded under the acquired lease.");
        Require(!await store.IsProcessedAsync(retryId, Handler, cancellationToken), "Failed handler became processed.");
        var retryLease = await leased.TryAcquireLeaseAsync(retryId, Handler, LeaseDuration, cancellationToken)
            ?? throw new InvalidOperationException("Failed handler was not re-admitted.");
        Require(await leased.CompleteAsync(retryId, Handler, retryLease, cancellationToken), "Retry completion failed.");
        Require(await store.IsProcessedAsync(retryId, Handler, cancellationToken), "Retry did not persist completion.");

        Console.WriteLine($"PASS {messageId}: 16 concurrent attempts, 1 effect, 1 completion, processed duplicate suppressed.");
        Console.WriteLine("PASS fresh-provider readback, exact tenant separation, failed attempt re-admitted and completed.");
        Console.WriteLine("Consumer-side demonstration only; no broker publication or atomic external business effect is claimed.");
    }

    public static async Task ProvisionAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("InboxSchema.sql")
            ?? throw new InvalidOperationException("Canonical inbox schema resource is missing.");
        using var reader = new StreamReader(resource);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var batch = new StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.Equals(line.Trim(), "GO", StringComparison.OrdinalIgnoreCase))
            {
                await ExecuteBatchAsync(connection, batch.ToString(), cancellationToken);
                batch.Clear();
            }
            else
            {
                batch.AppendLine(line);
            }
        }

        await ExecuteBatchAsync(connection, batch.ToString(), cancellationToken);
    }

    private static ServiceProvider CreateProvider(string connectionString, string tenant)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ITenantContext>(new SampleTenant(tenant));
        services.Configure<TenantContextOptions>(options => options.RequireTenant = true);
        services.AddExcaliburInbox(inbox => inbox.UseSqlServer(sql => sql.ConnectionString(connectionString)));
        // Illustrative producer policy: this bounded consumer demonstration does not run an outbox drain.
        services.Configure<OutboxDeliveryOptions>(options => options.DeliveryGuarantee = OutboxDeliveryGuarantee.AtLeastOnce);
        return services.BuildServiceProvider();
    }

    private static async Task ExecuteBatchAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return;
        }

#pragma warning disable CA2100 // SQL is exclusively the embedded canonical schema, never configuration or message data.
        await using var command = new SqlCommand(sql, connection);
#pragma warning restore CA2100
        command.CommandTimeout = 30;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class SampleTenant(string tenantId) : ITenantContext
    {
        public string TenantId => tenantId;
        public bool HasTenant => true;
    }
}
