// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Resilience;

using Microsoft.Extensions.DependencyInjection;

using Fixture = Excalibur.Dispatch.Transport.Abstractions.Tests.Pump.EnvelopeAdmissionFixture;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Pump;

[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Messaging")]
public sealed class EnvelopeAdmissionGuardsShould
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task DeliverASealedEventToItsBaseOrInterfaceHandler(bool useInterface)
	{
		MessageTypeRegistry.RegisterType<DerivedEvent>();
		await using var host = await Fixture.StartAsync((services, probe) =>
		{
			if (useInterface)
			{
				_ = services.AddEventHandler<IParentEvent, InterfaceEventHandler>();
			}
			else
			{
				_ = services.AddEventHandler<ParentEvent, ParentEventHandler>();
			}
		});

		var result = await host.DeliverAndDrainAsync(Fixture.Message(new DerivedEvent("base-match")));

		result.Kind.ShouldBe("ack", result.Reason);
		AssertOpened(host);
		host.Observations.Handled.ShouldBe(1);
		host.Observations.Value.ShouldBe("base-match");
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	[InlineData(3)]
	[InlineData(4)]
	public async Task OpenMessagesWhoseKindsDoNotEstablishExactlyOneDispatchContract(int kind)
	{
		MessageTypeRegistry.RegisterType<OrdinaryMessage>();
		MessageTypeRegistry.RegisterType<ActionEvent>();
		MessageTypeRegistry.RegisterType<ActionDocument>();
		MessageTypeRegistry.RegisterType<EventDocument>();
		MessageTypeRegistry.RegisterType<AllKinds>();
		IDispatchMessage message = kind switch
		{
			0 => new OrdinaryMessage("ordinary"),
			1 => new ActionEvent("action-event"),
			2 => new ActionDocument("action-document"),
			3 => new EventDocument("event-document"),
			_ => new AllKinds("all"),
		};
		await using var host = await Fixture.StartAsync();

		_ = await host.DeliverAndDrainAsync(Fixture.Message(message));

		// The existing dispatch path owns the eventual outcome. No kind-ambiguity proof may skip it.
		AssertOpened(host);
	}

	[Fact]
	public async Task LetOperativeMiddlewareAcceptAMessageWithoutALocalHandler()
	{
		await using var host = await Fixture.StartAsync(static (services, probe) =>
			services.AddDispatch(dispatch => dispatch.UseMiddleware<AcceptUnusedMiddleware>()));

		var result = await host.DeliverAndDrainAsync(Fixture.Message(new Fixture.UnusedEvent("middleware-owned")));

		result.Kind.ShouldBe("ack", result.Reason);
		AssertOpened(host);
		host.Observations.DispatcherCalls.ShouldBe(1);
		host.Observations.Value.ShouldBe("middleware-owned");
		host.Observations.Handled.ShouldBe(0);
	}

	[Fact]
	public async Task KeepLocalRoutingOnTheContinuingReceivePath()
	{
		await using var host = await Fixture.StartAsync(static (services, probe) => services.AddDispatchRouting());

		var result = await host.DeliverAndDrainAsync(Fixture.Message(new Fixture.UnusedEvent("routed")));

		result.Kind.ShouldBe("dead-letter", result.Reason);
		result.Reason.ShouldNotBeNull().ShouldContain("no handler");
		AssertOpened(host);
	}

	[Fact]
	public async Task UpcastAnInitiallyUnhandledEventIntoAHandledEvent()
	{
		MessageTypeRegistry.RegisterType<OldEvent>();
		var upcasting = A.Fake<IUpcastingPipeline>();
		A.CallTo(() => upcasting.GetLatestVersion("envelope-guard")).Returns(2);
		A.CallTo(() => upcasting.Upcast(A<IDispatchMessage>._))
			.ReturnsLazily((IDispatchMessage message) => new Fixture.AcceptedEvent(((OldEvent)message).Value));
		await using var host = await Fixture.StartAsync((services, probe) => services.AddSingleton(upcasting));

		var result = await host.DeliverAndDrainAsync(Fixture.Message(new OldEvent("upcast-payload")));

		result.Kind.ShouldBe("ack", result.Reason);
		AssertOpened(host);
		host.Observations.Handled.ShouldBe(1);
		host.Observations.Value.ShouldBe("upcast-payload");
		A.CallTo(() => upcasting.Upcast(A<IDispatchMessage>._)).MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task TreatACustomRegistrysNegativeAnswerAsUncertainty()
	{
		var registry = A.Fake<IHandlerRegistry>();
		A.CallTo(() => registry.GetAll()).Returns(Array.Empty<IHandlerRegistryEntry>());
		await using var host = await Fixture.StartAsync((services, probe) => services.AddSingleton(registry),
			acknowledgeUnhandled: true);

		var result = await host.DeliverAndDrainAsync(Fixture.Message(new Fixture.UnusedEvent("custom-registry")));

		result.Kind.ShouldBe("ack", result.Reason);
		AssertOpened(host);
		host.Observations.Handled.ShouldBe(0);
	}

	[Fact]
	public async Task RunAnEnabledLocalRetryPolicyBeforeSettlingAnUnhandledEvent()
	{
		var retry = A.Fake<IRetryPolicy>();
		A.CallTo(() => retry.ExecuteAsync(A<Func<CancellationToken, Task<IMessageResult>>>._, A<CancellationToken>._))
			.Returns(Task.FromResult<IMessageResult>(MessageResult.Success()));
		await using var host = await Fixture.StartAsync((services, probe) =>
		{
			_ = services.AddSingleton(retry);
			_ = services.AddSingleton<IDictionary<string, MessageBusOptions>>(
				new Dictionary<string, MessageBusOptions>(StringComparer.Ordinal)
				{
					["local"] = new LocalRetryOptions { Name = "local", EnableRetries = true },
				});
		});

		var result = await host.DeliverAndDrainAsync(Fixture.Message(new Fixture.UnusedEvent("retry-owned")));

		result.Kind.ShouldBe("ack", result.Reason);
		AssertOpened(host);
		A.CallTo(() => retry.ExecuteAsync(A<Func<CancellationToken, Task<IMessageResult>>>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		host.Observations.Handled.ShouldBe(0);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PreserveTheContinuingPathWhenDispatchBehaviorsAreRegistered(bool invokeBehavior)
	{
		MessageTypeRegistry.RegisterType<BehaviorAction>();
		await using var host = await Fixture.StartAsync(static (services, probe) =>
		{
			_ = services.AddActionHandler<BehaviorAction, string, BehaviorActionHandler>();
			_ = services.AddDispatchBehavior<BehaviorAction, string, AcceptingBehavior>();
		});
		IDispatchMessage message = invokeBehavior
			? new BehaviorAction("behavior-owned")
			: new Fixture.UnusedEvent("conservative-composition");

		var result = await host.DeliverAndDrainAsync(Fixture.Message(message));

		result.Kind.ShouldBe(invokeBehavior ? "ack" : "dead-letter", result.Reason);
		AssertOpened(host);
		host.Observations.DispatcherCalls.ShouldBe(invokeBehavior ? 1 : 0);
		host.Observations.Handled.ShouldBe(0);
		if (invokeBehavior)
		{
			host.Observations.Value.ShouldBe("behavior-owned");
		}
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public async Task ObserveARegistrationCompletedAfterDispatcherConstructionBeforeAdmission(int kind)
	{
		await using var host = await StartLateRegistrationHostAsync();
		_ = host.Services.GetRequiredService<IDispatcher>();
		var registry = host.Services.GetRequiredService<IHandlerRegistry>();
		RegisterLateHandler(registry, kind);

		_ = await host.DeliverAndDrainAsync(Fixture.Message(LateMessage(kind)));

		// Admission must consult live registration. Existing invocation-cache freshness is a separate contract.
		AssertOpened(host);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public async Task StopRefusingAfterAPriorNegativeDecisionAndCompletedRegistration(int kind)
	{
		await using var host = await StartLateRegistrationHostAsync();
		var before = await host.DeliverAsync(Fixture.Message(LateMessage(kind)));
		before.Kind.ShouldBe("dead-letter", before.Reason);
		before.Reason.ShouldNotBeNull().ShouldContain("no handler");
		var restores = host.Observations.Restores;
		var deserializations = host.Observations.Deserializations;

		RegisterLateHandler(host.Services.GetRequiredService<IHandlerRegistry>(), kind);
		_ = await host.DeliverAndDrainAsync(Fixture.Message(LateMessage(kind)));

		host.Observations.Restores.ShouldBe(restores + 1);
		host.Observations.Deserializations.ShouldBe(deserializations + 1);
	}

	[Fact]
	public async Task ObserveACompletedReplacementWithoutDemandingDispatchCacheReplacement()
	{
		MessageTypeRegistry.RegisterType<LateAction>();
		await using var host = await Fixture.StartAsync(static (services, probe) =>
		{
			_ = services.AddActionHandler<LateAction, LateActionHandler>();
			_ = services.AddTransient<ReplacementActionHandler>();
		});
		_ = host.Services.GetRequiredService<IDispatcher>();
		host.Services.GetRequiredService<IHandlerRegistry>()
			.Register(typeof(LateAction), typeof(ReplacementActionHandler), expectsResponse: false);

		_ = await host.DeliverAndDrainAsync(Fixture.Message(new LateAction("replacement")));

		AssertOpened(host);
	}

	[Fact]
	public async Task ObservePublicationAfterAnAdditionRacesWithAnEarlierDelivery()
	{
		await using var host = await StartLateRegistrationHostAsync();
		_ = host.Services.GetRequiredService<IDispatcher>();
		var registry = host.Services.GetRequiredService<IHandlerRegistry>();
		var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var registration = Task.Run(async () =>
		{
			await start.Task;
			RegisterLateHandler(registry, 0);
		});

		start.SetResult();
		_ = await host.DeliverAsync(Fixture.Message(new LateEvent("racing")));
		await registration.WaitAsync(TimeSpan.FromSeconds(15));
		// Either outcome is legal for the overlapping delivery. This one follows completed publication.
		var restores = host.Observations.Restores;
		var deserializations = host.Observations.Deserializations;
		_ = await host.DeliverAndDrainAsync(Fixture.Message(new LateEvent("published")));

		host.Observations.Restores.ShouldBe(restores + 1);
		host.Observations.Deserializations.ShouldBe(deserializations + 1);
	}

	private static void AssertOpened(Fixture host)
	{
		host.Observations.Restores.ShouldBe(1);
		host.Observations.Deserializations.ShouldBe(1);
	}

	private static Task<Fixture> StartLateRegistrationHostAsync()
	{
		MessageTypeRegistry.RegisterType<LateEvent>();
		MessageTypeRegistry.RegisterType<LateAction>();
		MessageTypeRegistry.RegisterType<LateDocument>();
		return Fixture.StartAsync(static (services, probe) =>
		{
			// Concrete registrations make activation possible without publishing message-handler keys yet.
			_ = services.AddTransient<LateEventHandler>();
			_ = services.AddTransient<LateActionHandler>();
			_ = services.AddTransient<LateDocumentHandler>();
		});
	}

	private static void RegisterLateHandler(IHandlerRegistry registry, int kind)
	{
		var (message, handler) = kind switch
		{
			0 => (typeof(LateEvent), typeof(LateEventHandler)),
			1 => (typeof(LateAction), typeof(LateActionHandler)),
			_ => (typeof(LateDocument), typeof(LateDocumentHandler)),
		};
		registry.Register(message, handler, expectsResponse: false);
	}

	private static IDispatchMessage LateMessage(int kind) => kind switch
	{
		0 => new LateEvent("late-event"),
		1 => new LateAction("late-action"),
		_ => new LateDocument("late-document"),
	};

	internal interface IParentEvent : IDispatchEvent
	{
		string Value { get; }
	}

	internal record ParentEvent(string Value) : IParentEvent;
	internal sealed record DerivedEvent(string Value) : ParentEvent(Value);
	internal sealed record OrdinaryMessage(string Value) : IDispatchMessage;
	internal sealed record ActionEvent(string Value) : IDispatchAction, IDispatchEvent;
	internal sealed record ActionDocument(string Value) : IDispatchAction, IDispatchDocument;
	internal sealed record EventDocument(string Value) : IDispatchEvent, IDispatchDocument;
	internal sealed record AllKinds(string Value) : IDispatchAction, IDispatchEvent, IDispatchDocument;
	internal sealed record BehaviorAction(string Value) : IDispatchAction<string>;
	internal sealed record LateEvent(string Value) : IDispatchEvent;
	internal sealed record LateAction(string Value) : IDispatchAction;
	internal sealed record LateDocument(string Value) : IDispatchDocument;

	internal sealed record OldEvent(string Value) : IDispatchEvent, IVersionedMessage
	{
		public int Version => 1;
		public string MessageType => "envelope-guard";
	}

	internal sealed class ParentEventHandler(Fixture.Probe probe) : IEventHandler<ParentEvent>
	{
		public ValueTask HandleAsync(ParentEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Value = eventMessage.Value;
			_ = Interlocked.Increment(ref probe.Handled);
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class InterfaceEventHandler(Fixture.Probe probe) : IEventHandler<IParentEvent>
	{
		public ValueTask HandleAsync(IParentEvent eventMessage, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Value = eventMessage.Value;
			_ = Interlocked.Increment(ref probe.Handled);
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class AcceptUnusedMiddleware(Fixture.Probe probe) : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;
		public ValueTask<IMessageResult> InvokeAsync(IDispatchMessage message, IMessageContext context,
			DispatchRequestDelegate nextDelegate, CancellationToken cancellationToken)
		{
			probe.Value = ((Fixture.UnusedEvent)message).Value;
			_ = Interlocked.Increment(ref probe.DispatcherCalls);
			return ValueTask.FromResult<IMessageResult>(MessageResult.Success());
		}
	}

	internal sealed class AcceptingBehavior(Fixture.Probe probe) : IDispatchBehavior<BehaviorAction, string>
	{
		public ValueTask<string> HandleAsync(BehaviorAction message, IMessageContext context,
			DispatchActionDelegate<BehaviorAction, string> next, CancellationToken cancellationToken)
		{
			probe.Value = message.Value;
			_ = Interlocked.Increment(ref probe.DispatcherCalls);
			return ValueTask.FromResult("accepted-by-behavior");
		}
	}

	internal sealed class BehaviorActionHandler : IActionHandler<BehaviorAction, string>
	{
		public ValueTask<string> HandleAsync(BehaviorAction action, IMessageContext context, CancellationToken cancellationToken) =>
			throw new InvalidOperationException("The behavior must short-circuit this handler.");
	}

	internal sealed class LateEventHandler : IEventHandler<LateEvent>
	{
		public ValueTask HandleAsync(LateEvent eventMessage, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.CompletedTask;
	}

	internal sealed class LateActionHandler : IActionHandler<LateAction>
	{
		public ValueTask HandleAsync(LateAction action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
	}

	internal sealed class ReplacementActionHandler : IActionHandler<LateAction>
	{
		public ValueTask HandleAsync(LateAction action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
	}

	internal sealed class LateDocumentHandler : IDocumentHandler<LateDocument>
	{
		public Task HandleAsync(LateDocument document, IMessageContext context, CancellationToken cancellationToken) => Task.CompletedTask;
	}

	private sealed class LocalRetryOptions : MessageBusOptions;
}
