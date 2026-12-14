// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

// The in-memory adapter hand-rolls its inbound MessageContext, and it cannot stop doing so: it lives in
// Excalibur.Dispatch, while the shared TransportContextFactory lives in Transport.Abstractions, which
// REFERENCES Excalibur.Dispatch. The dependency runs the wrong way, so "route it through the shared
// factory" does not compile. What it can do -- and now does -- is read the ambient tenant, which is the
// one term whose absence is silent.
//
// WHY THIS ADAPTER AND NOT THE CRON TIMER, which is the other hand-rolled one. This is the provider a
// consumer reaches for to verify THEIR OWN tenant isolation: they establish a scope, dispatch, and assert
// their tenant-scoped handler saw the right tenant. On the nine broker adapters the shared factory
// supplies it. Here it did not -- so that consumer either concludes the framework does not isolate, or
// writes the assertion to the absence they observed, and that assertion then passes forever while every
// real transport behaves differently. A testing double that diverges from the thing it stands in for
// makes the consumer's own protective test unable to fail. The cron timer is the opposite case: a trigger
// is self-generated, so there is no tenant to resolve and the ambient value would be an accident of where
// the hosted service was started.
//
// SAFETY AND LIVENESS, because the propagating arm alone is satisfied by a fix that stamps a constant.
// The second arm asserts that absence stays absence: a host with no ambient tenant must NOT have one
// fabricated for it. That is the pair the broker-adapter locks already carry, and it is the pair that
// caught an earlier fix on this seam which resolved the fallback through ITenantContext and would have
// stamped a default tenant onto hosts that never established one.

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport.Tests;

[Trait("Category", "Unit")]
[Trait("Component", "Dispatch.Core")]
public sealed class InMemoryReceiveContextParityShould
{
	// The bundled source generator cannot name a `private` nested type in generated code, so it emits no
	// invoker for the handler below. Registering the pair here is the shipped remedy, and it works because
	// a generic type argument need only be accessible AT THE CALL SITE: from inside this class both types
	// are visible, which is the one thing the generator -- writing from another file -- cannot do.
	static InMemoryReceiveContextParityShould() =>
		HandlerInvokerRegistry.RegisterInvoker<ParityCommandHandler, ParityCommand>(
			static (handler, action, context, token) => handler.HandleAsync(action, context, token));

	private sealed record ParityCommand : IDispatchAction;

	private sealed class Capture
	{
		public bool HandlerInvoked { get; set; }
		public string? ContextTenantId { get; set; }
	}

	private sealed class ParityCommandHandler(Capture capture) : IActionHandler<ParityCommand>
	{
		public ValueTask HandleAsync(ParityCommand action, IMessageContext context, CancellationToken cancellationToken)
		{
			capture.HandlerInvoked = true;
			capture.ContextTenantId = context.GetTenantId();
			return ValueTask.CompletedTask;
		}
	}

	private static ServiceProvider BuildDefaultContainer(Capture capture)
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSingleton(capture);

		// The CONFIGURE overload, because it performs no implicit assembly scan. A bare AddDispatch() falls
		// back to scanning the entry assembly, which drags every private nested handler in this assembly
		// into the registry; the bus then refuses to construct unless each has a compiled invoker.
		_ = services.AddDispatch(static _ => { });
		_ = services.AddActionHandler<ParityCommand, ParityCommandHandler>();
		return services.BuildServiceProvider();
	}

	private static InMemoryTransportAdapter BuildAdapter() =>
		new(NullLogger<InMemoryTransportAdapter>.Instance);

	[Fact]
	public async Task ThreadTheAmbientTenantOntoTheContext_WhenACommandIsReceivedInMemory()
	{
		var capture = new Capture();
		await using var provider = BuildDefaultContainer(capture);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var adapter = BuildAdapter();
		await adapter.StartAsync(CancellationToken.None);

		const string realTenantId = "tenant-42";

		IMessageResult receiveResult;
		using (TenantContextHolder.BeginScope(realTenantId))
		{
			receiveResult = await adapter.ReceiveAsync(new ParityCommand(), dispatcher, CancellationToken.None);
		}

		// Diagnostics first, so a failure to dispatch at all is not read as a tenancy failure.
		receiveResult.Succeeded.ShouldBeTrue($"receive failed: {receiveResult.ErrorMessage}");
		capture.HandlerInvoked.ShouldBeTrue("ParityCommandHandler was never invoked");

		// THE MEASUREMENT. A plain IDispatchAction carries no IDomainEvent.Metadata, so the only thing that
		// can supply a tenant here is the ambient fallback, which reads TenantContextHolder.Current
		// directly. The hand-rolled context never called it.
		capture.ContextTenantId.ShouldBe(realTenantId);
	}

	[Fact]
	public async Task LeaveTheContextUntenanted_WhenNoAmbientTenantIsEstablished()
	{
		var capture = new Capture();
		await using var provider = BuildDefaultContainer(capture);
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var adapter = BuildAdapter();
		await adapter.StartAsync(CancellationToken.None);

		// No TenantContextHolder scope at all: the shape of a single-tenant host that never calls a
		// tenancy API.
		var receiveResult = await adapter.ReceiveAsync(new ParityCommand(), dispatcher, CancellationToken.None);

		receiveResult.Succeeded.ShouldBeTrue($"receive failed: {receiveResult.ErrorMessage}");
		capture.HandlerInvoked.ShouldBeTrue("ParityCommandHandler was never invoked");

		// Absence stays absence. A fix that stamped a constant -- a single-tenant sentinel, anything --
		// would pass the arm above and fail here, which is the whole reason this arm exists.
		capture.ContextTenantId.ShouldBeNull();
	}
}
