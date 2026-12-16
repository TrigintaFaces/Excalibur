// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Routing;
using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Serialization;
using Excalibur.Security;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.Dispatch.Integration.Tests.Transport;

/// <summary>
/// Shared wiring for the signed round trip over a real broker: a message signed by the signing middleware is
/// published through the transport's message bus on its default (non-CloudEvents) path, received through the
/// inbound pump, and verified by the same middleware before the handler runs.
/// </summary>
internal static class SignedTransportRoundTrip
{
	internal const string KeyId = "round-trip-key";

	/// <summary>Registers dispatch, signing with a fixed key, the handler and the serializer.</summary>
	internal static IServiceCollection AddSignedRoundTrip(this IServiceCollection services, Probe probe)
	{
		MessageTypeRegistry.RegisterType<SignedPay>();
		_ = services.AddLogging();
		_ = services.AddSingleton(probe);
		_ = services.AddActionHandler<SignedPay, SignedPayHandler>(ServiceLifetime.Scoped);
		_ = services.AddDispatch(d => d.UseInbox());
		_ = services.AddInMemoryInboxStore();
		_ = services.AddSingleton<IPayloadSerializer>(new JsonPayloadSerializer());
		_ = services.AddSingleton<IKeyProvider>(new FixedKeyProvider());
		_ = services.AddMessageSigning(o => o.DefaultKeyId = KeyId);
		return services;
	}

	/// <summary>Signs <paramref name="message" /> as an outbound send to <paramref name="transport" /> and publishes it.</summary>
	internal static async Task SendSignedAsync(
		IServiceProvider provider, string transport, SignedPay message, Action<MessageContext>? configure = null)
	{
		var bus = provider.GetRequiredKeyedService<IMessageBus>(transport);
		var signing = provider.GetServices<IDispatchMiddleware>().OfType<MessageSigningMiddleware>().Single();
		var context = new MessageContext(message, provider) { MessageId = Guid.NewGuid().ToString("N") };
		configure?.Invoke(context);
		context.GetOrCreateRoutingFeature().RoutingDecision = RoutingDecision.Success(transport, [transport]);

		var result = await signing.InvokeAsync(
			message,
			context,
			async (m, c, ct) =>
			{
				await bus.PublishAsync((IDispatchAction)m, c, ct);
				return MessageResult.Success();
			},
			CancellationToken.None);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		context.GetPropagatedItem("MessageSignature").ShouldNotBeNull("the message must leave signed");
	}

	/// <summary>Publishes <paramref name="message" /> through the bus without signing it.</summary>
	internal static async Task SendUnsignedAsync(IServiceProvider provider, string transport, SignedPay message)
	{
		var bus = provider.GetRequiredKeyedService<IMessageBus>(transport);
		var context = new MessageContext(message, provider) { MessageId = Guid.NewGuid().ToString("N") };
		await bus.PublishAsync(message, context, CancellationToken.None);
	}

	internal static async Task<IHostedService> StartPumpAsync(IServiceProvider provider)
	{
		var pump = provider.GetServices<IHostedService>().Single(s => s.GetType().Name == "TransportInboundPump");
		await pump.StartAsync(CancellationToken.None);
		return pump;
	}

	internal static async Task StopPumpAsync(IHostedService pump)
	{
		using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
		await pump.StopAsync(stop.Token);
	}

	internal static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
	{
		var deadline = DateTime.UtcNow + timeout;
		while (!condition() && DateTime.UtcNow < deadline)
		{
			await Task.Delay(100);
		}
	}

	[MessageName("tests.signed-round-trip.pay")]
	internal sealed record SignedPay(string Id) : IDispatchAction;

	internal sealed class Probe
	{
		public ConcurrentQueue<string> Handled { get; } = new();
	}

	internal sealed class SignedPayHandler(Probe probe) : IActionHandler<SignedPay>
	{
		public ValueTask HandleAsync(SignedPay action, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Handled.Enqueue(action.Id);
			return ValueTask.CompletedTask;
		}
	}

	private sealed class FixedKeyProvider : IKeyProvider
	{
		public Task<byte[]> GetKeyAsync(string keyId, CancellationToken cancellationToken) =>
			Task.FromResult(System.Text.Encoding.UTF8.GetBytes(keyId.PadRight(32, '#')));

		public Task StoreKeyAsync(string keyId, byte[] key, CancellationToken cancellationToken) => throw new NotSupportedException();

		public Task<byte[]> RotateKeyAsync(string keyId, CancellationToken cancellationToken) => throw new NotSupportedException();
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
