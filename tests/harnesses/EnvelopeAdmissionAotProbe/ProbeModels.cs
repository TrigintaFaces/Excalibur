// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Text.Json.Serialization;

using CloudNative.CloudEvents;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Features;

namespace EnvelopeAdmissionAotProbe;

internal sealed record AcceptedNotice(string Value) : IDispatchEvent;

internal sealed record UnhandledNotice(string Value) : IDispatchEvent;

internal sealed record MissingPlanNotice(string Value) : IDispatchEvent;

internal sealed record LateNotice(string Value) : IDispatchEvent;

internal sealed class LateNoticeHandler(ProbeObservations observations) : IEventHandler<LateNotice>
{
	public ValueTask HandleAsync(LateNotice eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		observations.Record(eventMessage.Value, typeof(LateNotice), context);
		return ValueTask.CompletedTask;
	}
}

// Intentionally a plain class: preserving HandleAsync supplies no compiled invocation plan on either runtime.
internal sealed class MissingPlanHandler(ProbeObservations observations)
{
	public ValueTask HandleAsync(MissingPlanNotice eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		observations.Record(eventMessage.Value, typeof(MissingPlanNotice), context);
		return ValueTask.CompletedTask;
	}
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$kind")]
[JsonDerivedType(typeof(DerivedNotice), "derived")]
internal class BaseNotice : IDispatchEvent
{
	public string Value { get; set; } = string.Empty;
}

internal sealed class DerivedNotice : BaseNotice;

internal sealed class AcceptedNoticeHandler(ProbeObservations observations) : IEventHandler<AcceptedNotice>
{
	public ValueTask HandleAsync(AcceptedNotice eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		observations.Record(eventMessage.Value, typeof(AcceptedNotice), context);
		return ValueTask.CompletedTask;
	}
}

internal sealed class DerivedNoticeHandler(ProbeObservations observations) : IEventHandler<DerivedNotice>
{
	public ValueTask HandleAsync(DerivedNotice eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		observations.Record(eventMessage.Value, typeof(DerivedNotice), context);
		return ValueTask.CompletedTask;
	}
}

internal sealed class ProbeObservations
{
	internal ConcurrentQueue<HandledMessage> Handled { get; } = new();

	internal void Record(string value, Type runtimeType, IMessageContext context)
	{
		context.Items.TryGetValue("cloudevent", out var envelope);
		var cloudEvent = envelope as CloudEvent;
		Handled.Enqueue(new HandledMessage(value, runtimeType, context.MessageId, context.CorrelationId,
			context.GetTenantId(), context.GetMessageDirection(), context.Items.ContainsKey("transport.payload-protected"),
			cloudEvent, (cloudEvent?.Data as byte[])?.ToArray()));
	}
}

internal sealed record HandledMessage(string Value, Type RuntimeType, string? MessageId, string? CorrelationId,
	string? TenantId, MessageDirection Direction, bool Restored, CloudEvent? CloudEvent, byte[]? CloudEventDataAtHandling);

// Generated typed invocation must be used by the real dispatcher; reflective/untyped fallback fails visibly.
internal sealed class UntypedInvokerTrap : IHandlerInvoker
{
	public Task<object?> InvokeAsync(object handler, IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) =>
		throw new InvalidOperationException("The generated handler invocation plan was bypassed.");
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(AcceptedNotice))]
[JsonSerializable(typeof(UnhandledNotice))]
[JsonSerializable(typeof(MissingPlanNotice))]
[JsonSerializable(typeof(LateNotice))]
[JsonSerializable(typeof(BaseNotice))]
[JsonSerializable(typeof(DerivedNotice))]
internal sealed partial class ProbeJson : JsonSerializerContext;
