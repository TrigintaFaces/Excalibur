// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using CloudNative.CloudEvents;

using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Transport;

namespace EnvelopeAdmissionAotProbe;

internal static class ProbeCases
{
	internal static IEnumerable<ProbeScenario> Scenarios() =>
	[
		new("accepted protected"),
		new("accepted protected CloudEvent", CloudEvent: true),
		new("invalid type unavailable body", Body: BodyMode.Unavailable, UnknownType: true,
			Outcome: "dead-letter", Reason: "not a registered Dispatch message", Restorations: 0, Deserializations: 0, HandlerCalls: 0),
		new("wrong tenant unavailable body", Body: BodyMode.Unavailable, WrongTenant: true,
			Outcome: "dead-letter", Reason: "endpoint serves", Restorations: 0, Deserializations: 0, HandlerCalls: 0),
		new("sealed unhandled protected", Kind: MessageKind.Unhandled,
			Outcome: "dead-letter", Reason: "no handler is registered", Restorations: 0, Deserializations: 0, HandlerCalls: 0),
		new("sealed unhandled unavailable dead-letter", Kind: MessageKind.Unhandled, Body: BodyMode.Unavailable,
			Outcome: "dead-letter", Reason: "no handler is registered", Restorations: 0, Deserializations: 0, HandlerCalls: 0),
		new("sealed unhandled unavailable acknowledge", Kind: MessageKind.Unhandled, Body: BodyMode.Unavailable,
			Restorations: 0, Deserializations: 0, HandlerCalls: 0, AcknowledgeUnhandled: true),
		new("sealed unhandled malformed dead-letter", Kind: MessageKind.Unhandled, Body: BodyMode.Malformed,
			Outcome: "dead-letter", Reason: "no handler is registered", Restorations: 0, Deserializations: 0, HandlerCalls: 0),
		new("sealed unhandled malformed acknowledge", Kind: MessageKind.Unhandled, Body: BodyMode.Malformed,
			Restorations: 0, Deserializations: 0, HandlerCalls: 0, AcknowledgeUnhandled: true),
		new("nonsealed envelope derived handler", Kind: MessageKind.Polymorphic),
		new("nonsealed malformed continues", Kind: MessageKind.Polymorphic, Body: BodyMode.Malformed,
			Outcome: "dead-letter", Reason: "payload did not deserialize", Restorations: 0, HandlerCalls: 0, AcknowledgeUnhandled: true),
		new("default inbox unhandled continues", Kind: MessageKind.Unhandled, Inbox: true,
			Outcome: "dead-letter", Reason: "no handler is registered", HandlerCalls: 0),
		new("initial registered handler without invocation plan", Kind: MessageKind.MissingPlan,
			Outcome: "dead-letter", Reason: "No compiled invoker registered", Restorations: 0, Deserializations: 0,
			HandlerCalls: 0, AcknowledgeUnhandled: true),
		new("late registered handler without invocation plan", Kind: MessageKind.MissingPlan,
			Outcome: "dead-letter", Reason: "No compiled invoker registered", HandlerCalls: 0,
			AcknowledgeUnhandled: true, LateMissingPlan: true),
		new("accepted unavailable body still refused", Body: BodyMode.Unavailable,
			Outcome: "dead-letter", Reason: "protected body could not be restored", Deserializations: 0, HandlerCalls: 0),
		new("opaque outer invalid type still restores", UnknownType: true, Opaque: true,
			Outcome: "dead-letter", Reason: "not a registered Dispatch message", Deserializations: 0, HandlerCalls: 0),
	];

	internal static async Task RunAsync(ProbeScenario scenario, ProbeChecks checks)
	{
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
		await using var host = new ProbeHost(scenario.Inbox, scenario.AcknowledgeUnhandled, scenario.Opaque, scenario.Kind == MessageKind.MissingPlan);
		if (scenario.Kind == MessageKind.MissingPlan)
		{
			if (scenario.LateMissingPlan)
			{
				// Complete ordinary dispatcher construction before adding the handler key without a plan.
				host.CheckStandardDispatcher(checks);
				var selected = host.SelectedServices();
				await host.CheckScopedServicesAsync(selected.Dispatcher, selected.Registry, checks);
			}
			host.RegisterMissingPlan(checks);
		}
		var message = await MessageAsync(host, scenario, "delivery", "message", deadline.Token);
		var originalProtectedBody = scenario.Kind == MessageKind.MissingPlan && !scenario.LateMissingPlan
			? message.Body.ToArray() : null;
		message.ProviderData.TryGetValue("cloudevent", out var originalCloudEvent);
		var settlement = await host.DeliverAsync(message, deadline.Token);
		await host.StopAsync(deadline.Token);
		PrintCounters(scenario.Name, host, settlement);
		if (scenario.Kind == MessageKind.MissingPlan && !scenario.LateMissingPlan)
		{
			host.CheckMissingPlanDispatcherRefusal(checks);
		}
		else
		{
			host.CheckStandardDispatcher(checks);
		}
		CheckCounts(host, scenario.Restorations, scenario.Deserializations, scenario.HandlerCalls, 1, checks);
		checks.Require(settlement.Kind == scenario.Outcome, $"expected {scenario.Outcome}, observed {settlement.Kind}: {settlement.Reason}");
		if (scenario.Reason is { } reason)
		{
			checks.Require(settlement.Reason?.Contains(reason, StringComparison.Ordinal) == true, "unexpected settlement reason: " + settlement.Reason);
		}
		if (scenario.Kind == MessageKind.MissingPlan)
		{
			if (scenario.LateMissingPlan)
			{
				CheckRestoredDelivery(message, host.Serializer.Serialize(new MissingPlanNotice("native payload 雪")), checks);
			}
			else
			{
				checks.Require(originalProtectedBody is not null && message.Body.Span.SequenceEqual(originalProtectedBody),
					"initial missing-plan refusal leaves the protected body unchanged");
				checks.Require(!message.ProviderData.ContainsKey("transport.payload-restored")
					&& !message.ProviderData.ContainsKey("transport.payload-restore-failed"),
					"initial missing-plan refusal never attempts payload restoration");
			}
			checks.Require(settlement.Reason is { } configurationError
				&& configurationError.Contains(typeof(MissingPlanHandler).FullName!, StringComparison.Ordinal)
				&& configurationError.Contains(typeof(MissingPlanNotice).FullName!, StringComparison.Ordinal),
				"the configuration failure identifies the registered handler/message pair before any handler side effect");
		}

		if (scenario.HandlerCalls != 0)
		{
			CheckHandled(host, scenario.Kind == MessageKind.Polymorphic ? typeof(DerivedNotice) : typeof(AcceptedNotice), "message", checks);
			var plaintext = scenario.Kind == MessageKind.Polymorphic
				? host.Serializer.Serialize<BaseNotice>(new DerivedNotice { Value = "native payload 雪" })
				: host.Serializer.Serialize(new AcceptedNotice("native payload 雪"));
			CheckRestoredDelivery(message, plaintext, checks);
			checks.Require(host.Protector.RestorationTenants.Single() == (scenario.CloudEvent ? null : ProbeHost.Tenant),
				"restoration retains the original receiver's tenant-property semantics");
			if (scenario.CloudEvent)
			{
				CheckCloudEvent(host, message, originalCloudEvent, plaintext, checks);
			}
		}
	}

	internal static async Task DuplicateAsync(ProbeChecks checks)
	{
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
		await using var host = new ProbeHost(inbox: true);
		var scenario = new ProbeScenario("default inbox duplicate", Inbox: true);
		var first = await MessageAsync(host, scenario, "delivery-one", "same-message", deadline.Token);
		var second = await MessageAsync(host, scenario, "delivery-two", "same-message", deadline.Token);
		var firstSettlement = await host.DeliverAsync(first, deadline.Token);
		var secondSettlement = await host.DeliverAsync(second, deadline.Token);
		await host.StopAsync(deadline.Token);
		PrintCounters(scenario.Name, host, secondSettlement);
		host.CheckStandardDispatcher(checks);
		CheckCounts(host, 2, 2, 1, 2, checks);
		checks.Require(firstSettlement.Kind == "ack" && secondSettlement.Kind == "ack", "the handled delivery and inbox duplicate both acknowledge");
		CheckHandled(host, typeof(AcceptedNotice), "same-message", checks);
		var plaintext = host.Serializer.Serialize(new AcceptedNotice("native payload 雪"));
		CheckRestoredDelivery(first, plaintext, checks);
		CheckRestoredDelivery(second, plaintext, checks);
	}

	internal static async Task DirectReceiverAsync(ProbeChecks checks)
	{
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
		await using var host = new ProbeHost();
		var message = await MessageAsync(host, new ProbeScenario("direct"), "direct-delivery", "direct-message", deadline.Token);
		host.Queue.Enqueue(message);
		var received = await host.Outer.ReceiveAsync(1, deadline.Token);
		checks.Require(received.Count == 1 && ReferenceEquals(received[0], message), "direct receive returns the original delivery");
		checks.Require(host.Protector.Restorations == 1, "direct receive restores exactly once");
		checks.Require(host.Serializer.Deserializations == 0, "direct receive does not deserialize");
		var restored = host.Serializer.DeserializeObject(received[0].Body.ToArray(), typeof(AcceptedNotice));
		checks.Require(restored is AcceptedNotice { Value: "native payload 雪" }, "the direct receiver returned usable plaintext");
		checks.Require(host.Observations.Handled.IsEmpty && host.Queue.Settlements.IsEmpty, "direct receive does not dispatch or settle on the caller's behalf");
		CheckRestoredDelivery(message, host.Serializer.Serialize(new AcceptedNotice("native payload 雪")), checks);
	}

	internal static async Task LateRegistrationAsync(ProbeChecks checks)
	{
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
		await using var host = new ProbeHost(lateRegistration: true);
		var selected = host.SelectedServices();
		checks.Require(selected.Registry.GetAll().Count == 0, "the late-registration provider begins with an empty handler registry");
		await host.CheckScopedServicesAsync(selected.Dispatcher, selected.Registry, checks);
		var absent = new ProbeScenario("late registration absent", Kind: MessageKind.Late, Body: BodyMode.Unavailable);
		for (var attempt = 0; attempt < 2; attempt++)
		{
			var refused = await MessageAsync(host, absent, $"late-refused-{attempt}", "late-message", deadline.Token);
			var settlement = await host.DeliverAsync(refused, deadline.Token);
			PrintCounters($"late registration absent {attempt + 1}", host, settlement);
			checks.Require(settlement.Kind == "dead-letter", "each pre-registration delivery is dead-lettered");
			checks.Require(settlement.Reason?.Contains("no handler is registered", StringComparison.Ordinal) == true,
				"both cold and repeated absence use the no-handler policy");
			CheckCounts(host, 0, 0, 0, attempt + 1, checks);
		}

		selected.Registry.Register(typeof(LateNotice), typeof(LateNoticeHandler), expectsResponse: false);
		checks.Require(selected.Registry.TryGetHandler(typeof(LateNotice), out var entry) && entry.HandlerType == typeof(LateNoticeHandler),
			"late registration is complete before the next delivery");
		var continuing = new ProbeScenario("late registration accepted", Kind: MessageKind.Late);
		var accepted = await MessageAsync(host, continuing, "late-accepted", "late-message", deadline.Token);
		var acceptedSettlement = await host.DeliverAsync(accepted, deadline.Token);
		await host.StopAsync(deadline.Token);
		PrintCounters(continuing.Name, host, acceptedSettlement);
		host.CheckStandardDispatcher(checks);
		await host.CheckScopedServicesAsync(selected.Dispatcher, selected.Registry, checks);
		CheckCounts(host, 1, 1, 1, 3, checks);
		checks.Require(acceptedSettlement.Kind == "ack", "completed late registration replaces cached absence and acknowledges the handled delivery");
		CheckHandled(host, typeof(LateNotice), "late-message", checks);
		CheckRestoredDelivery(accepted, host.Serializer.Serialize(new LateNotice("native payload 雪")), checks);
	}

	private static async Task<TransportReceivedMessage> MessageAsync(ProbeHost host, ProbeScenario scenario, string deliveryId, string messageId, CancellationToken ct)
	{
		(object Value, Type Type) model = scenario.Kind switch
		{
			MessageKind.Accepted => (new AcceptedNotice("native payload 雪"), typeof(AcceptedNotice)),
			MessageKind.Unhandled => (new UnhandledNotice("native payload 雪"), typeof(UnhandledNotice)),
			MessageKind.MissingPlan => (new MissingPlanNotice("native payload 雪"), typeof(MissingPlanNotice)),
			MessageKind.Late => (new LateNotice("native payload 雪"), typeof(LateNotice)),
			MessageKind.Polymorphic => (new DerivedNotice { Value = "native payload 雪" }, typeof(BaseNotice)),
			_ => throw new InvalidOperationException("Unknown probe message kind."),
		};
		ReadOnlyMemory<byte> body = host.Serializer.SerializeObject(model.Value, model.Type);
		string? marker = null;
		if (scenario.Body == BodyMode.Encrypted)
		{
			var protectedBody = await host.Protector.ProtectSendAsync(body, model.Type.FullName, ct);
			body = protectedBody.Payload;
			marker = protectedBody.Marker;
		}
		else if (scenario.Body == BodyMode.Unavailable)
		{
			body = new byte[] { 0xBA, 0xDB, 0x0D, 0x00 };
			marker = ProbeProtector.UnavailableMarker;
		}
		else
		{
			body = new byte[] { host.Serializer.GetCurrentSerializerId(), (byte)'{' };
		}

		var properties = new Dictionary<string, object>(StringComparer.Ordinal)
		{
			["tenant-id"] = scenario.WrongTenant ? "other-tenant" : ProbeHost.Tenant,
		};
		if (marker is not null)
		{
			properties["DispatchEncryption"] = marker;
		}

		var message = new TransportReceivedMessage
		{
			DeliveryId = deliveryId, MessageId = messageId, CorrelationId = "native-correlation", DeliveryCount = 1,
			MessageType = scenario.UnknownType ? "unregistered-native-probe-type" : model.Type.FullName,
			Body = body, Properties = properties,
		};
		if (scenario.CloudEvent)
		{
			AttachCloudEvent(message);
		}

		return message;
	}

	private static void AttachCloudEvent(TransportReceivedMessage message)
	{
		// Model the decoded envelope attached by a transport binding; Data owns the protected payload.
		var cloudEvent = new CloudEvent
		{
			Id = message.MessageId!,
			Source = new Uri("urn:envelope-admission-native-probe"),
			Type = message.MessageType!,
			DataContentType = "application/octet-stream",
			Data = message.Body.ToArray(),
		};
		cloudEvent["dispatchencryption"] = ProbeProtector.Marker;
		cloudEvent["tenantid"] = ProbeHost.Tenant;
		cloudEvent["correlationid"] = "native-correlation";
		var properties = (Dictionary<string, object>)message.Properties;
		properties.Remove("tenant-id");
		properties.Remove("DispatchEncryption");
		message.ProviderData["cloudevent"] = cloudEvent;
		message.Body = new byte[] { 0xBA, 0xDB, 0x0D, 0x00 };
	}

	private static void CheckRestoredDelivery(TransportReceivedMessage message, byte[] plaintext, ProbeChecks checks)
	{
		checks.Require(message.Body.Span.SequenceEqual(plaintext), "the original received message Body is restored in place");
		checks.Require(message.ProviderData.TryGetValue("transport.payload-restored", out var marker) && marker is ProbeProtector.Marker,
			"the original received message retains its restored provider-data marker");
		checks.Require(!message.ProviderData.ContainsKey("transport.payload-restore-failed"), "accepted restoration does not carry a failure marker");
	}

	private static void CheckCloudEvent(ProbeHost host, TransportReceivedMessage message, object? original, byte[] plaintext, ProbeChecks checks)
	{
		checks.Require(original is CloudEvent && ReferenceEquals(message.ProviderData["cloudevent"], original),
			"restoration keeps the original decoded CloudEvent object");
		var cloudEvent = (CloudEvent)original!;
		checks.Require(cloudEvent.Data is byte[] data && data.AsSpan().SequenceEqual(plaintext), "the same CloudEvent Data is restored in place");
		var handled = host.Observations.Handled.Single();
		checks.Require(ReferenceEquals(handled.CloudEvent, original), "the handler context carries the same restored CloudEvent object");
		checks.Require(handled.CloudEventDataAtHandling is { } captured && captured.AsSpan().SequenceEqual(plaintext),
			"the handler observes restored CloudEvent Data during execution");
	}

	private static void CheckCounts(ProbeHost host, int restorations, int deserializations, int handlers, int settlements, ProbeChecks checks)
	{
		checks.Require(host.Protector.Restorations == restorations, $"expected {restorations} restorations, observed {host.Protector.Restorations}");
		checks.Require(host.Serializer.Deserializations == deserializations, $"expected {deserializations} deserializations, observed {host.Serializer.Deserializations}");
		checks.Require(host.Observations.Handled.Count == handlers, $"expected {handlers} handler calls, observed {host.Observations.Handled.Count}");
		checks.Require(host.Queue.Settlements.Count == settlements, "every delivery must be settled exactly once");
	}

	private static void CheckHandled(ProbeHost host, Type runtimeType, string messageId, ProbeChecks checks)
	{
		var handled = host.Observations.Handled.Single();
		checks.Require(handled.RuntimeType == runtimeType && handled.Value == "native payload 雪", "generated handler receives the deserialized runtime type and payload");
		checks.Require(handled.TenantId == ProbeHost.Tenant && handled.MessageId == messageId, "handler retains tenant and message identity");
		checks.Require(handled.CorrelationId == "native-correlation" && handled.Direction == MessageDirection.Inbound, "handler retains inbound lineage and direction");
		checks.Require(handled.Restored, "handler context records payload restoration");
	}

	private static void PrintCounters(string name, ProbeHost host, ProbeSettlement settlement) =>
		Console.WriteLine($"counts: {name}; restore={host.Protector.Restorations}; deserialize={host.Serializer.Deserializations}; handlers={host.Observations.Handled.Count}; settlements={host.Queue.Settlements.Count}; outcome={settlement.Kind}; reason={settlement.Reason}");
}

internal enum MessageKind
{
	Accepted,
	Unhandled,
	Polymorphic,
	MissingPlan,
	Late,
}

internal enum BodyMode
{
	Encrypted,
	Unavailable,
	Malformed,
}

internal sealed record ProbeScenario(string Name, MessageKind Kind = MessageKind.Accepted, BodyMode Body = BodyMode.Encrypted,
	string Outcome = "ack", string? Reason = null, int Restorations = 1, int Deserializations = 1, int HandlerCalls = 1,
	bool UnknownType = false, bool WrongTenant = false, bool Inbox = false, bool AcknowledgeUnhandled = false, bool Opaque = false,
	bool CloudEvent = false, bool LateMissingPlan = false);
