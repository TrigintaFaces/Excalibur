// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Configuration;

/// <summary>
/// Binds WHICH configured pipeline a dispatched message actually runs.
/// </summary>
/// <remarks>
/// The observation here is deliberately a DISPATCH, not a configuration callback. Every configuration
/// registered for a pipeline name is invoked -- the materialisation loop builds one pipeline per name --
/// so an arm that asserts "my configuration ran" is green whichever pipeline is then selected as the
/// default. That predicate is satisfied by the defect, so only running a message through the dispatcher
/// and seeing which middleware executed can bind the selection.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Configuration")]
public sealed class DefaultPipelineSelectionShould
{
	public DefaultPipelineSelectionShould()
	{
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<SelectionProbeCommand, SelectionProbeHandler>();
	}

	[Fact]
	public async Task RunThePipelineNamedDefaultWhateverOrderThePipelinesWereConfiguredIn()
	{
		var ran = new List<string>();
		var services = new ServiceCollection();
		_ = services.AddLogging();

		var handler = new SelectionProbeHandler();
		_ = services.AddSingleton<IActionHandler<SelectionProbeCommand>>(handler);
		_ = services.AddSingleton(handler);

		// "Events" is configured FIRST and "Default" SECOND -- the order that separates a positional
		// selection from a named one. A dispatcher that picks the first configured pipeline runs the
		// Events marker; one that looks "Default" up by name runs the Default marker.
		_ = services.AddDispatch(dispatch =>
		{
			_ = dispatch.ConfigurePipeline(
				"Events",
				pipeline => pipeline.ForMessageKinds(MessageKinds.All).Use(_ => new MarkerMiddleware("events", ran)));
			_ = dispatch.ConfigurePipeline(
				"Default",
				pipeline => pipeline.ForMessageKinds(MessageKinds.All).Use(_ => new MarkerMiddleware("default", ran)));
		});

		var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var context = new MessageContext(new SelectionProbeCommand(), provider);
		_ = await dispatcher.DispatchAsync(new SelectionProbeCommand(), context, CancellationToken.None);

		// MUTANT: the production selection is a lookup of "Default" with Values.First() as the fallback.
		// Restore the bare `pipelines.Values.First()` and the Events pipeline is selected, so "events"
		// is recorded here instead of "default" and this arm goes RED.
		ran.ShouldContain(
			"default",
			"the pipeline named Default must be the default pipeline, whatever order pipelines were configured in");
		ran.ShouldNotContain(
			"events",
			"a pipeline configured earlier under another name must not become the default by position");
	}

	[Fact]
	public async Task TreatTwoCasingsOfOnePipelineNameAsOnePipeline()
	{
		var ran = new List<string>();
		var services = new ServiceCollection();
		_ = services.AddLogging();

		var handler = new SelectionProbeHandler();
		_ = services.AddSingleton<IActionHandler<SelectionProbeCommand>>(handler);
		_ = services.AddSingleton(handler);

		// Two spellings of one name. The runtime dictionary is case-INSENSITIVE, so these are one pipeline
		// as far as dispatch is concerned; the accumulating dictionary must agree, or they are two
		// configurations whose runtime entries collide and one is silently dropped.
		_ = services.AddDispatch(dispatch =>
		{
			_ = dispatch.ConfigurePipeline(
				"Default",
				pipeline => pipeline.ForMessageKinds(MessageKinds.All).Use(_ => new MarkerMiddleware("upper", ran)));
			_ = dispatch.ConfigurePipeline(
				"default",
				pipeline => pipeline.Use(_ => new MarkerMiddleware("lower", ran)));
		});

		var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		var context = new MessageContext(new SelectionProbeCommand(), provider);
		_ = await dispatcher.DispatchAsync(new SelectionProbeCommand(), context, CancellationToken.None);

		// Observed through a DISPATCH, not through the configuration callbacks: both callbacks run either
		// way, because the materialisation loop builds one pipeline per accumulated key. Only the middleware
		// that actually executed can tell whether the two configurations reached ONE pipeline.
		// MUTANT: restore StringComparer.Ordinal on DispatchBuilderState.PipelineConfigurations -- the two
		// spellings accumulate separately, their runtime entries collide, and one marker disappears.
		ran.ShouldContain("upper", "the configuration written under \"Default\" must reach the dispatched pipeline");
		ran.ShouldContain("lower", "\"default\" names the same pipeline and its configuration must reach it too");
	}

	private sealed class MarkerMiddleware(string name, List<string> ran) : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

		public MessageKinds ApplicableMessageKinds => MessageKinds.All;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message,
			IMessageContext context,
			DispatchRequestDelegate nextDelegate,
			CancellationToken cancellationToken)
		{
			ran.Add(name);
			return nextDelegate(message, context, cancellationToken);
		}
	}

	private sealed class SelectionProbeCommand : IDispatchAction;

	private sealed class SelectionProbeHandler : IActionHandler<SelectionProbeCommand>
	{
		public ValueTask HandleAsync(SelectionProbeCommand action, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;
	}
}
