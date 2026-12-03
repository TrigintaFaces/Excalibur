// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Diagnostics.Metrics;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Decorators;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Decorators;

/// <summary>
/// The transport telemetry decorators emit the OpenTelemetry messaging metrics
/// (https://opentelemetry.io/docs/specs/semconv/messaging/messaging-metrics/): instrument names, units and the
/// required <c>messaging.operation.name</c> / <c>messaging.system.name</c> attributes, plus <c>error.type</c> on failure.
/// Observed through a real <see cref="MeterListener"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class TelemetryTransportMessagingMetricsShould : IDisposable
{
	private readonly Meter _meter = new($"test.messaging.metrics.{Guid.NewGuid():N}");
	private readonly ActivitySource _activitySource = new("test.messaging.metrics");
	private readonly List<(string Instrument, string? Unit, double Value, Dictionary<string, object?> Tags)> _measurements = [];
	private readonly MeterListener _listener = new();

	public TelemetryTransportMessagingMetricsShould()
	{
		_listener.InstrumentPublished = (instrument, listener) =>
		{
			if (ReferenceEquals(instrument.Meter, _meter))
			{
				listener.EnableMeasurementEvents(instrument);
			}
		};
		_listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Record(i, v, tags));
		_listener.SetMeasurementEventCallback<int>((i, v, tags, _) => Record(i, v, tags));
		_listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Record(i, v, tags));
		_listener.Start();
	}

	public void Dispose()
	{
		_listener.Dispose();
		_meter.Dispose();
		_activitySource.Dispose();
	}

	[Fact]
	public async Task CountSentMessagesIncludingFailedAttempts()
	{
		var inner = A.Fake<ITransportSender>();
		A.CallTo(() => inner.Destination).Returns("orders");
		A.CallTo(() => inner.SendAsync(A<TransportMessage>._, A<CancellationToken>._))
			.ReturnsNextFromSequence(SendResult.Success("m-1"), SendResult.Failure(new SendError { Code = "TIMEOUT", Message = "t" }));
		var sender = new TelemetryTransportSender(inner, _meter, _activitySource, "Kafka");

		_ = await sender.SendAsync(new TransportMessage(), CancellationToken.None);
		_ = await sender.SendAsync(new TransportMessage(), CancellationToken.None);

		var sent = Of("messaging.client.sent.messages");
		sent.Count.ShouldBe(2, "a failed send is still an attempted send, distinguished by error.type");
		sent.ShouldAllBe(m => m.Unit == "{message}");
		sent.ShouldAllBe(m => Equals(m.Tags["messaging.system.name"], "kafka") && Equals(m.Tags["messaging.operation.name"], "send")
			&& Equals(m.Tags["messaging.destination.name"], "orders"));
		sent.Count(m => m.Tags.ContainsKey("error.type")).ShouldBe(1);
		Of("dispatch.transport.messages.sent").ShouldBeEmpty();
		Of("dispatch.transport.messages.send_failed").ShouldBeEmpty();
	}

	[Fact]
	public async Task CountConsumedMessagesOncePerDelivery()
	{
		var inner = A.Fake<ITransportReceiver>();
		A.CallTo(() => inner.Source).Returns("orders");
		A.CallTo(() => inner.ReceiveAsync(A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult<IReadOnlyList<TransportReceivedMessage>>([new TransportReceivedMessage(), new TransportReceivedMessage()]));
		var receiver = new TelemetryTransportReceiver(inner, _meter, _activitySource, "RabbitMQ");

		_ = await receiver.ReceiveAsync(10, CancellationToken.None);

		var consumed = Of("messaging.client.consumed.messages").ShouldHaveSingleItem();
		consumed.Value.ShouldBe(2);
		consumed.Unit.ShouldBe("{message}");
		consumed.Tags["messaging.system.name"].ShouldBe("rabbitmq");
		consumed.Tags["messaging.operation.name"].ShouldBe("receive");
		Of("dispatch.transport.messages.received").ShouldBeEmpty();
	}

	[Fact]
	public async Task RecordProcessDurationInSecondsWithTheErrorTypeOfAFailedHandler()
	{
		var inner = A.Fake<ITransportSubscriber>();
		A.CallTo(() => inner.Source).Returns("orders");
		Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>>? wrapped = null;
		A.CallTo(() => inner.SubscribeAsync(A<Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>>>._, A<CancellationToken>._))
			.Invokes((Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>> h, CancellationToken _) => wrapped = h)
			.Returns(Task.CompletedTask);
		var subscriber = new TelemetryTransportSubscriber(inner, _meter, _activitySource, "AzureServiceBus");
		var calls = 0;
		await subscriber.SubscribeAsync((_, _) => ++calls == 1
			? Task.FromResult(MessageAction.Acknowledge)
			: throw new InvalidOperationException("handler failed"), CancellationToken.None);

		_ = await wrapped!(new TransportReceivedMessage(), CancellationToken.None);
		_ = await Should.ThrowAsync<InvalidOperationException>(() => wrapped(new TransportReceivedMessage(), CancellationToken.None));

		var process = Of("messaging.process.duration");
		process.Count.ShouldBe(2);
		process.ShouldAllBe(m => m.Unit == "s" && Equals(m.Tags["messaging.system.name"], "azure.servicebus")
			&& Equals(m.Tags["messaging.operation.name"], "process"));
		process.Count(m => Equals(m.Tags.GetValueOrDefault("error.type"), nameof(InvalidOperationException))).ShouldBe(1);
		Of("messaging.client.consumed.messages").Count.ShouldBe(2);
		Of("dispatch.transport.handler.duration").ShouldBeEmpty();
		Of("dispatch.transport.handler.errors").ShouldBeEmpty();
	}

	private List<(string Instrument, string? Unit, double Value, Dictionary<string, object?> Tags)> Of(string name) =>
		[.. _measurements.Where(m => m.Instrument == name)];

	private void Record<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
		where T : struct
	{
		var map = new Dictionary<string, object?>(StringComparer.Ordinal);
		foreach (var tag in tags)
		{
			map[tag.Key] = tag.Value;
		}

		lock (_measurements)
		{
			_measurements.Add((instrument.Name, instrument.Unit, Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture), map));
		}
	}
}
