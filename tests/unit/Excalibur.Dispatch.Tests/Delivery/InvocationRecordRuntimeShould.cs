// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Threading.Tasks.Sources;

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Routing;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.Logging.Abstractions;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "Concurrency")]
public sealed class InvocationRecordRuntimeShould
{
    [Fact]
    public async Task KeepTheRecordCapturedBeforeScopedFactoryActivation()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        HandlerInvokerRegistry.RegisterInvoker<IActionHandler<PausedQuery, int>, PausedQuery, int>(
            static (_, _, _, _) => new ValueTask<int>(11));
        using var provider = Build(services => services.AddScoped<IActionHandler<PausedQuery, int>>(_ =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
            {
                throw new TimeoutException("The replacement test did not release activation.");
            }
            return new PausedHandler();
        }));
        using var scope = provider.CreateScope();
        var context = new MessageContext { RequestServices = scope.ServiceProvider };
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        var dispatch = Task.Run(async () => await dispatcher.DispatchAsync<PausedQuery, int>(new(), context, CancellationToken.None));
        try
        {
            entered.Wait(TimeSpan.FromSeconds(15)).ShouldBeTrue();
            HandlerInvokerRegistry.RegisterInvoker<IActionHandler<PausedQuery, int>, PausedQuery, int>(
                static (_, _, _, _) => new ValueTask<int>(22));
        }
        finally
        {
            release.Set();
        }
        (await dispatch).ReturnValue.ShouldBe(11);
        (await dispatcher.DispatchAsync<PausedQuery, int>(new(), context, CancellationToken.None)).ReturnValue.ShouldBe(22);
        context.RequestServices.ShouldBeSameAs(scope.ServiceProvider);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WrapAnAwaitedResponseWithItsCapturedContract(bool routed)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new ObservedContract();
        var second = new ObservedContract();
        var key = new InvocationKey(typeof(AwaitedHandler), typeof(AwaitedQuery));
        var descriptor = new InvocationDescriptor(InvocationOrigin.Manual, key, null, InvocationAdapterKind.ValueTaskResponse, typeof(int));
        HandlerInvokerRegistry.PublishManual(new InvocationRecord(key, 0, descriptor, (_, _, _, _) =>
        {
            entered.SetResult();
            return new ValueTask<object?>(release.Task);
        }, first));
        using var provider = Build(services => services.AddTransient<IActionHandler<AwaitedQuery, int>, AwaitedHandler>());
        var context = new MessageContext();
        if (routed)
        {
            context.CachedRoutingDecision = RoutingDecision.Local;
        }
        var pending = provider.GetRequiredService<FinalDispatchHandler>().HandleAsync(new AwaitedQuery(), context, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        HandlerInvokerRegistry.PublishManual(new InvocationRecord(key, 0, descriptor,
            static (_, _, _, _) => new ValueTask<object?>(99), second));
        release.SetResult(7);
        var result = await pending;
        result.ShouldBeAssignableTo<IMessageResult<int>>().ReturnValue.ShouldBe(7);
        first.Wrapped.ShouldBe(1);
        second.Wrapped.ShouldBe(0);
    }

    [Fact]
    public async Task StartAFreshSingleUseValueTaskForEachNextWithTheSameRecord()
    {
        var calls = 0;
        HandlerInvokerRegistry.RegisterInvoker<RepeatedHandler, RepeatedQuery, int>((_, _, _, _) =>
            new ValueTask<int>(new SingleUseSource(Interlocked.Increment(ref calls)), 0));
        using var provider = Build(services =>
        {
            services.AddTransient<IActionHandler<RepeatedQuery, int>, RepeatedHandler>();
            services.AddDispatchBehavior<RepeatedQuery, int, RepeatBehavior>();
        });
        var result = await provider.GetRequiredService<IDispatcher>()
            .DispatchAsync<RepeatedQuery, int>(new(), new MessageContext(), CancellationToken.None);
        result.ReturnValue.ShouldBe(3);
        calls.ShouldBe(2);
        (await provider.GetRequiredService<IDispatcher>()
            .DispatchAsync<RepeatedQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(200);
    }

    [Fact]
    public async Task ShortCircuitWithoutActivatingOrInvokingTheHandler()
    {
        var calls = 0;
        HandlerInvokerRegistry.RegisterInvoker<ShortHandler, ShortQuery, int>((_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return new ValueTask<int>(1);
        });
        ShortHandler.Activations = 0;
        using var provider = Build(services =>
        {
            services.AddTransient<IActionHandler<ShortQuery, int>, ShortHandler>();
            services.AddDispatchBehavior<ShortQuery, int, ShortBehavior>();
        });
        var result = await provider.GetRequiredService<IDispatcher>()
            .DispatchAsync<ShortQuery, int>(new(), new MessageContext(), CancellationToken.None);
        result.ReturnValue.ShouldBe(42);
        calls.ShouldBe(0);
        ShortHandler.Activations.ShouldBe(0);
    }

    [Fact]
    public async Task HonorActualFactoryCapabilityAndOriginalScopeOnTypedAndErasedPaths()
    {
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<CapabilityQuery, IActionHandler<CapabilityQuery, int>, int>();
        using var provider = Build(services =>
        {
            services.AddScoped<ScopeMarker>();
            services.AddScoped<IActionHandler<CapabilityQuery, int>>(sp => new CapabilityHandler(sp.GetRequiredService<ScopeMarker>()));
        });
        using var scope = provider.CreateScope();
        var marker = scope.ServiceProvider.GetRequiredService<ScopeMarker>();
        var context = new MessageContext { RequestServices = scope.ServiceProvider };
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        (await dispatcher.DispatchAsync<CapabilityQuery, int>(new(), context, CancellationToken.None)).ReturnValue.ShouldBe(31);
        (await dispatcher.DispatchAsync(new CapabilityQuery(), context, CancellationToken.None)).UntypedReturnValue.ShouldBe(31);
        marker.Calls.ShouldBe(2);
        marker.Context.ShouldBeSameAs(context);
        marker.Services.ShouldBeSameAs(scope.ServiceProvider);
    }

    [Fact]
    public async Task ObserveManualReplacementThroughAnAlreadyCachedUltraLocalSlot()
    {
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<ReplacementQuery, ReplacementHandler, int>();
        using var provider = Build(services => services.AddSingleton<IActionHandler<ReplacementQuery, int>, ReplacementHandler>());
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        (await dispatcher.DispatchAsync<ReplacementQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(1);
        HandlerInvokerRegistry.RegisterInvoker<ReplacementHandler, ReplacementQuery, int>(static (_, _, _, _) => new ValueTask<int>(2));
        (await dispatcher.DispatchAsync<ReplacementQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(2);
        (await dispatcher.DispatchAsync(new ReplacementQuery(), new MessageContext(), CancellationToken.None)).UntypedReturnValue.ShouldBe(2);
    }

    [Fact]
    public async Task SupportManualResponseWithoutAGenericActionInterface()
    {
        HandlerInvokerRegistry.RegisterInvoker<PlainHandler, PlainAction, int>(static (_, _, _, _) => new ValueTask<int>(17));
        var registry = new HandlerRegistry();
        registry.Register(typeof(PlainAction), typeof(PlainHandler), expectsResponse: true, typeof(int));
        using var provider = Build(services =>
        {
            services.AddTransient<PlainHandler>();
            services.AddSingleton<IHandlerRegistry>(registry);
        });
        var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync(new PlainAction(), new MessageContext(), CancellationToken.None);
        result.ShouldBeAssignableTo<IMessageResult<int>>().ReturnValue.ShouldBe(17);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreserveDeclaredInterfaceAndNullOrNullableResponses(bool routed)
    {
        var dog = new Dog();
        HandlerInvokerRegistry.RegisterInvoker<AnimalHandler, AnimalQuery, IAnimal>( (_, _, _, _) => new ValueTask<IAnimal>(dog));
        HandlerInvokerRegistry.RegisterInvoker<NullHandler, NullQuery, string?>(static (_, _, _, _) => new ValueTask<string?>((string?)null));
        HandlerInvokerRegistry.RegisterInvoker<NullableHandler, NullableQuery, int?>(static (_, _, _, _) => new ValueTask<int?>((int?)null));
        using var provider = Build(services =>
        {
            services.AddTransient<IActionHandler<AnimalQuery, IAnimal>, AnimalHandler>();
            services.AddTransient<IActionHandler<NullQuery, string?>, NullHandler>();
            services.AddTransient<IActionHandler<NullableQuery, int?>, NullableHandler>();
        });
        var final = provider.GetRequiredService<FinalDispatchHandler>();
        var context = new MessageContext();
        if (routed) context.CachedRoutingDecision = RoutingDecision.Local;
        (await final.HandleAsync(new AnimalQuery(), context, CancellationToken.None))
            .ShouldBeAssignableTo<IMessageResult<IAnimal>>().ReturnValue.ShouldBeSameAs(dog);
        (await final.HandleAsync(new NullQuery(), context, CancellationToken.None))
            .ShouldBeAssignableTo<IMessageResult<string?>>().ReturnValue.ShouldBeNull();
        (await final.HandleAsync(new NullableQuery(), context, CancellationToken.None))
            .ShouldBeAssignableTo<IMessageResult<int?>>().ReturnValue.ShouldBeNull();
    }

    [Fact]
    public async Task KeepCustomBehaviorMetadataProviderScopedAndAdoptALaterCanonicalRecord()
    {
        ResultFactoryRegistry.RegisterFactory<int>();
        var registry = new HandlerRegistry();
        registry.Register(typeof(CustomQuery), typeof(CustomHandler), expectsResponse: true, typeof(int));
        registry.Register(typeof(CustomShortQuery), typeof(CustomHandler), expectsResponse: true, typeof(int));
        var custom = new CustomInvoker();
        using var provider = Build(services =>
        {
            services.AddTransient<CustomHandler>();
            services.AddSingleton<IHandlerRegistry>(registry);
            services.AddSingleton<IHandlerInvoker>(custom);
            services.AddDispatchBehavior<CustomQuery, int, CustomRepeatBehavior>();
            services.AddDispatchBehavior<CustomShortQuery, int, CustomShortBehavior>();
        });
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        (await dispatcher.DispatchAsync<CustomQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(6);
        custom.Calls.ShouldBe(2);
        (await dispatcher.DispatchAsync<CustomShortQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(42);
        custom.Calls.ShouldBe(2);
        HandlerInvokerRegistry.TryGetCell(new InvocationKey(typeof(CustomHandler), typeof(CustomQuery)), out _).ShouldBeFalse();
        HandlerInvokerRegistry.RegisterInvoker<CustomHandler, CustomQuery, int>(static (_, _, _, _) => new ValueTask<int>(10));
        (await dispatcher.DispatchAsync<CustomQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(20);
        custom.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task RejectAnIncompatibleFirstCanonicalResponseBeforeBehaviorOrHandlerEffects()
    {
        ResultFactoryRegistry.RegisterFactory<int>();
        var registry = new HandlerRegistry();
        registry.Register(typeof(LateResponseQuery), typeof(LateResponseHandler), expectsResponse: true, typeof(int));
        var custom = new CustomInvoker();
        LateResponseHandler.Activations = 0;
        using var provider = Build(services =>
        {
            services.AddTransient<LateResponseHandler>();
            services.AddSingleton<IHandlerRegistry>(registry);
            services.AddSingleton<IHandlerInvoker>(custom);
            services.AddDispatchBehavior<LateResponseQuery, int, LateResponseBehavior>();
        });
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        (await dispatcher.DispatchAsync<LateResponseQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(3);
        var activations = LateResponseHandler.Activations;
        var behavior = provider.GetRequiredService<LateResponseBehavior>();
        behavior.Calls.ShouldBe(1);
        var canonicalCalls = 0;
        HandlerInvokerRegistry.RegisterInvoker<LateResponseHandler, LateResponseQuery, string>((_, _, _, _) =>
        {
            Interlocked.Increment(ref canonicalCalls);
            return new ValueTask<string>("incompatible");
        });
        var error = await Should.ThrowAsync<InvalidOperationException>(() => dispatcher
            .DispatchAsync<LateResponseQuery, int>(new(), new MessageContext(), CancellationToken.None).AsTask());
        error.Message.ShouldContain(typeof(int).ToString());
        error.Message.ShouldContain(typeof(string).ToString());
        canonicalCalls.ShouldBe(0);
        LateResponseHandler.Activations.ShouldBe(activations);
        behavior.Calls.ShouldBe(1);
        custom.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task RetryABehaviorFactoryAfterItsFirstFailureAndCacheOnlyItsSuccessfulResolution()
    {
        var invocations = 0;
        var resolutions = 0;
        HandlerInvokerRegistry.RegisterInvoker<RetryBehaviorHandler, RetryBehaviorQuery, int>((_, _, _, _) =>
        {
            Interlocked.Increment(ref invocations);
            return new ValueTask<int>(7);
        });
        using var provider = Build(services =>
        {
            services.AddTransient<IActionHandler<RetryBehaviorQuery, int>, RetryBehaviorHandler>();
            services.AddSingleton<RetryBehavior>(_ =>
            {
                if (Interlocked.Increment(ref resolutions) == 1)
                {
                    throw new InvalidOperationException("First behavior resolution failed.");
                }
                return new RetryBehavior();
            });
            services.AddDispatchBehavior<RetryBehaviorQuery, int, RetryBehavior>();
        });
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        await Should.ThrowAsync<InvalidOperationException>(() => dispatcher
            .DispatchAsync<RetryBehaviorQuery, int>(new(), new MessageContext(), CancellationToken.None).AsTask());
        resolutions.ShouldBe(1);
        invocations.ShouldBe(0);
        (await dispatcher.DispatchAsync<RetryBehaviorQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(7);
        (await dispatcher.DispatchAsync<RetryBehaviorQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(7);
        resolutions.ShouldBe(2);
        invocations.ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectATypedResponseMismatchBeforeBehaviorOrHandlerEffects(bool scoped)
    {
        var invocations = 0;
        MismatchedResponseHandler.Activations = 0;
        MismatchedResponseBehavior.Activations = 0;
        MismatchedResponseBehavior.Calls = 0;
        HandlerInvokerRegistry.RegisterInvoker<MismatchedResponseHandler, MismatchedResponseQuery, int>((_, _, _, _) =>
        {
            Interlocked.Increment(ref invocations);
            return new ValueTask<int>(1);
        });
        var registry = new HandlerRegistry();
        registry.Register(typeof(MismatchedResponseQuery), typeof(MismatchedResponseHandler), expectsResponse: true, typeof(int));
        using var provider = Build(services =>
        {
            if (scoped) services.AddScoped<MismatchedResponseHandler>();
            else services.AddSingleton<MismatchedResponseHandler>();
            services.AddSingleton<IHandlerRegistry>(registry);
            services.AddDispatchBehavior<MismatchedResponseQuery, int, MismatchedResponseBehavior>();
        });
        provider.GetRequiredService<LocalMessageBus>().TryGetDirectLocalSlot(typeof(MismatchedResponseQuery), out var response, out var requiresContext, out _).ShouldBeTrue();
        response.ShouldBeTrue();
        requiresContext.ShouldBe(scoped);
        var error = await Should.ThrowAsync<InvalidOperationException>(() => provider.GetRequiredService<IDispatcher>()
            .DispatchAsync<MismatchedResponseQuery, string>(new(), new MessageContext(), CancellationToken.None).AsTask());
        error.Message.ShouldContain(typeof(int).ToString());
        error.Message.ShouldContain(typeof(string).ToString());
        invocations.ShouldBe(0);
        MismatchedResponseHandler.Activations.ShouldBe(0);
        MismatchedResponseBehavior.Activations.ShouldBe(0);
        MismatchedResponseBehavior.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task CaptureBeforeActivatingABehaviorWhoseConstructorPublishesAReplacement()
    {
        HandlerInvokerRegistry.RegisterInvoker<BehaviorActivationHandler, BehaviorActivationQuery, int>(static (_, _, _, _) => new ValueTask<int>(1));
        using var provider = Build(services =>
        {
            services.AddTransient<IActionHandler<BehaviorActivationQuery, int>, BehaviorActivationHandler>();
            services.AddDispatchBehavior<BehaviorActivationQuery, int, PublishingConstructorBehavior>();
        });
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        (await dispatcher.DispatchAsync<BehaviorActivationQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(1);
        (await dispatcher.DispatchAsync<BehaviorActivationQuery, int>(new(), new MessageContext(), CancellationToken.None)).ReturnValue.ShouldBe(2);
    }

    [Fact]
    public async Task PreserveCapabilityDocumentRawIdentityAndOrdinaryNullSuccess()
    {
        var payload = new object();
        var registry = new HandlerRegistry();
        registry.Register(typeof(CapabilityDocument), typeof(DocumentCapability), expectsResponse: false);
        var handler = new DocumentCapability(payload);
        using var provider = Build(services =>
        {
            services.AddSingleton(handler);
            services.AddSingleton<IHandlerRegistry>(registry);
        });
        var bus = provider.GetRequiredService<LocalMessageBus>();
        (await bus.PublishAsync(new CapabilityDocument(), new MessageContext(), CancellationToken.None)).UntypedReturnValue.ShouldBeSameAs(payload);
        (await provider.GetRequiredService<FinalDispatchHandler>().HandleAsync(new CapabilityDocument(), new MessageContext(), CancellationToken.None))
            .UntypedReturnValue.ShouldBeSameAs(payload);
        handler.Payload = null;
        var result = await bus.PublishAsync(new CapabilityDocument(), new MessageContext(), CancellationToken.None);
        result.Succeeded.ShouldBeTrue();
        result.UntypedReturnValue.ShouldBeNull();
    }

    [Fact]
    public async Task PreserveAnExplicitDocumentResponseUnderItsDeclaredInterface()
    {
        var payload = new Dog();
        HandlerInvokerRegistry.RegisterInvoker<ManualDocumentHandler, ManualDocument, IAnimal>((_, _, _, _) => new ValueTask<IAnimal>(payload));
        var registry = new HandlerRegistry();
        registry.Register(typeof(ManualDocument), typeof(ManualDocumentHandler), expectsResponse: true, typeof(IAnimal));
        using var provider = Build(services =>
        {
            services.AddTransient<ManualDocumentHandler>();
            services.AddSingleton<IHandlerRegistry>(registry);
        });
        var bus = provider.GetRequiredService<LocalMessageBus>();
        (await bus.PublishAsync(new ManualDocument(), new MessageContext(), CancellationToken.None))
            .ShouldBeAssignableTo<IMessageResult<IAnimal>>().ReturnValue.ShouldBeSameAs(payload);
        (await provider.GetRequiredService<FinalDispatchHandler>().HandleAsync(new ManualDocument(), new MessageContext(), CancellationToken.None))
            .ShouldBeAssignableTo<IMessageResult<IAnimal>>().ReturnValue.ShouldBeSameAs(payload);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PreserveAnAwaitedNullDocumentResponseUnderItsDeclaredInterface(bool throughFinal, bool routed)
    {
        var completion = new TaskCompletionSource<IAnimal?>(TaskCreationOptions.RunContinuationsAsynchronously);
        HandlerInvokerRegistry.RegisterInvoker<NullInterfaceDocumentHandler, NullInterfaceDocument, IAnimal?>((_, _, _, _) => completion.Task);
        var registry = new HandlerRegistry();
        registry.Register(typeof(NullInterfaceDocument), typeof(NullInterfaceDocumentHandler), expectsResponse: true, typeof(IAnimal));
        using var provider = Build(services =>
        {
            services.AddTransient<NullInterfaceDocumentHandler>();
            services.AddSingleton<IHandlerRegistry>(registry);
        });
        var context = new MessageContext();
        if (routed) context.CachedRoutingDecision = RoutingDecision.Local;
        var pending = throughFinal
            ? provider.GetRequiredService<FinalDispatchHandler>().HandleAsync(new NullInterfaceDocument(), context, CancellationToken.None)
            : provider.GetRequiredService<LocalMessageBus>().PublishAsync(new NullInterfaceDocument(), context, CancellationToken.None);
        pending.IsCompleted.ShouldBeFalse();
        completion.SetResult(null);
        (await pending).ShouldBeAssignableTo<IMessageResult<IAnimal>>().ReturnValue.ShouldBeNull();
    }

    [Fact]
    public async Task ConsumeThePublicDocumentTaskOnceAndPropagateFaultsAndCancellation()
    {
        var source = new SingleUseObjectSource();
        var key = new InvocationKey(typeof(VoidDocumentHandler), typeof(VoidDocument));
        HandlerInvokerRegistry.PublishManual(new InvocationRecord(key, 0,
            new InvocationDescriptor(InvocationOrigin.Manual, key, null, InvocationAdapterKind.ValueTask, null),
            (_, _, _, _) => new ValueTask<object?>(source, 0), InvocationResultContract.NoResponse));
        var registry = new HandlerRegistry();
        registry.Register(typeof(VoidDocument), typeof(VoidDocumentHandler), expectsResponse: false);
        using var provider = Build(services =>
        {
            services.AddTransient<VoidDocumentHandler>();
            services.AddSingleton<IHandlerRegistry>(registry);
        });
        var bus = provider.GetRequiredService<LocalMessageBus>();
        await bus.SendDocumentAsync(new VoidDocument(), new MessageContext(), CancellationToken.None);
        source.Consumed.ShouldBe(1);
        HandlerInvokerRegistry.RegisterInvoker<VoidDocumentHandler, VoidDocument>(static (_, _, _, _) => ValueTask.FromException(new InvalidOperationException("document failure")));
        await Should.ThrowAsync<InvalidOperationException>(() => bus.SendDocumentAsync(new VoidDocument(), new MessageContext(), CancellationToken.None));
        HandlerInvokerRegistry.RegisterInvoker<VoidDocumentHandler, VoidDocument>(static (_, _, _, token) => ValueTask.FromCanceled(token));
        await Should.ThrowAsync<OperationCanceledException>(() => bus.SendDocumentAsync(new VoidDocument(), new MessageContext(), new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task UseManualLocalContractsForStagedResponsesWithoutInvokingHandlersOrPublishingResultFactories()
    {
        ResultFactoryRegistry.GetContract(typeof(IStagedAnimal)).ShouldBeNull();
        var calls = 0;
        var animal = new StagedAnimal();
        HandlerInvokerRegistry.RegisterInvoker<ManualStageHandler, ManualStageQuery, IStagedAnimal>((_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return new ValueTask<IStagedAnimal>(animal);
        });
        HandlerInvokerRegistry.RegisterInvoker<ManualStageHandler, ManualStageAction, IStagedAnimal>((_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return new ValueTask<IStagedAnimal>(animal);
        });
        ResultFactoryRegistry.GetContract(typeof(IStagedAnimal)).ShouldBeNull();
        var registry = new HandlerRegistry();
        registry.Register(typeof(ManualStageQuery), typeof(ManualStageHandler), expectsResponse: true, typeof(IStagedAnimal));
        registry.Register(typeof(ManualStageAction), typeof(ManualStageHandler), expectsResponse: true, typeof(IStagedAnimal));
        ManualStageHandler.Activations = 0;
        using var provider = Build(services =>
        {
            services.AddTransient<ManualStageHandler>();
            services.AddSingleton<IHandlerRegistry>(registry);
        });
        var final = provider.GetRequiredService<FinalDispatchHandler>();
        foreach (var routed in new[] { false, true })
        {
            foreach (IDispatchAction message in new IDispatchAction[] { new ManualStageQuery(), new ManualStageAction() })
            {
                var context = new MessageContext();
                if (routed) context.CachedRoutingDecision = RoutingDecision.Local;
                context.SetCacheHit(animal);
                var result = await final.HandleAsync(message, context, CancellationToken.None);
                result.ShouldBeAssignableTo<IMessageResult<IStagedAnimal>>().ReturnValue.ShouldBeSameAs(animal);
                result.Disposition.ShouldBe(MessageDisposition.ServedFromCache);
            }
        }
        calls.ShouldBe(0);
        ManualStageHandler.Activations.ShouldBe(0);
        ResultFactoryRegistry.GetContract(typeof(IStagedAnimal)).ShouldBeNull();
    }

    [Fact]
    public async Task BindTheDeclaredCustomBusContractBeforePublishingAndPreserveSubclassIdentity()
    {
        ResultFactoryRegistry.GetContract(typeof(IRemoteResult)).ShouldBeNull();
        var payload = new RemoteResult();
        var bus = A.Fake<IMessageBus>();
        var calls = 0;
        A.CallTo(() => bus.PublishAsync(A<IDispatchAction>._, A<IMessageContext>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                Interlocked.Increment(ref calls);
                return new ValueTask<IMessageResult>(MessageResult.Success<object?>(payload));
            });
        var buses = A.Fake<IMessageBusProvider>();
        IMessageBus? resolved = bus;
        A.CallTo(() => buses.TryGet(A<string>._, out resolved)).Returns(true).AssignsOutAndRefParameters(bus);
        var final = new FinalDispatchHandler(buses, NullLogger<FinalDispatchHandler>.Instance, null, new Dictionary<string, MessageBusOptions>());
        foreach (var routed in new[] { false, true })
        {
            var context = new MessageContext();
            if (routed) context.CachedRoutingDecision = RoutingDecision.Local;
            (await final.HandleAsync(new RemoteQuery(), context, CancellationToken.None)).Succeeded.ShouldBeFalse();
        }
        calls.ShouldBe(0);
        ResultFactoryRegistry.RegisterFactory<IRemoteResult>();
        foreach (var routed in new[] { false, true })
        {
            var context = new MessageContext();
            if (routed) context.CachedRoutingDecision = RoutingDecision.Local;
            (await final.HandleAsync(new RemoteQuery(), context, CancellationToken.None))
                .ShouldBeAssignableTo<IMessageResult<IRemoteResult>>().ReturnValue.ShouldBeSameAs(payload);
        }
        calls.ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConsumeAGeneratedEventSourceThatCompletesBetweenStatusChecks(bool multipleHandlers)
    {
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<CompletingEvent, CompletingEventHandler>();
        PrecompiledDirectDispatchRegistry.RegisterEventHandler<CompletingEvent, FollowingEventHandler>();
        var source = new CompletingEventSource();
        var following = new FollowingEventHandler();
        using var provider = Build(services =>
        {
            services.AddSingleton(source);
            services.AddTransient<IEventHandler<CompletingEvent>, CompletingEventHandler>();
            if (multipleHandlers) services.AddSingleton<IEventHandler<CompletingEvent>>(following);
        });
        HandlerInvokerRegistry.GetRequiredCell(new InvocationKey(typeof(CompletingEventHandler), typeof(CompletingEvent)))
            .Read().TypedPlan.ShouldBeOfType<LocalMessageBus.EventHandlerAsyncInvoker>();
        (await provider.GetRequiredService<LocalMessageBus>()
            .PublishAsync(new CompletingEvent(), new MessageContext(), CancellationToken.None)).Succeeded.ShouldBeTrue();
        source.StatusReads.ShouldBeGreaterThanOrEqualTo(2);
        source.Consumed.ShouldBe(1);
        following.Calls.ShouldBe(multipleHandlers ? 1 : 0);
    }

    private static ServiceProvider Build(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        configure(services);
        services.AddDispatch(static _ => { });
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    internal sealed class PausedQuery : IDispatchAction<int>;
    internal sealed class PausedHandler : IActionHandler<PausedQuery, int>
    {
        public ValueTask<int> HandleAsync(PausedQuery message, IMessageContext context, CancellationToken token) => new(-1);
    }
    internal sealed class AwaitedQuery : IDispatchAction<int>;
    internal sealed class AwaitedHandler : IActionHandler<AwaitedQuery, int>
    {
        public ValueTask<int> HandleAsync(AwaitedQuery message, IMessageContext context, CancellationToken token) => new(-1);
    }
    internal sealed class RepeatedQuery : IDispatchAction<int>;
    internal sealed class RepeatedHandler : IActionHandler<RepeatedQuery, int>
    {
        public ValueTask<int> HandleAsync(RepeatedQuery message, IMessageContext context, CancellationToken token) => new(-1);
    }
    internal sealed class RepeatBehavior : IDispatchBehavior<RepeatedQuery, int>
    {
        public async ValueTask<int> HandleAsync(RepeatedQuery message, IMessageContext context, DispatchActionDelegate<RepeatedQuery, int> next, CancellationToken token)
        {
            var first = await next(message, context, token);
            HandlerInvokerRegistry.RegisterInvoker<RepeatedHandler, RepeatedQuery, int>(static (_, _, _, _) => new ValueTask<int>(100));
            return first + await next(message, context, token);
        }
    }
    internal sealed class ShortQuery : IDispatchAction<int>;
    internal sealed class ShortHandler : IActionHandler<ShortQuery, int>
    {
        internal static int Activations;
        public ShortHandler() => Interlocked.Increment(ref Activations);
        public ValueTask<int> HandleAsync(ShortQuery message, IMessageContext context, CancellationToken token) => new(-1);
    }
    internal sealed class ShortBehavior : IDispatchBehavior<ShortQuery, int>
    {
        public ValueTask<int> HandleAsync(ShortQuery message, IMessageContext context, DispatchActionDelegate<ShortQuery, int> next, CancellationToken token) => new(42);
    }
    internal sealed class CapabilityQuery : IDispatchAction<int>;
    internal sealed class ScopeMarker
    {
        internal int Calls;
        internal IMessageContext? Context;
        internal IServiceProvider? Services;
    }
    internal sealed class CapabilityHandler(ScopeMarker marker) : IActionHandler<CapabilityQuery, int>, IInvocableHandler
    {
        public ValueTask<int> HandleAsync(CapabilityQuery message, IMessageContext context, CancellationToken token) => throw new InvalidOperationException("Capability precedence was bypassed.");
        public ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken token)
        {
            marker.Calls++;
            marker.Context = context;
            marker.Services = context.RequestServices;
            return new(31);
        }
    }
    internal sealed class ReplacementQuery : IDispatchAction<int>;
    internal sealed class ReplacementHandler : IActionHandler<ReplacementQuery, int>
    {
        public ValueTask<int> HandleAsync(ReplacementQuery message, IMessageContext context, CancellationToken token) => new(1);
    }
    internal sealed class PlainAction : IDispatchAction;
    internal sealed class PlainHandler
    {
        public ValueTask HandleAsync(PlainAction message, IMessageContext context, CancellationToken token) => throw new InvalidOperationException("Manual plan was ignored.");
    }
    internal interface IAnimal;
    internal sealed class Dog : IAnimal;
    internal sealed class AnimalQuery : IDispatchAction<IAnimal>;
    internal sealed class AnimalHandler : IActionHandler<AnimalQuery, IAnimal>
    {
        public ValueTask<IAnimal> HandleAsync(AnimalQuery message, IMessageContext context, CancellationToken token) => throw new InvalidOperationException();
    }
    internal sealed class NullQuery : IDispatchAction<string?>;
    internal sealed class NullHandler : IActionHandler<NullQuery, string?>
    {
        public ValueTask<string?> HandleAsync(NullQuery message, IMessageContext context, CancellationToken token) => throw new InvalidOperationException();
    }
    internal sealed class NullableQuery : IDispatchAction<int?>;
    internal sealed class NullableHandler : IActionHandler<NullableQuery, int?>
    {
        public ValueTask<int?> HandleAsync(NullableQuery message, IMessageContext context, CancellationToken token) => throw new InvalidOperationException();
    }

    internal sealed class CustomQuery : IDispatchAction<int>;
    internal sealed class CustomShortQuery : IDispatchAction<int>;
    internal sealed class CustomHandler;
    internal sealed class CustomInvoker : IHandlerInvoker
    {
        internal int Calls;
        public Task<object?> InvokeAsync(object handler, IDispatchMessage message, IMessageContext context, CancellationToken token)
        {
            Calls++;
            return Task.FromResult<object?>(3);
        }
    }
    internal sealed class CustomRepeatBehavior : IDispatchBehavior<CustomQuery, int>
    {
        public async ValueTask<int> HandleAsync(CustomQuery message, IMessageContext context, DispatchActionDelegate<CustomQuery, int> next, CancellationToken token) =>
            await next(message, context, token) + await next(message, context, token);
    }
    internal sealed class CustomShortBehavior : IDispatchBehavior<CustomShortQuery, int>
    {
        public ValueTask<int> HandleAsync(CustomShortQuery message, IMessageContext context, DispatchActionDelegate<CustomShortQuery, int> next, CancellationToken token) => new(42);
    }

    internal sealed class LateResponseQuery : IDispatchAction<int>, IDispatchAction<string>;
    internal sealed class LateResponseHandler
    {
        internal static int Activations;
        public LateResponseHandler() => Interlocked.Increment(ref Activations);
        public object Identity { get; } = new();
    }
    internal sealed class LateResponseBehavior : IDispatchBehavior<LateResponseQuery, int>
    {
        internal int Calls;
        public ValueTask<int> HandleAsync(LateResponseQuery message, IMessageContext context, DispatchActionDelegate<LateResponseQuery, int> next, CancellationToken token)
        {
            Calls++;
            return next(message, context, token);
        }
    }

    internal sealed class RetryBehaviorQuery : IDispatchAction<int>;
    internal sealed class RetryBehaviorHandler : IActionHandler<RetryBehaviorQuery, int>
    {
        public ValueTask<int> HandleAsync(RetryBehaviorQuery message, IMessageContext context, CancellationToken token) => new(-1);
    }
    internal sealed class RetryBehavior : IDispatchBehavior<RetryBehaviorQuery, int>
    {
        public ValueTask<int> HandleAsync(RetryBehaviorQuery message, IMessageContext context, DispatchActionDelegate<RetryBehaviorQuery, int> next, CancellationToken token) => next(message, context, token);
    }
    internal sealed class MismatchedResponseQuery : IDispatchAction<int>, IDispatchAction<string>;
    internal sealed class MismatchedResponseHandler
    {
        internal static int Activations;
        public MismatchedResponseHandler() => Interlocked.Increment(ref Activations);
        public object Identity { get; } = new();
    }
    internal sealed class MismatchedResponseBehavior : IDispatchBehavior<MismatchedResponseQuery, int>
    {
        internal static int Activations;
        internal static int Calls;
        public MismatchedResponseBehavior() => Interlocked.Increment(ref Activations);
        public ValueTask<int> HandleAsync(MismatchedResponseQuery message, IMessageContext context, DispatchActionDelegate<MismatchedResponseQuery, int> next, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return next(message, context, token);
        }
    }

    internal sealed class BehaviorActivationQuery : IDispatchAction<int>;
    internal sealed class BehaviorActivationHandler : IActionHandler<BehaviorActivationQuery, int>
    {
        public ValueTask<int> HandleAsync(BehaviorActivationQuery message, IMessageContext context, CancellationToken token) => new(-1);
    }
    internal sealed class PublishingConstructorBehavior : IDispatchBehavior<BehaviorActivationQuery, int>
    {
        public PublishingConstructorBehavior() =>
            HandlerInvokerRegistry.RegisterInvoker<BehaviorActivationHandler, BehaviorActivationQuery, int>(static (_, _, _, _) => new ValueTask<int>(2));
        public ValueTask<int> HandleAsync(BehaviorActivationQuery message, IMessageContext context, DispatchActionDelegate<BehaviorActivationQuery, int> next, CancellationToken token) => next(message, context, token);
    }
    internal sealed class CapabilityDocument : IDispatchDocument;
    internal sealed class DocumentCapability(object? payload) : IInvocableHandler
    {
        internal object? Payload = payload;
        public ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken token) => new(Payload);
    }
    internal sealed class ManualDocument : IDispatchDocument;
    internal sealed class ManualDocumentHandler;
    internal sealed class NullInterfaceDocument : IDispatchDocument;
    internal sealed class NullInterfaceDocumentHandler;
    internal sealed class VoidDocument : IDispatchDocument;
    internal sealed class VoidDocumentHandler;
    private sealed class SingleUseObjectSource : IValueTaskSource<object?>
    {
        internal int Consumed;
        public object? GetResult(short token)
        {
            if (Interlocked.Increment(ref Consumed) != 1) throw new InvalidOperationException("ValueTask consumed twice.");
            return null;
        }
        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Succeeded;
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) => throw new NotSupportedException();
    }

    private interface IStagedAnimal;
    private sealed class StagedAnimal : IStagedAnimal;
    private sealed class ManualStageQuery : IDispatchAction<IStagedAnimal>;
    private sealed class ManualStageAction : IDispatchAction;
    private sealed class ManualStageHandler
    {
        internal static int Activations;
        public ManualStageHandler() => Interlocked.Increment(ref Activations);
        public object Identity { get; } = new();
    }

    private interface IRemoteResult;
    private sealed class RemoteResult : IRemoteResult;
    private sealed class RemoteQuery : IDispatchAction<IRemoteResult>;

    internal sealed class CompletingEvent : IDispatchEvent;
    internal sealed class CompletingEventHandler(CompletingEventSource source) : IEventHandler<CompletingEvent>
    {
        public ValueTask HandleAsync(CompletingEvent message, IMessageContext context, CancellationToken token) => new(source, 0);
    }
    internal sealed class FollowingEventHandler : IEventHandler<CompletingEvent>
    {
        internal int Calls;
        public ValueTask HandleAsync(CompletingEvent message, IMessageContext context, CancellationToken token)
        {
            Calls++;
            return ValueTask.CompletedTask;
        }
    }
    internal sealed class CompletingEventSource : IValueTaskSource
    {
        internal int StatusReads;
        internal int Consumed;
        public void GetResult(short token)
        {
            if (Interlocked.Increment(ref Consumed) != 1) throw new InvalidOperationException("ValueTask consumed twice.");
        }
        public ValueTaskSourceStatus GetStatus(short token) =>
            Interlocked.Increment(ref StatusReads) == 1 ? ValueTaskSourceStatus.Pending : ValueTaskSourceStatus.Succeeded;
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            throw new InvalidOperationException("The deterministic source completes before continuation registration.");
    }

    private sealed class SingleUseSource(int value) : IValueTaskSource<int>
    {
        private int _consumed;
        public int GetResult(short token)
        {
            if (Interlocked.Exchange(ref _consumed, 1) != 0) throw new InvalidOperationException("ValueTask consumed twice.");
            return value;
        }
        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Succeeded;
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) => throw new NotSupportedException();
    }

    private sealed class ObservedContract : InvocationResultContract
    {
        internal int Wrapped;
        internal override Type ResponseType => typeof(int);
        internal override IMessageResult CreateResult(object? value, RoutingDecision? routing, object? validation,
            IAuthorizationResult? authorization, MessageDisposition disposition)
        {
            Interlocked.Increment(ref Wrapped);
            return InvocationResultContract<int>.Instance.CreateResult(value, routing, validation, authorization, disposition);
        }
        internal override IMessageResult CreateLeanResult(object? value, MessageDisposition disposition)
        {
            Interlocked.Increment(ref Wrapped);
            return InvocationResultContract<int>.Instance.CreateLeanResult(value, disposition);
        }
        internal override HandlerSlot CreateResponseSlot(InvocationCell cell, HandlerRegistryEntry entry,
            IReadOnlyList<DispatchBehaviorRegistration> behaviors, LocalMessageBus bus, IServiceProvider services) =>
            bus.CreateResponseSlot<int>(cell, entry, behaviors, services);
    }
}
