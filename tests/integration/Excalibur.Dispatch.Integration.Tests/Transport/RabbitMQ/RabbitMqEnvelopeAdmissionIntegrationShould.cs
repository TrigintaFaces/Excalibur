// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.Hosting;

using global::RabbitMQ.Client;

namespace Excalibur.Dispatch.Integration.Tests.Transport.RabbitMQ;

/// <summary>Real broker settlement through the standard protected receiver and a bare dispatcher.</summary>
[Collection(ContainerCollections.RabbitMQ)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "RabbitMQ")]
[Trait(TraitNames.Component, TestComponents.Transport)]
[Trait("Pattern", "Regression")]
public sealed class RabbitMqEnvelopeAdmissionIntegrationShould(RabbitMqContainerFixture fixture)
{
	private const string User = "envelope-admission";
	private const string Tenant = "admission-tenant";
	private const string Marker = "admission-aes-gcm";
	private const string DeadLetterRoutingKey = "dead";
	private static readonly string Password = Guid.NewGuid().ToString("N");
	private static readonly SemaphoreSlim UserGate = new(1, 1);
	private static bool _userCreated;

	[Theory]
	[InlineData("unknown-type", false)]
	[InlineData("wrong-tenant", false)]
	[InlineData("unhandled", false)]
	[InlineData("unhandled", true)]
	public async Task Decide_from_the_envelope_before_restoration_and_preserve_broker_settlement(
		string refusal, bool acknowledgeUnhandled)
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "RabbitMQ is required; this regression must never skip");
		await EnsureUserAsync();
		MessageTypeRegistry.RegisterType<Accepted>();
		MessageTypeRegistry.RegisterType<Unhandled>();
		var id = Guid.NewGuid().ToString("N");
		var queue = $"admission-{id}";
		var deadQueue = $"{queue}.dead";
		var deadExchange = $"{queue}.dlx";
		await DeclareAsync(queue, deadQueue, deadExchange);
		var probe = new Probe();
		var protector = new CountingProtector(probe);
		var refusedId = $"refused-{id}";
		var acceptedId = $"accepted-{id}";
		var correlation = $"correlation-{id}";
		byte[] unopenedBody = [0xDE, 0xAD, 0xBE, 0xEF];
		var plaintext = JsonSerializer.SerializeToUtf8Bytes(new Accepted("accepted sensitive value"));
		var protectedBody = protector.Protect(plaintext);
		protectedBody.ShouldNotBe(plaintext);
		BasicGetResult? refusedDeadLetter = null;

		await using (var provider = Build(queue, deadExchange, probe, protector, acknowledgeUnhandled))
		{
			// Public transport registration must retain its actual standard outer wrapper. A decorator or
			// operative middleware would make this a different, deliberately ineligible composition.
			provider.GetRequiredKeyedService<ITransportReceiver>(queue).GetType().Name.ShouldBe("PayloadRestoringTransportReceiver");
			provider.GetRequiredService<IDispatcher>().GetType().FullName.ShouldBe("Excalibur.Dispatch.Delivery.Dispatcher");
			var type = refusal == "unknown-type" ? $"unregistered-{id}" : MessageNameHelper.GetDeclaredName(
				refusal == "unhandled" ? typeof(Unhandled) : typeof(Accepted));
			await PublishAsync(queue, refusedId, type!, refusal == "wrong-tenant" ? "other-tenant" : Tenant,
				correlation, unopenedBody);
			await PublishAsync(queue, acceptedId, MessageNameHelper.GetDeclaredName(typeof(Accepted))!, Tenant,
				correlation, protectedBody);

			var pump = provider.GetServices<IHostedService>().Single(service => service.GetType().Name == "TransportInboundPump");
			await pump.StartAsync(CancellationToken.None);
			var execution = pump.ShouldBeAssignableTo<BackgroundService>().ExecuteTask.ShouldNotBeNull();
			try
			{
				var accepted = await probe.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(60));
				accepted.Value.ShouldBe("accepted sensitive value");
				accepted.MessageId.ShouldBe(acceptedId);
				accepted.CorrelationId.ShouldBe(correlation);
				accepted.TenantId.ShouldBe(Tenant);
				accepted.Direction.ShouldBe(MessageDirection.Inbound);
				accepted.ProtectionMarker.ShouldBe(Marker);
				accepted.Header.ShouldBe("preserved-header");
				// Handler completion precedes settlement. Observe a positive broker ACK counter before
				// cancellation, not a possibly stale zero queue-depth sample or a fixed delay.
				await WaitForAcknowledgementsAsync(queue, acknowledgeUnhandled ? 2 : 1);
				if (!(refusal == "unhandled" && acknowledgeUnhandled))
				{
					// Worker scheduling can admit the accepted delivery first even at concurrency one.
					// Observe the other delivery's actual DLQ settlement before canceling either worker.
					refusedDeadLetter = await ReadDeadLetterAsync(deadQueue);
				}
			}
			finally
			{
				using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30)); // deadline-ok: cleanup starts after acceptance and settlement observations exit; it cannot truncate their earlier waits.
				await pump.StopAsync(stop.Token);
				await execution.WaitAsync(stop.Token);
			}
		}

		// Positive broker ACK/DLQ evidence above establishes both settlements without assuming worker
		// ordering. Closing the real receiver would return any remaining unacknowledged delivery.
		probe.Restores.ShouldBe(1, "only the accepted body may be opened, including when the refused body cannot be decrypted");
		probe.Deserializations.ShouldBe(1, "envelope refusals must not reach the serializer");
		probe.ProtectionTenants.ToArray().ShouldBe([Tenant]);
		(await ReadyCountAsync(queue)).ShouldBe(0u, "closing the receiver must not expose an unsettled delivery");
		if (refusal == "unhandled" && acknowledgeUnhandled)
		{
			(await ReadyCountAsync(deadQueue)).ShouldBe(0u, "the opt-in unhandled policy acknowledges without dead-lettering");
		}
		else
		{
			var dead = refusedDeadLetter.ShouldNotBeNull("DLQ settlement must have been observed before stopping the pump");
			dead.BasicProperties.MessageId.ShouldBe(refusedId);
			dead.Body.ToArray().ShouldBe(unopenedBody, "the broker retains the original refused protected body");
			dead.BasicProperties.Headers.ShouldNotBeNull().ShouldContainKey("x-death");
			(await ReadyCountAsync(deadQueue)).ShouldBe(0u, "exactly the refused delivery was dead-lettered");
		}
	}

	private ServiceProvider Build(string queue, string deadExchange, Probe probe,
		CountingProtector protector, bool acknowledgeUnhandled)
	{
		var services = new ServiceCollection().AddLogging();
		_ = services.AddSingleton(probe);
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<Accepted, AcceptedHandler>();
		_ = services.AddScoped<IActionHandler<Accepted>, AcceptedHandler>();
		_ = services.AddDispatch(static _ => { });
		// RabbitMQ's classic queue does not count deliveries. Satisfy the pump's durable-count
		// capability without adding operative inbox middleware to the bare dispatch composition.
		_ = services.AddInMemoryInboxStore();
		_ = services.AddSingleton<IPayloadSerializer>(new CountingSerializer(probe));
		_ = services.AddSingleton<ITransportPayloadProtector>(protector);
		_ = services.AddRabbitMQTransport(queue, rabbit => rabbit
			.ConnectionString(new UriBuilder(fixture.ConnectionString) { UserName = User, Password = Password }.Uri.ToString())
			.RequireTls(false)
			.ConfigureQueue(q => q.Name(queue))
			.ConfigureDeadLetter(d => d.Exchange(deadExchange).RoutingKey(DeadLetterRoutingKey)));
		_ = services.AddTransportInboundPump(queue, options =>
		{
			options.MaxConcurrentMessages = 1;
			options.MaxDeliveryAttempts = 1;
			options.AcknowledgeUnhandledMessages = acknowledgeUnhandled;
			options.Tenancy = EndpointTenancy.PerEndpoint;
			options.TenantId = Tenant;
		});
		return services.BuildServiceProvider();
	}

	private async Task DeclareAsync(string queue, string deadQueue, string deadExchange)
	{
		await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
		await using var channel = await connection.CreateChannelAsync();
		await channel.ExchangeDeclareAsync(deadExchange, ExchangeType.Direct, durable: false, autoDelete: false);
		_ = await channel.QueueDeclareAsync(deadQueue, durable: false, exclusive: false, autoDelete: false);
		await channel.QueueBindAsync(deadQueue, deadExchange, DeadLetterRoutingKey);
		_ = await channel.QueueDeclareAsync(queue, durable: false, exclusive: false, autoDelete: false,
			arguments: new Dictionary<string, object?>
			{
				["x-dead-letter-exchange"] = deadExchange,
				["x-dead-letter-routing-key"] = DeadLetterRoutingKey,
			});
	}

	private async Task PublishAsync(string queue, string messageId, string type, string tenant,
		string correlation, byte[] body)
	{
		await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
		await using var channel = await connection.CreateChannelAsync();
		var properties = new BasicProperties
		{
			MessageId = messageId,
			Type = type,
			CorrelationId = correlation,
			ContentType = "application/json",
			Headers = new Dictionary<string, object?>
			{
				["DispatchEncryption"] = Marker,
				["tenant-id"] = tenant,
				["probe-header"] = "preserved-header",
			},
		};
		await channel.BasicPublishAsync(string.Empty, queue, mandatory: true, properties, body);
	}

	private async Task<uint> ReadyCountAsync(string queue)
	{
		await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
		await using var channel = await connection.CreateChannelAsync();
		return (await channel.QueueDeclarePassiveAsync(queue)).MessageCount;
	}

	private async Task WaitForAcknowledgementsAsync(string queue, long expected)
	{
		using var http = new HttpClient { BaseAddress = new Uri(fixture.ManagementUrl) };
		http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic",
			Convert.ToBase64String(Encoding.UTF8.GetBytes($"{RabbitMqContainerFixture.DefaultUsername}:{RabbitMqContainerFixture.DefaultPassword}")));
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
		while (true)
		{
			using var snapshot = JsonDocument.Parse(await http.GetStringAsync(new Uri($"/api/queues/%2F/{queue}", UriKind.Relative), timeout.Token));
			if (snapshot.RootElement.TryGetProperty("message_stats", out var statistics)
				&& statistics.ValueKind == JsonValueKind.Object
				&& statistics.TryGetProperty("ack", out var acknowledgements)
				&& acknowledgements.TryGetInt64(out var count) && count >= expected)
			{
				return;
			}
			await Task.Delay(250, timeout.Token); // delay-ok: polls the real broker ACK counter within the cancellation bound; elapsed time is never success evidence.
		}
	}

	private async Task<BasicGetResult> ReadDeadLetterAsync(string queue)
	{
		await using var connection = await new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) }.CreateConnectionAsync();
		await using var channel = await connection.CreateChannelAsync();
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
		while (DateTime.UtcNow < deadline)
		{
			if (await channel.BasicGetAsync(queue, autoAck: true) is { } message)
			{
				return message;
			}
			await Task.Delay(100); // delay-ok: polls the real DLQ for the refused envelope within the observation window; only an actual delivery satisfies the arm.
		}
		throw new TimeoutException("The refused envelope never reached the real RabbitMQ dead-letter queue.");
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
			http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic",
				Convert.ToBase64String(Encoding.UTF8.GetBytes($"{RabbitMqContainerFixture.DefaultUsername}:{RabbitMqContainerFixture.DefaultPassword}")));
			using var user = await http.PutAsJsonAsync($"/api/users/{User}", new { password = Password, tags = string.Empty });
			_ = user.EnsureSuccessStatusCode();
			using var permissions = await http.PutAsJsonAsync($"/api/permissions/%2F/{User}", new { configure = ".*", write = ".*", read = ".*" });
			_ = permissions.EnsureSuccessStatusCode();
			_userCreated = true;
		}
		finally
		{
			_ = UserGate.Release();
		}
	}

	[MessageName("tests.envelope-admission.rabbit.accepted")]
	internal sealed record Accepted(string Value) : IDispatchAction;

	[MessageName("tests.envelope-admission.rabbit.unhandled")]
	internal sealed record Unhandled(string Value) : IDispatchAction;

	internal sealed record Observation(string Value, string? MessageId, string? CorrelationId, string? TenantId,
		MessageDirection Direction, string? ProtectionMarker, string? Header);

	internal sealed class Probe
	{
		internal int Restores;
		internal int Deserializations;
		internal ConcurrentQueue<string?> ProtectionTenants { get; } = new();
		internal TaskCompletionSource<Observation> Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}

	internal sealed class AcceptedHandler(Probe probe) : IActionHandler<Accepted>
	{
		public ValueTask HandleAsync(Accepted action, IMessageContext context, CancellationToken cancellationToken)
		{
			var properties = (IDictionary<string, object>)context.Items["transport.properties"];
			_ = probe.Accepted.TrySetResult(new Observation(action.Value, context.MessageId, context.CorrelationId,
				context.GetTenantId(), context.GetMessageDirection(), context.Items["transport.payload-protected"] as string,
				properties["probe-header"] as string));
			return ValueTask.CompletedTask;
		}
	}

	private sealed class CountingSerializer(Probe probe) : IPayloadSerializer
	{
		public byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value);
		public T Deserialize<T>(byte[] data) => JsonSerializer.Deserialize<T>(data)!;
		public byte GetCurrentSerializerId() => 1;
		public string GetCurrentSerializerName() => "json-real-broker-admission";
		public byte[] SerializeObject(object value, Type type) => JsonSerializer.SerializeToUtf8Bytes(value, type);
		public object DeserializeObject(byte[] data, Type type)
		{
			_ = Interlocked.Increment(ref probe.Deserializations);
			return JsonSerializer.Deserialize(data, type)!;
		}
	}

	private sealed class CountingProtector(Probe probe) : ITransportPayloadProtector
	{
		private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

		internal byte[] Protect(ReadOnlySpan<byte> plaintext)
		{
			var protectedBody = new byte[12 + 16 + plaintext.Length];
			RandomNumberGenerator.Fill(protectedBody.AsSpan(0, 12));
			using var aes = new AesGcm(_key, 16);
			aes.Encrypt(protectedBody.AsSpan(0, 12), plaintext, protectedBody.AsSpan(28), protectedBody.AsSpan(12, 16));
			return protectedBody;
		}

		public ValueTask<ProtectedTransportPayload> ProtectAsync(ReadOnlyMemory<byte> payload, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.FromResult(new ProtectedTransportPayload(Protect(payload.Span), Marker));
		public ValueTask<ProtectedTransportPayload> ProtectSendAsync(ReadOnlyMemory<byte> payload, string? messageType, CancellationToken cancellationToken) =>
			ValueTask.FromResult(new ProtectedTransportPayload(Protect(payload.Span), Marker));
		public ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(ReadOnlyMemory<byte> payload, string marker, string? tenantId, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref probe.Restores);
			probe.ProtectionTenants.Enqueue(tenantId);
			marker.ShouldBe(Marker);
			if (payload.Length < 28)
			{
				throw new CryptographicException("The refused envelope's protected body cannot be opened.");
			}
			var plaintext = new byte[payload.Length - 28];
			using var aes = new AesGcm(_key, 16);
			aes.Decrypt(payload.Span[..12], payload.Span[28..], payload.Span.Slice(12, 16), plaintext);
			return ValueTask.FromResult<ReadOnlyMemory<byte>>(plaintext);
		}
	}
}
