// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Transport.Decorators;

using Microsoft.Extensions.DependencyInjection;

using Fixture = Excalibur.Dispatch.Transport.Abstractions.Tests.Pump.EnvelopeAdmissionFixture;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Pump;

/// <summary>Binds envelope admission to decoding, delivery cancellation, and payload-owned inbox identity.</summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Concurrency")]
public sealed class EnvelopeAdmissionCompositionShould
{
	private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public async Task DecodeTheWireCloudEventBeforeAdmissionAndRestoreOnlyContinuingData(bool structured, bool unhandled)
	{
		var decoder = new ObservingDecoder();
		var protector = new ReversingProtector();
		await using var host = await Fixture.StartAsync(
			configure: (services, _) => services.AddSingleton<ITransportPayloadProtector>(protector),
			decorateInner: inner => new CloudEventDecodingTransportReceiver(inner, decoder),
			tenancy: EndpointTenancy.PerEndpoint);
		IDispatchMessage payload = unhandled
			? new Fixture.UnusedEvent("unused wire data")
			: new Fixture.AcceptedEvent("decoded wire data");
		var message = Fixture.Message(payload);
		var type = message.MessageType;
		var plaintext = message.Body.ToArray();
		var ciphertext = plaintext.Reverse().ToArray();
		message.MessageType = "the-cloud-event-type-must-win";
		var properties = (Dictionary<string, object>)message.Properties;
		properties.Clear();
		if (structured)
		{
			message.ContentType = "application/cloudevents+json";
			message.Body = JsonSerializer.SerializeToUtf8Bytes(new
			{
				specversion = "1.0",
				id = message.MessageId,
				source = "urn:admission-composition",
				type,
				datacontenttype = "application/octet-stream",
				data_base64 = Convert.ToBase64String(ciphertext),
				dispatchencryption = "reverse",
				tenantid = "expected",
			});
		}
		else
		{
			message.ContentType = "application/octet-stream";
			message.Body = ciphertext;
			properties["ce-specversion"] = "1.0";
			properties["ce-id"] = message.MessageId!;
			properties["ce-source"] = "urn:admission-composition";
			properties["ce-type"] = type!;
			properties["ce-dispatchencryption"] = "reverse";
			properties["ce-tenantid"] = "expected";
		}
		var wireBody = message.Body.ToArray();
		var result = await host.DeliverAndDrainAsync(message);

		decoder.Calls.ShouldBe(1);
		var decoded = decoder.Decoded.ShouldNotBeNull();
		decoder.DataBeforeRestoration.ShouldBe(ciphertext);
		message.ProviderData["cloudevent"].ShouldBeSameAs(decoded);
		message.ProviderData.ShouldNotContainKey("cloudevent.error");
		host.Input.LastSettledMessage.ShouldBeSameAs(message);
		if (unhandled)
		{
			result.Kind.ShouldBe("dead-letter");
			result.Reason.ShouldNotBeNull().ShouldContain("no handler");
			protector.Calls.ShouldBe(0);
			host.Observations.Deserializations.ShouldBe(0);
			host.Observations.Handled.ShouldBe(0);
			message.Body.ToArray().ShouldBe(wireBody);
			((byte[])decoded.Data!).ShouldBe(ciphertext);
			message.ProviderData.ShouldNotContainKey(TransportPayloadProtection.RestoredProviderData);
		}
		else
		{
			result.Kind.ShouldBe("ack", result.Reason);
			protector.Calls.ShouldBe(1, "the processor fallback must not decrypt the restored data again");
			protector.Tenant.ShouldBeNull("restoration retains its property-derived tenant argument");
			host.Observations.Deserializations.ShouldBe(1);
			host.Observations.Handled.ShouldBe(1);
			host.Observations.Value.ShouldBe("decoded wire data");
			host.Observations.Tenant.ShouldBe("expected");
			host.Observations.CloudEvent.ShouldBeSameAs(decoded);
			host.Observations.RestoredMarker.ShouldBe("reverse");
			message.Body.ToArray().ShouldBe(plaintext);
			((byte[])decoded.Data!).ShouldBe(plaintext);
			message.ProviderData[TransportPayloadProtection.RestoredProviderData].ShouldBe("reverse");
		}
		message.ProviderData.ShouldNotContainKey(TransportPayloadProtection.RestoreFailedProviderData);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task CancelActiveRestorationFromThePumpAndAllowTheWaitingDeliveryToProgress(bool deliveryLost)
	{
		var protector = new CancelledOwnerProtector();
		var secondScope = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var resolutions = 0;
		await using var host = await Fixture.StartAsync(configure: (services, observations) =>
		{
			_ = services.AddSingleton<ITransportPayloadProtector>(protector);
			var original = services.Last(static descriptor => descriptor.ServiceType == typeof(IDispatcher));
			var factory = original.ImplementationFactory.ShouldNotBeNull();
			_ = services.AddScoped<IDispatcher>(provider =>
			{
				var dispatcher = (IDispatcher)factory(provider);
				if (Interlocked.Increment(ref resolutions) == 2)
				{
					_ = secondScope.TrySetResult();
				}
				return dispatcher;
			});
		}, configureOptions: options =>
		{
			options.MaxConcurrentMessages = 2;
			options.ProcessingTimeout = deliveryLost ? TimeSpan.FromMinutes(1) : TimeSpan.FromSeconds(3);
		});
		using var lost = new CancellationTokenSource();
		var owner = Fixture.Message(new Fixture.AcceptedEvent("cancelled owner"));
		var ownerBody = owner.Body.ToArray();
		var survivor = Fixture.Message(new Fixture.AcceptedEvent("surviving delivery"));
		if (deliveryLost)
		{
			TransportDeliveryLease.Attach(owner, lost.Token);
		}

		try
		{
			await host.EnqueueAsync(owner);
			await protector.Entered.WaitAsync(Deadline);
			if (deliveryLost)
			{
				await lost.CancelAsync();
			}
			await protector.CancellationObserved.WaitAsync(Deadline);
			// Hold the canceled owner inside the protector while a second actual delivery reaches its
			// dispatcher. Its independent processing budget begins after the owner's cancellation.
			await host.EnqueueAsync(survivor);
			await secondScope.Task.WaitAsync(Deadline);
			protector.Calls.ShouldBe(1);
			protector.ReleaseOwner();

			var expectedSettlements = deliveryLost ? 1 : 2;
			var settlements = new List<Fixture.Settlement>();
			for (var i = 0; i < expectedSettlements; i++)
			{
				settlements.Add(await host.ReadSettlementAsync());
			}
			await host.DrainAsync(expectedSettlements);

			settlements.Single(item => item.DeliveryId == survivor.DeliveryId).Kind.ShouldBe("ack");
			if (deliveryLost)
			{
				settlements.ShouldNotContain(item => item.DeliveryId == owner.DeliveryId);
			}
			else
			{
				var timedOut = settlements.Single(item => item.DeliveryId == owner.DeliveryId);
				timedOut.Kind.ShouldBe("dead-letter", "the configured attempt limit is one");
				timedOut.Reason.ShouldNotBeNull().ShouldContain("processing timeout");
			}
			protector.Calls.ShouldBe(2);
			protector.Overlapped.ShouldBeFalse();
			host.Observations.Deserializations.ShouldBe(1);
			host.Observations.Handled.ShouldBe(1);
			host.Observations.Value.ShouldBe("surviving delivery");
			owner.Body.ToArray().ShouldBe(ownerBody);
			owner.ProviderData.ShouldNotContainKey(TransportPayloadProtection.RestoredProviderData);
			owner.ProviderData.ShouldNotContainKey(TransportPayloadProtection.RestoreFailedProviderData);
			survivor.ProviderData[TransportPayloadProtection.RestoredProviderData].ShouldBe("identity-probe");
		}
		finally
		{
			protector.ReleaseOwner();
		}
	}

	[Fact]
	public async Task DeduplicateByTheDomainEventIdEvenWhenWireIdentitiesDifferOrAreReused()
	{
		var probe = new DomainProbe();
		await using var host = await DomainHostAsync(probe);
		var first = DomainMessage("domain-one", "wire-one");
		var duplicate = DomainMessage("domain-one", "wire-two");
		var distinct = DomainMessage("domain-two", "wire-one");

		(await host.DeliverAsync(first)).Kind.ShouldBe("ack");
		(await host.DeliverAsync(duplicate)).Kind.ShouldBe("ack");
		(await host.DeliverAndDrainAsync(distinct)).Kind.ShouldBe("ack");

		probe.Handled.ShouldBe(2, "payload identity suppresses the repeated event and admits a distinct event sharing a wire ID");
		host.Observations.Restores.ShouldBe(3);
		host.Observations.Deserializations.ShouldBe(3, "identity is read only after restoring and deserializing each delivery");
	}

	[Fact]
	public async Task RequeueTheDefaultInboxInflightDomainDuplicateThenAcknowledgeItAfterCompletion()
	{
		var probe = new DomainProbe(blockFirst: true);
		await using var host = await DomainHostAsync(probe);
		var owner = DomainMessage("domain-inflight", "wire-owner");
		var inflight = DomainMessage("domain-inflight", "wire-concurrent");
		try
		{
			await host.EnqueueAsync(owner);
			await probe.Entered.WaitAsync(Deadline);
			var refused = await host.DeliverAsync(inflight);
			refused.Kind.ShouldBe("requeue", "unfinished default-inbox work is never acknowledged or terminally refused");
			probe.Handled.ShouldBe(1);
			probe.Release();
			var completed = await host.ReadSettlementAsync();
			completed.DeliveryId.ShouldBe(owner.DeliveryId);
			completed.Kind.ShouldBe("ack");
			var duplicate = await host.DeliverAndDrainAsync(DomainMessage("domain-inflight", "wire-after-completion"));
			duplicate.Kind.ShouldBe("ack");
			probe.Handled.ShouldBe(1);
			host.Observations.Restores.ShouldBe(3);
			host.Observations.Deserializations.ShouldBe(3);
		}
		finally
		{
			probe.Release();
		}
	}

	private static Task<Fixture> DomainHostAsync(DomainProbe probe)
	{
		MessageTypeRegistry.RegisterType<DomainNotice>();
		return Fixture.StartAsync(configure: (services, observations) =>
		{
			_ = services.AddSingleton(probe);
			PrecompiledDirectDispatchRegistry.RegisterEventHandler<DomainNotice, DomainHandler>();
			_ = services.AddScoped<IEventHandler<DomainNotice>, DomainHandler>();
			_ = services.AddDispatch(static dispatch => dispatch.UseInbox());
		}, configureOptions: static options => options.MaxConcurrentMessages = 2);
	}

	private static TransportReceivedMessage DomainMessage(string eventId, string wireId)
	{
		var message = Fixture.Message(new DomainNotice(eventId));
		message.MessageId = wireId;
		return message;
	}

	internal sealed record DomainNotice(string EventId) : IDomainEvent
	{
		public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UnixEpoch;
		public IDictionary<string, object>? Metadata => null;
	}

	private sealed class ObservingDecoder : ICloudEventDecoder<TransportReceivedMessage>
	{
		private readonly TransportReceivedMessageCloudEventDecoder _inner = new(CloudEventBinding.HouseConvention);
		internal int Calls { get; private set; }
		internal CloudEvent? Decoded { get; private set; }
		internal byte[]? DataBeforeRestoration { get; private set; }

		public async Task<CloudEvent?> TryDecodeAsync(TransportReceivedMessage message, CancellationToken cancellationToken)
		{
			Calls++;
			Decoded = await _inner.TryDecodeAsync(message, cancellationToken);
			DataBeforeRestoration = ((byte[])Decoded.ShouldNotBeNull().Data!).ToArray();
			return Decoded;
		}
	}

	private sealed class ReversingProtector : ITransportPayloadProtector
	{
		internal int Calls { get; private set; }
		internal string? Tenant { get; private set; }
		public ValueTask<ProtectedTransportPayload> ProtectAsync(ReadOnlyMemory<byte> payload, IMessageContext context,
			CancellationToken cancellationToken) => throw new InvalidOperationException("Only receive is exercised.");
		public ValueTask<ProtectedTransportPayload> ProtectSendAsync(ReadOnlyMemory<byte> payload, string? messageType,
			CancellationToken cancellationToken) => throw new InvalidOperationException("Only receive is exercised.");
		public ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(ReadOnlyMemory<byte> payload, string marker, string? tenantId,
			CancellationToken cancellationToken)
		{
			Calls++;
			Tenant = tenantId;
			marker.ShouldBe("reverse");
			return ValueTask.FromResult<ReadOnlyMemory<byte>>(payload.ToArray().Reverse().ToArray());
		}
	}

	private sealed class CancelledOwnerProtector : ITransportPayloadProtector
	{
		private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private int _calls;
		private int _active;
		private int _overlapped;
		internal Task Entered => _entered.Task;
		internal Task CancellationObserved => _cancelled.Task;
		internal int Calls => Volatile.Read(ref _calls);
		internal bool Overlapped => Volatile.Read(ref _overlapped) != 0;
		internal void ReleaseOwner() => _release.TrySetResult();

		public ValueTask<ProtectedTransportPayload> ProtectAsync(ReadOnlyMemory<byte> payload, IMessageContext context,
			CancellationToken cancellationToken) => throw new InvalidOperationException("Only receive is exercised.");
		public ValueTask<ProtectedTransportPayload> ProtectSendAsync(ReadOnlyMemory<byte> payload, string? messageType,
			CancellationToken cancellationToken) => throw new InvalidOperationException("Only receive is exercised.");

		public async ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(ReadOnlyMemory<byte> payload, string marker, string? tenantId,
			CancellationToken cancellationToken)
		{
			var ordinal = Interlocked.Increment(ref _calls);
			if (Interlocked.Increment(ref _active) != 1)
			{
				_ = Interlocked.Exchange(ref _overlapped, 1);
			}
			try
			{
				if (ordinal == 1)
				{
					using var registration = cancellationToken.Register(() => _cancelled.TrySetResult());
					_ = _entered.TrySetResult();
					await _cancelled.Task.WaitAsync(Deadline);
					await _release.Task.WaitAsync(Deadline);
					cancellationToken.ThrowIfCancellationRequested();
					throw new InvalidOperationException("The pump never cancelled the owner.");
				}
				return payload;
			}
			finally
			{
				_ = Interlocked.Decrement(ref _active);
			}
		}
	}

	private sealed class DomainProbe(bool blockFirst = false)
	{
		private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private int _handled;
		internal int Handled => Volatile.Read(ref _handled);
		internal Task Entered => _entered.Task;
		internal void Release() => _release.TrySetResult();

		internal async ValueTask HandleAsync(CancellationToken cancellationToken)
		{
			var ordinal = Interlocked.Increment(ref _handled);
			if (blockFirst && ordinal == 1)
			{
				_ = _entered.TrySetResult();
				await _release.Task.WaitAsync(cancellationToken);
			}
		}
	}

	private sealed class DomainHandler(DomainProbe probe) : IEventHandler<DomainNotice>
	{
		public ValueTask HandleAsync(DomainNotice message, IMessageContext context, CancellationToken cancellationToken) =>
			probe.HandleAsync(cancellationToken);
	}
}
