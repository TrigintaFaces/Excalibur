// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Observability.Metrics;
using Excalibur.Dispatch.Telemetry;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Observability.Tests.Metrics;

/// <summary>
/// The dispatch span follows the OpenTelemetry messaging conventions (semantic conventions v1.45.0): it is
/// named "{messaging.operation.name} {destination}", its sampling-relevant attributes are visible to the
/// sampler at creation, and a consumed message produces exactly one consumer span that continues the
/// producer's trace whether the traceparent arrived on the identity feature or as a header item.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Observability")]
[Trait("Feature", "Tracing")]
public sealed class TracingMiddlewareSemanticConventionsShould : IDisposable
{
	private readonly ConcurrentQueue<(string Name, ActivityKind Kind, Dictionary<string, object?> Tags)> _sampled = new();
	private readonly ConcurrentQueue<Activity> _started = new();
	private readonly ActivityListener _listener;

	public TracingMiddlewareSemanticConventionsShould()
	{
		_listener = new ActivityListener
		{
			ShouldListenTo = static _ => true,
			Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
			{
				var tags = new Dictionary<string, object?>(StringComparer.Ordinal);
				foreach (var tag in options.Tags ?? [])
				{
					tags[tag.Key] = tag.Value;
				}

				_sampled.Enqueue((options.Name, options.Kind, tags));
				return ActivitySamplingResult.AllDataAndRecorded;
			},
			ActivityStarted = a => _started.Enqueue(a),
		};
		ActivitySource.AddActivityListener(_listener);
	}

	public void Dispose() => _listener.Dispose();

	[Fact]
	public async Task NameTheSpanPerConvention_AndExposeItsAttributesToTheSampler()
	{
		var middleware = new TracingMiddleware(
			Microsoft.Extensions.Options.Options.Create(new ObservabilityOptions()), NullTelemetrySanitizer.Instance);

		_ = await middleware.InvokeAsync(new SemconvProbeOne(), DispatchContextInitializer.CreateDefaultContext(), Next, CancellationToken.None);

		var span = _sampled.Single(s => s.Name.EndsWith(nameof(SemconvProbeOne), StringComparison.Ordinal));
		span.Name.ShouldBe("process " + nameof(SemconvProbeOne));
		span.Tags["messaging.operation.name"].ShouldBe("process");
		span.Tags["messaging.operation.type"].ShouldBe("process");
		span.Tags["messaging.system.name"].ShouldBe("excalibur.dispatch");
		span.Tags.ShouldNotContainKey("messaging.system", "the deprecated name must not be emitted");
	}

	[Fact]
	public async Task EmitExactlyOneConsumerSpan_ContinuingATraceparentCarriedAsAHeaderItem()
	{
		var traceId = ActivityTraceId.CreateRandom();
		var parentSpanId = ActivitySpanId.CreateRandom();
		var context = DispatchContextInitializer.CreateFromMetadata(new Dictionary<string, string?>(StringComparer.Ordinal)
		{
			["traceparent"] = $"00-{traceId}-{parentSpanId}-01",
			["tracestate"] = "vendor=value",
		});

		// The tracing pipeline as a consumer composes it: tracing is the only component that starts a span.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static b => b.UseTracing());
		await using var provider = services.BuildServiceProvider();
		var middleware = provider.GetServices<IDispatchMiddleware>().OfType<TracingMiddleware>().SingleOrDefault()
			?? ActivatorUtilities.CreateInstance<TracingMiddleware>(provider);

		_ = await middleware.InvokeAsync(new SemconvProbeTwo(), context, Next, CancellationToken.None);

		var consumerSpans = _started.Where(a => a.TraceId == traceId && a.Kind == ActivityKind.Consumer).ToList();
		consumerSpans.Count.ShouldBe(1);
		consumerSpans[0].ParentSpanId.ShouldBe(parentSpanId);
		consumerSpans[0].TraceStateString.ShouldBe("vendor=value");
	}

	[Fact]
	public void ShipNoSecondInboundTraceContextMiddleware()
	{
		typeof(DispatchMetrics).Assembly.GetType("Excalibur.Dispatch.Observability.Http.W3CTraceContextMiddleware")
			.ShouldBeNull("TracingMiddleware continues the inbound parent; a second middleware emits a duplicate consumer span");
		typeof(DispatchMetrics).Assembly.GetType("Excalibur.Dispatch.Observability.Metrics.TracingMiddleware")
			.ShouldNotBeNull("positive control: the lookup finds a type that exists");
	}

	private static ValueTask<IMessageResult> Next(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) =>
		new(MessageResult.Success());

	private sealed class SemconvProbeOne : IDispatchAction;

	private sealed class SemconvProbeTwo : IDispatchAction;
}
