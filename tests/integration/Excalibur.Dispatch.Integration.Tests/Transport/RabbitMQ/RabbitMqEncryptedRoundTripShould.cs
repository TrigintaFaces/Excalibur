// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Net.Http.Json;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Routing;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;
using Excalibur.Security;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using global::RabbitMQ.Client;

using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Integration.Tests.Transport.RabbitMQ;

/// <summary>
/// With message encryption registered, a sensitive message sent through the RabbitMQ bus's default path leaves
/// with its body encrypted and its marker in a header, and the inbound pump decrypts it before the handler reads it.
/// </summary>
[Collection(ContainerCollections.RabbitMQ)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "RabbitMQ")]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class RabbitMqEncryptedRoundTripShould(RabbitMqContainerFixture fixture)
{
	private const string User = "encrypted-round-trip";
	private const string Secret = "card-4111-1111-1111-1111";
	private static readonly string Password = Guid.NewGuid().ToString("N");
	private static readonly SemaphoreSlim UserGate = new(1, 1);
	private static bool _userCreated;

	[Fact]
	public async Task Encrypt_the_body_on_the_wire_and_handle_the_decrypted_message()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "this arm needs RabbitMQ and is never skipped");
		await EnsureUserAsync();
		var id = Guid.NewGuid().ToString("N");
		var name = $"rabbit-encrypted-{id}";
		var exchange = $"encrypted-{id}";
		MessageTypeRegistry.RegisterType<Charge>();
		var handled = new ConcurrentQueue<string>();
		var services = new ServiceCollection().AddLogging();
		_ = services.AddSingleton(handled);
		_ = services.AddScoped<IActionHandler<Charge>, ChargeHandler>();
		_ = services.AddDispatch(d => d.UseInbox());
		_ = services.AddInMemoryInboxStore();
		_ = services.AddSingleton<IPayloadSerializer>(new JsonPayloadSerializer());
		_ = services.AddMessageEncryption();
		_ = services.AddRabbitMQTransport(name, rabbit => rabbit
			.ConnectionString(ConnectionString())
			.RequireTls(false)
			.ConfigureExchange(e => e.Name(exchange).Type(global::Excalibur.Dispatch.Transport.RabbitMQ.RabbitMQExchangeType.Fanout))
			.ConfigureQueue(q => q.Name($"encrypted-{id}"))
			.ConfigureDeadLetter(d => d.Exchange($"encrypted-{id}.dlx").RoutingKey("dead")));
		_ = services.AddTransportInboundPump(name, o => o.MaxDeliveryAttempts = 3);
		await using var provider = services.BuildServiceProvider();

		// The first send declares the topology; a tap queue bound to the same fanout exchange then sees exactly
		// what the broker carries for the second.
		await SendAsync(provider, name);
		await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
		await using var channel = await connection.CreateChannelAsync();
		var tap = (await channel.QueueDeclareAsync(string.Empty, durable: false, exclusive: true, autoDelete: true)).QueueName;
		await channel.QueueBindAsync(tap, exchange, string.Empty);
		await SendAsync(provider, name);

		BasicGetResult? wire = null;
		for (var i = 0; i < 50 && wire is null; i++)
		{
			wire = await channel.BasicGetAsync(tap, autoAck: true);
			if (wire is null)
			{
				await Task.Delay(100);
			}
		}

		wire.ShouldNotBeNull();
		System.Text.Encoding.UTF8.GetString(wire.Body.Span).ShouldNotContain(Secret, Case.Sensitive, "the body must be encrypted on the wire");
		(wire.BasicProperties.Headers?["DispatchEncryption"] as byte[]).ShouldNotBeNull("the marker travels as a header");

		var pump = provider.GetServices<IHostedService>().Single(s => s.GetType().Name == "TransportInboundPump");
		await pump.StartAsync(CancellationToken.None);
		try
		{
			var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
			while (handled.Count < 2 && DateTime.UtcNow < deadline)
			{
				await Task.Delay(100);
			}
		}
		finally
		{
			using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
			await pump.StopAsync(stop.Token);
		}

		handled.ToArray().ShouldBe([Secret, Secret], "the pump decrypts each body before the handler reads it");
	}

	/// <summary>
	/// A transport sender and receiver used directly, outside the bus and the pump, apply the same protection:
	/// the direct send leaves encrypted, and the direct receive hands back the decrypted body.
	/// </summary>
	[Fact]
	public async Task Encrypt_a_direct_send_and_decrypt_a_direct_receive()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "this arm needs RabbitMQ and is never skipped");
		await EnsureUserAsync();
		var id = Guid.NewGuid().ToString("N");
		var name = $"rabbit-direct-{id}";
		var exchange = $"direct-{id}";
		MessageTypeRegistry.RegisterType<Charge>();
		var services = new ServiceCollection().AddLogging();
		_ = services.AddDispatch(_ => { });
		_ = services.AddSingleton<IPayloadSerializer>(new JsonPayloadSerializer());
		_ = services.AddMessageEncryption(o => o.EncryptByDefault = false);
		_ = services.AddRabbitMQTransport(name, rabbit => rabbit
			.ConnectionString(ConnectionString())
			.RequireTls(false)
			.ConfigureExchange(e => e.Name(exchange).Type(global::Excalibur.Dispatch.Transport.RabbitMQ.RabbitMQExchangeType.Fanout))
			.ConfigureQueue(q => q.Name($"direct-{id}"))
			.ConfigureDeadLetter(d => d.Exchange($"direct-{id}.dlx").RoutingKey("dead")));
		await using var provider = services.BuildServiceProvider();

		// The bus's first send declares the topology; then the tap, then the direct send.
		await SendAsync(provider, name);
		await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
		await using var channel = await connection.CreateChannelAsync();
		var tap = (await channel.QueueDeclareAsync(string.Empty, durable: false, exclusive: true, autoDelete: true)).QueueName;
		await channel.QueueBindAsync(tap, exchange, string.Empty);

		var sender = provider.GetRequiredKeyedService<ITransportSender>(name);
		_ = await sender.SendAsync(new TransportMessage
		{
			Body = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Charge(Secret)),
			MessageType = MessageNameHelper.GetDeclaredName(typeof(Charge)),
			ContentType = "application/json",
		}, CancellationToken.None);

		BasicGetResult? wire = null;
		for (var i = 0; i < 50 && wire is null; i++)
		{
			wire = await channel.BasicGetAsync(tap, autoAck: true);
			if (wire is null)
			{
				await Task.Delay(100);
			}
		}

		wire.ShouldNotBeNull();
		System.Text.Encoding.UTF8.GetString(wire.Body.Span).ShouldNotContain(Secret, Case.Sensitive, "a direct send of a sensitive type leaves encrypted");

		var receiver = provider.GetRequiredKeyedService<ITransportReceiver>(name);
		var received = new List<TransportReceivedMessage>();
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
		while (received.Count < 2 && DateTime.UtcNow < deadline)
		{
			foreach (var message in await receiver.ReceiveAsync(10, CancellationToken.None))
			{
				received.Add(message);
				await receiver.AcknowledgeAsync(message, CancellationToken.None);
			}
		}

		received.Count.ShouldBe(2);
		received.Select(static m => m.ProviderData.TryGetValue("transport.payload-restore-failed", out var why) ? why as string : null)
			.Where(static why => why is not null).ShouldBeEmpty("no received body failed to restore");
		received.Select(static m => System.Text.Encoding.UTF8.GetString(m.Body.ToArray()).Contains(Secret, StringComparison.Ordinal))
			.ShouldAllBe(static decrypted => decrypted, "a direct receive decrypts the bus's send and the direct send alike");
	}

	// Sends a sensitive message as a routed dispatch would: the encryption middleware marks it, the bus sends it.
	private static async Task SendAsync(IServiceProvider provider, string transport)
	{
		var message = new Charge(Secret);
		var context = new MessageContext(message, provider) { MessageId = Guid.NewGuid().ToString("N") };
		context.GetOrCreateRoutingFeature().RoutingDecision = RoutingDecision.Success(transport, [transport]);
		var encryption = provider.GetServices<IDispatchMiddleware>().OfType<MessageEncryptionMiddleware>().Single();
		var bus = provider.GetRequiredKeyedService<IMessageBus>(transport);
		var result = await encryption.InvokeAsync(message, context, async (m, c, ct) =>
		{
			await bus.PublishAsync((IDispatchAction)m, c, ct);
			return MessageResult.Success();
		}, CancellationToken.None);
		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
	}

	private async Task EnsureUserAsync()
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
			using var user = await http.PutAsJsonAsync($"/api/users/{User}", new { password = Password, tags = string.Empty });
			_ = user.EnsureSuccessStatusCode();
			using var permissions = await http.PutAsJsonAsync(
				$"/api/permissions/%2F/{User}", new { configure = ".*", write = ".*", read = ".*" });
			_ = permissions.EnsureSuccessStatusCode();
			_userCreated = true;
		}
		finally
		{
			_ = UserGate.Release();
		}
	}

	private string ConnectionString() =>
		new UriBuilder(fixture.ConnectionString) { UserName = User, Password = Password }.Uri.ToString();

	[MessageName("tests.encrypted-round-trip.charge")]
	internal sealed record Charge(string Card) : IDispatchAction, ISensitiveMessage;

	internal sealed class ChargeHandler(ConcurrentQueue<string> handled) : IActionHandler<Charge>
	{
		public ValueTask HandleAsync(Charge action, IMessageContext context, CancellationToken cancellationToken)
		{
			handled.Enqueue(action.Card);
			return ValueTask.CompletedTask;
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
