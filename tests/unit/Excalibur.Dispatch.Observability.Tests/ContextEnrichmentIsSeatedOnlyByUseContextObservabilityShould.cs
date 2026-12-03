// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Observability.Context;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Observability.Tests;

/// <summary>
/// Spans are enriched from the message context by one middleware, and only <c>UseContextObservability()</c> seats
/// it. <c>UseObservability()</c> registers the observability services and leaves the pipeline alone, because the
/// middleware is a per-dispatch cost a host has to ask for. Each arm builds a real container, dispatches through
/// the real pipeline, and counts calls on the registered <see cref="IContextTraceEnricher"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Observability")]
public sealed class ContextEnrichmentIsSeatedOnlyByUseContextObservabilityShould(ITestOutputHelper output)
{
	[Fact]
	public async Task EnrichOncePerDispatchWithTheDispatchContext()
	{
		var enricher = new RecordingEnricher();
		using var provider = Build(enricher, static dispatch => dispatch.UseObservability().UseContextObservability());
		var context = new MessageContext();

		var result = await provider.GetRequiredService<IDispatcher>()
			.DispatchAsync(new Ping(), context, CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		enricher.Contexts.Count.ShouldBe(1);
		enricher.Contexts[0].ShouldBeSameAs(context);
	}

	[Fact]
	public async Task EnrichOnceWhenTheMiddlewareIsSeatedTwice()
	{
		var enricher = new RecordingEnricher();
		using var provider = Build(
			enricher, static dispatch => dispatch.UseObservability().UseContextObservability().UseContextObservability());

		_ = await provider.GetRequiredService<IDispatcher>()
			.DispatchAsync(new Ping(), new MessageContext(), CancellationToken.None);

		enricher.Contexts.Count.ShouldBe(1);
	}

	[Fact]
	public async Task NotEnrichWhenOnlyUseObservabilityIsCalled()
	{
		var enricher = new RecordingEnricher();
		using var provider = Build(enricher, static dispatch => dispatch.UseObservability());

		var result = await provider.GetRequiredService<IDispatcher>()
			.DispatchAsync(new Ping(), new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		enricher.Contexts.ShouldBeEmpty();
	}

	[Fact]
	public async Task NotEnrichWhenOnlyTheConfigurationOverloadIsCalled()
	{
		var enricher = new RecordingEnricher();
		var configuration = new ConfigurationBuilder().Build();
		using var provider = Build(enricher, dispatch => dispatch.UseObservability(configuration));

		_ = await provider.GetRequiredService<IDispatcher>()
			.DispatchAsync(new Ping(), new MessageContext(), CancellationToken.None);

		enricher.Contexts.ShouldBeEmpty();
	}

	[Fact]
	public async Task NotEnrichOnAHostThatSeatsNeither()
	{
		var enricher = new RecordingEnricher();
		using var provider = Build(enricher, static _ => { });

		var result = await provider.GetRequiredService<IDispatcher>()
			.DispatchAsync(new Ping(), new MessageContext(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		enricher.Contexts.ShouldBeEmpty();
	}

	// Measurements, not bounds: they print what a dispatch allocates under each pipeline shape.
	[Theory]
	[InlineData("UseObservability only")]
	[InlineData("UseObservability + UseContextObservability")]
	[InlineData("one pass-through middleware")]
	public void ReportAllocationPerDispatch(string shape)
	{
		using var provider = Build(new RecordingEnricher { Record = false }, dispatch => _ = shape switch
		{
			"UseObservability only" => dispatch.UseObservability(),
			"UseObservability + UseContextObservability" => dispatch.UseObservability().UseContextObservability(),
			_ => dispatch.UseMiddleware<PassThrough>(),
		});
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var context = new MessageContext();
		var message = new Ping();

		for (var i = 0; i < 2000; i++)
		{
			Completed(dispatcher.DispatchAsync(message, context, CancellationToken.None)).ShouldBeTrue();
		}

		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < 1000; i++)
		{
			_ = Completed(dispatcher.DispatchAsync(message, context, CancellationToken.None));
		}

		output.WriteLine($"{shape}: {(GC.GetAllocatedBytesForCurrentThread() - before) / 1000d:F1} B per dispatch");
	}

	private static bool Completed<T>(ValueTask<T> pending) => pending.IsCompletedSuccessfully;

	private static ServiceProvider Build(RecordingEnricher enricher, Action<IDispatchBuilder> configure)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IContextTraceEnricher>(enricher);
		_ = services.AddSingleton<PassThrough>();
		_ = services.AddDispatch(configure);
		_ = services.AddActionHandler<Ping, PingHandler>(ServiceLifetime.Singleton);
		return services.BuildServiceProvider();
	}

	private sealed class Ping : IDispatchAction;

	private sealed class PassThrough : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message, IMessageContext context, DispatchRequestDelegate nextDelegate, CancellationToken cancellationToken) =>
			nextDelegate(message, context, cancellationToken);
	}

	private sealed class PingHandler : IActionHandler<Ping>
	{
		public ValueTask HandleAsync(Ping action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
	}

	private sealed class RecordingEnricher : IContextTraceEnricher
	{
		public bool Record { get; init; } = true;

		public List<IMessageContext> Contexts { get; } = [];

		public void EnrichActivity(Activity? activity, IMessageContext context)
		{
			if (Record)
			{
				Contexts.Add(context);
			}
		}

		public Activity? CreateContextOperationSpan(string operationName, IMessageContext context, ActivityKind kind = ActivityKind.Internal) => null;

		public void LinkRelatedTrace(Activity? activity, string correlationId, string linkType = "correlation")
		{
		}

		public void PropagateContextAsBaggage(IMessageContext context, IDictionary<string, string> carrier)
		{
		}

		public void ExtractContextFromBaggage(IDictionary<string, string> carrier, IMessageContext context)
		{
		}

		public void AddContextEvent(string eventName, IMessageContext context, IReadOnlyDictionary<string, object>? attributes = null)
		{
		}
	}
}
