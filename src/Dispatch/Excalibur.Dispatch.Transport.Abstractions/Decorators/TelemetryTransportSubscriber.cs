// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Diagnostics.Metrics;

using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Transport.Diagnostics;

namespace Excalibur.Dispatch.Transport.Decorators;

/// <summary>
/// Decorates an <see cref="ITransportSubscriber"/> with OpenTelemetry metrics and distributed tracing.
/// Wraps both subscription lifecycle (<c>transport.subscribe</c> span) and per-message handler
/// invocations (<c>transport.process</c> span + metrics).
/// </summary>
/// <remarks>
/// <para>
/// Records the OpenTelemetry messaging metrics <c>messaging.client.consumed.messages</c> (once per delivery) and
/// <c>messaging.process.duration</c> (seconds; a handler failure carries <c>error.type</c>).
/// </para>
/// <para>
/// Also records the settlement outcome: <c>dispatch.transport.messages.acknowledged</c>,
/// <c>dispatch.transport.messages.rejected</c> and <c>dispatch.transport.messages.requeued</c>.
/// </para>
/// </remarks>
internal sealed class TelemetryTransportSubscriber : DelegatingTransportSubscriber
{
	private const string Process = "process";

	private readonly Counter<long> _receivedCounter;
	private readonly Counter<long> _acknowledgedCounter;
	private readonly Counter<long> _rejectedCounter;
	private readonly Counter<long> _requeuedCounter;
	private readonly Histogram<double> _processDuration;
	private readonly ActivitySource _activitySource;
	private readonly string _transportName;
	private readonly string _messagingSystem;
	private readonly TagCardinalityGuard _sourceGuard;

	/// <summary>
	/// Initializes a new instance of the <see cref="TelemetryTransportSubscriber"/> class.
	/// </summary>
	/// <param name="innerSubscriber">The inner subscriber to decorate.</param>
	/// <param name="meter">The meter for recording metrics.</param>
	/// <param name="activitySource">The activity source for distributed tracing.</param>
	/// <param name="transportName">The transport name for tagging (e.g., "Kafka", "AzureServiceBus").</param>
	public TelemetryTransportSubscriber(
		ITransportSubscriber innerSubscriber,
		Meter meter,
		ActivitySource activitySource,
		string transportName) : base(innerSubscriber)
	{
		ArgumentNullException.ThrowIfNull(meter);
		ArgumentNullException.ThrowIfNull(activitySource);
		ArgumentException.ThrowIfNullOrEmpty(transportName);

		_activitySource = activitySource;
		_transportName = transportName;
		_messagingSystem = TransportTelemetryConstants.MessagingConventions.Systems.For(transportName);
		_sourceGuard = new TagCardinalityGuard(maxCardinality: 100);

		_receivedCounter = meter.CreateCounter<long>(
			TransportTelemetryConstants.MetricNames.ClientConsumedMessages,
			"{message}",
			"Number of messages that were delivered to the application");

		_acknowledgedCounter = meter.CreateCounter<long>(
			TransportTelemetryConstants.MetricNames.MessagesAcknowledged,
			"{messages}",
			"Total messages acknowledged by subscriber handler");

		_rejectedCounter = meter.CreateCounter<long>(
			TransportTelemetryConstants.MetricNames.MessagesRejected,
			"{messages}",
			"Total messages rejected by subscriber handler");

		_requeuedCounter = meter.CreateCounter<long>(
			TransportTelemetryConstants.MetricNames.MessagesRequeued,
			"{messages}",
			"Total messages requeued by subscriber handler");

		_processDuration = meter.CreateHistogram<double>(
			TransportTelemetryConstants.MetricNames.ProcessDuration,
			"s",
			"Duration of processing operation");
	}

	/// <inheritdoc />
	public override async Task SubscribeAsync(
		Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>> handler,
		CancellationToken cancellationToken)
	{
		var guardedSource = _sourceGuard.Guard(Source);

		async Task<MessageAction> InstrumentedHandler(TransportReceivedMessage message, CancellationToken ct)
		{
			using var activity = _activitySource.StartActivity("transport.process");
			activity?.SetTag(TransportTelemetryConstants.Tags.TransportName, _transportName);
			activity?.SetTag(TransportTelemetryConstants.Tags.Source, guardedSource);
			activity?.SetTag(TransportTelemetryConstants.Tags.Operation, "process");

			var tags = new TagList
			{
				{ TransportTelemetryConstants.Tags.TransportName, _transportName },
				{ TransportTelemetryConstants.Tags.Source, guardedSource },
			};
			var messagingTags = new TagList
			{
				{ TransportTelemetryConstants.MessagingConventions.System, _messagingSystem },
				{ TransportTelemetryConstants.MessagingConventions.OperationName, TransportTelemetryConstants.MessagingConventions.OperationReceive },
				{ TransportTelemetryConstants.MessagingConventions.DestinationName, guardedSource },
			};

			_receivedCounter.Add(1, messagingTags);
			messagingTags = new TagList
			{
				{ TransportTelemetryConstants.MessagingConventions.System, _messagingSystem },
				{ TransportTelemetryConstants.MessagingConventions.OperationName, Process },
				{ TransportTelemetryConstants.MessagingConventions.DestinationName, guardedSource },
			};
			var stopwatch = ValueStopwatch.StartNew();

			try
			{
				var action = await handler(message, ct).ConfigureAwait(false);
				_processDuration.Record(stopwatch.Elapsed.TotalSeconds, messagingTags);

				switch (action)
				{
					case MessageAction.Acknowledge:
						_acknowledgedCounter.Add(1, tags);
						break;
					case MessageAction.Reject:
						_rejectedCounter.Add(1, tags);
						break;
					case MessageAction.Requeue:
						_requeuedCounter.Add(1, tags);
						break;
				}

				return action;
			}
			catch (Exception ex)
			{
				messagingTags.Add(TransportTelemetryConstants.Tags.ErrorType, ex.GetType().Name);
				_processDuration.Record(stopwatch.Elapsed.TotalSeconds, messagingTags);
				activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
				throw;
			}
		}

		using var subscribeActivity = _activitySource.StartActivity("transport.subscribe");
		subscribeActivity?.SetTag(TransportTelemetryConstants.Tags.TransportName, _transportName);
		subscribeActivity?.SetTag(TransportTelemetryConstants.Tags.Source, guardedSource);

		await base.SubscribeAsync(InstrumentedHandler, cancellationToken).ConfigureAwait(false);
	}
}
