// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Extensions;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Telemetry;

using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Observability.Metrics;

/// <summary>
/// Middleware that provides distributed tracing for message processing using OpenTelemetry.
/// </summary>
/// <remarks>
/// <para>
/// This middleware creates spans for each message processed through the dispatch pipeline.
/// It uses the <see cref="DispatchActivitySource"/> to create activities that can be
/// exported to OpenTelemetry-compatible backends.
/// </para>
/// <para>
/// To enable tracing, add the Dispatch activity source to your OpenTelemetry configuration:
/// <code>
/// services.AddOpenTelemetry()
///     .WithTracing(tracing => tracing.AddSource("Excalibur.Dispatch"));
/// </code>
/// </para>
/// </remarks>
/// <param name="observabilityOptions">The observability options controlling detailed timing and sensitive data inclusion.</param>
/// <param name="sanitizer">The telemetry sanitizer for PII protection.</param>
[AppliesTo(MessageKinds.All)]
internal sealed class TracingMiddleware(IOptions<ObservabilityOptions> observabilityOptions, ITelemetrySanitizer sanitizer) : IDispatchMiddleware
{
	// OpenTelemetry messaging semantic conventions, v1.45.0 attribute names.
	private const string MessagingSystemName = "messaging.system.name";
	private const string MessagingOperationName = "messaging.operation.name";
	private const string MessagingOperationType = "messaging.operation.type";
	private const string MessagingMessageId = "messaging.message.id";
	private const string OperationProcess = "process";
	private const string DispatchMessagingSystem = "excalibur.dispatch";
	private const string TraceParentItemKey = "traceparent";
	private const string TraceStateItemKey = "tracestate";

	private readonly ObservabilityOptions _observabilityOptions = observabilityOptions?.Value ?? throw new ArgumentNullException(nameof(observabilityOptions));
	private readonly ITelemetrySanitizer _sanitizer = sanitizer ?? throw new ArgumentNullException(nameof(sanitizer));
	/// <inheritdoc />
	public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

	/// <inheritdoc />
	public async ValueTask<IMessageResult> InvokeAsync(
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(nextDelegate);

		// No listener: no name, no tags, no allocation.
		if (!DispatchActivitySource.Instance.HasListeners())
		{
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		var messageType = message.GetType();
		using var activity = StartDispatchActivity(message, messageType, context);

		if (activity is null)
		{
			// Listeners exist but none sampled this span.
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		// Only include potentially sensitive identifiers when IncludeSensitiveData is true
		if (_observabilityOptions.IncludeSensitiveData)
		{
			_ = activity.SetTag(MessagingMessageId, context.MessageId ?? string.Empty);
			_ = activity.SetTag("dispatch.correlation.id", context.CorrelationId ?? string.Empty);
		}

		// Add handler type if available
		if (context.GetItem<Type>("HandlerType") is { } handlerType)
		{
			_ = activity.SetTag("handler.type", handlerType.Name);
		}

		try
		{
			var result = await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);

			if (result.Succeeded)
			{
				_ = activity.SetStatus(ActivityStatusCode.Ok);
				_ = activity.SetTag("dispatch.status", "success");
			}
			else
			{
				_ = activity.SetStatus(ActivityStatusCode.Error, result.ProblemDetails?.Detail ?? "Message processing failed");
				_ = activity.SetTag("dispatch.status", "failed");

				if (result.ProblemDetails is { } pd)
				{
					_ = activity.SetTag("error.type", pd.Type ?? "unknown");
					_ = activity.SetTag("error.code", pd.ErrorCode);
				}
			}

			return result;
		}
		catch (Exception ex)
		{
			activity.SetSanitizedErrorStatus(ex, _sanitizer);
			_ = activity.SetTag("dispatch.status", "exception");
			throw;
		}
	}

	/// <summary>
	/// Starts the dispatch span, named and tagged per the OpenTelemetry messaging conventions: the name is
	/// <c>"{messaging.operation.name} {destination}"</c> and the sampling-relevant attributes are supplied to
	/// <c>StartActivity</c> so a sampler can see them. The dispatcher does not know the transport entity, so the
	/// message type name stands in for the destination; it is low-cardinality by construction.
	/// </summary>
	/// <remarks>
	/// When an inbound W3C <c>traceparent</c> is present - on the identity feature, or as the <c>traceparent</c>
	/// header item a transport copied into the context - the span is the single <see cref="ActivityKind.Consumer"/>
	/// span for the message and continues that trace, carrying its <c>tracestate</c>. When another span is already
	/// ambient, it stays the parent and the inbound context becomes a link. Otherwise the span is
	/// <see cref="ActivityKind.Internal"/> under the ambient activity. A malformed traceparent falls back to the
	/// in-process span.
	/// </remarks>
	private static Activity? StartDispatchActivity(IDispatchMessage message, Type messageType, IMessageContext context)
	{
		var name = string.Concat(OperationProcess, " ", messageType.Name);
		TagList tags = new()
		{
			{ MessagingSystemName, DispatchMessagingSystem },
			{ MessagingOperationName, OperationProcess },
			{ MessagingOperationType, OperationProcess },
			{ "message.type", messageType.Name },
			{
				"message.kind", message switch
				{
					IDispatchAction => "Action",
					IDispatchEvent => "Event",
					IDispatchDocument => "Document",
					_ => "Message",
				}
			},
		};

		var traceParent = context.GetTraceParent();
		if (string.IsNullOrEmpty(traceParent))
		{
			traceParent = context.GetItem<string>(TraceParentItemKey);
		}

		if (string.IsNullOrEmpty(traceParent) ||
			!ActivityContext.TryParse(traceParent, context.GetItem<string>(TraceStateItemKey), out var parentContext))
		{
			return DispatchActivitySource.Instance.StartActivity(ActivityKind.Internal, tags: tags, name: name);
		}

		var activity = Activity.Current is null
			? DispatchActivitySource.Instance.StartActivity(name, ActivityKind.Consumer, parentContext, tags)
			: DispatchActivitySource.Instance.StartActivity(
				name,
				ActivityKind.Consumer,
				parentContext: default,
				tags,
				links: [new ActivityLink(parentContext)]);

		if (activity is not null && parentContext.TraceState is { Length: > 0 } traceState)
		{
			activity.TraceStateString = traceState;
		}

		return activity;
	}
}
