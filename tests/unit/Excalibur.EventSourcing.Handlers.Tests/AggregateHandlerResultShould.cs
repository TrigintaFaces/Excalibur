// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing.InMemory;
using FakeItEasy;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Excalibur.EventSourcing.Handlers.Tests;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Regression")]
public sealed class AggregateHandlerResultShould
{
    [Fact]
    public void LeaveOpenGenericDescriptorsForContainerValidation()
    {
        var typedServices = new ServiceCollection();
        typedServices.AddTransient(typeof(IActionHandler<>), typeof(OpenVoidHandler<>));
        Should.NotThrow(() => typedServices.AddAggregateHandlerWithResult<Counter, Guid, Increase>(
            m => m.Id, (_, _, _) => Task.CompletedTask));
        var voidServices = new ServiceCollection();
        voidServices.AddTransient(typeof(IActionHandler<,>), typeof(OpenResultHandler<,>));
        Should.NotThrow(() => voidServices.AddAggregateHandler<Counter, Guid, Increase>(
            m => m.Id, (_, _, _) => Task.CompletedTask));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectMixedVoidAndResultRegistrationBeforeChangingServices(bool resultFirst)
    {
        var services = new ServiceCollection();
        void AddVoid() => services.AddAggregateHandler<Counter, Guid, Increase>(m => m.Id, (a, _, _) =>
        {
            a.Add(100);
            return Task.CompletedTask;
        });
        void AddResult() => services.AddAggregateHandlerWithResult<Counter, Guid, Increase>(m => m.Id, (a, _, _) =>
        {
            a.Add(1);
            return Task.CompletedTask;
        });
        if (resultFirst) { AddResult(); } else { AddVoid(); }
        var descriptors = services.ToArray();
        Should.Throw<InvalidOperationException>(() => { if (resultFirst) { AddVoid(); } else { AddResult(); } });
        services.ToArray().ShouldBe(descriptors);
    }

    [Fact]
    public async Task ReturnEveryRepositoryResultFieldUnchanged()
    {
        var repository = A.Fake<IEventSourcedRepository<Counter, Guid>>();
        var aggregate = new Counter(Guid.NewGuid());
        var expectedETag = aggregate.ETag;
        var receipt = new ProjectionAttestation("subscription", "roster", 71, new Dictionary<string, Guid>());
        var expected = new SaveResult(9, 71, ProjectionFreshness.Attested) { Attestation = receipt };
        A.CallTo(() => repository.GetByIdAsync(aggregate.Id, A<CancellationToken>._)).Returns(aggregate);
        A.CallTo(() => repository.SaveAsync(aggregate, expectedETag, A<CancellationToken>._)).Returns(expected);
        var services = new ServiceCollection();
        services.AddSingleton(repository);
        services.AddAggregateHandlerWithResult<Counter, Guid,Increase>(m => m.Id, (a, _, _) =>
        {
            a.Add(1);
            return Task.CompletedTask;
        });
        await using var provider = services.BuildServiceProvider();
        var handler = provider.GetRequiredService<IActionHandler<Increase, SaveResult>>();
        var actual = await handler.HandleAsync(new Increase(aggregate.Id, 1), new MessageContext(), CancellationToken.None);
        actual.ShouldBe(expected);
        actual.Attestation.ShouldBeSameAs(receipt);
        A.CallTo(() => repository.SaveAsync(aggregate, expectedETag, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 2)]
    public async Task ReturnCommitEvidenceThroughPublicDispatch(bool aotInvoker, int amount)
    {
        await using var provider = Build(aotInvoker);
        var repository = provider.GetRequiredService<IEventSourcedRepository<Counter, Guid>>();
        var aggregate = new Counter(Guid.NewGuid());
        aggregate.Add(1);
        await repository.SaveAsync(aggregate, CancellationToken.None);
        var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync<Increase, SaveResult>(
            new Increase(aggregate.Id, amount), new MessageContext(), CancellationToken.None);
        result.Succeeded.ShouldBeTrue();
        result.ReturnValue.CommittedVersion.ShouldBe(amount == 0 ? 1 : 2);
        result.ReturnValue.SessionToken.ShouldBe(amount == 0 ? (long?)null : 2L);
        result.ReturnValue.Projections.ShouldBe(ProjectionFreshness.NotRequested);
        var loaded = await repository.GetByIdAsync(aggregate.Id, CancellationToken.None);
        loaded.ShouldNotBeNull();
        loaded.Total.ShouldBe(1 + amount);
    }

    [Fact]
    public async Task KeepDecisionsAndScopedHandlersSeparateAcrossProviders()
    {
        await using var first = Build(true, 1);
        await using var second = Build(true, 10);
        var id = Guid.NewGuid();
        foreach (var provider in new[] { first, second })
        {
            var aggregate = new Counter(id);
            aggregate.Add(1);
            await provider.GetRequiredService<IEventSourcedRepository<Counter, Guid>>().SaveAsync(aggregate, CancellationToken.None);
            var result = await provider.GetRequiredService<IDispatcher>().DispatchAsync<Increase, SaveResult>(
                new Increase(id, 1), new MessageContext(), CancellationToken.None);
            result.Succeeded.ShouldBeTrue();
        }
        (await first.GetRequiredService<IEventSourcedRepository<Counter, Guid>>().GetByIdAsync(id, CancellationToken.None))!.Total.ShouldBe(2);
        (await second.GetRequiredService<IEventSourcedRepository<Counter, Guid>>().GetByIdAsync(id, CancellationToken.None))!.Total.ShouldBe(11);
        using var firstScope = first.CreateScope();
        using var secondScope = first.CreateScope();
        firstScope.ServiceProvider.GetRequiredService<IActionHandler<Increase, SaveResult>>()
            .ShouldNotBeSameAs(secondScope.ServiceProvider.GetRequiredService<IActionHandler<Increase, SaveResult>>());
    }

    [Fact]
    public async Task PreserveNotFoundAndCancellationWithoutFabricatingResults()
    {
        await using var provider = Build(true);
        var handler = provider.GetRequiredService<IActionHandler<Increase, SaveResult>>();
        await Should.ThrowAsync<ResourceNotFoundException>(() => handler.HandleAsync(new Increase(Guid.NewGuid(), 1), new MessageContext(), CancellationToken.None).AsTask());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = await Should.ThrowAsync<OperationCanceledException>(() => handler.HandleAsync(new Increase(Guid.NewGuid(), 1), new MessageContext(), cancellation.Token).AsTask());
        error.CancellationToken.ShouldBe(cancellation.Token);
    }

    private static ServiceProvider Build(bool aotInvoker, int multiplier = 1)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddExcalibur(x => x.AddEventSourcing(es =>
        {
            es.UseInMemory();
            es.RegisterEventTypes<Added>();
            es.AddRepository<Counter, Guid>(id => new Counter(id));
        }));
        services.AddAggregateHandlerWithResult<Counter, Guid, Increase>(m => m.Id, (aggregate, message, _) =>
        {
            if (message.Amount != 0) { aggregate.Add(message.Amount * multiplier); }
            return Task.CompletedTask;
        });
        if (aotInvoker) { services.AddSingleton<IHandlerInvoker, HandlerInvokerAot>(); }
        services.AddDispatch(_ => { });
        return services.BuildServiceProvider();
    }

    [MessageName("ResultHandler.Increase")]
    internal sealed record Increase(Guid Id, int Amount) : IDispatchAction<SaveResult>;

    [MessageName("ResultHandler.Added")]
    internal sealed record Added(int Amount) : DomainEvent;

    private sealed class OpenVoidHandler<T> : IActionHandler<T> where T : IDispatchAction
    {
        public ValueTask HandleAsync(T message, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class OpenResultHandler<T, TResult> : IActionHandler<T, TResult> where T : IDispatchAction<TResult>
    {
        public ValueTask<TResult> HandleAsync(T message, IMessageContext context, CancellationToken cancellationToken) => ValueTask.FromResult(default(TResult)!);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1034:Nested types should not be visible", Justification = "Public aggregate type is required by the repository test proxy.")]
    [MessageName("Counter")]
    public sealed class Counter(Guid id) : AggregateRoot<Guid>(id)
    {
        public int Total { get; private set; }
        public void Add(int amount) => RaiseEvent(new Added(amount));
        protected override bool ApplyEventInternal(IDomainEvent @event)
        {
            if (@event is not Added added) { return false; }
            Total += added.Amount;
            return true;
        }
    }
}
