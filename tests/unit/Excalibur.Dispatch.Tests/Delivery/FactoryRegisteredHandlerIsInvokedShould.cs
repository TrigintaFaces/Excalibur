// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A handler the index cannot see must be refused at startup, never dropped in silence.
/// </summary>
/// <remarks>
/// <para>
/// The handler index is built from a descriptor's implementation type and implementation instance. A
/// factory registration supplies neither, so such a descriptor used to contribute no entry and the
/// handler was simply never invoked — for an action that surfaced much later as a dispatch-time "no
/// handler registered", and for an event as nothing at all, since publishing to zero handlers is legal.
/// </para>
/// <para>
/// An action handler registered by a factory is now resolved through its service type and invoked. An event
/// handler registered by a factory is refused where it is made, with a message naming the supported forms,
/// because several handlers share one event interface and a factory names no type to tell them apart. The
/// arms pair the refusal (safety) with invocations (liveness).
/// </para>
/// </remarks>
public sealed class FactoryRegisteredHandlerIsInvokedShould
{
	public FactoryRegisteredHandlerIsInvokedShould()
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<ProbeAction, RecordingHandler>();
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<ProbeAction, IActionHandler<ProbeAction>>();
	}

	private sealed record ProbeAction(string Value) : IDispatchAction;

	private sealed record ProbeEvent(string Value) : IDispatchEvent;

	private sealed class RecordingHandler(List<string> log) : IActionHandler<ProbeAction>
	{
		public ValueTask HandleAsync(ProbeAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			log.Add(action.Value);
			return ValueTask.CompletedTask;
		}
	}

	private sealed class RecordingEventHandler(List<string> log) : IEventHandler<ProbeEvent>
	{
		public ValueTask HandleAsync(ProbeEvent @event, IMessageContext context, CancellationToken cancellationToken)
		{
			log.Add(@event.Value);
			return ValueTask.CompletedTask;
		}
	}

	[Fact]
	public async Task InvokeAHandlerRegisteredByType()
	{
		// LIVENESS. The documented registration shape must still work. Without this arm, a scan that
		// refused every handler would satisfy both refusal arms below while breaking the framework.
		var log = new List<string>();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddScoped<IActionHandler<ProbeAction>, RecordingHandler>();
		_ = services.AddSingleton(log);
		_ = services.AddDispatch(_ => { });

		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		_ = await dispatcher.DispatchAsync(new ProbeAction("by-type"), CancellationToken.None);

		log.ShouldContain("by-type",
			"a handler registered by type must be invoked; if this fails the control is broken, not the subject");
	}

	[Fact]
	public async Task InvokeAnActionHandlerRegisteredByFactory()
	{
		// An action has exactly one handler, so a factory registration is resolved through its service type:
		// the factory runs, with its lifetime, and its product is invoked.
		var log = new List<string>();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddScoped<IActionHandler<ProbeAction>>(_ => new RecordingHandler(log));
		_ = services.AddDispatch(_ => { });
		await using var provider = services.BuildServiceProvider();

		_ = await provider.GetRequiredService<IDispatcher>().DispatchAsync(new ProbeAction("by-factory"), CancellationToken.None);

		log.ShouldBe(["by-factory"], "the factory-registered action handler must be the one invoked");
	}

	[Fact]
	public void RefuseAnEventHandlerRegisteredByFactory()
	{
		// SAFETY, and this is the half that was previously undetectable. An unindexed ACTION handler at
		// least produced an exception at dispatch; an unindexed EVENT handler produced nothing, because
		// publishing to zero handlers is a legal no-op.
		var log = new List<string>();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddScoped<IEventHandler<ProbeEvent>>(_ => new RecordingEventHandler(log));
		_ = services.AddDispatch(_ => { });

		var ex = Should.Throw<InvalidOperationException>(() =>
		{
			using var provider = services.BuildServiceProvider();
			_ = provider.GetRequiredService<IDispatcher>();
		});

		ex.Message.ShouldContain(nameof(ProbeEvent), customMessage:
			"the refusal must name the offending registration; a consumer with many handlers cannot "
			+ "otherwise tell which one to change");
	}
}
