// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Diagnostics.Metrics;

using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Transport.Diagnostics;

namespace Excalibur.Dispatch.Transport.Decorators;

/// <summary>
/// Decorates an <see cref="ITransportReceiver"/> with OpenTelemetry metrics and distributed tracing.
/// Records the OpenTelemetry messaging metric <c>messaging.client.consumed.messages</c>, plus
/// <c>dispatch.transport.messages.acknowledged</c> and <c>dispatch.transport.messages.rejected</c>. Operation duration is
/// recorded by the transport adapter itself, not here.
/// </summary>
internal sealed class TelemetryTransportReceiver : DelegatingTransportReceiver
{
	// The W3C traceparent a transport copies onto the received message's properties.
	private const string TraceParentProperty = "traceparent";

	private readonly Counter<long> _receivedCounter;
	private readonly Counter<long> _acknowledgedCounter;
	private readonly Counter<long> _rejectedCounter;
	private readonly ActivitySource _activitySource;
	private readonly string _transportName;
	private readonly string _messagingSystem;
	private readonly TagCardinalityGuard _sourceGuard;

	/// <summary>
	/// Initializes a new instance of the <see cref="TelemetryTransportReceiver"/> class.
	/// </summary>
	/// <param name="innerReceiver">The inner receiver to decorate.</param>
	/// <param name="meter">The meter for recording metrics.</param>
	/// <param name="activitySource">The activity source for distributed tracing.</param>
	/// <param name="transportName">The transport name for tagging (e.g., "Kafka", "AzureServiceBus").</param>
	public TelemetryTransportReceiver(
		ITransportReceiver innerReceiver,
		Meter meter,
		ActivitySource activitySource,
		string transportName) : base(innerReceiver)
	{
		ArgumentNullException.ThrowIfNull(meter);
		_activitySource = activitySource ?? throw new ArgumentNullException(nameof(activitySource));
		_transportName = transportName ?? throw new ArgumentNullException(nameof(transportName));
		_messagingSystem = TransportTelemetryConstants.MessagingConventions.Systems.For(transportName);
		_sourceGuard = new TagCardinalityGuard(maxCardinality: 100);

		_receivedCounter = meter.CreateCounter<long>(
			TransportTelemetryConstants.MetricNames.ClientConsumedMessages,
			"{message}",
			"Number of messages that were delivered to the application");

		_acknowledgedCounter = meter.CreateCounter<long>(
			TransportTelemetryConstants.MetricNames.MessagesAcknowledged,
			"{messages}",
			"Total messages acknowledged");

		_rejectedCounter = meter.CreateCounter<long>(
			TransportTelemetryConstants.MetricNames.MessagesRejected,
			"{messages}",
			"Total messages rejected");
	}

	/// <inheritdoc />
	public override async Task<IReadOnlyList<TransportReceivedMessage>> ReceiveAsync(int maxMessages, CancellationToken cancellationToken)
	{
		var guardedSource = _sourceGuard.Guard(Source);

		// A pull-based batch receive: one CLIENT span named "receive {source}", tagged at creation, linking to the
		// creation context of every message it returned (OpenTelemetry messaging conventions).
		using var activity = _activitySource.HasListeners()
			? _activitySource.StartActivity(
				ActivityKind.Client,
				tags: new TagList
				{
					{ TransportTelemetryConstants.Tags.TransportName, _transportName },
					{ TransportTelemetryConstants.Tags.Source, guardedSource },
					{ TransportTelemetryConstants.Tags.Operation, TransportTelemetryConstants.MessagingConventions.OperationReceive },
					{ TransportTelemetryConstants.MessagingConventions.OperationName, TransportTelemetryConstants.MessagingConventions.OperationReceive },
					{ TransportTelemetryConstants.MessagingConventions.Operation, TransportTelemetryConstants.MessagingConventions.OperationReceive },
					{ TransportTelemetryConstants.MessagingConventions.DestinationName, guardedSource },
				},
				name: string.Concat(TransportTelemetryConstants.MessagingConventions.OperationReceive, " ", guardedSource))
			: null;

		var messages = await base.ReceiveAsync(maxMessages, cancellationToken).ConfigureAwait(false);
		if (messages.Count > 0)
		{
			_receivedCounter.Add(messages.Count, ReceiveTags(guardedSource));
		}

		if (activity is not null)
		{
			foreach (var received in messages)
			{
				if (received.Properties.TryGetValue(TraceParentProperty, out var value)
					&& value is string traceParent
					&& ActivityContext.TryParse(traceParent, traceState: null, out var creationContext))
				{
					_ = activity.AddLink(new ActivityLink(creationContext));
				}
			}
		}

		return messages;
	}

	private TagList ReceiveTags(string? source) => new()
	{
		{ TransportTelemetryConstants.MessagingConventions.System, _messagingSystem },
		{ TransportTelemetryConstants.MessagingConventions.OperationName, TransportTelemetryConstants.MessagingConventions.OperationReceive },
		{ TransportTelemetryConstants.MessagingConventions.DestinationName, source },
	};

	/// <inheritdoc />
	public override async Task AcknowledgeAsync(TransportReceivedMessage message, CancellationToken cancellationToken)
	{
		await base.AcknowledgeAsync(message, cancellationToken).ConfigureAwait(false);

		var tags = new TagList
		{
			{ TransportTelemetryConstants.Tags.TransportName, _transportName },
			{ TransportTelemetryConstants.Tags.Source, _sourceGuard.Guard(Source) },
		};
		_acknowledgedCounter.Add(1, tags);
	}

	/// <inheritdoc />
	public override async Task RejectAsync(TransportReceivedMessage message, string? reason, bool requeue, CancellationToken cancellationToken)
	{
		await base.RejectAsync(message, reason, requeue, cancellationToken).ConfigureAwait(false);

		var tags = new TagList
		{
			{ TransportTelemetryConstants.Tags.TransportName, _transportName },
			{ TransportTelemetryConstants.Tags.Source, _sourceGuard.Guard(Source) },
		};
		_rejectedCounter.Add(1, tags);
	}
}
