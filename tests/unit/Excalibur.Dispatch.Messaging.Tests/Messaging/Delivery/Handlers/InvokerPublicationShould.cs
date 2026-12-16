// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Threading.Tasks.Sources;

using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery.Handlers;

[Collection("HandlerInvokerRegistry")]
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "Regression")]
public sealed class InvokerPublicationShould
{
    [Fact]
    public async Task ObserveLateFirstRegistrationAfterANegativeLookupAndFreeze()
    {
        var handler = new Handler<Late>();
        var message = new Message<Late>();
        var invoker = new HandlerInvoker();
        await Should.ThrowAsync<InvalidOperationException>(() => invoker.InvokeAsync(handler, message, new MessageContext(), CancellationToken.None));
        HandlerInvokerRegistry.FreezeCache();
        HandlerInvokerRegistry.RegisterInvoker<Handler<Late>, Message<Late>, int>(static (_, _, _, _) => ValueTask.FromResult(42));
        (await invoker.InvokeAsync(handler, message, new MessageContext(), CancellationToken.None)).ShouldBe(42);
        (await new HandlerInvokerAot().InvokeAsync(handler, message, new MessageContext(), CancellationToken.None)).ShouldBe(42);
    }

    [Fact]
    public async Task PublishOneWholeReplacementAndRetainAnInFlightRecord()
    {
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<Query<Replacement>, QueryHandler<Replacement>, int>();
        var key = new InvocationKey(typeof(QueryHandler<Replacement>), typeof(Query<Replacement>));
        var cell = HandlerInvokerRegistry.GetRequiredCell(key);
        var old = cell.Read();
        old.TypedPlan.ShouldNotBeNull();
        HandlerInvokerRegistry.FreezeCache();
        HandlerInvokerRegistry.RegisterInvoker<QueryHandler<Replacement>, Query<Replacement>, int>(static (_, _, _, _) => Task.FromResult(73));
        var current = cell.Read();
        current.Version.ShouldBeGreaterThan(old.Version);
        current.Descriptor.Origin.ShouldBe(InvocationOrigin.Manual);
        current.TypedPlan.ShouldBeNull();
        current.Results.ShouldBeSameAs(InvocationResultContract<int>.Instance);
        HandlerInvokerRegistry.GetRequiredCell(key).ShouldBeSameAs(cell);
        var handler = new QueryHandler<Replacement>();
        var message = new Query<Replacement>();
        (await old.Invoke(handler, message, new MessageContext(), CancellationToken.None)).ShouldBe(11);
        (await current.Invoke(handler, message, new MessageContext(), CancellationToken.None)).ShouldBe(73);
    }

    [Fact]
    public void MakeEquivalentGeneratedRegistrationANoOpAndKeepManualPrecedence()
    {
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<Query<Idempotent>, QueryHandler<Idempotent>, int>();
        var cell = HandlerInvokerRegistry.GetRequiredCell(new InvocationKey(typeof(QueryHandler<Idempotent>), typeof(Query<Idempotent>)));
        var generated = cell.Read();
        var generation = HandlerInvokerRegistry.RegistrationGeneration;
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<Query<Idempotent>, QueryHandler<Idempotent>, int>();
        cell.Read().ShouldBeSameAs(generated);
        HandlerInvokerRegistry.RegistrationGeneration.ShouldBe(generation);
        HandlerInvokerRegistry.RegisterInvoker<QueryHandler<Idempotent>, Query<Idempotent>, int>(static (_, _, _, _) => ValueTask.FromResult(19));
        var manual = cell.Read();
        generation = HandlerInvokerRegistry.RegistrationGeneration;
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<Query<Idempotent>, QueryHandler<Idempotent>, int>();
        cell.Read().ShouldBeSameAs(manual);
        HandlerInvokerRegistry.RegistrationGeneration.ShouldBe(generation);
    }

    [Fact]
    public async Task KeepManualFirstRegistrationAheadOfGeneratedInitialization()
    {
        HandlerInvokerRegistry.RegisterInvoker<QueryHandler<ManualFirst>, Query<ManualFirst>, int>(static (_, _, _, _) => ValueTask.FromResult(91));
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<Query<ManualFirst>, QueryHandler<ManualFirst>, int>();
        (await new HandlerInvoker().InvokeAsync(new QueryHandler<ManualFirst>(), new Query<ManualFirst>(), new MessageContext(), CancellationToken.None)).ShouldBe(91);
    }

    [Fact]
    public void DeduplicateClosedServiceInterfaceAdaptersWithoutContributorIdentity()
    {
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<Query<ServiceKey>, IActionHandler<Query<ServiceKey>, int>, int>();
        var key = new InvocationKey(typeof(IActionHandler<Query<ServiceKey>, int>), typeof(Query<ServiceKey>));
        var before = HandlerInvokerRegistry.GetRequiredCell(key).Read();
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<Query<ServiceKey>, IActionHandler<Query<ServiceKey>, int>, int>();
        HandlerInvokerRegistry.GetRequiredCell(key).Read().ShouldBeSameAs(before);
        before.Descriptor.HandlerInterface.ShouldBe(typeof(IActionHandler<Query<ServiceKey>, int>));
    }

    [Fact]
    public void RejectAConflictingResultBeforePrecedenceAndWithoutPublishingItsFactory()
    {
        HandlerInvokerRegistry.RegisterInvoker<Handler<Conflict>, Message<Conflict>, string>(static (_, _, _, _) => Task.FromResult("accepted"));
        var key = new InvocationKey(typeof(Handler<Conflict>), typeof(Message<Conflict>));
        var before = HandlerInvokerRegistry.GetRequiredCell(key).Read();
        var generation = HandlerInvokerRegistry.RegistrationGeneration;
        ResultFactoryRegistry.GetContract(typeof(RejectedResponse)).ShouldBeNull();
        var rejected = new InvocationRecord(key, 0,
            new InvocationDescriptor(InvocationOrigin.Generated, key, null, InvocationAdapterKind.TaskResponse, typeof(RejectedResponse)),
            static (_, _, _, _) => ValueTask.FromResult<object?>(new RejectedResponse()),
            InvocationResultContract<RejectedResponse>.Instance);
        Should.Throw<InvalidOperationException>(() => HandlerInvokerRegistry.PublishGenerated(rejected));
        Should.Throw<InvalidOperationException>(() => HandlerInvokerRegistry.RegisterInvoker<Handler<Conflict>, Message<Conflict>, RejectedResponse>(
            static (_, _, _, _) => Task.FromResult(new RejectedResponse())));
        HandlerInvokerRegistry.GetRequiredCell(key).Read().ShouldBeSameAs(before);
        HandlerInvokerRegistry.RegistrationGeneration.ShouldBe(generation);
        ResultFactoryRegistry.GetContract(typeof(RejectedResponse)).ShouldBeNull();
    }

    [Fact]
    public void RejectTheFirstManualResponseMismatchBeforeAnyPublication()
    {
        var error = Should.Throw<InvalidOperationException>(() =>
            HandlerInvokerRegistry.RegisterInvoker<Handler<Declared>, AnimalQuery, object>(static (_, _, _, _) => Task.FromResult<object>(new Dog())));
        error.Message.ShouldContain(nameof(IAnimal));
        error.Message.ShouldContain("System.Object");
        Should.Throw<InvalidOperationException>(() =>
            HandlerInvokerRegistry.RegisterInvoker<Handler<Declared>, AnimalQuery>(static (_, _, _, _) => Task.CompletedTask));
        HandlerInvokerRegistry.TryGetCell(new InvocationKey(typeof(Handler<Declared>), typeof(AnimalQuery)), out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SelectEitherExactDeclaredResponseWithTaskOrValueTask(bool valueTask, bool text)
    {
        if (text)
        {
            if (valueTask)
            {
                HandlerInvokerRegistry.RegisterInvoker<TwoFacedHandler<MultiStringValueTask>, TwoFaced<MultiStringValueTask>, string>(static (_, _, _, _) => ValueTask.FromResult("manual"));
                await VerifyTextSelection<MultiStringValueTask>();
            }
            else
            {
                HandlerInvokerRegistry.RegisterInvoker<TwoFacedHandler<MultiStringTask>, TwoFaced<MultiStringTask>, string>(static (_, _, _, _) => Task.FromResult("manual"));
                await VerifyTextSelection<MultiStringTask>();
            }
        }
        else if (valueTask)
        {
            HandlerInvokerRegistry.RegisterInvoker<TwoFacedHandler<MultiIntValueTask>, TwoFaced<MultiIntValueTask>, int>(static (_, _, _, _) => ValueTask.FromResult(37));
            await VerifyIntegerSelection<MultiIntValueTask>();
        }
        else
        {
            HandlerInvokerRegistry.RegisterInvoker<TwoFacedHandler<MultiIntTask>, TwoFaced<MultiIntTask>, int>(static (_, _, _, _) => Task.FromResult(37));
            await VerifyIntegerSelection<MultiIntTask>();
        }
    }

    [Fact]
    public void RejectResponseLessAndForeignManualAdaptersForMultipleDeclaredResponses()
    {
        Should.Throw<InvalidOperationException>(() => HandlerInvokerRegistry.RegisterInvoker<Handler<MultiRejected>, TwoFaced<MultiRejected>>(static (_, _, _, _) => Task.CompletedTask));
        Should.Throw<InvalidOperationException>(() => HandlerInvokerRegistry.RegisterInvoker<Handler<MultiRejected>, TwoFaced<MultiRejected>>(static (_, _, _, _) => ValueTask.CompletedTask));
        Should.Throw<InvalidOperationException>(() => HandlerInvokerRegistry.RegisterInvoker<Handler<MultiRejected>, TwoFaced<MultiRejected>, object>(static (_, _, _, _) => Task.FromResult<object>("wrong")));
        Should.Throw<InvalidOperationException>(() => HandlerInvokerRegistry.RegisterInvoker<Handler<MultiRejected>, TwoFaced<MultiRejected>, object>(static (_, _, _, _) => ValueTask.FromResult<object>(17)));
        HandlerInvokerRegistry.TryGetCell(new InvocationKey(typeof(Handler<MultiRejected>), typeof(TwoFaced<MultiRejected>)), out _).ShouldBeFalse();
    }

    [Fact]
    public void RejectChangingTheSelectedResponseEvenWhenBothContractsAreDeclared()
    {
        HandlerInvokerRegistry.RegisterInvoker<TwoFacedHandler<MultiConflict>, TwoFaced<MultiConflict>, string>(static (_, _, _, _) => Task.FromResult("first"));
        var key = new InvocationKey(typeof(TwoFacedHandler<MultiConflict>), typeof(TwoFaced<MultiConflict>));
        var before = HandlerInvokerRegistry.GetRequiredCell(key).Read();
        var generation = HandlerInvokerRegistry.RegistrationGeneration;
        Should.Throw<InvalidOperationException>(() => HandlerInvokerRegistry.RegisterInvoker<TwoFacedHandler<MultiConflict>, TwoFaced<MultiConflict>, int>(static (_, _, _, _) => ValueTask.FromResult(42)));
        Should.Throw<InvalidOperationException>(() => PrecompiledDirectDispatchRegistry.RegisterActionHandler<TwoFaced<MultiConflict>, TwoFacedHandler<MultiConflict>, int>());
        HandlerInvokerRegistry.GetRequiredCell(key).Read().ShouldBeSameAs(before);
        HandlerInvokerRegistry.RegistrationGeneration.ShouldBe(generation);
    }

    [Fact]
    public void RejectResponseLessActionPlansUniformlyBeforeAnyEffect()
    {
        var key = new InvocationKey(typeof(ResponseLessHandler<RejectedVoid>), typeof(ResponseLessAction<RejectedVoid>));
        var generation = HandlerInvokerRegistry.RegistrationGeneration;
        var generatedError = Should.Throw<InvalidOperationException>(() =>
            PrecompiledDirectDispatchRegistry.RegisterActionHandler<ResponseLessAction<RejectedVoid>, ResponseLessHandler<RejectedVoid>>());
        var taskError = Should.Throw<InvalidOperationException>(() =>
            HandlerInvokerRegistry.RegisterInvoker<ResponseLessHandler<RejectedVoid>, ResponseLessAction<RejectedVoid>>(static (h, m, c, ct) => h.HandleAsync(m, c, ct).AsTask()));
        var valueTaskError = Should.Throw<InvalidOperationException>(() =>
            HandlerInvokerRegistry.RegisterInvoker<ResponseLessHandler<RejectedVoid>, ResponseLessAction<RejectedVoid>>(static (h, m, c, ct) => h.HandleAsync(m, c, ct)));
        generatedError.Message.ShouldContain("System.Int32");
        taskError.Message.ShouldContain("System.Int32");
        valueTaskError.Message.ShouldContain("System.Int32");
        HandlerInvokerRegistry.TryGetCell(key, out _).ShouldBeFalse();
        HandlerInvokerRegistry.RegistrationGeneration.ShouldBe(generation);
        ResponseLessHandler<RejectedVoid>.Activations.ShouldBe(0);
        ResponseLessHandler<RejectedVoid>.Calls.ShouldBe(0);

        // Validation also precedes generated-vs-manual precedence for an existing valid response plan.
        HandlerInvokerRegistry.RegisterInvoker<ResponseLessHandler<RejectedVoid>, ResponseLessAction<RejectedVoid>, int>(static (_, _, _, _) => Task.FromResult(42));
        var accepted = HandlerInvokerRegistry.GetRequiredCell(key).Read();
        generation = HandlerInvokerRegistry.RegistrationGeneration;
        Should.Throw<InvalidOperationException>(() =>
            PrecompiledDirectDispatchRegistry.RegisterActionHandler<ResponseLessAction<RejectedVoid>, ResponseLessHandler<RejectedVoid>>());
        HandlerInvokerRegistry.GetRequiredCell(key).Read().ShouldBeSameAs(accepted);
        HandlerInvokerRegistry.RegistrationGeneration.ShouldBe(generation);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ContinueInvokingValidResponseLessActions(int adapter)
    {
        switch (adapter)
        {
            case 0:
                PrecompiledDirectDispatchRegistry.RegisterActionHandler<Command<GeneratedVoid>, CommandHandler<GeneratedVoid>>();
                await VerifyCommand<GeneratedVoid>();
                break;
            case 1:
                HandlerInvokerRegistry.RegisterInvoker<CommandHandler<TaskVoid>, Command<TaskVoid>>(static (h, m, c, ct) => h.HandleAsync(m, c, ct).AsTask());
                await VerifyCommand<TaskVoid>();
                break;
            default:
                HandlerInvokerRegistry.RegisterInvoker<CommandHandler<ValueTaskVoid>, Command<ValueTaskVoid>>(static (h, m, c, ct) => h.HandleAsync(m, c, ct));
                await VerifyCommand<ValueTaskVoid>();
                break;
        }
    }

    private static async Task VerifyCommand<T>()
    {
        var handler = new CommandHandler<T>();
        (await new HandlerInvokerAot().InvokeAsync(handler, new Command<T>(), new MessageContext(), CancellationToken.None)).ShouldBeNull();
        handler.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData(MessageDisposition.Handled)]
    [InlineData(MessageDisposition.ServedFromCache)]
    public void CacheNullLeanSuccessResults(MessageDisposition disposition)
    {
        var first = InvocationResultContract.NoResponse.CreateLeanResult(null, disposition);
        InvocationResultContract.NoResponse.CreateLeanResult(null, disposition).ShouldBeSameAs(first);
        first.Disposition.ShouldBe(disposition);
    }

    private static async Task VerifyTextSelection<T>()
    {
        var key = new InvocationKey(typeof(TwoFacedHandler<T>), typeof(TwoFaced<T>));
        var selected = HandlerInvokerRegistry.GetRequiredCell(key).Read();
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<TwoFaced<T>, TwoFacedHandler<T>, string>();
        HandlerInvokerRegistry.GetRequiredCell(key).Read().ShouldBeSameAs(selected);
        var raw = await new HandlerInvoker().InvokeAsync(new TwoFacedHandler<T>(), new TwoFaced<T>(), new MessageContext(), CancellationToken.None);
        selected.Results.CreateLeanResult(raw, MessageDisposition.Handled).ShouldBeAssignableTo<IMessageResult<string>>().ReturnValue.ShouldBe("manual");
    }

    private static async Task VerifyIntegerSelection<T>()
    {
        var key = new InvocationKey(typeof(TwoFacedHandler<T>), typeof(TwoFaced<T>));
        var selected = HandlerInvokerRegistry.GetRequiredCell(key).Read();
        PrecompiledDirectDispatchRegistry.RegisterActionHandler<TwoFaced<T>, TwoFacedHandler<T>, int>();
        HandlerInvokerRegistry.GetRequiredCell(key).Read().ShouldBeSameAs(selected);
        var raw = await new HandlerInvokerAot().InvokeAsync(new TwoFacedHandler<T>(), new TwoFaced<T>(), new MessageContext(), CancellationToken.None);
        selected.Results.CreateLeanResult(raw, MessageDisposition.Handled).ShouldBeAssignableTo<IMessageResult<int>>().ReturnValue.ShouldBe(37);
    }

    [Fact]
    public async Task PreserveTheDeclaredInterfaceAndReferenceInFullAndLeanResults()
    {
        var dog = new Dog();
        HandlerInvokerRegistry.RegisterInvoker<Handler<AnimalResult>, AnimalQuery, IAnimal>((_, _, _, _) => ValueTask.FromResult<IAnimal>(dog));
        var record = HandlerInvokerRegistry.GetRequiredCell(new InvocationKey(typeof(Handler<AnimalResult>), typeof(AnimalQuery))).Read();
        var raw = await record.Invoke(new Handler<AnimalResult>(), new AnimalQuery(), new MessageContext(), CancellationToken.None);
        record.Results.CreateResult(raw, null, null, null, MessageDisposition.Handled)
            .ShouldBeAssignableTo<IMessageResult<IAnimal>>().ReturnValue.ShouldBeSameAs(dog);
        record.Results.CreateLeanResult(raw, MessageDisposition.ServedFromCache)
            .ShouldBeAssignableTo<IMessageResult<IAnimal>>().ReturnValue.ShouldBeSameAs(dog);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValidateNullAndWrongValuesIdenticallyInFullAndLeanResults(bool lean)
    {
        IMessageResult Create(InvocationResultContract contract, object? value) => lean
            ? contract.CreateLeanResult(value, MessageDisposition.Handled)
            : contract.CreateResult(value, null, null, null, MessageDisposition.Handled);
        Should.Throw<InvalidOperationException>(() => Create(InvocationResultContract<int>.Instance, null));
        Should.Throw<InvalidOperationException>(() => Create(InvocationResultContract<int>.Instance, "wrong"));
        Create(InvocationResultContract<int?>.Instance, null).ShouldBeAssignableTo<IMessageResult<int?>>().ReturnValue.ShouldBeNull();
        Create(InvocationResultContract<IAnimal>.Instance, null).ShouldBeAssignableTo<IMessageResult<IAnimal>>().ReturnValue.ShouldBeNull();
        var dog = new Dog();
        Create(InvocationResultContract.NoResponse, dog).ShouldBeAssignableTo<IMessageResult<object?>>().ReturnValue.ShouldBeSameAs(dog);
        Create(InvocationResultContract.NoResponse, null).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public async Task SeeLateMoreSpecificKeysAndKeepHandlerIdentityExact()
    {
        HandlerInvokerRegistry.RegisterInvoker<HierarchyHandler, IBaseMessage, string>(static (_, _, _, _) => Task.FromResult("broad"));
        var invoker = new HandlerInvoker();
        var message = new NarrowMessage();
        (await invoker.InvokeAsync(new HierarchyHandler(), message, new MessageContext(), CancellationToken.None)).ShouldBe("broad");
        HandlerInvokerRegistry.FreezeCache();
        HandlerInvokerRegistry.RegisterInvoker<HierarchyHandler, INarrowMessage, string>(static (_, _, _, _) => Task.FromResult("narrow"));
        (await invoker.InvokeAsync(new HierarchyHandler(), message, new MessageContext(), CancellationToken.None)).ShouldBe("narrow");
        await Should.ThrowAsync<InvalidOperationException>(() => invoker.InvokeAsync(new DerivedHierarchyHandler(), message, new MessageContext(), CancellationToken.None));
    }

    [Fact]
    public async Task InvalidateRetainedSelectionsAfterResetWithoutInvalidatingCapturedRecords()
    {
        HandlerInvokerRegistry.RegisterInvoker<Handler<Reset>, Message<Reset>, int>(static (_, _, _, _) => Task.FromResult(1));
        var key = new InvocationKey(typeof(Handler<Reset>), typeof(Message<Reset>));
        var oldCell = HandlerInvokerRegistry.GetRequiredCell(key);
        var captured = oldCell.Read();
        var invoker = new HandlerInvoker();
        (await invoker.InvokeAsync(new Handler<Reset>(), new Message<Reset>(), new MessageContext(), CancellationToken.None)).ShouldBe(1);
        HandlerInvokerRegistry.ClearCache();
        HandlerInvokerRegistry.ResetEpoch.ShouldBeGreaterThan(oldCell.Epoch);
        HandlerInvokerRegistry.RegisterInvoker<Handler<Reset>, Message<Reset>, int>(static (_, _, _, _) => Task.FromResult(2));
        var current = HandlerInvokerRegistry.GetRequiredCell(key);
        current.ShouldNotBeSameAs(oldCell);
        current.Epoch.ShouldBe(HandlerInvokerRegistry.ResetEpoch);
        (await invoker.InvokeAsync(new Handler<Reset>(), new Message<Reset>(), new MessageContext(), CancellationToken.None)).ShouldBe(2);
        (await captured.Invoke(new Handler<Reset>(), new Message<Reset>(), new MessageContext(), CancellationToken.None)).ShouldBe(1);
    }

    [Fact]
    public async Task PreferTheActualCapabilityWithAndWithoutCanonicalRegistration()
    {
        var handler = new CapabilityHandler();
        var message = new Message<Capability>();
        (await new HandlerInvoker().InvokeAsync(handler, message, new MessageContext(), CancellationToken.None)).ShouldBe("capability");
        HandlerInvokerRegistry.RegisterInvoker<CapabilityHandler, Message<Capability>, string>(static (_, _, _, _) => Task.FromResult("manual"));
        (await new HandlerInvokerAot().InvokeAsync(handler, message, new MessageContext(), CancellationToken.None)).ShouldBe("capability");
        var record = HandlerInvokerRegistry.GetRequiredCell(new InvocationKey(typeof(CapabilityHandler), typeof(Message<Capability>))).Read();
        (await record.Invoke(handler, message, new MessageContext(), CancellationToken.None)).ShouldBe("capability");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConsumeSourceBackedValueTasksExactlyOnce(bool completed)
    {
        var source = new CountingSource();
        HandlerInvokerRegistry.RegisterInvoker<Handler<Source>, Message<Source>, bool>((_, _, _, _) => source.CreateValueTask());
        if (completed)
        {
            source.Complete();
        }

        var pending = new HandlerInvoker().InvokeValueTaskAsync(new Handler<Source>(), new Message<Source>(), new MessageContext(), CancellationToken.None);
        if (!completed)
        {
            source.Complete();
        }

        (await pending).ShouldBe(true);
        source.Consumptions.ShouldBe(1);
        var voidSource = new CountingSource();
        HandlerInvokerRegistry.RegisterInvoker<Handler<VoidSource>, Message<VoidSource>>((_, _, _, _) => voidSource.CreateVoidValueTask());
        if (completed)
        {
            voidSource.Complete();
        }

        var voidPending = new HandlerInvokerAot().InvokeValueTaskAsync(new Handler<VoidSource>(), new Message<VoidSource>(), new MessageContext(), CancellationToken.None);
        if (!completed)
        {
            voidSource.Complete();
        }

        (await voidPending).ShouldBeNull();
        voidSource.Consumptions.ShouldBe(1);
    }

    [Fact]
    public async Task ReuseBooleanBoxesAcrossTaskAndValueTaskAdapters()
    {
        HandlerInvokerRegistry.RegisterInvoker<Handler<BoxTask>, Message<BoxTask>, bool>(static (_, _, _, _) => Task.FromResult(true));
        HandlerInvokerRegistry.RegisterInvoker<Handler<BoxValueTask>, Message<BoxValueTask>, bool>(static (_, _, _, _) => ValueTask.FromResult(true));
        var invoker = new HandlerInvoker();
        var first = await invoker.InvokeAsync(new Handler<BoxTask>(), new Message<BoxTask>(), new MessageContext(), CancellationToken.None);
        var second = await invoker.InvokeAsync(new Handler<BoxValueTask>(), new Message<BoxValueTask>(), new MessageContext(), CancellationToken.None);
        first.ShouldBeSameAs(second);
    }

    [Fact]
    public async Task PreserveFaultIdentityAcrossAllFourCompiledAwaitableShapes()
    {
        var expected = new InvalidOperationException("original");
        HandlerInvokerRegistry.RegisterInvoker<Handler<TaskFault>, Message<TaskFault>>((_, _, _, _) => Task.FromException(expected));
        HandlerInvokerRegistry.RegisterInvoker<Handler<TaskResultFault>, Message<TaskResultFault>, int>((_, _, _, _) => Task.FromException<int>(expected));
        HandlerInvokerRegistry.RegisterInvoker<Handler<ValueTaskFault>, Message<ValueTaskFault>>((_, _, _, _) => new ValueTask(Task.FromException(expected)));
        HandlerInvokerRegistry.RegisterInvoker<Handler<ValueTaskResultFault>, Message<ValueTaskResultFault>, int>((_, _, _, _) => new ValueTask<int>(Task.FromException<int>(expected)));
        foreach (var invoke in new Func<Task<object?>>[] { Invoke<TaskFault>, Invoke<TaskResultFault>, Invoke<ValueTaskFault>, Invoke<ValueTaskResultFault> })
        {
            (await Should.ThrowAsync<InvalidOperationException>(invoke)).ShouldBeSameAs(expected);
        }
    }

    [Fact]
    public async Task PreserveCancellationAcrossAllFourCompiledAwaitableShapes()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var token = cancellation.Token;
        HandlerInvokerRegistry.RegisterInvoker<Handler<TaskCancel>, Message<TaskCancel>>((_, _, _, _) => Task.FromCanceled(token));
        HandlerInvokerRegistry.RegisterInvoker<Handler<TaskResultCancel>, Message<TaskResultCancel>, int>((_, _, _, _) => Task.FromCanceled<int>(token));
        HandlerInvokerRegistry.RegisterInvoker<Handler<ValueTaskCancel>, Message<ValueTaskCancel>>((_, _, _, _) => new ValueTask(Task.FromCanceled(token)));
        HandlerInvokerRegistry.RegisterInvoker<Handler<ValueTaskResultCancel>, Message<ValueTaskResultCancel>, int>((_, _, _, _) => new ValueTask<int>(Task.FromCanceled<int>(token)));
        foreach (var invoke in new Func<Task<object?>>[] { Invoke<TaskCancel>, Invoke<TaskResultCancel>, Invoke<ValueTaskCancel>, Invoke<ValueTaskResultCancel> })
        {
            (await Should.ThrowAsync<OperationCanceledException>(invoke)).CancellationToken.ShouldBe(token);
        }
    }

    private static Task<object?> Invoke<T>() =>
        new HandlerInvoker().InvokeAsync(new Handler<T>(), new Message<T>(), new MessageContext(), CancellationToken.None);

    private sealed class CountingSource : IValueTaskSource<bool>, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _source = new() { RunContinuationsAsynchronously = true };
        internal int Consumptions { get; private set; }
        internal ValueTask<bool> CreateValueTask() => new(this, _source.Version);
        internal ValueTask CreateVoidValueTask() => new(this, _source.Version);
        internal void Complete() => _source.SetResult(true);
        public bool GetResult(short token)
        {
            Consumptions++;
            return _source.GetResult(token);
        }
        void IValueTaskSource.GetResult(short token) => _ = GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _source.OnCompleted(continuation, state, token, flags);
    }

    private sealed class Handler<T>;
    private sealed class Message<T> : IDispatchMessage;
    private sealed class Query<T> : IDispatchAction<int>;
    private sealed class QueryHandler<T> : IActionHandler<Query<T>, int>
    {
        public ValueTask<int> HandleAsync(Query<T> message, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(11);
    }
    private sealed class TwoFaced<T> : IDispatchAction<int>, IDispatchAction<string>;
    private sealed class TwoFacedHandler<T> : IActionHandler<TwoFaced<T>, int>, IActionHandler<TwoFaced<T>, string>
    {
        ValueTask<int> IActionHandler<TwoFaced<T>, int>.HandleAsync(TwoFaced<T> message, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(11);
        ValueTask<string> IActionHandler<TwoFaced<T>, string>.HandleAsync(TwoFaced<T> message, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult("generated");
    }
    private sealed class ResponseLessAction<T> : IDispatchAction<int>;
    private sealed class ResponseLessHandler<T> : IActionHandler<ResponseLessAction<T>>
    {
        internal static int Activations { get; private set; }
        internal static int Calls { get; private set; }
        public ResponseLessHandler() => Activations++;
        public ValueTask HandleAsync(ResponseLessAction<T> message, IMessageContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.CompletedTask;
        }
    }
    private sealed class Command<T> : IDispatchAction;
    private sealed class CommandHandler<T> : IActionHandler<Command<T>>
    {
        internal int Calls { get; private set; }
        public ValueTask HandleAsync(Command<T> message, IMessageContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.CompletedTask;
        }
    }
    private interface IAnimal;
    private sealed class Dog : IAnimal;
    private sealed class AnimalQuery : IDispatchAction<IAnimal>;
    private interface IBaseMessage : IDispatchMessage;
    private interface INarrowMessage : IBaseMessage;
    private sealed class NarrowMessage : INarrowMessage;
    private class HierarchyHandler;
    private sealed class DerivedHierarchyHandler : HierarchyHandler;
    private sealed class CapabilityHandler : IInvocableHandler
    {
        public ValueTask<object?> InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult<object?>("capability");
    }
    private sealed class RejectedResponse;
    private sealed class Late;
    private sealed class Replacement;
    private sealed class Idempotent;
    private sealed class ManualFirst;
    private sealed class ServiceKey;
    private sealed class Conflict;
    private sealed class Declared;
    private sealed class MultiStringTask;
    private sealed class MultiStringValueTask;
    private sealed class MultiIntTask;
    private sealed class MultiIntValueTask;
    private sealed class MultiRejected;
    private sealed class MultiConflict;
    private sealed class RejectedVoid;
    private sealed class GeneratedVoid;
    private sealed class TaskVoid;
    private sealed class ValueTaskVoid;
    private sealed class AnimalResult;
    private sealed class Reset;
    private sealed class Capability;
    private sealed class Source;
    private sealed class VoidSource;
    private sealed class BoxTask;
    private sealed class BoxValueTask;
    private sealed class TaskFault;
    private sealed class TaskResultFault;
    private sealed class ValueTaskFault;
    private sealed class ValueTaskResultFault;
    private sealed class TaskCancel;
    private sealed class TaskResultCancel;
    private sealed class ValueTaskCancel;
    private sealed class ValueTaskResultCancel;
}
