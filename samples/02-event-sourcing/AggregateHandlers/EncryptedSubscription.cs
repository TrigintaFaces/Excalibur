// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Compliance;
using Excalibur.Compliance.Configuration;
using Excalibur.Compliance.CryptoShredding;
using Excalibur.Compliance.Encryption;
using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Encryption.Decorators;
using Excalibur.EventSourcing.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.Examples.AggregateHandlers;

public static class EncryptedSubscription
{
    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddDataSubjectHashing();
        services.Configure<DataSubjectHashingOptions>(options =>
            options.Pepper = "sample-only-pepper-not-a-secret-0123456789abcdef");
        services.AddEncryption(builder => builder.UseInMemoryKeyManagement("sample").SetAsPrimary("sample"));
        services.AddInMemoryErasureStore();
        services.AddEventSourcingCryptoShredding();
    }

    public static async Task VerifyAsync()
    {
        await using var provider = Program.CreateProvider(configureServices: ConfigureServices);
        var hosted = provider.GetServices<IHostedService>().ToArray();
        foreach (var service in hosted) { await service.StartAsync(CancellationToken.None); }
        try
        {
            await using var scope = provider.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredKeyedService<IEventStore>("default");
            if (store is not EncryptingEventStoreDecorator)
            {
                throw new InvalidOperationException("The public crypto-shredding registration must decorate the selected store.");
            }
            var id = Guid.NewGuid().ToString();
            var manager = scope.ServiceProvider.GetRequiredService<IEventSubscriptionManager>();
            var subscription = manager.CreateSubscription("encrypted-customers", new EventSubscriptionOptions
            {
                StartPosition = SubscriptionStartPosition.End,
                PollingInterval = TimeSpan.FromMilliseconds(10),
                BufferSize = 1,
            });
            var received = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            await subscription.SubscribeAsync(id, "Customer", events =>
            {
                if (events.Count == 1 && events[0] is CustomerNamed named) { received.TrySetResult(named.Name); }
                return Task.CompletedTask;
            }, CancellationToken.None);
            var personal = new CustomerNamed { SubjectId = "sample-subject", Name = "Ada" };
            var encoder = scope.ServiceProvider.GetRequiredService<EventDataEncoder>();
            var append = await store.AppendAsync(id, "Customer", encoder.Encode([personal], id, "Customer"), -1, CancellationToken.None);
            if (!append.Success || await StoredInPlaintextAsync(scope.ServiceProvider, id, "Ada"))
            {
                throw new InvalidOperationException("The personal field must be encrypted before persistence.");
            }
            if (await received.Task.WaitAsync(TimeSpan.FromSeconds(30)) != "Ada")
            {
                throw new InvalidOperationException("The bounded subscription did not decrypt the personal field.");
            }
            Console.WriteLine("PASS encrypted bounded subscription with real AES-GCM and generated event metadata.");
        }
        finally
        {
            foreach (var service in hosted.Reverse()) { await service.StopAsync(CancellationToken.None); }
        }
    }

    // Reads the bytes the undecorated store holds: the personal field must be ciphertext at rest.
    private static async Task<bool> StoredInPlaintextAsync(IServiceProvider services, string id, string value)
    {
        var raw = services.GetRequiredKeyedService<IEventStore>("inmemory");
        var stored = (await raw.LoadAsync(id, "Customer", CancellationToken.None)).Single();
        return System.Text.Encoding.UTF8.GetString(stored.EventData!).Contains($"\"{value}\"", StringComparison.Ordinal);
    }
}

[MessageName("AggregateSample.CustomerNamed")]
public sealed record CustomerNamed : DomainEvent
{
    [DataSubjectId]
    public string SubjectId { get; set; } = string.Empty;

    [PersonalData]
    public string? Name { get; set; }
}
