// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net.Http.Json;

using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.RabbitMQ;

using Microsoft.Extensions.DependencyInjection;

using RabbitMQ.Client;

using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Integration.Tests.Transport.RabbitMQ;

/// <summary>
/// One <c>AddRabbitMQTransport</c> configured with an exchange, a queue, a binding and a dead-letter exchange starts on
/// a real broker: the bus's first publish declares the topology once, the message reaches the queue, and a message
/// rejected without requeue reaches the dead-letter queue. Before, the exchange and the queue were each declared twice
/// with different settings, and the broker refused the second declaration with PRECONDITION_FAILED.
/// </summary>
[Collection(ContainerCollections.RabbitMQ)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "RabbitMQ")]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class RabbitMqTopologyDeclaredOnceIntegrationShould(RabbitMqContainerFixture fixture)
{
	private const string User = "topology-tests";

	// The transport refuses the broker's default credentials, so it connects as a user the test creates.
	private static readonly string Password = Guid.NewGuid().ToString("N");

	[Fact]
	public async Task Start_with_an_exchange_a_queue_and_a_dead_letter_exchange_and_round_trip_a_message()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "this arm needs RabbitMQ and is never skipped");
		await CreateUserAsync();
		var id = Guid.NewGuid().ToString("N");
		var exchange = $"orders-{id}";
		var queue = $"orders-handler-{id}";
		var deadLetterExchange = $"orders-{id}.dlx";
		var deadLetterQueue = $"orders-{id}.dlq";
		var name = $"rabbit-topology-{id}";

		var services = new ServiceCollection().AddLogging();
		_ = services.AddSingleton<IPayloadSerializer>(new JsonPayloadSerializer());
		_ = services.AddRabbitMQTransport(name, rabbit => rabbit
			.ConnectionString(new UriBuilder(fixture.ConnectionString) { UserName = User, Password = Password }.Uri.ToString())
			.RequireTls(false)
			.ConfigureExchange(e => e.Name(exchange).Type(RabbitMQExchangeType.Fanout))
			.ConfigureQueue(q => q.Name(queue).MessageTtl(TimeSpan.FromMinutes(5)))
			.ConfigureBinding(b => b.Exchange(exchange).Queue(queue).RoutingKey("orders.created"))
			.ConfigureDeadLetter(d => d.Exchange(deadLetterExchange).Queue(deadLetterQueue).RoutingKey("failed")));
		await using var provider = services.BuildServiceProvider();
		var bus = provider.GetRequiredKeyedService<RabbitMqMessageBus>(name);

		var message = new OrderPlaced("o-1");
		await bus.PublishAsync(message, new MessageContext(message, provider), CancellationToken.None);

		await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
		await using var channel = await connection.CreateChannelAsync();
		var delivered = await GetAsync(channel, queue);
		delivered.ShouldNotBeNull("the published message reaches the configured queue");

		// The consumed queue was declared by the builder and still carries the dead-letter exchange.
		await channel.BasicNackAsync(delivered.DeliveryTag, multiple: false, requeue: false);
		(await GetAsync(channel, deadLetterQueue)).ShouldNotBeNull("a rejected message reaches the dead-letter queue");
	}

	private static async Task<BasicGetResult?> GetAsync(IChannel channel, string queue)
	{
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
		while (DateTime.UtcNow < deadline)
		{
			if (await channel.BasicGetAsync(queue, autoAck: false) is { } result)
			{
				return result;
			}

			await Task.Delay(100);
		}

		return null;
	}

	private async Task CreateUserAsync()
	{
		using var http = new HttpClient { BaseAddress = new Uri(fixture.ManagementUrl) };
		http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
			"Basic",
			Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
				$"{RabbitMqContainerFixture.DefaultUsername}:{RabbitMqContainerFixture.DefaultPassword}")));
		using var user = await http.PutAsJsonAsync($"/api/users/{User}", new { password = Password, tags = string.Empty });
		_ = user.EnsureSuccessStatusCode();
		using var permissions = await http.PutAsJsonAsync($"/api/permissions/%2F/{User}", new { configure = ".*", write = ".*", read = ".*" });
		_ = permissions.EnsureSuccessStatusCode();
	}

	[MessageName("tests.topology.order-placed")]
	internal sealed record OrderPlaced(string Id) : IDispatchEvent;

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
