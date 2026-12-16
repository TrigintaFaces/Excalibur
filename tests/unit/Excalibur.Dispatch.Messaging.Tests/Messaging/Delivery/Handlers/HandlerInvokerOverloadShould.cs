// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery.Handlers;

[Collection("HandlerInvokerRegistry")]
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Trait("Pattern", "Handler")]
public sealed class HandlerInvokerOverloadShould : IDisposable
{
    private readonly HandlerInvoker _invoker = new();

    public HandlerInvokerOverloadShould()
    {
        HandlerInvoker.ClearCache();
        HandlerInvokerRegistry.ClearCache();
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<FirstEvent, PublicEvents>();
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<SecondEvent, PublicEvents>();
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<FirstEvent, ExplicitEvents>();
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<SecondEvent, ExplicitEvents>();
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<BaseEvent, InheritedEvents>();
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<IdAction, TypedActions, Guid>();
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<TextAction, TypedActions, string>();
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<BaseEvent, SpecificEvents>();
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<DerivedEvent, SpecificEvents>();
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<ILeftEvent, AmbiguousEvents>();
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<IRightEvent, AmbiguousEvents>();
        HandlerInvokerRegistry.RegisterInvoker<DuckOverloads, BaseEvent, string>(static (h, m, _, ct) => h.HandleAsync(m, ct));
        HandlerInvokerRegistry.RegisterInvoker<DuckOverloads, DerivedEvent, string>(static (h, m, _, ct) => h.HandleAsync(m, ct));
    }

    public void Dispose()
    {
        HandlerInvoker.ClearCache();
        HandlerInvokerRegistry.ClearCache();
    }

    [Fact]
    public async Task SelectPublicEventOverloadsBeforeAndAfterFreeze()
    {
        var handler = new PublicEvents();
        var first = new FirstEvent();
        var second = new SecondEvent();
        (await _invoker.InvokeAsync(handler, first, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None)).ShouldBeNull();
        (await _invoker.InvokeAsync(handler, second, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None)).ShouldBeNull();
        HandlerInvoker.FreezeCache();
        (await _invoker.InvokeAsync(handler, first, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None)).ShouldBeNull();
        (await _invoker.InvokeAsync(handler, second, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None)).ShouldBeNull();
        handler.FirstCount.ShouldBe(2);
        handler.SecondCount.ShouldBe(2);
        handler.LastFirst.ShouldBeSameAs(first);
        handler.LastSecond.ShouldBeSameAs(second);
    }

    [Fact]
    public async Task SelectExplicitEventContracts()
    {
        var handler = new ExplicitEvents();
        await _invoker.InvokeAsync(handler, new FirstEvent(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
        await _invoker.InvokeAsync(handler, new SecondEvent(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
        handler.FirstCount.ShouldBe(1);
        handler.SecondCount.ShouldBe(1);
    }

    [Fact]
    public async Task InvokeInheritedContravariantContract()
    {
        var handler = new InheritedEvents();
        var message = new DerivedEvent();
        await _invoker.InvokeAsync(handler, message, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
        handler.Last.ShouldBeSameAs(message);
    }

    [Fact]
    public async Task PreserveDistinctTypedResults()
    {
        var handler = new TypedActions();
        var id = Guid.NewGuid();
        (await _invoker.InvokeAsync(handler, new IdAction(id), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None)).ShouldBe(id);
        (await _invoker.InvokeAsync(handler, new TextAction("payload"), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None)).ShouldBe("payload");
    }

    [Fact]
    public async Task PreferNarrowerContractForColdFrozenAndStartupKnownPairs()
    {
        HandlerInvoker.FreezeCache();
        var handler = new SpecificEvents();
        await _invoker.InvokeAsync(handler, new FurtherEvent(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
        handler.NarrowCount.ShouldBe(1);
        handler.BroadCount.ShouldBe(0);
        HandlerInvoker.ClearCache();
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<BaseEvent, SpecificEvents>();
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<DerivedEvent, SpecificEvents>();
        HandlerInvoker.PreWarmGeneratedInvokerCache([new HandlerRegistryEntry(typeof(DerivedEvent), typeof(SpecificEvents), false)]);
        await _invoker.InvokeAsync(handler, new DerivedEvent(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
        handler.NarrowCount.ShouldBe(2);
        handler.BroadCount.ShouldBe(0);
    }

    [Fact]
    public async Task RefuseIncomparableContractsWithoutInvokingEither()
    {
        var handler = new AmbiguousEvents();
        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            _invoker.InvokeAsync(handler, new CombinedEvent(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None));
        error.Message.ShouldContain("Ambiguous invocation registrations");
        handler.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task RequireExplicitChoiceForDistinctContractsSharingOneImplementation()
    {
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<ActionEvent, SharedContractHandler>();
        var error = Should.Throw<InvalidOperationException>(() =>
            PrecompiledDirectDispatchRegistry.RegisterEventHandler<ActionEvent, SharedContractHandler>());
        error.Message.ShouldContain("Conflicting generated invocation contracts");
        error.Message.ShouldContain(nameof(IActionHandler<ActionEvent>));
        error.Message.ShouldContain(nameof(IEventHandler<ActionEvent>));
        HandlerInvokerRegistry.RegisterInvoker<SharedContractHandler, ActionEvent>(static (h, m, c, ct) => h.HandleAsync(m, c, ct));
        // A manual choice supersedes generated descriptors, including later module registration.
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<ActionEvent, SharedContractHandler>();
        var handler = new SharedContractHandler();
        await _invoker.InvokeAsync(handler, new ActionEvent(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
        handler.Calls.ShouldBe(1);
    }

    [Fact]
    public void RefuseDistinctResponseContractsWithoutGuessing()
    {
        var handler = new AmbiguousActions<object>();
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<CombinedAction, AmbiguousActions<object>, Guid>();
        Should.Throw<InvalidOperationException>(() =>
            PrecompiledDirectDispatchRegistry.RegisterActionHandler<CombinedAction, AmbiguousActions<object>, string>());
        handler.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task SelectDuckTypedOverloadAndPreserveValueTaskResult()
    {
        var handler = new DuckOverloads();
        (await _invoker.InvokeAsync(handler, new DerivedEvent(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None)).ShouldBe("narrow");
        (await _invoker.InvokeAsync(handler, new FurtherEvent(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None)).ShouldBe("narrow");
        (await _invoker.InvokeAsync(handler, new BaseEvent(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None)).ShouldBe("broad");
        handler.UnrelatedCalls.ShouldBe(0);
    }

    private sealed class FirstEvent : IDispatchEvent;
    private sealed class SecondEvent : IDispatchEvent;
    private class BaseEvent : IDispatchEvent;
    private class DerivedEvent : BaseEvent;
    private sealed class FurtherEvent : DerivedEvent;
    private interface ILeftEvent : IDispatchEvent;
    private interface IRightEvent : IDispatchEvent;
    private sealed class CombinedEvent : ILeftEvent, IRightEvent;
    private sealed class ActionEvent : IDispatchAction, IDispatchEvent;
    private sealed class CombinedAction : IDispatchAction<Guid>, IDispatchAction<string>;
    private sealed record IdAction(Guid Id) : IDispatchAction<Guid>;
    private sealed record TextAction(string Text) : IDispatchAction<string>;

    private sealed class PublicEvents : IEventHandler<FirstEvent>, IEventHandler<SecondEvent>
    {
        public int FirstCount { get; private set; }
        public int SecondCount { get; private set; }
        public FirstEvent? LastFirst { get; private set; }
        public SecondEvent? LastSecond { get; private set; }
        public ValueTask HandleAsync(FirstEvent message, IMessageContext context, CancellationToken cancellationToken)
        { FirstCount++; LastFirst = message; return ValueTask.CompletedTask; }
        public ValueTask HandleAsync(SecondEvent message, IMessageContext context, CancellationToken cancellationToken)
        { SecondCount++; LastSecond = message; return ValueTask.CompletedTask; }
    }

    private sealed class ExplicitEvents : IEventHandler<FirstEvent>, IEventHandler<SecondEvent>
    {
        public int FirstCount { get; private set; }
        public int SecondCount { get; private set; }
        ValueTask IEventHandler<FirstEvent>.HandleAsync(FirstEvent message, IMessageContext context, CancellationToken cancellationToken)
        { FirstCount++; return ValueTask.CompletedTask; }
        ValueTask IEventHandler<SecondEvent>.HandleAsync(SecondEvent message, IMessageContext context, CancellationToken cancellationToken)
        { SecondCount++; return ValueTask.CompletedTask; }
    }

    private class BaseEvents : IEventHandler<BaseEvent>
    {
        public BaseEvent? Last { get; private set; }
        public ValueTask HandleAsync(BaseEvent message, IMessageContext context, CancellationToken cancellationToken)
        { Last = message; return ValueTask.CompletedTask; }
    }
    private sealed class InheritedEvents : BaseEvents;

    private sealed class TypedActions : IActionHandler<IdAction, Guid>, IActionHandler<TextAction, string>
    {
        public ValueTask<Guid> HandleAsync(IdAction action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(action.Id);
        public ValueTask<string> HandleAsync(TextAction action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(action.Text);
    }

    private sealed class SpecificEvents : IEventHandler<BaseEvent>, IEventHandler<DerivedEvent>
    {
        public int BroadCount { get; private set; }
        public int NarrowCount { get; private set; }
        public ValueTask HandleAsync(BaseEvent message, IMessageContext context, CancellationToken cancellationToken)
        { BroadCount++; return ValueTask.CompletedTask; }
        public ValueTask HandleAsync(DerivedEvent message, IMessageContext context, CancellationToken cancellationToken)
        { NarrowCount++; return ValueTask.CompletedTask; }
    }

    private sealed class AmbiguousEvents : IEventHandler<ILeftEvent>, IEventHandler<IRightEvent>
    {
        public int Calls { get; private set; }
        ValueTask IEventHandler<ILeftEvent>.HandleAsync(ILeftEvent message, IMessageContext context, CancellationToken cancellationToken)
        { Calls++; return ValueTask.CompletedTask; }
        ValueTask IEventHandler<IRightEvent>.HandleAsync(IRightEvent message, IMessageContext context, CancellationToken cancellationToken)
        { Calls++; return ValueTask.CompletedTask; }
    }

    private sealed class SharedContractHandler : IActionHandler<ActionEvent>, IEventHandler<ActionEvent>
    {
        public int Calls { get; private set; }
        public ValueTask HandleAsync(ActionEvent message, IMessageContext context, CancellationToken cancellationToken)
        { Calls++; return ValueTask.CompletedTask; }
    }

    // Open generic fixtures are excluded from zero-configuration assembly scanning; this deliberately
    // invalid closed contract belongs only to the explicit refusal control above.
    private sealed class AmbiguousActions<T> : IActionHandler<CombinedAction, Guid>, IActionHandler<CombinedAction, string>
    {
        public int Calls { get; private set; }
        ValueTask<Guid> IActionHandler<CombinedAction, Guid>.HandleAsync(CombinedAction action, IMessageContext context, CancellationToken cancellationToken)
        { Calls++; return ValueTask.FromResult(Guid.Empty); }
        ValueTask<string> IActionHandler<CombinedAction, string>.HandleAsync(CombinedAction action, IMessageContext context, CancellationToken cancellationToken)
        { Calls++; return ValueTask.FromResult("wrong"); }
    }

    private sealed class DuckOverloads
    {
        public int UnrelatedCalls { get; private set; }
        public Task<string> HandleAsync(BaseEvent message, CancellationToken cancellationToken) => Task.FromResult("broad");
        public ValueTask<string> HandleAsync(DerivedEvent message, CancellationToken cancellationToken) => ValueTask.FromResult("narrow");
        public Task HandleAsync(string unrelated, CancellationToken cancellationToken)
        { UnrelatedCalls++; return Task.CompletedTask; }
    }
}
