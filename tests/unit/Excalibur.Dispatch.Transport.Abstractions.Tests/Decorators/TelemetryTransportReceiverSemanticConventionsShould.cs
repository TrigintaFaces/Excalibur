using System.Diagnostics;
using System.Diagnostics.Metrics;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Decorators;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Decorators;

/// <summary>
/// A batch receive is one CLIENT span named "receive {source}", with its messaging attributes visible to the
/// sampler, linking to the creation context of each received message that carries a traceparent.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class TelemetryTransportReceiverSemanticConventionsShould : IDisposable
{
	private readonly Meter _meter = new("test.receiver.semconv");
	private readonly ActivitySource _activitySource = new("test.receiver.semconv");
	private readonly List<Activity> _stopped = [];
	private readonly List<IEnumerable<KeyValuePair<string, object?>>> _samplingTags = [];
	private readonly ActivityListener _listener;

	public TelemetryTransportReceiverSemanticConventionsShould()
	{
		_listener = new ActivityListener
		{
			ShouldListenTo = s => s.Name == "test.receiver.semconv",
			Sample = (ref ActivityCreationOptions<ActivityContext> o) =>
			{
				_samplingTags.Add([.. o.Tags ?? []]);
				return ActivitySamplingResult.AllDataAndRecorded;
			},
			ActivityStopped = a => _stopped.Add(a),
		};
		ActivitySource.AddActivityListener(_listener);
	}

	public void Dispose()
	{
		_listener.Dispose();
		_meter.Dispose();
		_activitySource.Dispose();
	}

	[Fact]
	public async Task EmitOneReceiveSpan_LinkingEveryMessageThatCarriesATraceparent()
	{
		var first = (ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom());
		var second = (ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom());
		var inner = A.Fake<ITransportReceiver>();
		A.CallTo(() => inner.Source).Returns("orders");
		A.CallTo(() => inner.ReceiveAsync(10, A<CancellationToken>._)).Returns(new List<TransportReceivedMessage>
		{
			Received($"00-{first.Item1}-{first.Item2}-01"),
			Received($"00-{second.Item1}-{second.Item2}-01"),
			new() { DeliveryId = "no-trace" },
		});
		var receiver = new TelemetryTransportReceiver(inner, _meter, _activitySource, "Kafka");

		_ = await receiver.ReceiveAsync(10, CancellationToken.None);

		var span = _stopped.ShouldHaveSingleItem();
		span.DisplayName.ShouldBe("receive orders");
		span.Kind.ShouldBe(ActivityKind.Client);
		span.Links.Select(static l => l.Context.TraceId).ShouldBe([first.Item1, second.Item1]);
		_samplingTags.ShouldHaveSingleItem().ShouldContain(new KeyValuePair<string, object?>("messaging.operation.type", "receive"));
	}

	private static TransportReceivedMessage Received(string traceParent) => new()
	{
		DeliveryId = Guid.NewGuid().ToString(),
		Properties = new Dictionary<string, object>(StringComparer.Ordinal) { ["traceparent"] = traceParent },
	};
}
