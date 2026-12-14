// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Threading.Channels;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Exceptions;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Serialization;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Pump;

/// <summary>A real pump and selected dispatcher; observations do not decorate the dispatcher.</summary>
internal sealed class EnvelopeAdmissionFixture : IAsyncDisposable
{
	private readonly ServiceProvider _provider;
	private readonly TransportInboundPump _pump;
	private bool _stopped;
	private int _delivered;

	private EnvelopeAdmissionFixture(ServiceProvider provider, TransportInboundPump pump, Probe probe, Receiver receiver)
	{
		_provider = provider;
		_pump = pump;
		Observations = probe;
		Input = receiver;
	}

	internal Probe Observations { get; }
	internal Receiver Input { get; }
	internal IServiceProvider Services => _provider;
	internal Task Execution => _pump.ExecuteTask.ShouldNotBeNull();
	internal Task StopAsync(CancellationToken cancellationToken) => _pump.StopAsync(cancellationToken);

	internal static async Task<EnvelopeAdmissionFixture> StartAsync(
		Action<IServiceCollection, Probe>? configure = null,
		bool acknowledgeUnhandled = false,
		bool opaqueReceiver = false,
		EndpointTenancy tenancy = EndpointTenancy.Single,
		Func<ITransportReceiver, ITransportReceiver>? decorateInner = null,
		Action<TransportConsumerOptions>? configureOptions = null,
		bool wrapPayloadRestoration = true)
	{
		MessageTypeRegistry.RegisterType<AcceptedEvent>();
		MessageTypeRegistry.RegisterType<UnusedEvent>();
		MessageTypeRegistry.RegisterType<UnusedAction>();
		MessageTypeRegistry.RegisterType<UnusedDocument>();
		var probe = new Probe();
		var receiver = new Receiver();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(probe);
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<AcceptedEvent, AcceptedHandler>();
		_ = services.AddScoped<IEventHandler<AcceptedEvent>, AcceptedHandler>();
		_ = services.AddDispatch(static _ => { });
		_ = services.AddSingleton<IPayloadSerializer>(new CountingSerializer(probe));
		_ = services.AddSingleton<ITransportPayloadProtector>(new CountingProtector(probe));
		_ = services.AddKeyedSingleton<ITransportReceiver>("admission", (sp, _) =>
		{
			ITransportReceiver restoring = decorateInner?.Invoke(receiver) ?? receiver;
			if (wrapPayloadRestoration)
			{
				restoring = new PayloadRestoringTransportReceiver(restoring, sp);
			}
			return opaqueReceiver ? new OpaqueReceiver(restoring, probe) : restoring;
		});
		_ = services.AddTransportInboundPump("admission", o =>
		{
			o.MaxConcurrentMessages = 1;
			o.MaxDeliveryAttempts = 1;
			o.AcknowledgeUnhandledMessages = acknowledgeUnhandled;
			o.Tenancy = tenancy;
			o.TenantId = tenancy == EndpointTenancy.PerEndpoint ? "expected" : null;
			configureOptions?.Invoke(o);
		});
		configure?.Invoke(services, probe);
		var provider = services.BuildServiceProvider();
		var pump = provider.GetServices<IHostedService>().OfType<TransportInboundPump>().Single();
		try
		{
			await pump.StartAsync(CancellationToken.None);
			await receiver.Receiving.Task.WaitAsync(TimeSpan.FromSeconds(15));
			return new EnvelopeAdmissionFixture(provider, pump, probe, receiver);
		}
		catch
		{
			await provider.DisposeAsync();
			throw;
		}
	}

	internal static TransportReceivedMessage Message(
		IDispatchMessage value,
		string? typeName = null,
		bool malformed = false,
		Dictionary<string, object>? providerData = null,
		string? deliveryId = null,
		string? messageId = null,
		bool noMessageId = false)
	{
		var id = Guid.NewGuid().ToString("N");
		return new TransportReceivedMessage
		{
			DeliveryId = deliveryId ?? id,
			MessageId = noMessageId ? null : messageId ?? id,
			ProviderData = providerData ?? [],
			DeliveryCount = 1,
			MessageType = typeName ?? MessageNameHelper.GetDeclaredName(value.GetType()) ?? value.GetType().FullName!,
			Body = malformed ? "invalid-json"u8.ToArray() : JsonSerializer.SerializeToUtf8Bytes(value, value.GetType()),
			Properties = new Dictionary<string, object>(StringComparer.Ordinal) { ["DispatchEncryption"] = "identity-probe" },
		};
	}

	internal async Task<Settlement> DeliverAndDrainAsync(TransportReceivedMessage message)
	{
		var settlement = await DeliverAsync(message);
		await DrainAsync(_delivered);
		return settlement;
	}

	internal async Task DrainAsync(int expectedSettlements)
	{
		using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		await _pump.StopAsync(stop.Token);
		await _pump.ExecuteTask.ShouldNotBeNull().WaitAsync(stop.Token);
		_stopped = true;
		Input.TotalSettlements.ShouldBe(expectedSettlements, "settlement counts are checked only after a successful pump drain");
	}

	internal async Task<Settlement> DeliverAsync(TransportReceivedMessage message)
	{
		await EnqueueAsync(message);
		var settlement = await ReadSettlementAsync();
		settlement.DeliveryId.ShouldBe(message.DeliveryId);
		return settlement;
	}

	internal async Task EnqueueAsync(TransportReceivedMessage message)
	{
		_ = Interlocked.Increment(ref _delivered);
		await Input.Queue.Writer.WriteAsync(message);
	}

	internal async Task<Settlement> ReadSettlementAsync()
	{
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		return await Input.Settlements.Reader.ReadAsync(timeout.Token);
	}

	public async ValueTask DisposeAsync()
	{
		try
		{
			if (!_stopped)
			{
				using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
				await _pump.StopAsync(stop.Token);
				await _pump.ExecuteTask.ShouldNotBeNull().WaitAsync(stop.Token);
			}
		}
		finally
		{
			await _provider.DisposeAsync();
		}
	}

	internal sealed record AcceptedEvent(string Value) : IDispatchEvent;
	internal sealed record UnusedEvent(string Value) : IDispatchEvent;
	internal sealed record UnusedAction(string Value) : IDispatchAction;
	internal sealed record UnusedDocument(string Value) : IDispatchDocument;
	internal sealed record Settlement(string Kind, string? Reason, string DeliveryId);

	internal sealed class Probe
	{
		internal int Restores;
		internal int Deserializations;
		internal int Handled;
		internal int DispatcherResolutions;
		internal int DispatcherCalls;
		internal int Disposals;
		internal int OpaqueReceives;
		internal bool FailRestore;
		internal bool FailDisposal;
		internal string? Value;
		internal object? CloudEvent;
		internal string? RestoredMarker;
		internal string? Tenant;
		internal ITransportDeliveryFeature? Delivery;
	}

	internal sealed class AcceptedHandler(Probe probe) : IEventHandler<AcceptedEvent>
	{
		public ValueTask HandleAsync(AcceptedEvent message, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Value = message.Value;
			probe.CloudEvent = context.Items.TryGetValue("cloudevent", out var cloudEvent) ? cloudEvent : null;
			probe.RestoredMarker = context.Items.TryGetValue(TransportPayloadProtection.RestoredItem, out var marker) ? marker as string : null;
			probe.Tenant = context.GetTenantId();

			// What a handler is supported to read about the delivery it is running for. Captured through
			// the public accessor, not by reaching into Features, so the arm binds the surface a consumer
			// actually calls.
			probe.Delivery = context.GetTransportDeliveryFeature();
			_ = Interlocked.Increment(ref probe.Handled);
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class ScopeWitness(Probe probe) : IAsyncDisposable
	{
		public ValueTask DisposeAsync()
		{
			_ = Interlocked.Increment(ref probe.Disposals);
			if (probe.FailDisposal)
			{
				throw new HandlerNotRegisteredException("scope disposal failed");
			}
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class SelectedDispatcher(IServiceProvider services, Probe probe) : IDispatcher
	{
		public IServiceProvider ServiceProvider => services;
		public ValueTask<IMessageResult> DispatchAsync<TMessage>(TMessage message, IMessageContext context, CancellationToken cancellationToken)
			where TMessage : IDispatchMessage
		{
			ReferenceEquals(services, context.RequestServices).ShouldBeTrue();
			_ = services.GetRequiredService<ScopeWitness>();
			_ = Interlocked.Increment(ref probe.DispatcherCalls);
			return ValueTask.FromResult<IMessageResult>(MessageResult.Success());
		}

		public ValueTask<MessageResult<TResponse>> DispatchAsync<TMessage, TResponse>(TMessage message, IMessageContext context, CancellationToken cancellationToken)
			where TMessage : IDispatchAction<TResponse> => throw new InvalidOperationException("Unexpected typed dispatch");
	}

	private sealed class CountingSerializer(Probe probe) : IPayloadSerializer
	{
		public byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value);
		public T Deserialize<T>(byte[] data) => JsonSerializer.Deserialize<T>(data)!;
		public byte GetCurrentSerializerId() => 1;
		public string GetCurrentSerializerName() => "json-admission-probe";
		public byte[] SerializeObject(object value, Type type) => JsonSerializer.SerializeToUtf8Bytes(value, type);
		public object DeserializeObject(byte[] data, Type type)
		{
			_ = Interlocked.Increment(ref probe.Deserializations);
			return JsonSerializer.Deserialize(data, type)!;
		}
	}

	private sealed class CountingProtector(Probe probe) : ITransportPayloadProtector
	{
		public ValueTask<ProtectedTransportPayload> ProtectAsync(ReadOnlyMemory<byte> payload, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.FromResult(new ProtectedTransportPayload(payload, "identity-probe"));
		public ValueTask<ProtectedTransportPayload> ProtectSendAsync(ReadOnlyMemory<byte> payload, string? messageType, CancellationToken cancellationToken) =>
			ValueTask.FromResult(new ProtectedTransportPayload(payload, "identity-probe"));
		public ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(ReadOnlyMemory<byte> payload, string marker, string? tenantId, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref probe.Restores);
			if (probe.FailRestore)
			{
				throw new InvalidOperationException("probe body cannot be opened");
			}
			return ValueTask.FromResult(payload);
		}
	}

	private sealed class OpaqueReceiver(ITransportReceiver inner, Probe probe) : DelegatingTransportReceiver(inner)
	{
		public override Task<IReadOnlyList<TransportReceivedMessage>> ReceiveAsync(int maxMessages, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref probe.OpaqueReceives);
			return base.ReceiveAsync(maxMessages, cancellationToken);
		}
	}

	internal sealed class Receiver : ITransportReceiver
	{
		internal int TotalSettlements;
		internal TransportReceivedMessage? LastSettledMessage;
		internal TaskCompletionSource Receiving { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		internal Channel<TransportReceivedMessage> Queue { get; } = Channel.CreateUnbounded<TransportReceivedMessage>();
		internal Channel<Settlement> Settlements { get; } = Channel.CreateUnbounded<Settlement>();
		public string Source => "admission";
		public async Task<IReadOnlyList<TransportReceivedMessage>> ReceiveAsync(int maxMessages, CancellationToken cancellationToken)
		{
			_ = Receiving.TrySetResult();
			return [await Queue.Reader.ReadAsync(cancellationToken)];
		}
		public Task AcknowledgeAsync(TransportReceivedMessage message, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref TotalSettlements);
			LastSettledMessage = message;
			_ = Settlements.Writer.TryWrite(new Settlement("ack", null, message.DeliveryId));
			return Task.CompletedTask;
		}
		public Task RejectAsync(TransportReceivedMessage message, string? reason, bool requeue, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref TotalSettlements);
			LastSettledMessage = message;
			_ = Settlements.Writer.TryWrite(new Settlement(requeue ? "requeue" : "dead-letter", reason, message.DeliveryId));
			return Task.CompletedTask;
		}
		public object? GetService(Type serviceType) => serviceType == typeof(TransportReceiverCapabilities)
			? new TransportReceiverCapabilities { HasDeadLetterDestination = true, ReportsDeliveryCount = true }
			: null;
		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}
}
