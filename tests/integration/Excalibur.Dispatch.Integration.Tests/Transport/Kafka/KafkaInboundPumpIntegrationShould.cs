// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Text;

using Confluent.Kafka;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

/// <summary>
/// The inbound pump over a real Kafka broker (Testcontainers), wired through the public registrations: a record
/// whose handler always fails is dead-lettered once the inbox store's attempt count reaches the limit, and
/// records sharing a key are handled in the order they were produced.
/// </summary>
[Collection(ContainerCollections.Kafka)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "Kafka")]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class KafkaInboundPumpIntegrationShould(KafkaContainerFixture fixture)
{
	[Fact]
	public async Task Dead_letter_a_record_whose_handler_always_fails_at_the_attempt_limit()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "this arm needs Kafka and is never skipped");
		var topic = $"pump-poison-{Guid.NewGuid():N}";
		var probe = new Probe { AlwaysFail = true };
		await using var provider = Build(topic, probe, maxAttempts: 2);
		await ProduceAsync(topic, ("k", new Pay("p-1")));

		var pump = await StartAsync(provider);
		try
		{
			var copy = await ConsumeOneAsync($"{topic}.dead-letter", TimeSpan.FromSeconds(60));
			copy.ShouldNotBeNull("the poison record must reach the dead-letter topic");
			probe.Handled.Count.ShouldBe(2, "it is attempted exactly up to the limit, counted by the inbox store");
		}
		finally
		{
			await StopAsync(pump);
		}
	}

	[Fact]
	public async Task Keep_the_attempt_count_across_a_restart_of_the_consumer()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "this arm needs Kafka and is never skipped");
		var topic = $"pump-restart-{Guid.NewGuid():N}";
		var group = $"grp-{Guid.NewGuid():N}";
		var probe = new Probe { AlwaysFail = true };

		// The inbox store outlives both hosts, as a durable store outlives a process.
		await using var storeHost = new ServiceCollection().AddLogging().AddInMemoryInboxStore().BuildServiceProvider();
		var store = storeHost.GetRequiredService<IInboxStore>();
		await ProduceAsync(topic, ("k", new Pay("p-r")));

		// The first host attempts the record once and stops before the 1 s redelivery backoff elapses, so the
		// offset is never committed and the same group reads the record again after the restart. Disposing it
		// closes its consumer, so the group rebalances to the second host at once.
		var first = Build(topic, probe, maxAttempts: 3, group: group, store: store);
		var pump = await StartAsync(first);
		await WaitUntilAsync(() => !probe.Handled.IsEmpty, TimeSpan.FromSeconds(60));
		await StopAsync(pump);
		await first.DisposeAsync();

		await using var second = Build(topic, probe, maxAttempts: 3, group: group, store: store);
		pump = await StartAsync(second);
		try
		{
			var copy = await ConsumeOneAsync($"{topic}.dead-letter", TimeSpan.FromSeconds(60));
			copy.ShouldNotBeNull("the record must be dead-lettered after the restart");
			probe.Handled.Count.ShouldBe(3, "the limit counts attempts made before the restart, read back from the inbox store");
		}
		finally
		{
			await StopAsync(pump);
		}
	}

	[Fact]
	public async Task Handle_records_sharing_a_key_in_the_order_they_were_produced()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "this arm needs Kafka and is never skipped");
		var topic = $"pump-order-{Guid.NewGuid():N}";
		var probe = new Probe();
		await using var provider = Build(topic, probe, maxAttempts: 5, maxConcurrent: 4);
		var sent = Enumerable.Range(1, 8).Select(i => ("same-key", new Pay($"p-{i}"))).ToArray();
		await ProduceAsync(topic, sent);

		var pump = await StartAsync(provider);
		try
		{
			await WaitUntilAsync(() => probe.Handled.Count >= sent.Length, TimeSpan.FromSeconds(60));

			probe.Handled.ToArray().ShouldBe(sent.Select(static s => s.Item2.Id).ToArray());
		}
		finally
		{
			await StopAsync(pump);
		}
	}

	private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
	{
		var deadline = DateTime.UtcNow + timeout;
		while (!condition() && DateTime.UtcNow < deadline)
		{
			await Task.Delay(50);
		}
	}

	private ServiceProvider Build(
		string topic, Probe probe, int maxAttempts, int maxConcurrent = 1, string? group = null, IInboxStore? store = null)
	{
		MessageTypeRegistry.RegisterType<Pay>();
		var name = $"kafka-pump-{Guid.NewGuid():N}";
		var services = new ServiceCollection().AddLogging();
		_ = services.AddSingleton(probe);
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<Pay, PayHandler>();
		_ = services.AddScoped<IActionHandler<Pay>, PayHandler>();
		_ = services.AddDispatch(d => d.UseInbox());
		_ = services.AddInMemoryInboxStore();
		if (store is not null)
		{
			_ = services.AddSingleton(store);
		}

		_ = services.AddSingleton<IPayloadSerializer>(new JsonPayloadSerializer());
		_ = services.AddKafkaTransport(name, kafka => kafka
			.BootstrapServers(fixture.BootstrapServers)
			.RequireTls(false)
			.ConfigureConsumer(consumer => consumer
				.GroupId(group ?? $"grp-{Guid.NewGuid():N}")
				.AutoOffsetReset(KafkaOffsetReset.Earliest)
				.EnableAutoCommit(false))
			.MapTopic<Pay>(topic));
		_ = services.AddKafkaDeadLetterQueue(name);
		_ = services.AddTransportInboundPump(name, o =>
		{
			o.MaxDeliveryAttempts = maxAttempts;
			o.MaxConcurrentMessages = maxConcurrent;
		});
		return services.BuildServiceProvider();
	}

	private static async Task<IHostedService> StartAsync(ServiceProvider provider)
	{
		var pump = provider.GetServices<IHostedService>().Single(s => s.GetType().Name == "TransportInboundPump");
		await pump.StartAsync(CancellationToken.None);
		return pump;
	}

	private static async Task StopAsync(IHostedService pump)
	{
		using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
		await pump.StopAsync(stop.Token);
	}

	private async Task ProduceAsync(string topic, params (string Key, Pay Value)[] records)
	{
		using var producer = new ProducerBuilder<string, byte[]>(new ProducerConfig { BootstrapServers = fixture.BootstrapServers }).Build();
		foreach (var (key, value) in records)
		{
			var headers = new Headers { new Header("message-type", Encoding.UTF8.GetBytes(MessageNameHelper.GetDeclaredName(typeof(Pay))!)) };
			_ = await producer.ProduceAsync(topic, new Message<string, byte[]>
			{
				Key = key,
				Value = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value),
				Headers = headers,
			});
		}

		producer.Flush(TimeSpan.FromSeconds(10));
	}

	private async Task<Confluent.Kafka.ConsumeResult<string, byte[]>?> ConsumeOneAsync(string topic, TimeSpan timeout)
	{
		using var consumer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
		{
			BootstrapServers = fixture.BootstrapServers,
			GroupId = $"probe-{Guid.NewGuid():N}",
			AutoOffsetReset = AutoOffsetReset.Earliest,
			AllowAutoCreateTopics = true,
		}).Build();
		consumer.Subscribe(topic);
		var deadline = DateTime.UtcNow + timeout;
		while (DateTime.UtcNow < deadline)
		{
			try
			{
				var result = await Task.Run(() => consumer.Consume(TimeSpan.FromSeconds(1)));
				if (result?.Message is not null)
				{
					return result;
				}
			}
			catch (ConsumeException ex) when (ex.Error.Code == ErrorCode.UnknownTopicOrPart)
			{
				// The dead-letter topic is created by the first dead-letter write; keep polling until it exists.
				await Task.Delay(250);
			}
		}

		return null;
	}

	[MessageName("tests.pump.kafka-pay")]
	internal sealed record Pay(string Id) : IDispatchAction;

	internal sealed class Probe
	{
		public ConcurrentQueue<string> Handled { get; } = new();

		public bool AlwaysFail { get; init; }
	}

	internal sealed class PayHandler(Probe probe) : IActionHandler<Pay>
	{
		public async ValueTask HandleAsync(Pay action, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Handled.Enqueue(action.Id);
			await Task.Delay(50, cancellationToken);
			if (probe.AlwaysFail)
			{
				throw new TimeoutException("the payment provider timed out");
			}
		}
	}

	private sealed class JsonPayloadSerializer : IPayloadSerializer
	{
		public byte[] Serialize<T>(T value) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value);

		public T Deserialize<T>(byte[] data) => System.Text.Json.JsonSerializer.Deserialize<T>(data)!;

		public byte GetCurrentSerializerId() => 1;

		public string GetCurrentSerializerName() => "json";

		public byte[] SerializeObject(object value, Type type) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value, type);

		public object DeserializeObject(byte[] data, Type type) => System.Text.Json.JsonSerializer.Deserialize(data, type)!;
	}
}
