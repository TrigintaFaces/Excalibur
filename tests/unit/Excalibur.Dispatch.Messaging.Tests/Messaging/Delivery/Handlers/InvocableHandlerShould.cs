// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery.Handlers;

[Collection("HandlerInvokerRegistry")]
[Trait("Category", "Unit")]
[Trait("Component", "Handlers")]
[Trait("Pattern", "Regression")]
public sealed class InvocableHandlerShould : IDisposable
{
    public InvocableHandlerShould() { HandlerInvoker.ClearCache(); HandlerInvokerRegistry.ClearCache(); }
    public void Dispose() { HandlerInvoker.ClearCache(); HandlerInvokerRegistry.ClearCache(); }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task InvokeTheSuppliedInstanceAcrossMessagesAndFrozenCaches(bool aot, bool frozen)
    {
        var first = new Handler<int>("first");
        var second = new Handler<int>("second");
        if (frozen) { HandlerInvoker.FreezeCache(); HandlerInvokerRegistry.FreezeCache(); }
        var invoker = Create(aot);
        (await invoker.InvokeAsync(first, new First(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None)).ShouldBe("first:one");
        (await invoker.InvokeAsync(second, new Second(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None)).ShouldBe("second:two");
        (await invoker.InvokeAsync(first, new Second(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None)).ShouldBe("first:two");
        first.Calls.ShouldBe(2);
        second.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreferCapabilityOverRegisteredAndPrewarmedInvokers(bool aot)
    {
        HandlerInvokerRegistry.RegisterInvoker<Handler<int>, First, string>(static (_, _, context, _) => Task.FromResult("registered"));
        HandlerInvoker.PreWarmGeneratedInvokerCache([new HandlerRegistryEntry(typeof(First), typeof(Handler<int>), true, typeof(string))]);
        HandlerInvoker.FreezeCache();
        HandlerInvokerRegistry.FreezeCache();
        var handler = new Handler<int>("actual");
        (await Create(aot).InvokeAsync(handler, new First(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None)).ShouldBe("actual:one");
        handler.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectUnsupportedMessageBeforeDomainWork(bool aot)
    {
        var handler = new Handler<int>("actual");
        await Should.ThrowAsync<InvalidOperationException>(() => Create(aot).InvokeAsync(handler, new Unsupported(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None));
        handler.Calls.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreserveCancellationAndFailureIdentity(bool aot)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var handler = new Handler<int>("actual");
        var invoker = Create(aot);
        var canceled = await Should.ThrowAsync<OperationCanceledException>(() => invoker.InvokeAsync(handler, new First(), new Excalibur.Dispatch.Messaging.MessageContext(), cancellation.Token));
        canceled.CancellationToken.ShouldBe(cancellation.Token);
        handler.Calls.ShouldBe(0);
        var failure = new InvalidOperationException("domain failure");
        handler.Failure = failure;
        var error = await Should.ThrowAsync<InvalidOperationException>(() => invoker.InvokeAsync(handler, new First(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None));
        error.ShouldBeSameAs(failure);
    }

    [Fact]
    public async Task StillRejectAnOrdinaryUnregisteredAotHandler()
    {
        await Should.ThrowAsync<InvalidOperationException>(() => new HandlerInvokerAot().InvokeAsync(new Ordinary(), new First(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task AwaitIncompleteCapabilityExactlyOnce(bool aot, bool valueTaskEntry, bool voidResult)
    {
        var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler((_, _) => new ValueTask<object?>(completion.Task));
        var invoker = Create(aot);
        var pending = valueTaskEntry
            ? ((IValueTaskHandlerInvoker)invoker).InvokeValueTaskAsync(handler, new First(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None).AsTask()
            : invoker.InvokeAsync(handler, new First(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None);
        pending.IsCompleted.ShouldBeFalse();
        handler.Calls.ShouldBe(1);
        var expected = voidResult ? null : "completed";
        completion.SetResult(expected);
        (await pending).ShouldBe(expected);
        handler.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeepNestedInvocationBoundToEachSuppliedInstance(bool aot)
    {
        var invoker = Create(aot);
        var inner = new DelegateHandler((_, _) => new ValueTask<object?>("inner"));
        var outer = new DelegateHandler(async (message, token) =>
            "outer(" + await invoker.InvokeAsync(inner, message, new Excalibur.Dispatch.Messaging.MessageContext(), token) + ")");
        (await invoker.InvokeAsync(outer, new First(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None)).ShouldBe("outer(inner)");
        outer.Calls.ShouldBe(1);
        inner.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreserveNullGuardsAtBothEntryPoints(bool aot)
    {
        var invoker = Create(aot);
        await Should.ThrowAsync<ArgumentNullException>(() => invoker.InvokeAsync(null!, new First(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None));
        await Should.ThrowAsync<ArgumentNullException>(() => invoker.InvokeAsync(new Ordinary(), null!, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None));
        var valueInvoker = (IValueTaskHandlerInvoker)invoker;
        await Should.ThrowAsync<ArgumentNullException>(() => valueInvoker.InvokeValueTaskAsync(null!, new First(), new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None).AsTask());
        await Should.ThrowAsync<ArgumentNullException>(() => valueInvoker.InvokeValueTaskAsync(new Ordinary(), null!, new Excalibur.Dispatch.Messaging.MessageContext(), CancellationToken.None).AsTask());
    }

    private static IHandlerInvoker Create(bool aot) => aot ? new HandlerInvokerAot() : new HandlerInvoker();
    private sealed class First : IDispatchAction<string>;
    private sealed class Second : IDispatchAction<string>;
    private sealed class Unsupported : IDispatchMessage;
    private sealed class Ordinary { public Task<string> HandleAsync(First message, CancellationToken token) => Task.FromResult("ordinary"); }

    private sealed class DelegateHandler(Func<IDispatchMessage, CancellationToken, ValueTask<object?>> invoke) : IInvocableHandler
    {
        internal int Calls { get; private set; }
        public ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken token)
        {
            Calls++;
            return invoke(message, token);
        }
    }

    private sealed class Handler<T>(string name) : IActionHandler<First, string>, IActionHandler<Second, string>, IInvocableHandler
    {
        internal int Calls { get; private set; }
        internal Exception? Failure { get; set; }
        public ValueTask<string> HandleAsync(First action, IMessageContext context, CancellationToken token) => new ValueTask<string>(Handle("one", token));
        public ValueTask<string> HandleAsync(Second action, IMessageContext context, CancellationToken token) => new ValueTask<string>(Handle("two", token));
        public async ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(message);
            return message switch
            {
                First first => await HandleAsync(first, new Excalibur.Dispatch.Messaging.MessageContext(), token),
                Second second => await HandleAsync(second, new Excalibur.Dispatch.Messaging.MessageContext(), token),
                _ => throw new InvalidOperationException("Unsupported message.")
            };
        }
        private Task<string> Handle(string suffix, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Failure is { } failure) { throw failure; }
            Calls++;
            return Task.FromResult(name + ":" + suffix);
        }
    }
}
