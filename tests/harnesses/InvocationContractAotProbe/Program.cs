// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Transport;

using InvocationContracts;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace InvocationContractProbe;

internal static class Program
{
    private static int _checks;
    private static int _missingConstructions;

    public static async Task Main()
    {
        Check(!RuntimeFeature.IsDynamicCodeSupported, "published native executable");
        var invoker = new HandlerInvokerAot();
        var context = new MessageContext();
        await invoker.InvokeAsync(new CrossAssemblyHandler(), new CrossAssemblyAction(), context, CancellationToken.None);
        Check(CrossAssemblyHandler.Calls == 1, "generated record in referenced assembly");
        var generated = new MultipleHandler();
        Check(Equals(await invoker.InvokeAsync(generated, new InheritedQuery(), context, CancellationToken.None), "inherited"), "inherited cross-assembly interface");
        Check(await invoker.InvokeAsync(generated, new NullableQuery(false), context, CancellationToken.None) is null, "generated nullable null");
        Check(Equals(await invoker.InvokeAsync(generated, new NullableQuery(true), context, CancellationToken.None), 19), "generated nullable value");
        await invoker.InvokeAsync(generated, new GeneratedEvent(), context, CancellationToken.None);
        await invoker.InvokeAsync(generated, new GeneratedDocument(), context, CancellationToken.None);
        Check(generated.EventCalls == 1 && generated.DocumentCalls == 1, "generated event ValueTask and document Task");

        await CheckManualAdapters(invoker, context);
        await CheckDispatchResultsAndFactory(context);
        await CheckErasedCustomBus(context);
        CheckActivation(context);
        await CheckLateSetter(context);
        CheckMissingPlan();
        Console.WriteLine($"PASS: {_checks} native invocation-contract checks");
    }

    private static async Task CheckManualAdapters(HandlerInvokerAot invoker, IMessageContext context)
    {
        HandlerInvokerRegistry.RegisterInvoker<ManualHandler, TaskAction>(static (handler, _, _, _) =>
        { handler.Calls++; return Task.CompletedTask; });
        HandlerInvokerRegistry.RegisterInvoker<ManualHandler, ValueTaskAction>(static (handler, _, _, _) =>
        { handler.Calls++; return ValueTask.CompletedTask; });
        HandlerInvokerRegistry.RegisterInvoker<ManualHandler, TaskResultAction, IAnswer>(static (handler, _, _, _) =>
        { handler.Calls++; return Task.FromResult<IAnswer>(handler.Answer); });
        HandlerInvokerRegistry.RegisterInvoker<ManualHandler, ValueTaskResultAction, int?>(static (handler, action, _, _) =>
        { handler.Calls++; return ValueTask.FromResult<int?>(action.HasValue ? 23 : null); });
        var handler = new ManualHandler();
        Check(await invoker.InvokeAsync(handler, new TaskAction(), context, CancellationToken.None) is null, "manual Task");
        Check(await invoker.InvokeAsync(handler, new ValueTaskAction(), context, CancellationToken.None) is null, "manual ValueTask");
        Check(ReferenceEquals(await invoker.InvokeAsync(handler, new TaskResultAction(), context, CancellationToken.None), handler.Answer), "manual Task<R> interface identity");
        Check(await invoker.InvokeAsync(handler, new ValueTaskResultAction(false), context, CancellationToken.None) is null, "manual ValueTask<R> nullable null");
        Check(Equals(await invoker.InvokeAsync(handler, new ValueTaskResultAction(true), context, CancellationToken.None), 23), "manual ValueTask<R> nullable value");
        Check(handler.Calls == 5, "manual adapters exactly once");
    }

    private static async Task CheckDispatchResultsAndFactory(IMessageContext context)
    {
        var answer = new Answer();
        HandlerInvokerRegistry.RegisterInvoker<ManualResponseHandler, ManualResponseAction, IAnswer>(
            (_, _, _, _) => Task.FromResult<IAnswer>(answer));
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<FactoryAction, IActionHandler<FactoryAction, IAnswer>, IAnswer>();
        var factories = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDispatch(static _ => { });
        services.AddActionHandler<ManualResponseAction, IAnswer, ManualResponseHandler>();
        services.AddActionHandler<CapabilityAction, IAnswer, CapabilityHandler>();
        services.AddTransient<SynthesizedHandler>();
        services.AddTransient<IActionHandler<SynthesizedAction, IAnswer>, SynthesizedHandler>();
        services.AddTransient<RawCapabilityHandler>();
        services.AddTransient<IActionHandler<RawCapabilityAction>, RawCapabilityHandler>();
        services.AddScoped<IActionHandler<FactoryAction, IAnswer>>(_ =>
        {
            factories++;
            return new FactoryHandler(answer);
        });
        using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        Check(factories == 0, "ordinary preflight does not activate scoped action factory");
        var typed = await dispatcher.DispatchAsync<ManualResponseAction, IAnswer>(new ManualResponseAction(), context, CancellationToken.None);
        Check(ReferenceEquals(typed.ReturnValue, answer), "manual Task<R> typed declared interface result");
        IDispatchMessage message = new ManualResponseAction();
        var erased = await dispatcher.DispatchAsync(message, context, CancellationToken.None);
        Check(ReferenceEquals(erased.UntypedReturnValue, answer), "manual Task<R> erased declared interface result");
        var capable = await dispatcher.DispatchAsync<CapabilityAction, IAnswer>(new CapabilityAction(), context, CancellationToken.None);
        Check(ReferenceEquals(capable.ReturnValue, CapabilityHandler.Answer), "actual capability precedes generated typed adapter");
        var synthesized = await dispatcher.DispatchAsync<SynthesizedAction, IAnswer>(new SynthesizedAction(), context, CancellationToken.None);
        Check(ReferenceEquals(synthesized.ReturnValue, CapabilityHandler.Answer), "capability-only metadata with prebound declared result");
        var raw = await dispatcher.DispatchAsync(new RawCapabilityAction(), context, CancellationToken.None);
        Check(ReferenceEquals(raw.UntypedReturnValue, CapabilityHandler.Answer), "no typed contract preserves capability raw value");
        using var scope = provider.CreateScope();
        var scopedContext = new MessageContext { RequestServices = scope.ServiceProvider };
        var factory = await dispatcher.DispatchAsync<FactoryAction, IAnswer>(new FactoryAction(), scopedContext, CancellationToken.None);
        Check(ReferenceEquals(factory.ReturnValue, answer) && factories == 1, "explicit service-interface bridge preserves scoped factory");
        Check(FactoryHandler.ContextWasBound, "factory actual capability receives context");
    }

    private static void CheckActivation(IMessageContext context)
    {
        using var provider = new ServiceCollection().AddTransient<PrivatePropertyHandler>()
            .AddTransient<InheritedPropertyHandler>().AddTransient<ReadOnlyShadowHandler>().BuildServiceProvider();
        IHandlerActivator[] activators = [new HandlerActivator(), new AotHandlerActivator()];
        foreach (var activator in activators)
        {
            var privateProperty = (PrivatePropertyHandler)activator.ActivateHandler(typeof(PrivatePropertyHandler), context, provider);
            Check(ReferenceEquals(privateProperty.Context, context), "private setter without dynamic code: " + activator.GetType().Name);
            var inherited = (InheritedPropertyHandler)activator.ActivateHandler(typeof(InheritedPropertyHandler), context, provider);
            Check(ReferenceEquals(inherited.Context, context), "inherited private setter: " + activator.GetType().Name);
            var shadow = (ReadOnlyShadowHandler)activator.ActivateHandler(typeof(ReadOnlyShadowHandler), context, provider);
            Check(shadow.Context is null && ((PropertyBase)shadow).Context is null,
                "readonly shadow does not expose hidden base setter: " + activator.GetType().Name);
        }

        HandlerActivatorRegistry.RegisterContextSetter<PrivatePropertyHandler>(static (handler, value) => handler.SetRegistered(value));
        foreach (var activator in activators)
        {
            var privateProperty = (PrivatePropertyHandler)activator.ActivateHandler(typeof(PrivatePropertyHandler), context, provider);
            Check(ReferenceEquals(privateProperty.Registered, context) && privateProperty.Context is null,
                "late registered setter wins cached property fallback: " + activator.GetType().Name);
        }
    }

    private static async Task CheckErasedCustomBus(IMessageContext context)
    {
        ResultFactoryRegistry.RegisterFactory<IErasedResult>();
        var response = new DerivedErasedResult();
        var bus = new ErasedResultBus(response);
        var final = new FinalDispatchHandler(new ErasedBusProvider(bus), NullLogger<FinalDispatchHandler>.Instance,
            retryPolicy: null, new Dictionary<string, MessageBusOptions>());
        // The private derived query has no generated/manual handler plan. Only its base in the
        // referenced assembly declares the response interface. Do not use a closed typed dispatch here.
        IDispatchMessage query = new DerivedErasedQuery();
        var result = await final.HandleAsync(query, context, CancellationToken.None);
        Check(result.Succeeded && result is IMessageResult<IErasedResult>, "erased custom bus retains cross-assembly declared interface contract");
        Check(ReferenceEquals(result.UntypedReturnValue, response)
            && ReferenceEquals(((IMessageResult<IErasedResult>)result).ReturnValue, response), "erased custom bus preserves subclass reference identity");
        IDispatchMessage command = new ErasedCommand();
        var noResponse = await final.HandleAsync(command, context, CancellationToken.None);
        Check(noResponse.Succeeded && noResponse.UntypedReturnValue is null, "erased custom bus no-response action control");
        Check(bus.Calls == 2, "erased custom bus invoked exactly once per action");
    }

    private static async Task CheckLateSetter(IMessageContext context)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDispatch(static _ => { });
        services.AddActionHandler<LateAction, LateHandler>();
        using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        await dispatcher.DispatchAsync(new LateAction(), context, CancellationToken.None);
        Check(!LateHandler.WasBound, "warm slot without setter");
        HandlerActivatorRegistry.RegisterContextSetter<LateHandler>(static (handler, value) => handler.Bound = value);
        await dispatcher.DispatchAsync(new LateAction(), context, CancellationToken.None);
        Check(LateHandler.WasBound, "cached dispatcher observes late setter");
    }

    private static void CheckMissingPlan()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDispatch(static _ => { });
        services.AddTransient<MissingHandler>();
        services.AddTransient<IActionHandler<MissingAction>, MissingHandler>();
        using var provider = services.BuildServiceProvider();
        try
        {
            _ = provider.GetRequiredService<IDispatcher>();
            throw new InvalidOperationException("Missing invocation plan was accepted");
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains(nameof(MissingHandler), StringComparison.Ordinal)
            && exception.Message.Contains(nameof(MissingAction), StringComparison.Ordinal))
        {
            Check(_missingConstructions == 0, "missing plan fails before handler construction with both names");
        }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + name);
        _checks++;
    }

    private sealed class ManualHandler
    {
        public int Calls;
        public IAnswer Answer { get; } = new Answer();
    }
    private sealed class ManualResponseHandler : IActionHandler<ManualResponseAction, IAnswer>
    {
        public ManualResponseHandler() { }
        public ValueTask<IAnswer> HandleAsync(ManualResponseAction action, IMessageContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Generated adapter displaced explicit manual registration");
    }
    private sealed class FactoryHandler(IAnswer answer) : IActionHandler<FactoryAction, IAnswer>, IInvocableHandler, IMessageContextAware
    {
        private IMessageContext? _context;
        public static bool ContextWasBound;
        public void SetContext(IMessageContext context) => _context = context;
        public ValueTask<IAnswer> HandleAsync(FactoryAction action, IMessageContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Capability precedence lost");
        public ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
        {
            ContextWasBound = ReferenceEquals(context, _context);
            return ValueTask.FromResult<object?>(answer);
        }
    }
    private sealed class MissingAction : IDispatchAction;
    private sealed class DerivedErasedQuery : ErasedQueryBase;
    private sealed class DerivedErasedResult : ErasedResultBase;
    private sealed class ErasedCommand : IDispatchAction;

    private sealed class ErasedResultBus(IErasedResult response) : IMessageBus
    {
        internal int Calls { get; private set; }

        public ValueTask<IMessageResult> PublishAsync(IDispatchAction action, IMessageContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult<IMessageResult>(action is ErasedCommand
                ? MessageResult.Success()
                : MessageResult.Success<object?>(response));
        }

        public ValueTask<IMessageResult> PublishAsync(IDispatchEvent evt, IMessageContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected event");

        public ValueTask<IMessageResult> PublishAsync(IDispatchDocument doc, IMessageContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected document");
    }

    private sealed class ErasedBusProvider(IMessageBus bus) : IMessageBusProvider
    {
        public IMessageBus? GetMessageBus(string name) => name.Equals("local", StringComparison.OrdinalIgnoreCase) ? bus : null;
        public IEnumerable<IMessageBus> GetAllMessageBuses() => [bus];
        public IEnumerable<string> GetAllMessageBusNames() => ["local"];
        public IMessageBus? GetRemoteMessageBus(string name) => null;
        public bool TryGet(string name, out IMessageBus? result)
        {
            result = GetMessageBus(name);
            return result is not null;
        }
    }
    private sealed class SynthesizedHandler : IActionHandler<SynthesizedAction, IAnswer>, IInvocableHandler
    {
        public SynthesizedHandler() { }
        public ValueTask<IAnswer> HandleAsync(SynthesizedAction action, IMessageContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Capability precedence lost");
        public ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult<object?>(CapabilityHandler.Answer);
    }
    private sealed class RawCapabilityHandler : IActionHandler<RawCapabilityAction>, IInvocableHandler
    {
        public RawCapabilityHandler() { }
        public ValueTask HandleAsync(RawCapabilityAction action, IMessageContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Capability precedence lost");
        public ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult<object?>(CapabilityHandler.Answer);
    }
    private sealed class MissingHandler : IActionHandler<MissingAction>
    {
        public MissingHandler() => _missingConstructions++;
        public ValueTask HandleAsync(MissingAction action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}

public sealed record MultipleHandler : InheritedHandler, IActionHandler<NullableQuery, int?>, IEventHandler<GeneratedEvent>, IDocumentHandler<GeneratedDocument>
{
    public int EventCalls { get; private set; }
    public int DocumentCalls { get; private set; }
    public ValueTask<int?> HandleAsync(NullableQuery message, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult<int?>(message.HasValue ? 19 : null);
    public ValueTask HandleAsync(GeneratedEvent message, IMessageContext context, CancellationToken cancellationToken)
    { EventCalls++; return ValueTask.CompletedTask; }
    public Task HandleAsync(GeneratedDocument message, IMessageContext context, CancellationToken cancellationToken)
    { DocumentCalls++; return Task.CompletedTask; }
}

public interface IAnswer;
public sealed class Answer : IAnswer;
public sealed record TaskAction : IDispatchAction;
public sealed record ValueTaskAction : IDispatchAction;
public sealed record TaskResultAction : IDispatchAction<IAnswer>;
public sealed record ValueTaskResultAction(bool HasValue) : IDispatchAction<int?>;
public sealed record ManualResponseAction : IDispatchAction<IAnswer>;
public sealed record FactoryAction : IDispatchAction<IAnswer>;
public sealed record CapabilityAction : IDispatchAction<IAnswer>;
public sealed record SynthesizedAction : IDispatchAction<IAnswer>;
public sealed record RawCapabilityAction : IDispatchAction;
public sealed class CapabilityHandler : IActionHandler<CapabilityAction, IAnswer>, IInvocableHandler
{
    public static IAnswer Answer { get; } = new Answer();
    public ValueTask<IAnswer> HandleAsync(CapabilityAction action, IMessageContext context, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Capability precedence lost");
    public ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult<object?>(Answer);
}
public sealed class PrivatePropertyHandler
{
    public IMessageContext? Context { get; private set; }
    public IMessageContext? Registered { get; private set; }
    public void SetRegistered(IMessageContext context) => Registered = context;
}
public class PropertyBase
{
    public IMessageContext? Context { get; private set; }
}
public sealed class InheritedPropertyHandler : PropertyBase;
public sealed class ReadOnlyShadowHandler : PropertyBase
{
    public new IMessageContext? Context => null;
}
public sealed record LateAction : IDispatchAction;
public sealed class LateHandler : IActionHandler<LateAction>
{
    internal IMessageContext? Bound;
    public static bool WasBound { get; private set; }
    public ValueTask HandleAsync(LateAction action, IMessageContext context, CancellationToken cancellationToken)
    { WasBound = ReferenceEquals(Bound, context); return ValueTask.CompletedTask; }
}
