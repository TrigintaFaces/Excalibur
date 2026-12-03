// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Diagnostics.Metrics;

using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Transport.Diagnostics;

namespace Excalibur.Dispatch.Transport.Decorators;

/// <summary>
/// Decorates an <see cref="ITransportSender"/> with OpenTelemetry metrics and distributed tracing.
/// Records the OpenTelemetry messaging metric <c>messaging.client.sent.messages</c> (a failed attempt carries
/// <c>error.type</c>) and <c>dispatch.transport.batch.size</c>. Operation duration is recorded by the transport adapter
/// itself, not here.
/// </summary>
internal sealed class TelemetryTransportSender : DelegatingTransportSender
{
	private const string Send = TransportTelemetryConstants.MessagingConventions.OperationSend;

	private readonly Counter<long> _sentCounter;
	private readonly Histogram<int> _batchSizeHistogram;
	private readonly string _messagingSystem;
	private readonly ActivitySource _activitySource;
	private readonly string _transportName;
	private readonly TagCardinalityGuard _destinationGuard;
	private readonly TagCardinalityGuard _errorTypeGuard;

	/// <summary>
	/// Initializes a new instance of the <see cref="TelemetryTransportSender"/> class.
	/// </summary>
	/// <param name="innerSender">The inner sender to decorate.</param>
	/// <param name="meter">The meter for recording metrics.</param>
	/// <param name="activitySource">The activity source for distributed tracing.</param>
	/// <param name="transportName">The transport name for tagging (e.g., "Kafka", "AzureServiceBus").</param>
	public TelemetryTransportSender(
		ITransportSender innerSender,
		Meter meter,
		ActivitySource activitySource,
		string transportName) : base(innerSender)
	{
		ArgumentNullException.ThrowIfNull(meter);
		_activitySource = activitySource ?? throw new ArgumentNullException(nameof(activitySource));
		_transportName = transportName ?? throw new ArgumentNullException(nameof(transportName));
		_messagingSystem = TransportTelemetryConstants.MessagingConventions.Systems.For(transportName);
		_destinationGuard = new TagCardinalityGuard(maxCardinality: 100);
		_errorTypeGuard = new TagCardinalityGuard(maxCardinality: 50);

		_sentCounter = meter.CreateCounter<long>(
			TransportTelemetryConstants.MetricNames.ClientSentMessages,
			"{message}",
			"Number of messages the producer attempted to send to the broker");

		_batchSizeHistogram = meter.CreateHistogram<int>(
			TransportTelemetryConstants.MetricNames.BatchSize,
			"{messages}",
			"Number of messages in a batch operation");
	}

	/// <inheritdoc />
	public override async Task<SendResult> SendAsync(TransportMessage message, CancellationToken cancellationToken)
	{
		var guardedDestination = _destinationGuard.Guard(Destination);

		using var activity = _activitySource.StartActivity("transport.send");
		activity?.SetTag(TransportTelemetryConstants.Tags.TransportName, _transportName);
		activity?.SetTag(TransportTelemetryConstants.Tags.Destination, guardedDestination);
		activity?.SetTag(TransportTelemetryConstants.Tags.Operation, "send");

		try
		{
			var result = await base.SendAsync(message, cancellationToken).ConfigureAwait(false);
			var errorType = result.IsSuccess ? null : _errorTypeGuard.Guard(result.Error?.Code ?? "unknown");
			Record(1, guardedDestination, errorType);
			if (!result.IsSuccess)
			{
				activity?.SetStatus(ActivityStatusCode.Error, result.Error?.Message);
			}

			return result;
		}
		catch (Exception ex)
		{
			Record(1, guardedDestination, _errorTypeGuard.Guard(ex.GetType().Name));
			activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
			throw;
		}
	}

	// Attempted sends, named and attributed per the OpenTelemetry messaging metrics conventions.
	private void Record(long count, string? destination, string? errorType)
	{
		var tags = new TagList
		{
			{ TransportTelemetryConstants.MessagingConventions.System, _messagingSystem },
			{ TransportTelemetryConstants.MessagingConventions.OperationName, Send },
			{ TransportTelemetryConstants.MessagingConventions.DestinationName, destination },
		};
		if (errorType is not null)
		{
			tags.Add(TransportTelemetryConstants.Tags.ErrorType, errorType);
		}

		_sentCounter.Add(count, tags);
	}

	/// <inheritdoc />
	public override async Task<BatchSendResult> SendBatchAsync(IReadOnlyList<TransportMessage> messages, CancellationToken cancellationToken)
	{
		var guardedDestination = _destinationGuard.Guard(Destination);

		using var activity = _activitySource.StartActivity("transport.send_batch");
		activity?.SetTag(TransportTelemetryConstants.Tags.TransportName, _transportName);
		activity?.SetTag(TransportTelemetryConstants.Tags.Destination, guardedDestination);
		activity?.SetTag(TransportTelemetryConstants.Tags.Operation, "send_batch");

		var batchTags = new TagList
		{
			{ TransportTelemetryConstants.Tags.TransportName, _transportName },
			{ TransportTelemetryConstants.Tags.Destination, guardedDestination },
		};
		_batchSizeHistogram.Record(messages.Count, batchTags);

		try
		{
			var result = await base.SendBatchAsync(messages, cancellationToken).ConfigureAwait(false);
			var tags = new TagList
			{
				{ TransportTelemetryConstants.MessagingConventions.System, _messagingSystem },
				{ TransportTelemetryConstants.MessagingConventions.OperationName, Send },
				{ TransportTelemetryConstants.MessagingConventions.DestinationName, guardedDestination },
			};

			if (result.SuccessCount > 0)
			{
				_sentCounter.Add(result.SuccessCount, tags);
			}

			if (result.FailureCount > 0)
			{
				var failed = tags;
				failed.Add(TransportTelemetryConstants.Tags.ErrorType, "batch_item_failed");
				_sentCounter.Add(result.FailureCount, failed);
			}

			return result;
		}
		catch (Exception ex)
		{
			Record(messages.Count, guardedDestination, _errorTypeGuard.Guard(ex.GetType().Name));

			activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
			throw;
		}
	}
}
