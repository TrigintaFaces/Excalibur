// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization;

using CloudNative.CloudEvents;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Exceptions;
using Excalibur.Dispatch.Serialization;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Fixture = Excalibur.Dispatch.Transport.Abstractions.Tests.Pump.EnvelopeAdmissionFixture;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Pump;

[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Messaging")]
public sealed class EnvelopeAdmissionShould
{
	[Theory]
	[InlineData(0, false)]
	[InlineData(0, true)]
	[InlineData(1, false)]
	[InlineData(1, true)]
	[InlineData(2, false)]
	[InlineData(2, true)]
	public async Task SettleAProvenUnhandledTypeWithoutOpeningItsUnusableBody(int kind, bool acknowledge)
	{
		await using var host = await Fixture.StartAsync(acknowledgeUnhandled: acknowledge);
		host.Observations.FailRestore = true;
		IDispatchMessage value = kind switch
		{
			0 => new Fixture.UnusedEvent("unused"),
			1 => new Fixture.UnusedAction("unused"),
			_ => new Fixture.UnusedDocument("unused"),
		};
		var result = await host.DeliverAndDrainAsync(Fixture.Message(value, malformed: true));

		result.Kind.ShouldBe(acknowledge ? "ack" : "dead-letter");
		if (!acknowledge)
		{
			result.Reason.ShouldNotBeNull().ShouldContain("no handler");
		}
		host.Observations.Restores.ShouldBe(0);
		host.Observations.Deserializations.ShouldBe(0);
		host.Observations.Handled.ShouldBe(0);
	}

	[Fact]
	public async Task RestoreAndDeserializeAnAcceptedMessageExactlyOnce()
	{
		await using var host = await Fixture.StartAsync();
		var result = await host.DeliverAndDrainAsync(Fixture.Message(new Fixture.AcceptedEvent("preserved")));

		result.Kind.ShouldBe("ack", result.Reason);
		host.Observations.Restores.ShouldBe(1);
		host.Observations.Deserializations.ShouldBe(1);
		host.Observations.Handled.ShouldBe(1);
		host.Observations.Value.ShouldBe("preserved");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RefuseInvalidEnvelopeBeforeRestorationOrDispatcherResolution(bool wrongTenant)
	{
		await using var host = await Fixture.StartAsync(
			configure: static (services, probe) => services.AddScoped<IDispatcher>(sp =>
			{
				_ = Interlocked.Increment(ref probe.DispatcherResolutions);
				throw new InvalidOperationException("must not resolve");
			}),
			tenancy: EndpointTenancy.PerEndpoint);
		var message = Fixture.Message(new Fixture.AcceptedEvent("unused"), wrongTenant ? null : "admission.unknown-type");
		if (wrongTenant)
		{
			((Dictionary<string, object>)message.Properties)["tenant-id"] = "other";
		}
		var result = await host.DeliverAndDrainAsync(message);

		result.Kind.ShouldBe("dead-letter");
		result.Reason.ShouldNotBeNull().ShouldContain(wrongTenant ? "tenant" : "not a registered");
		host.Observations.Restores.ShouldBe(0);
		host.Observations.Deserializations.ShouldBe(0);
		host.Observations.DispatcherResolutions.ShouldBe(0);
	}

	[Fact]
	public async Task ResolveTheSelectedScopedDispatcherOnceAndReuseItsScope()
	{
		await using var host = await Fixture.StartAsync(configure: static (services, probe) =>
		{
			_ = services.AddScoped<Fixture.ScopeWitness>();
			_ = services.AddScoped<IDispatcher>(sp =>
			{
				_ = Interlocked.Increment(ref probe.DispatcherResolutions);
				return new Fixture.SelectedDispatcher(sp, probe);
			});
		});
		// Construct every registered dispatcher first: an earlier framework singleton must not establish
		// eligibility for the custom dispatcher selected by the actual per-message scope.
		await using (var scope = host.Services.CreateAsyncScope())
		{
			_ = scope.ServiceProvider.GetServices<IDispatcher>().ToArray();
		}
		host.Observations.DispatcherResolutions = 0;
		var result = await host.DeliverAndDrainAsync(Fixture.Message(new Fixture.UnusedEvent("custom")));

		result.Kind.ShouldBe("ack", result.Reason);
		host.Observations.DispatcherResolutions.ShouldBe(1);
		host.Observations.DispatcherCalls.ShouldBe(1);
		host.Observations.Disposals.ShouldBe(1);
		host.Observations.Restores.ShouldBe(1);
		host.Observations.Deserializations.ShouldBe(1);
	}

	[Fact]
	public async Task DisposeTheSelectedScopeWhenItsBodyCannotBeRestored()
	{
		await using var host = await Fixture.StartAsync(configure: static (services, probe) =>
		{
			_ = services.AddScoped<Fixture.ScopeWitness>();
			_ = services.AddScoped<IDispatcher>(sp =>
			{
				_ = sp.GetRequiredService<Fixture.ScopeWitness>();
				_ = Interlocked.Increment(ref probe.DispatcherResolutions);
				return new Fixture.SelectedDispatcher(sp, probe);
			});
		});
		host.Observations.FailRestore = true;
		var result = await host.DeliverAndDrainAsync(Fixture.Message(new Fixture.UnusedEvent("unreadable")));

		result.Kind.ShouldBe("dead-letter");
		result.Reason.ShouldNotBeNull().ShouldContain("could not be restored");
		host.Observations.DispatcherResolutions.ShouldBe(1);
		host.Observations.DispatcherCalls.ShouldBe(0);
		host.Observations.Disposals.ShouldBe(1);
	}

	[Fact]
	public async Task KeepResolutionFailuresOutsideTheUnhandledCatchAndDisposeTheirScope()
	{
		await using var host = await Fixture.StartAsync(acknowledgeUnhandled: true, configure: static (services, probe) =>
		{
			_ = services.AddScoped<Fixture.ScopeWitness>();
			_ = services.AddScoped<IDispatcher>(sp =>
			{
				_ = sp.GetRequiredService<Fixture.ScopeWitness>();
				_ = Interlocked.Increment(ref probe.DispatcherResolutions);
				throw new HandlerNotRegisteredException("dispatcher construction failed");
			});
		});
		var result = await host.DeliverAndDrainAsync(Fixture.Message(new Fixture.UnusedEvent("unused")));

		result.Kind.ShouldBe("dead-letter", "the retry policy exhausts at one, never AcknowledgeUnhandled");
		result.Reason.ShouldNotBeNull().ShouldContain("dispatcher construction failed");
		host.Observations.DispatcherResolutions.ShouldBe(1);
		host.Observations.Disposals.ShouldBe(1);
		host.Observations.Restores.ShouldBe(0);
		host.Observations.Deserializations.ShouldBe(0);
	}

	[Fact]
	public async Task DisposeTheScopeBeforeSettlingAnEarlyUnhandledOutcome()
	{
		await using var host = await Fixture.StartAsync(acknowledgeUnhandled: true,
			configure: static (services, probe) => ScopeTheStandardDispatcher(services, probe));
		var result = await host.DeliverAndDrainAsync(Fixture.Message(new Fixture.UnusedEvent("unused")));

		result.Kind.ShouldBe("ack", result.Reason);
		host.Observations.DispatcherResolutions.ShouldBe(1);
		host.Observations.Disposals.ShouldBe(1);
		host.Observations.Restores.ShouldBe(0);
		host.Observations.Deserializations.ShouldBe(0);
	}

	[Fact]
	public async Task LetScopeDisposalFailureOverrideAnEarlyUnhandledAcknowledgement()
	{
		await using var host = await Fixture.StartAsync(acknowledgeUnhandled: true,
			configure: static (services, probe) => ScopeTheStandardDispatcher(services, probe));
		host.Observations.FailDisposal = true;
		var result = await host.DeliverAndDrainAsync(Fixture.Message(new Fixture.UnusedEvent("unused")));

		result.Kind.ShouldBe("dead-letter");
		result.Reason.ShouldNotBeNull().ShouldContain("scope disposal failed");
		host.Observations.Disposals.ShouldBe(1);
		host.Observations.Restores.ShouldBe(0);
		host.Observations.Deserializations.ShouldBe(0);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ObserveCancellationThatArrivesDuringDispatcherResolution(bool acknowledge)
	{
		using var cancellation = new CancellationTokenSource();
		await using var host = await Fixture.StartAsync(configure: (services, probe) =>
			ScopeTheStandardDispatcher(services, probe, cancellation.Cancel));
		var processor = new TransportMessageProcessor("admission", host.Services,
			new TransportConsumerOptions { AcknowledgeUnhandledMessages = acknowledge },
			host.Services.GetRequiredService<IPayloadSerializer>(), TimeProvider.System, true, NullLogger.Instance);

		_ = await Should.ThrowAsync<OperationCanceledException>(() => processor.DispatchAsync(
			Fixture.Message(new Fixture.UnusedEvent("cancelled")), cancellation.Token));
		host.Observations.Disposals.ShouldBe(1);
		host.Observations.Restores.ShouldBe(0);
		host.Observations.Deserializations.ShouldBe(0);
	}

	private static void ScopeTheStandardDispatcher(IServiceCollection services, Fixture.Probe probe, Action? afterResolution = null)
	{
		var original = services.Last(static descriptor => descriptor.ServiceType == typeof(IDispatcher));
		var factory = original.ImplementationFactory.ShouldNotBeNull();
		_ = services.AddScoped<Fixture.ScopeWitness>();
		_ = services.AddScoped<IDispatcher>(sp =>
		{
			_ = sp.GetRequiredService<Fixture.ScopeWitness>();
			_ = Interlocked.Increment(ref probe.DispatcherResolutions);
			var dispatcher = (IDispatcher)factory(sp);
			afterResolution?.Invoke();
			return dispatcher;
		});
	}

	[Fact]
	public async Task PreserveOpaqueOuterReceiverBehaviorWithoutDoubleRestoration()
	{
		await using var host = await Fixture.StartAsync(opaqueReceiver: true);
		var result = await host.DeliverAndDrainAsync(Fixture.Message(new Fixture.AcceptedEvent("opaque")));

		result.Kind.ShouldBe("ack", result.Reason);
		host.Observations.OpaqueReceives.ShouldBeGreaterThan(0);
		host.Observations.Restores.ShouldBe(1);
		host.Observations.Deserializations.ShouldBe(1);
		host.Observations.Handled.ShouldBe(1);
	}

	[Fact]
	public async Task ContinueThroughInboxForAnUnhandledMessage()
	{
		await using var host = await Fixture.StartAsync(configure: static (services, _) =>
			services.AddDispatch(static d => d.UseInbox()));
		var result = await host.DeliverAndDrainAsync(Fixture.Message(new Fixture.UnusedEvent("inbox")));

		result.Kind.ShouldBe("dead-letter");
		result.Reason.ShouldNotBeNull().ShouldContain("no handler");
		host.Observations.Restores.ShouldBe(1);
		host.Observations.Deserializations.ShouldBe(1);
	}

	[Fact]
	public async Task DeserializeAPolymorphicBaseEnvelopeBeforeChoosingItsDerivedHandler()
	{
		MessageTypeRegistry.RegisterType<PolymorphicEvent>();
		PrecompiledDirectDispatchRegistry.RegisterEventHandler<DerivedEvent, DerivedHandler>();
		await using var host = await Fixture.StartAsync(configure: static (services, _) =>
			services.AddScoped<IEventHandler<DerivedEvent>, DerivedHandler>());
		var message = Fixture.Message(new DerivedEvent { Value = "derived" }, typeof(PolymorphicEvent).FullName!);
		message.Body = JsonSerializer.SerializeToUtf8Bytes<PolymorphicEvent>(new DerivedEvent { Value = "derived" });
		var result = await host.DeliverAndDrainAsync(message);

		result.Kind.ShouldBe("ack", result.Reason);
		host.Observations.Restores.ShouldBe(1);
		host.Observations.Deserializations.ShouldBe(1);
		host.Observations.Handled.ShouldBe(1);
		host.Observations.Value.ShouldBe("derived");
	}

	[Fact]
	public async Task PreserveRestoredBodyCloudEventAndMarkersForHandlerAndSettlement()
	{
		var protector = new ReverseProtector();
		await using var host = await Fixture.StartAsync(
			configure: (services, probe) => services.AddSingleton<ITransportPayloadProtector>(protector),
			tenancy: EndpointTenancy.PerEndpoint);
		var message = Fixture.Message(new Fixture.AcceptedEvent("restored-in-place"));
		var plaintext = message.Body.ToArray();
		message.Body = plaintext.Reverse().ToArray();
		var cloudEvent = new CloudEvent
		{
			Id = message.DeliveryId,
			Source = new Uri("urn:admission-test"),
			Type = message.MessageType,
			Data = message.Body.ToArray(),
		};
		cloudEvent["tenantid"] = "expected";
		message.ProviderData["cloudevent"] = cloudEvent;

		var result = await host.DeliverAndDrainAsync(message);

		result.Kind.ShouldBe("ack", result.Reason);
		protector.Calls.ShouldBe(1);
		protector.Tenant.ShouldBeNull("the existing receiver supplies the property tenant, not the endpoint/CloudEvent tenant");
		host.Observations.Tenant.ShouldBe("expected");
		ReferenceEquals(host.Observations.CloudEvent, cloudEvent).ShouldBeTrue();
		((byte[])cloudEvent.Data!).ShouldBe(plaintext);
		message.Body.ToArray().ShouldBe(plaintext);
		message.ProviderData[TransportPayloadProtection.RestoredProviderData].ShouldBe("identity-probe");
		host.Observations.RestoredMarker.ShouldBe("identity-probe");
		ReferenceEquals(host.Input.LastSettledMessage, message).ShouldBeTrue();
	}

	[Fact]
	public async Task PreserveInPlaceRestorationWhenSubsequentDeserializationFails()
	{
		var protector = new ReverseProtector();
		await using var host = await Fixture.StartAsync(
			configure: (services, probe) => services.AddSingleton<ITransportPayloadProtector>(protector));
		var message = Fixture.Message(new Fixture.AcceptedEvent("unused"), malformed: true);
		var plaintext = message.Body.ToArray();
		message.Body = plaintext.Reverse().ToArray();
		var result = await host.DeliverAndDrainAsync(message);

		result.Kind.ShouldBe("dead-letter");
		result.Reason.ShouldNotBeNull().ShouldContain("did not deserialize");
		message.Body.ToArray().ShouldBe(plaintext);
		message.ProviderData[TransportPayloadProtection.RestoredProviderData].ShouldBe("identity-probe");
		ReferenceEquals(host.Input.LastSettledMessage, message).ShouldBeTrue();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PreserveReceiverFailureMarkersWithoutChangingItsUnreadableBody(bool missingProtector)
	{
		var logger = A.Fake<ILogger<PayloadRestoringTransportReceiver>>();
		A.CallTo(() => logger.IsEnabled(LogLevel.Error)).Returns(true);
		await using var host = await Fixture.StartAsync(configure: (services, probe) =>
		{
			_ = services.AddSingleton(logger);
			if (missingProtector)
			{
				services.RemoveAll<ITransportPayloadProtector>();
			}
			else
			{
				probe.FailRestore = true;
			}
		});
		var message = Fixture.Message(new Fixture.AcceptedEvent("unreadable"));
		var ciphertext = message.Body.ToArray();
		var result = await host.DeliverAndDrainAsync(message);

		result.Kind.ShouldBe("dead-letter");
		message.Body.ToArray().ShouldBe(ciphertext);
		message.ProviderData.ShouldContainKey(TransportPayloadProtection.RestoreFailedProviderData);
		message.ProviderData.ShouldNotContainKey(TransportPayloadProtection.RestoredProviderData);
		host.Observations.Deserializations.ShouldBe(0);
		host.Observations.Restores.ShouldBe(missingProtector ? 0 : 1);
		A.CallTo(logger).Where(call => call.Method.Name == "Log").MustHaveHappenedOnceExactly();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task LeaveAlreadyRestoredAndUnprotectedBodiesAlone(bool alreadyRestored)
	{
		await using var host = await Fixture.StartAsync();
		host.Observations.FailRestore = true;
		var message = Fixture.Message(new Fixture.AcceptedEvent("already-readable"));
		if (alreadyRestored)
		{
			message.ProviderData[TransportPayloadProtection.RestoredProviderData] = "identity-probe";
		}
		else
		{
			_ = ((Dictionary<string, object>)message.Properties).Remove(TransportPayloadProtection.MarkerItem);
		}
		var before = message.Body.ToArray();
		var result = await host.DeliverAndDrainAsync(message);

		result.Kind.ShouldBe("ack", result.Reason);
		message.Body.ToArray().ShouldBe(before);
		host.Observations.Restores.ShouldBe(0);
		host.Observations.Deserializations.ShouldBe(1);
		host.Observations.Handled.ShouldBe(1);
	}

	private sealed class ReverseProtector : ITransportPayloadProtector
	{
		internal int Calls;
		internal string? Tenant;
		public ValueTask<ProtectedTransportPayload> ProtectAsync(ReadOnlyMemory<byte> payload, IMessageContext context, CancellationToken cancellationToken) =>
			ProtectSendAsync(payload, null, cancellationToken);
		public ValueTask<ProtectedTransportPayload> ProtectSendAsync(ReadOnlyMemory<byte> payload, string? messageType, CancellationToken cancellationToken) =>
			ValueTask.FromResult(new ProtectedTransportPayload(payload.ToArray().Reverse().ToArray(), "identity-probe"));
		public ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(ReadOnlyMemory<byte> payload, string marker, string? tenantId, CancellationToken cancellationToken)
		{
			Calls++;
			Tenant = tenantId;
			return ValueTask.FromResult<ReadOnlyMemory<byte>>(payload.ToArray().Reverse().ToArray());
		}
	}

	[Fact]
	public async Task ObserveCancellationBeforeReturningAnEarlyUnhandledAcknowledgement()
	{
		await using var host = await Fixture.StartAsync(acknowledgeUnhandled: true);
		var processor = new TransportMessageProcessor("admission", host.Services,
			new TransportConsumerOptions { AcknowledgeUnhandledMessages = true },
			host.Services.GetRequiredService<IPayloadSerializer>(), TimeProvider.System, true, NullLogger.Instance);
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();

		_ = await Should.ThrowAsync<OperationCanceledException>(() => processor.DispatchAsync(
			Fixture.Message(new Fixture.UnusedEvent("cancelled")), cancellation.Token));
		host.Observations.Restores.ShouldBe(0);
		host.Observations.Deserializations.ShouldBe(0);
	}

	[JsonPolymorphic(TypeDiscriminatorPropertyName = "$kind")]
	[JsonDerivedType(typeof(DerivedEvent), "derived")]
	internal class PolymorphicEvent : IDispatchEvent
	{
		public PolymorphicEvent() { }
		public string Value { get; init; } = string.Empty;
	}

	internal sealed class DerivedEvent : PolymorphicEvent
	{
		public DerivedEvent() { }
	}

	private sealed class DerivedHandler(Fixture.Probe probe) : IEventHandler<DerivedEvent>
	{
		public ValueTask HandleAsync(DerivedEvent message, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Value = message.Value;
			_ = Interlocked.Increment(ref probe.Handled);
			return ValueTask.CompletedTask;
		}
	}
}
