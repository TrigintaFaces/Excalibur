// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Options.CloudEvents;

namespace Excalibur.Dispatch.Tests.CloudEvents;

/// <summary>
/// A message's lineage survives being written to a CloudEvent and read back, and the trace context is
/// carried under the names the CloudEvents distributed-tracing extension defines.
/// </summary>
/// <remarks>
/// <para>
/// In process, a message dispatched from inside a handler is a child of the message being handled: it
/// carries the parent's correlation and names the parent as its cause. A transport hop goes through a
/// CloudEvent, so anything the CloudEvent does not carry is lost at the first boundary, and the receiving
/// side sees a message with no cause.
/// </para>
/// <para>
/// The extension attribute names for trace context are not this framework's to choose. A conformant
/// consumer written by someone else looks for <c>traceparent</c> and <c>tracestate</c>; an attribute
/// under any other name is invisible to it.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class ACloudEventCarriesTheMessageLineageShould
{
	private const string TraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";

	private readonly CloudEventEnvelopeConverter _sut = new(new CloudEventOptions());

	[Fact]
	public async Task RoundTripCorrelationCausationTenantUserAndTraceContext()
	{
		var sent = new MessageEnvelope(new LineageEvent())
		{
			MessageId = "message-1",
			CorrelationId = "correlation-1",
			CausationId = "parent-message-0",
			TenantId = "tenant-a",
			UserId = "user-1",
			TraceParent = TraceParent,
		};

		var cloudEvent = await _sut.FromEnvelopeAsync(sent, CancellationToken.None);
		var received = await _sut.ToEnvelopeAsync(cloudEvent, CancellationToken.None);

		received.ShouldSatisfyAllConditions(
			() => received.CorrelationId.ShouldBe("correlation-1"),
			() => received.CausationId.ShouldBe("parent-message-0", "the cause is what makes the received message a child rather than a root"),
			() => received.TenantId.ShouldBe("tenant-a"),
			() => received.UserId.ShouldBe("user-1"),
			() => received.TraceParent.ShouldBe(TraceParent));
	}

	[Fact]
	public async Task WriteTheTraceContextUnderTheDistributedTracingExtensionName()
	{
		var sent = new MessageEnvelope(new LineageEvent()) { TraceParent = TraceParent };

		var cloudEvent = await _sut.FromEnvelopeAsync(sent, CancellationToken.None);

		cloudEvent["traceparent"].ShouldBe(TraceParent, "a conformant consumer reads the trace context from 'traceparent'");
	}

	[Fact]
	public async Task WriteNoCausationAttributeForAMessageThatHasNoCause()
	{
		// LIVENESS partner of the round trip. A root message has no cause; writing an empty attribute, or
		// inventing one, would make every root look like somebody's child on the receiving side.
		var sent = new MessageEnvelope(new LineageEvent()) { CorrelationId = "correlation-1" };

		var cloudEvent = await _sut.FromEnvelopeAsync(sent, CancellationToken.None);
		var received = await _sut.ToEnvelopeAsync(cloudEvent, CancellationToken.None);

		cloudEvent[new CloudEventOptions().DispatchExtensionPrefix + "causationid"].ShouldBeNull();
		received.CausationId.ShouldBeNull();
		received.CorrelationId.ShouldBe("correlation-1");
	}

	[Fact]
	public void CarryTheCauseWhenAnEventIsConvertedDirectly()
	{
		// The direct conversion reserves the name "causationid", so a consumer's own item under that name
		// is dropped. Reserving it without writing it loses the cause both ways.
		var context = new MessageContext { CorrelationId = "correlation-1", CausationId = "parent-message-0" };

		var cloudEvent = new LineageEvent().ToCloudEvent(context);

		cloudEvent["causationid"].ShouldBe("parent-message-0");
		cloudEvent["correlationid"].ShouldBe("correlation-1");
	}

	[Fact]
	public void WriteNoCausationAttributeWhenAnEventConvertedDirectlyHasNoCause()
	{
		var cloudEvent = new LineageEvent().ToCloudEvent(new MessageContext { CorrelationId = "correlation-1" });

		cloudEvent["causationid"].ShouldBeNull();
	}

	[MessageName("contoso.tests.lineage-event.v1")]
	private sealed class LineageEvent : IDispatchEvent;
}
