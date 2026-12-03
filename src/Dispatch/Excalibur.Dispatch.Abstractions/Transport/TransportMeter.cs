// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics;
using System.Diagnostics.Metrics;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// The transport adapters' meter, created from the container's <see cref="IMeterFactory"/>.
/// </summary>
/// <remarks>
/// <para>
/// Instruments, per the OpenTelemetry messaging metrics conventions where one applies:
/// <list type="bullet">
///   <item><c>messaging.client.operation.duration</c> - histogram, seconds, with <c>messaging.system.name</c>,
///   <c>messaging.operation.name</c> (<c>send</c> or <c>receive</c>) and, on a failure, <c>error.type</c></item>
///   <item><c>dispatch.transport.errors_total</c> - counter of transport errors</item>
///   <item><c>dispatch.transport.starts_total</c> and <c>dispatch.transport.stops_total</c> - lifecycle counters</item>
///   <item><c>dispatch.transport.connection_status</c> - gauge (0=disconnected, 1=connected)</item>
///   <item><c>dispatch.transport.pending_messages</c> - gauge of queue depth</item>
/// </list>
/// Sent and consumed message counts are recorded by the transport telemetry decorators as
/// <c>messaging.client.sent.messages</c> and <c>messaging.client.consumed.messages</c>.
/// </para>
/// <para>
/// Each container owns one instance, so two hosts in one process report their own transports. The meter
/// belongs to the container's <see cref="IMeterFactory"/>, which disposes it.
/// </para>
/// </remarks>
public sealed class TransportMeter
{
	/// <summary>
	/// The meter name for transport metrics.
	/// </summary>
	public const string MeterName = "Excalibur.Dispatch.Transport";

	/// <summary>
	/// The meter version.
	/// </summary>
	public const string MeterVersion = "1.0.0";

	internal const string OperationDurationName = "messaging.client.operation.duration";
	internal const string Send = "send";
	internal const string Receive = "receive";

	// Bucket boundaries the OpenTelemetry messaging conventions advise for this histogram.
	private static readonly double[] DurationBuckets = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10];

	private readonly Counter<long> _errors;
	private readonly Histogram<double> _operationDuration;
	private readonly Counter<long> _starts;
	private readonly Counter<long> _stops;
	private readonly Dictionary<string, TransportMetricsState> _states = new(StringComparer.Ordinal);
	private readonly Lock _stateLock = new();

	internal TransportMeter(IMeterFactory meterFactory)
	{
		ArgumentNullException.ThrowIfNull(meterFactory);
		var meter = meterFactory.Create(new MeterOptions(MeterName) { Version = MeterVersion });
		_errors = meter.CreateCounter<long>("dispatch.transport.errors_total", "{errors}", "Total number of transport errors");
		_operationDuration = meter.CreateHistogram(
			OperationDurationName,
			unit: "s",
			description: "Duration of messaging operation initiated by a producer or consumer client.",
			advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBuckets });
		_starts = meter.CreateCounter<long>("dispatch.transport.starts_total", "{starts}", "Total number of transport starts");
		_stops = meter.CreateCounter<long>("dispatch.transport.stops_total", "{stops}", "Total number of transport stops");

		_ = meter.CreateObservableGauge(
			"dispatch.transport.connection_status",
			() => Observe(static state => state.IsConnected ? 1 : 0),
			unit: "{status}",
			description: "Transport connection status (0=disconnected, 1=connected)");
		_ = meter.CreateObservableGauge(
			"dispatch.transport.pending_messages",
			() => Observe(static state => state.PendingMessages),
			unit: "{messages}",
			description: "Number of pending messages in transport queue");
	}

	/// <summary>
	/// Registers the container's transport meter. The caller registers <see cref="IMeterFactory"/>
	/// (<c>services.AddMetrics()</c>) beside it.
	/// </summary>
	internal static void TryAddTo(IServiceCollection services) =>
		services.TryAddSingleton(static sp => new TransportMeter(sp.GetRequiredService<IMeterFactory>()));

	/// <summary>
	/// Maps a transport type (for example <c>"Kafka"</c> or <c>"azure-servicebus"</c>) to its
	/// <c>messaging.system.name</c> value; a transport with no registered value reports its type in lower case.
	/// </summary>
	internal static string MessagingSystemFor(string transportType)
	{
		var name = transportType.ToUpperInvariant();
		return name switch
		{
			_ when name.Contains("KAFKA", StringComparison.Ordinal) => "kafka",
			_ when name.Contains("RABBIT", StringComparison.Ordinal) => "rabbitmq",
			_ when name.Contains("SERVICEBUS", StringComparison.Ordinal) => "azure.servicebus",
			_ when name.Contains("EVENTHUB", StringComparison.Ordinal) => "azure.eventhubs",
			_ when name.Contains("SNS", StringComparison.Ordinal) => "aws.sns",
			_ when name.Contains("SQS", StringComparison.Ordinal) => "aws.sqs",
			_ when name.Contains("PUBSUB", StringComparison.Ordinal) => "gcp.pubsub",
			_ when name.Contains("PULSAR", StringComparison.Ordinal) => "pulsar",
#pragma warning disable CA1308 // messaging.system.name values are lower case by the OpenTelemetry convention.
			_ => transportType.ToLowerInvariant(),
#pragma warning restore CA1308
		};
	}

	internal void RecordError(string transportName, string transportType, string errorType) =>
		_errors.Add(1, new TagList
		{
			{ "transport_name", transportName },
			{ "transport_type", transportType },
			{ "error_type", errorType },
		});

	/// <summary>Records one send or receive attempt; <paramref name="errorType"/> is set when it failed.</summary>
	internal void RecordOperationDuration(string transportType, string operation, TimeSpan elapsed, string? errorType = null)
	{
		var tags = new TagList
		{
			{ "messaging.system.name", MessagingSystemFor(transportType) },
			{ "messaging.operation.name", operation },
		};
		if (errorType is not null)
		{
			tags.Add("error.type", errorType);
		}

		_operationDuration.Record(elapsed.TotalSeconds, tags);
	}

	internal void RecordTransportStarted(string transportName, string transportType) =>
		_starts.Add(1, new TagList { { "transport_name", transportName }, { "transport_type", transportType } });

	internal void RecordTransportStopped(string transportName, string transportType) =>
		_stops.Add(1, new TagList { { "transport_name", transportName }, { "transport_type", transportType } });

	internal void UpdateTransportState(string transportName, string transportType, bool isConnected, long pendingMessages = 0)
	{
		lock (_stateLock)
		{
			_states[transportName] = new TransportMetricsState(transportType, isConnected, pendingMessages);
		}
	}

	internal void RemoveTransport(string transportName)
	{
		lock (_stateLock)
		{
			_ = _states.Remove(transportName);
		}
	}

	private Measurement<T>[] Observe<T>(Func<TransportMetricsState, T> read)
		where T : struct
	{
		lock (_stateLock)
		{
			return [.. _states.Select(entry => new Measurement<T>(
				read(entry.Value),
				new KeyValuePair<string, object?>("transport_name", entry.Key),
				new KeyValuePair<string, object?>("transport_type", entry.Value.TransportType)))];
		}
	}

	private sealed record TransportMetricsState(string TransportType, bool IsConnected, long PendingMessages);
}
