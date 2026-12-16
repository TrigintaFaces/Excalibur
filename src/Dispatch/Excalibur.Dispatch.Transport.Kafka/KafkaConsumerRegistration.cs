// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Confluent.Kafka;

using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composes one receive session and native-client owner per transport name.</summary>
internal static class KafkaConsumerRegistration
{
    internal static void Register(IServiceCollection services, string name, KafkaTransportOptions transportOptions)
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(RegistrationMarker)
            && descriptor.IsKeyedService && Equals(descriptor.ServiceKey, name)))
        {
            return;
        }

        // Capture registration order here, never by inspecting the mutable service collection from a provider.
        var first = !services.Any(descriptor => descriptor.ServiceType == typeof(RegistrationMarker));
        services.AddKeyedSingleton(name, new RegistrationMarker());
        services.TryAddSingleton(static _ => new ConsumerOwnership());
        services.TryAddKeyedSingleton(name, static (_, _) => new ConsumerProvenance());
        if (first)
        {
            services.TryAddSingleton<KafkaPartitionProgress>();
        }
        else
        {
            services.TryAddKeyedSingleton<KafkaPartitionProgress>(name);
        }

        var mappedTopics = KafkaTransportReceiveRegistration.ReceiveTopics(transportOptions, topic: null);
        var source = transportOptions.ConsumerOptions?.GroupId ?? name;
        services.TryAddKeyedSingleton(name, (sp, _) => CaptureSettings(sp, name, mappedTopics));

        if (first)
        {
            services.TryAddSingleton<IConsumer<string, byte[]>>(sp => CreateConsumer(sp, name, first));
        }
        else
        {
            services.TryAddKeyedSingleton<IConsumer<string, byte[]>>(name, (sp, _) => CreateConsumer(sp, name, first));
        }

        services.TryAddKeyedSingleton(name, (sp, _) =>
        {
            // An application factory can mutate options or fail. Capture receive decisions first, then
            // claim the resolved handle before any later construction can fail or another name can use it.
            var settings = sp.GetRequiredKeyedService<ReceiveSettings>(name);
            var ownership = sp.GetRequiredService<ConsumerOwnership>();
            var consumer = first
                ? sp.GetRequiredService<IConsumer<string, byte[]>>()
                : sp.GetRequiredKeyedService<IConsumer<string, byte[]>>(name);
            ownership.Claim(consumer, name);
            var provenance = sp.GetRequiredKeyedService<ConsumerProvenance>(name);

            // The raw factory result remains DI's sole native-client owner. Resolving it before this
            // session makes provider disposal drain the session before disposing the raw client.
            return new KafkaConsumerSession(consumer, Progress(sp, name, first), settings.Topics, source,
                sp.GetRequiredService<ILogger<KafkaConsumerSession>>(),
                closeConsumer: ReferenceEquals(provenance.CreatedConsumer, consumer));
        });
    }

    private static IConsumer<string, byte[]> CreateConsumer(IServiceProvider services, string name, bool first)
    {
        _ = services.GetRequiredKeyedService<ReceiveSettings>(name);
        var ownership = services.GetRequiredService<ConsumerOwnership>();
        var provenance = services.GetRequiredKeyedService<ConsumerProvenance>(name);
        var progress = Progress(services, name, first);
        var options = services.GetRequiredService<IOptionsMonitor<KafkaOptions>>().Get(name);
        var config = KafkaConsumerConfigBuilder.Build(options);
        var logger = services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Excalibur.Dispatch.Transport.Kafka.KafkaConsumerRebalance");
        var builder = new ConsumerBuilder<string, byte[]>(config);
        KafkaConsumerRebalance.Configure(builder, logger, progress);
        var consumer = builder.Build();

        // Raw clients can be resolved before either adapter. Publish ownership before returning that
        // handle, otherwise a second endpoint's external factory could alias it and claim it first.
        ownership.Claim(consumer, name);
        provenance.CreatedConsumer = consumer;
        return consumer;
    }

    private static KafkaPartitionProgress Progress(IServiceProvider services, string name, bool first) => first
        ? services.GetRequiredService<KafkaPartitionProgress>()
        : services.GetRequiredKeyedService<KafkaPartitionProgress>(name);

    private static ReceiveSettings CaptureSettings(IServiceProvider services, string name, string[] mappedTopics)
    {
        var options = services.GetRequiredService<IOptionsMonitor<KafkaOptions>>().Get(name);
        var topics = new List<string>(mappedTopics);
        if (!string.IsNullOrWhiteSpace(options.Topic) && !topics.Contains(options.Topic))
        {
            topics.Add(options.Topic);
        }

        return new ReceiveSettings([.. topics], options.Consumer.MaxPayloadBytes,
            options.Consumer.MaxBatchSize, TimeSpan.FromMilliseconds(options.Consumer.MaxPollIntervalMs * 0.9));
    }

    internal sealed record ReceiveSettings(string[] Topics, int? MaxPayloadBytes, int MaxBatchSize, TimeSpan HandlerBudget);

    private sealed class RegistrationMarker;

    private sealed class ConsumerProvenance
    {
        public object? CreatedConsumer { get; set; }
    }

    private sealed class ConsumerOwnership
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<object, string> _owners = new(ReferenceEqualityComparer.Instance);

        public void Claim(object consumer, string name)
        {
            lock (_gate)
            {
                if (_owners.TryGetValue(consumer, out var owner))
                {
                    if (!string.Equals(owner, name, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"Kafka consumer is already bound to transport '{owner}' and cannot also serve '{name}'. Register a distinct native consumer for each transport name.");
                    }
                    return;
                }

                // Retained for this provider's lifetime, including failed session construction and
                // adapter disposal. Neither event transfers subscription or settlement authority.
                _owners.Add(consumer, name);
            }
        }
    }
}
