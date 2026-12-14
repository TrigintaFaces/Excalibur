// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Builders;
using Excalibur.Dispatch.Transport.Diagnostics;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the Kafka receive side (sender/receiver pair and push subscriber); split from
/// <see cref="KafkaTransportServiceCollectionExtensions"/> to keep each registration class within the coupling limit.
/// </summary>
internal static class KafkaTransportReceiveRegistration
{
	/// <summary>
	/// Registers the rich <see cref="ITransportSender"/> and <see cref="ITransportReceiver"/>
	/// implementations keyed by transport name so they are instantiated and reachable on the
	/// <c>AddKafkaTransport</c> path instead of orphaned. <c>TryAdd*</c> lets a consumer
	/// override the registration (Microsoft-first).
	/// </summary>
	/// <remarks>
	/// Unconditional registration is intentional: capabilities are
	/// lazy factory lambdas that construct no infrastructure at registration time, so the
	/// registered-iff-configured guard is scoped to eager-construct transports (GooglePubSub) only.
	/// See the authoritative contract on <c>AwsSqsTransportServiceCollectionExtensions.RegisterTransportSenderReceiver</c>.
	/// </remarks>
	internal static void RegisterTransportSenderReceiver(
		IServiceCollection services,
		string name,
		KafkaTransportOptions transportOptions)
	{
		_ = services.AddMetrics();
		var source = transportOptions.ConsumerOptions?.GroupId ?? name;

		services.TryAddKeyedProtectedSender(name, (sp, _) =>
		{
			var producer = sp.GetRequiredService<IProducer<string, byte[]>>();
			var logger = sp.GetRequiredService<ILogger<KafkaTransportSender>>();
			return new KafkaTransportSender(producer, name, logger).WithCloudEventEncoding();
		});

		var decodeConfluentFraming = transportOptions.UseSchemaRegistryEnabled && transportOptions.SchemaRegistry is not null;

		services.TryAddKeyedProtectedReceiver(name, (sp, _) =>
		{
			var deadLetterManager = ResolveDeadLetterManager(sp, name);
			var session = sp.GetRequiredService<KafkaConsumerSession>();
			var logger = sp.GetRequiredService<ILogger<KafkaTransportReceiver>>();
			var consumerOptions = sp.GetRequiredService<IOptionsMonitor<KafkaOptions>>().Get(name).Consumer;
			var maxPayloadBytes = consumerOptions.MaxPayloadBytes;

			// READ, not defaulted. KafkaOptions.Consumer.MaxBatchSize is a documented, Range-validated
			// option with a fluent builder behind it, and the receiver used a private const instead --
			// so a host calling MaxBatchSize(500) had the value carried through three types and then
			// ignored. Advertised and unwired.
			var maxBatchSize = consumerOptions.MaxBatchSize;

			// A record that cannot become a message goes to the dead-letter queue AddKafkaDeadLetterQueue registered
			// under this transport's name; without one it is discarded with an Error log and a metric.
			var meter = sp.GetRequiredService<IMeterFactory>().Create(TransportTelemetryConstants.MeterName(name));
			var poison = new KafkaPoisonRecordRouter(deadLetterManager, meter, source, logger);
			return KafkaTransportReceiver.CreateShared(
					session, source, logger, maxPayloadBytes, decodeConfluentFraming, poison, maxBatchSize)
				.WithCloudEventDecoding(CloudEventBinding.Kafka);
		});
	}

	/// <summary>
	/// The topics a receiver consumes: every topic a message type is mapped to, and the transport's own topic.
	/// </summary>
	internal static string[] ReceiveTopics(KafkaTransportOptions transportOptions, string? topic)
	{
		var topics = new List<string>();
		foreach (var mapped in transportOptions.TopicMappings.Values)
		{
			if (!topics.Contains(mapped))
			{
				topics.Add(mapped);
			}
		}

		if (!string.IsNullOrWhiteSpace(topic) && !topics.Contains(topic))
		{
			topics.Add(topic);
		}

		return [.. topics];
	}

	/// <summary>
	/// Registers a keyed <see cref="ITransportSubscriber"/> composed with telemetry.
	/// </summary>
	internal static void RegisterSubscriber(
		IServiceCollection services,
		string name,
		KafkaTransportOptions transportOptions)
	{
		_ = services.AddMetrics();
		var decodeConfluentFraming = transportOptions.UseSchemaRegistryEnabled && transportOptions.SchemaRegistry is not null;

		_ = services.AddKeyedSingleton(name, (sp, _) =>
		{
			var deadLetterManager = ResolveDeadLetterManager(sp, name);
			var session = sp.GetRequiredService<KafkaConsumerSession>();
			var logger = sp.GetRequiredService<ILogger<KafkaTransportSubscriber>>();
			var source = transportOptions.ConsumerOptions?.GroupId ?? name;
			var consumerOptions = sp.GetRequiredService<IOptionsMonitor<KafkaOptions>>().Get(name).Consumer;
			var maxPayloadBytes = consumerOptions.MaxPayloadBytes;

			// A handler must finish inside max.poll.interval.ms or the consumer is evicted; 10% is left for the poll.
			var handlerBudget = TimeSpan.FromMilliseconds(consumerOptions.MaxPollIntervalMs * 0.9);
			// The session shares the native consumer's subscription, tracker, and settlement authority.
			var meter = sp.GetRequiredService<IMeterFactory>().Create(TransportTelemetryConstants.MeterName(name));
			var poison = new KafkaPoisonRecordRouter(deadLetterManager, meter, source, logger);
			var nativeSubscriber = KafkaTransportSubscriber.CreateShared(
				session, source, logger, maxPayloadBytes, decodeConfluentFraming, poison, handlerBudget, meter);

			var activitySource = new ActivitySource(TransportTelemetryConstants.ActivitySourceName(name));

			return new TransportSubscriberBuilder(nativeSubscriber.WithCloudEventDecoding(CloudEventBinding.Kafka))
				.UseTelemetry(name, meter, activitySource)
				.Build();
		});
	}

	private static IDeadLetterQueueManager? ResolveDeadLetterManager(IServiceProvider services, string name)
	{
		var manager = services.GetKeyedService<IDeadLetterQueueManager>(name);
		if (string.Equals(name, "default", StringComparison.Ordinal)
			&& manager is KafkaDeadLetterQueueManager { IsLegacyUnnamed: true })
		{
			throw new InvalidOperationException(
				"The legacy unnamed Kafka dead-letter manager is for direct administration. "
				+ "For a receive endpoint named 'default', call AddKafkaDeadLetterQueue(\"default\", ...) "
				+ "to select that endpoint's named options before consuming source records.");
		}
		return manager;
	}

}
