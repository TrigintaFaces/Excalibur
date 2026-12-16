// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Net.Http.Json;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using RabbitMQ.Client;

using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Integration.Tests.Transport.RabbitMQ;

/// <summary>
/// The inbound pump over a real RabbitMQ broker (Testcontainers), wired through the public registrations, on a
/// classic queue whose dead-letter exchange the test declares as a consumer's own topology would: a message whose
/// handler always fails reaches the dead-letter queue at the attempt limit counted by the inbox store, a second
/// copy of a message arriving while the first is being handled is not handled twice and is not lost, and a queue
/// read by one handler at a time is handled in publish order.
/// </summary>
[Collection(ContainerCollections.RabbitMQ)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "RabbitMQ")]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class RabbitMqInboundPumpIntegrationShould(RabbitMqContainerFixture fixture)
{
	private const string DeadLetterRoutingKey = "dead";
	private const string PumpUser = "pump-tests";

	// The transport refuses the broker's default credentials, so the pump connects as a user the test creates.
	private static readonly string PumpPassword = Guid.NewGuid().ToString("N");
	private static readonly SemaphoreSlim UserGate = new(1, 1);
	private static bool _userCreated;

	[Fact]
	public async Task Dead_letter_a_message_whose_handler_always_fails_at_the_attempt_limit()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "this arm needs RabbitMQ and is never skipped");
		var (queue, deadLetterQueue, exchange) = await DeclareAsync();
		var probe = new Probe { AlwaysFail = true };
		await using var provider = Build(queue, exchange, probe, maxAttempts: 2);
		await PublishAsync(queue, ("m-1", new Pay("p-1")));

		var pump = await StartAsync(provider);
		try
		{
			(await WaitForMessageAsync(deadLetterQueue, TimeSpan.FromSeconds(60)))
				.ShouldBeTrue("the poison message must reach the dead-letter queue");
			probe.Handled.Count.ShouldBe(2, "it is attempted exactly up to the limit, counted by the inbox store");
		}
		finally
		{
			await StopAsync(pump);
		}
	}

	[Fact]
	public async Task Handle_a_second_copy_arriving_during_the_first_exactly_once_and_settle_both()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "this arm needs RabbitMQ and is never skipped");
		var (queue, deadLetterQueue, exchange) = await DeclareAsync();
		var probe = new Probe { HandlerDelay = TimeSpan.FromSeconds(1) };
		await using var provider = Build(queue, exchange, probe, maxAttempts: 5, maxConcurrent: 2);

		// Two copies of one message, as a publisher retry or a redelivery produces, read concurrently.
		await PublishAsync(queue, ("m-dup", new Pay("p-dup")), ("m-dup", new Pay("p-dup")));

		var pump = await StartAsync(provider);
		try
		{
			await WaitUntilAsync(async () => !probe.Handled.IsEmpty && await ReadyCountAsync(queue) == 0, TimeSpan.FromSeconds(60));

			// The in-flight copy is requeued and redelivered after the backoff, then suppressed as a duplicate.
			await Task.Delay(TimeSpan.FromSeconds(4));
		}
		finally
		{
			await StopAsync(pump);
		}

		// Stopping returns any unacknowledged delivery to the queue, so an empty queue means both copies settled.
		probe.Handled.Count.ShouldBe(1, "the handler runs once, not zero times and not twice");
		(await ReadyCountAsync(queue)).ShouldBe(0u, "neither copy is left unsettled");
		(await ReadyCountAsync(deadLetterQueue)).ShouldBe(0u, "a duplicate is not dead-lettered");
	}

	[Fact]
	public async Task Handle_a_queue_read_one_at_a_time_in_publish_order()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "this arm needs RabbitMQ and is never skipped");
		var (queue, _, exchange) = await DeclareAsync();
		var probe = new Probe();
		await using var provider = Build(queue, exchange, probe, maxAttempts: 5);
		var sent = Enumerable.Range(1, 8).Select(i => ($"m-o{i}", new Pay($"p-{i}"))).ToArray();
		await PublishAsync(queue, sent);

		var pump = await StartAsync(provider);
		try
		{
			await WaitUntilAsync(() => Task.FromResult(probe.Handled.Count >= sent.Length), TimeSpan.FromSeconds(60));
			probe.Handled.ToArray().ShouldBe(sent.Select(static s => s.Item2.Id).ToArray());
		}
		finally
		{
			await StopAsync(pump);
		}
	}

	[Fact]
	public async Task Receive_a_message_published_after_the_pump_started_on_the_queue_the_transport_declares()
	{
		// A consumer-only service starts its pump before anything has published, so nothing has declared the queue.
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "this arm needs RabbitMQ and is never skipped");
		await EnsurePumpUserAsync();
		var id = Guid.NewGuid().ToString("N");
		var queue = $"pump-first-{id}";
		var probe = new Probe();
		await using var provider = Build(queue, $"pump-first-{id}.dlx", probe, maxAttempts: 5);

		var pump = await StartAsync(provider);
		try
		{
			await Task.Delay(TimeSpan.FromSeconds(2));
			await PublishAsync(queue, ("m-first", new Pay("p-first")));

			await WaitUntilAsync(() => Task.FromResult(!probe.Handled.IsEmpty), TimeSpan.FromSeconds(30));
			probe.Handled.ToArray().ShouldBe(["p-first"], "the receiver declared its queue at start, so the publish was routed to it");
		}
		finally
		{
			await StopAsync(pump);
		}
	}

	[Fact]
	public async Task Recover_its_channel_after_polling_a_queue_that_did_not_exist_yet()
	{
		// No queue is configured, so the receiver polls the queue named after the transport, which another service
		// creates later. Each poll before then is refused with 404 NOT_FOUND, and the broker closes the channel.
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "this arm needs RabbitMQ and is never skipped");
		await EnsurePumpUserAsync();
		var name = $"rabbit-pump-late-{Guid.NewGuid():N}";
		var probe = new Probe();
		await using var provider = Build(queue: null, $"{name}.dlx", probe, maxAttempts: 5, name: name);

		var pump = await StartAsync(provider);
		try
		{
			await Task.Delay(TimeSpan.FromSeconds(3));
			await using (var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync())
			await using (var channel = await connection.CreateChannelAsync())
			{
				_ = await channel.QueueDeclareAsync(name, durable: false, exclusive: false, autoDelete: false);
			}

			await PublishAsync(name, ("m-late", new Pay("p-late")));

			await WaitUntilAsync(() => Task.FromResult(!probe.Handled.IsEmpty), TimeSpan.FromSeconds(30));
			probe.Handled.ToArray().ShouldBe(["p-late"], "the receiver replaced the channel the 404 closed");
		}
		finally
		{
			await StopAsync(pump);
		}
	}

	private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
	{
		var deadline = DateTime.UtcNow + timeout;
		while (!await condition() && DateTime.UtcNow < deadline)
		{
			await Task.Delay(100);
		}
	}

	private async Task EnsurePumpUserAsync()
	{
		await UserGate.WaitAsync();
		try
		{
			if (_userCreated)
			{
				return;
			}

			using var http = new HttpClient { BaseAddress = new Uri(fixture.ManagementUrl) };
			http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
				"Basic",
				Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
					$"{RabbitMqContainerFixture.DefaultUsername}:{RabbitMqContainerFixture.DefaultPassword}")));
			using var user = await http.PutAsJsonAsync($"/api/users/{PumpUser}", new { password = PumpPassword, tags = string.Empty });
			_ = user.EnsureSuccessStatusCode();
			using var permissions = await http.PutAsJsonAsync(
				$"/api/permissions/%2F/{PumpUser}", new { configure = ".*", write = ".*", read = ".*" });
			_ = permissions.EnsureSuccessStatusCode();
			_userCreated = true;
		}
		finally
		{
			_ = UserGate.Release();
		}
	}

	private string PumpConnectionString()
	{
		var uri = new UriBuilder(fixture.ConnectionString) { UserName = PumpUser, Password = PumpPassword };
		return uri.Uri.ToString();
	}

	private async Task<(string Queue, string DeadLetterQueue, string Exchange)> DeclareAsync()
	{
		await EnsurePumpUserAsync();
		var id = Guid.NewGuid().ToString("N");
		var queue = $"pump-{id}";
		var deadLetterQueue = $"pump-{id}.dead-letter";
		var exchange = $"pump-{id}.dlx";
		await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
		await using var channel = await connection.CreateChannelAsync();
		await channel.ExchangeDeclareAsync(exchange, ExchangeType.Direct, durable: false, autoDelete: false);
		_ = await channel.QueueDeclareAsync(deadLetterQueue, durable: false, exclusive: false, autoDelete: false);
		await channel.QueueBindAsync(deadLetterQueue, exchange, DeadLetterRoutingKey);
		_ = await channel.QueueDeclareAsync(queue, durable: false, exclusive: false, autoDelete: false, arguments: new Dictionary<string, object?>
		{
			["x-dead-letter-exchange"] = exchange,
			["x-dead-letter-routing-key"] = DeadLetterRoutingKey,
		});
		return (queue, deadLetterQueue, exchange);
	}

	private async Task PublishAsync(string queue, params (string MessageId, Pay Value)[] messages)
	{
		await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
		await using var channel = await connection.CreateChannelAsync();
		foreach (var (messageId, value) in messages)
		{
			var properties = new BasicProperties
			{
				MessageId = messageId,
				Type = MessageNameHelper.GetDeclaredName(typeof(Pay)),
				ContentType = "application/json",
			};
			await channel.BasicPublishAsync(string.Empty, queue, mandatory: true, properties, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value));
		}
	}

	private async Task<uint> ReadyCountAsync(string queue)
	{
		await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
		await using var channel = await connection.CreateChannelAsync();
		return (await channel.QueueDeclarePassiveAsync(queue)).MessageCount;
	}

	private async Task<bool> WaitForMessageAsync(string queue, TimeSpan timeout)
	{
		var deadline = DateTime.UtcNow + timeout;
		while (DateTime.UtcNow < deadline)
		{
			if (await ReadyCountAsync(queue) > 0)
			{
				return true;
			}

			await Task.Delay(250);
		}

		return false;
	}

	private ServiceProvider Build(
		string? queue, string deadLetterExchange, Probe probe, int maxAttempts, int maxConcurrent = 1, string? name = null)
	{
		MessageTypeRegistry.RegisterType<Pay>();
		name ??= $"rabbit-pump-{Guid.NewGuid():N}";
		var services = new ServiceCollection().AddLogging();
		_ = services.AddSingleton(probe);
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<Pay, PayHandler>();
		_ = services.AddScoped<IActionHandler<Pay>, PayHandler>();
		_ = services.AddDispatch(d => d.UseInbox());
		_ = services.AddInMemoryInboxStore();
		_ = services.AddSingleton<IPayloadSerializer>(new JsonPayloadSerializer());
		_ = services.AddRabbitMQTransport(name, rabbit =>
		{
			_ = rabbit
				.ConnectionString(PumpConnectionString())
				.RequireTls(false)
				.ConfigureDeadLetter(d => d.Exchange(deadLetterExchange).RoutingKey(DeadLetterRoutingKey));
			if (queue is not null)
			{
				_ = rabbit.ConfigureQueue(q => q.Name(queue));
			}
		});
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

	[MessageName("tests.pump.rabbit-pay")]
	internal sealed record Pay(string Id) : IDispatchAction;

	internal sealed class Probe
	{
		public ConcurrentQueue<string> Handled { get; } = new();

		public bool AlwaysFail { get; init; }

		public TimeSpan HandlerDelay { get; init; } = TimeSpan.FromMilliseconds(50);
	}

	internal sealed class PayHandler(Probe probe) : IActionHandler<Pay>
	{
		public async ValueTask HandleAsync(Pay action, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Handled.Enqueue(action.Id);
			await Task.Delay(probe.HandlerDelay, cancellationToken);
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
