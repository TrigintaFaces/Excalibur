// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Security;
using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Builders;
using Excalibur.Dispatch.Transport.Diagnostics;
using Excalibur.Dispatch.Transport.RabbitMQ;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the RabbitMQ transport's keyed sender, receiver and subscriber.</summary>
internal static class RabbitMQTransportEndpointRegistration
{
	/// <summary>
	/// The default QoS prefetch count applied to a subscriber when no queue-specific value is
	/// configured. Matches the documented default on <see cref="RabbitMQQueueOptions.PrefetchCount"/>.
	/// </summary>
	private const ushort DefaultPrefetchCount = 100;

	/// <summary>
	/// Registers the rich <see cref="ITransportSender"/> and <see cref="ITransportReceiver"/>
	/// implementations keyed by transport name so they are instantiated and reachable on the
	/// <c>AddRabbitMQTransport</c> path instead of orphaned. <c>TryAdd*</c> lets a consumer
	/// override the registration (Microsoft-first). Publisher-confirm behavior is layered on
	/// this wired seam.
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
		RabbitMQTransportOptions transportOptions)
	{
		var queueOptions = transportOptions.Topology.Queues.Count > 0
			? transportOptions.Topology.Queues[0]
			: null;
		var queueName = queueOptions?.Name ?? name;
		var exchange = transportOptions.Topology.Exchanges.Count > 0
			? transportOptions.Topology.Exchanges[0].Name
			: string.Empty;
		var destination = string.IsNullOrEmpty(exchange) ? queueName : exchange;

		// give the unified sender a DEDICATED channel with publisher confirms + tracking ENABLED
		// so BasicPublishAsync awaits the broker ack = at-least-once —
		// instead of the shared channel whose confirms are off-by-default (advertised-but-inert). The
		// receiver/bus stay on the shared channel; this keyed channel is owned/disposed by the container.
		// The SUBSCRIBER no longer stays there -- see RegisterSubscriber. This sentence read
		// "receiver/bus" while the subscriber was ALSO on the shared channel, and the subscriber's
		// presence there is what made per-transport prefetch inert.
		var senderChannelKey = $"{name}:sender-confirms";
		services.TryAddKeyedSingleton<IChannel>(senderChannelKey, (sp, _) =>
		{
			var connection = sp.GetRequiredService<IConnection>();
			var createOptions = new CreateChannelOptions(
				true,
				true,
				outstandingPublisherConfirmationsRateLimiter: null,
				consumerDispatchConcurrency: null);
			return RabbitMQTransportServiceCollectionExtensions.ExecuteSync(() => connection.CreateChannelAsync(createOptions));
		});

		services.TryAddKeyedProtectedSender(name, (sp, _) =>
		{
			var channel = sp.GetRequiredKeyedService<IChannel>(senderChannelKey);
			var logger = sp.GetRequiredService<ILogger<RabbitMqTransportSender>>();
			return new RabbitMqTransportSender(channel, destination, exchange, queueName, logger).WithCloudEventEncoding();
		});

		services.TryAddKeyedProtectedReceiver(name, (sp, _) =>
		{
			var logger = sp.GetRequiredService<ILogger<RabbitMqTransportReceiver>>();
			var options = sp.GetRequiredService<IOptionsMonitor<RabbitMqOptions>>().Get(name);

			// Its own channel, not the bus's: the broker closes a channel on a refused poll (a queue that does not exist
			// yet), and that must not close the channel the bus publishes on. The factory replaces it. A channel the
			// caller supplied is used as given and cannot be replaced.
			var named = sp.GetRequiredKeyedService<NamedRabbitMqChannel>(name);
			Func<CancellationToken, Task<IChannel>>? openChannel = named.Connection is { } connection
				? cancellationToken => connection.CreateChannelAsync(options: null, cancellationToken)
				: null;
			var channel = openChannel is null ? named.Channel : RabbitMQTransportServiceCollectionExtensions.ExecuteSync(() => openChannel(CancellationToken.None));

			// The transport's own topology, declared before the first poll, so a consumer-only service that starts
			// before anything has published finds its queue.
			var topology = new RabbitMqTopologyInitializer(
				options,
				sp.GetService<IOptionsMonitor<RabbitMqCloudEventOptions>>()?.Get(name),
				sp.GetService<ILogger<RabbitMqTopologyInitializer>>(),
				transportOptions.Topology,
				transportOptions.EnableDeadLetter ? transportOptions.DeadLetter : null);

			return new RabbitMqTransportReceiver(
					channel, queueName, queueName, logger, options.Consumption.MaxPayloadBytes,
					hasDeadLetterExchange: options.DeadLetter.EnableDeadLetterExchange && !string.IsNullOrWhiteSpace(options.DeadLetter.DeadLetterExchange),
					channelFactory: openChannel,
					ensureTopology: topology.EnsureInitializedAsync)
				.WithCloudEventDecoding(CloudEventBinding.HouseConvention);
		});
	}

	/// <summary>
	/// Registers a keyed <see cref="ITransportSubscriber"/> composed with telemetry.
	/// </summary>
	internal static void RegisterSubscriber(
		IServiceCollection services,
		string name,
		RabbitMQTransportOptions transportOptions)
	{
		_ = services.AddMetrics();
		// THE SUBSCRIBER GETS ITS OWN CHANNEL, and this is the fix rather than a tidy-up. BasicQos is
		// CHANNEL-SCOPED in AMQP. The subscriber is what applies PrefetchCount -- it calls
		// _channel.BasicQosAsync(prefetchCount: _prefetchCount) -- and every named transport's subscriber
		// resolved the SAME unkeyed singleton IChannel. So PrefetchCount was advertised and configured per
		// named transport and applied PROCESS-WIDE: the last registration to run won, every other
		// transport's setting was silently overwritten, and nothing reported it. A consumer who set a low
		// prefetch on one transport to bound its memory got another transport's value instead.
		//
		// No publisher confirms on this one, unlike the sender's: it only consumes, so enabling
		// confirmation tracking would allocate that machinery for nothing.
		//
		// THE RECEIVER DELIBERATELY STAYS on the shared channel. It never calls BasicQos, so it was not
		// the cause -- what it got was whichever prefetch the last subscriber happened to set. With the
		// subscribers moved off, nothing calls BasicQos there and the receiver takes the broker default:
		// a predictable value rather than an arbitrary one, and the behaviour change this fix carries.
		var subscriberChannelKey = $"{name}:subscriber-qos";
		services.TryAddKeyedSingleton<IChannel>(subscriberChannelKey, (sp, _) =>
		{
			var connection = sp.GetRequiredService<IConnection>();
			var createOptions = new CreateChannelOptions(
				false,
				false,
				outstandingPublisherConfirmationsRateLimiter: null,
				consumerDispatchConcurrency: null);
			return RabbitMQTransportServiceCollectionExtensions.ExecuteSync(() => connection.CreateChannelAsync(createOptions));
		});

		_ = services.AddKeyedSingleton(name, (sp, _) =>
		{
			var channel = sp.GetRequiredKeyedService<IChannel>(subscriberChannelKey);
			var logger = sp.GetRequiredService<ILogger<RabbitMqTransportSubscriber>>();
			var queueOptions = transportOptions.Topology.Queues.Count > 0
				? transportOptions.Topology.Queues[0]
				: null;
			var queueName = queueOptions?.Name ?? name;
			// Honor the documented default prefetch (100) when no queue-specific value is configured,
			// rather than falling back to 0 which disables QoS (unbounded prefetch).
			var prefetchCount = queueOptions?.PrefetchCount ?? DefaultPrefetchCount;
			var maxPayloadBytes = sp.GetRequiredService<IOptionsMonitor<RabbitMqOptions>>().Get(name).Consumption.MaxPayloadBytes;
			var nativeSubscriber = new RabbitMqTransportSubscriber(
				channel,
				queueName,
				queueName,
				logger,
				prefetchCount,
				prefetchGlobal: false,
				maxPayloadBytes);

			var meter = sp.GetRequiredService<IMeterFactory>().Create(TransportTelemetryConstants.MeterName(name));
			var activitySource = new ActivitySource(TransportTelemetryConstants.ActivitySourceName(name));

			return new TransportSubscriberBuilder(nativeSubscriber.WithCloudEventDecoding(CloudEventBinding.HouseConvention))
				.UseTelemetry(name, meter, activitySource)
				.Build();
		});
	}
}
