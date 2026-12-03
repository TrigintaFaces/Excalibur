// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Azure.Messaging.EventHubs;

using CloudNative.CloudEvents;

using Confluent.Kafka;

using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Options.CloudEvents;
using Excalibur.Dispatch.Transport.Azure;
using Excalibur.Dispatch.Transport.Kafka;
using Excalibur.Dispatch.Transport.RabbitMQ;

using Microsoft.Extensions.DependencyInjection;

using RabbitMQ.Client;

namespace Excalibur.Dispatch.Transport.Tests.CloudEvents;

/// <summary>
/// The transport CloudEvent adapter interfaces are public and registered provide-if-absent, which invites a
/// consumer to register their own. These arms bind that the consumer's implementation is the one the
/// transport encodes through, on the real container, for every transport that publishes such an interface.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Dispatch.CloudEvents")]
public sealed class CloudEventAdapterReplacementShould
{
	[Fact]
	public async Task EncodeKafkaMessagesThroughTheConsumerSuppliedAdapter()
	{
		var replacement = new KafkaReplacement();
		var services = Services();
		_ = services.AddSingleton<IKafkaCloudEventAdapter>(replacement);
		_ = services.AddCloudEventsForKafka();

		await AssertEncodesThroughAsync(services, replacement);
	}

	[Fact]
	public async Task EncodeRabbitMqMessagesThroughTheConsumerSuppliedAdapter()
	{
		var replacement = new RabbitMqReplacement();
		var services = Services();
		_ = services.AddSingleton<IRabbitMqCloudEventAdapter>(replacement);
		_ = services.AddCloudEventsForRabbitMq();

		await AssertEncodesThroughAsync(services, replacement);
	}

	[Fact]
	public async Task EncodeEventHubsMessagesThroughTheConsumerSuppliedAdapter()
	{
		var replacement = new EventHubsReplacement();
		var services = Services();
		_ = services.AddSingleton<IAzureEventHubsCloudEventAdapter>(replacement);
		_ = services.AddCloudEventsForEventHubs();

		await AssertEncodesThroughAsync(services, replacement);
	}

	// LIVENESS: the arms above are satisfied by a registration that only works when replaced.
	[Fact]
	public void EncodeThroughTheBuiltInAdapterWhenNoneIsSupplied()
	{
		var services = Services();
		_ = services.AddCloudEventsForKafka();
		_ = services.AddCloudEventsForRabbitMq();
		_ = services.AddCloudEventsForEventHubs();

		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<ICloudEventEncoder<Message<string, string>>>()
			.ShouldBeSameAs(provider.GetRequiredService<IKafkaCloudEventAdapter>());
		provider.GetRequiredService<ICloudEventEncoder<(IBasicProperties properties, ReadOnlyMemory<byte> body)>>()
			.ShouldBeSameAs(provider.GetRequiredService<IRabbitMqCloudEventAdapter>());
		provider.GetRequiredService<ICloudEventEncoder<EventData>>()
			.ShouldBeSameAs(provider.GetRequiredService<IAzureEventHubsCloudEventAdapter>());
		provider.GetRequiredService<IKafkaCloudEventAdapter>().ShouldNotBeOfType<KafkaReplacement>();
	}

	private static ServiceCollection Services()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(TestCloudEventSerializers.Reflection);
		return services;
	}

	private static async Task AssertEncodesThroughAsync<TOutbound>(ServiceCollection services, Recording<TOutbound> replacement)
	{
		await using var provider = services.BuildServiceProvider();

		// The path the envelope bridge takes: the adapter for this transport-message type, then encode.
		var bridgeAdapter = provider.GetServices<ICloudEventEncoderAdapter>()
			.Single(adapter => adapter.TransportMessageType == typeof(TOutbound));
		_ = await bridgeAdapter.ToTransportAsync(
			new CloudEvent { Id = "1", Type = "t", Source = new Uri("urn:test") }, CloudEventMode.Binary, CancellationToken.None);

		replacement.Calls.ShouldBe(1);
		provider.GetRequiredService<ICloudEventEncoder<TOutbound>>().ShouldBeSameAs(replacement);
	}

	private abstract class Recording<TOutbound>(TOutbound message) : ICloudEventEncoder<TOutbound>
	{
		public int Calls { get; private set; }

		public CloudEventOptions Options { get; } = new();

		public Task<TOutbound> ToTransportMessageAsync(CloudEvent cloudEvent, CloudEventMode mode, CancellationToken cancellationToken)
		{
			Calls++;
			return Task.FromResult(message);
		}
	}

	private sealed class KafkaReplacement() : Recording<Message<string, string>>(new()), IKafkaCloudEventAdapter;

	private sealed class RabbitMqReplacement()
		: Recording<(IBasicProperties properties, ReadOnlyMemory<byte> body)>((new global::RabbitMQ.Client.BasicProperties(), default)),
			IRabbitMqCloudEventAdapter;

	private sealed class EventHubsReplacement() : Recording<EventData>(new()), IAzureEventHubsCloudEventAdapter;
}
