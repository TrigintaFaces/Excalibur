// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.Core.Subscriptions;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Contract")]
public sealed class LiveSubscriptionIdentityShould
{
    [Theory]
    [InlineData(SubscriptionStartPosition.Beginning, "old", true)]
    [InlineData(SubscriptionStartPosition.End, "new", true)]
    [InlineData(SubscriptionStartPosition.End, "new", false)]
    [InlineData(SubscriptionStartPosition.Position, "new", true)]
    public async Task ReadTheExplicitStreamAndDecodeGeneratedEvents(SubscriptionStartPosition mode, string expected, bool seed)
    {
        var store = new InMemoryEventStore(UntenantedContext.Instance);
        var serializer = new AotJsonEventSerializer(LiveSubscriptionJson.Default, typeof(SubscriptionObserved));
        if (seed) { (await store.AppendAsync("id42", "Order", [new SubscriptionObserved("old")], -1, CancellationToken.None)).Success.ShouldBeTrue(); }
        (await store.AppendAsync("id42", "Other", [new SubscriptionObserved("wrong-type")], -1, CancellationToken.None)).Success.ShouldBeTrue();
        await using var subscription = Create(store, serializer, mode);
        var observed = new TaskCompletionSource<IReadOnlyList<IDomainEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await subscription.SubscribeAsync("id42", "Order", events =>
        {
            observed.TrySetResult(events);
            return Task.CompletedTask;
        }, CancellationToken.None);
        if (mode != SubscriptionStartPosition.Beginning)
        {
            (await store.AppendAsync("id42", "Order", [new SubscriptionObserved("new")], seed ? 0 : -1, CancellationToken.None)).Success.ShouldBeTrue();
        }
        var events = await observed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await subscription.UnsubscribeAsync(CancellationToken.None);
        events.Count.ShouldBe(1);
        events[0].ShouldBeOfType<SubscriptionObserved>().Value.ShouldBe(expected);
    }

    [Fact]
    public async Task RefuseEndWhenOuterStoreDoesNotExposeReader()
    {
        var store = A.Fake<IEventStore>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(null);
        await using var subscription = Create(store, A.Fake<IEventSerializer>(), SubscriptionStartPosition.End);
        await Should.ThrowAsync<NotSupportedException>(() => subscription.SubscribeAsync("id42", "Order", _ => Task.CompletedTask, CancellationToken.None));
        A.CallTo(() => store.LoadAsync(A<string>._, A<string>._, A<long>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task RefuseMissingAggregateType(string? aggregateType)
    {
        await using var subscription = Create(A.Fake<IEventStore>(), A.Fake<IEventSerializer>(), SubscriptionStartPosition.Beginning);
        await Should.ThrowAsync<ArgumentException>(() => subscription.SubscribeAsync("id42", aggregateType!, _ => Task.CompletedTask, CancellationToken.None));
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("failure")]
    [InlineData("cancel")]
    public async Task RefuseAnUnusableHeadWithoutPolling(string outcome)
    {
        var store = A.Fake<IEventStore>();
        var probe = A.Fake<IEventStoreStreamReader>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(probe);
        A.CallTo(() => probe.GetHeadAsync(A<KeyedTenantPartition>._, "id42", "Order", A<CancellationToken>._)).ReturnsLazily(() => outcome switch
        {
            "invalid" => ValueTask.FromResult(-2L),
            "cancel" => ValueTask.FromException<long>(new OperationCanceledException()),
            _ => ValueTask.FromException<long>(new InvalidOperationException("head unavailable"))
        });
        await using var subscription = Create(store, A.Fake<IEventSerializer>(), SubscriptionStartPosition.End);
        var error = await Record.ExceptionAsync(() => subscription.SubscribeAsync("id42", "Order", _ => Task.CompletedTask, CancellationToken.None));
        if (outcome == "cancel") { error.ShouldBeOfType<OperationCanceledException>(); }
        else { error.ShouldBeOfType<InvalidOperationException>(); }
        A.CallTo(() => store.LoadAsync(A<string>._, A<string>._, A<long>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task PreserveActiveRunWhenReplacementHasNoReader()
    {
        var store = A.Fake<IEventStore>();
        var reader = A.Fake<IEventStoreStreamReader>();
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(reader);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stillPolling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refused = false;
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, "original", "Order", A<long>._, A<int>._, A<CancellationToken>._)).ReturnsLazily(() =>
        {
            entered.TrySetResult();
            if (Volatile.Read(ref refused)) { stillPolling.TrySetResult(); }
            return ValueTask.FromResult<IReadOnlyList<StoredEvent>>([]);
        });
        var options = new EventSubscriptionOptions { StartPosition = SubscriptionStartPosition.Beginning, PollingInterval = TimeSpan.FromMilliseconds(1) };
        await using var subscription = new EventStoreLiveSubscription(store, A.Fake<IEventSerializer>(), options, NullLogger<EventStoreLiveSubscription>.Instance, UntenantedContext.Instance);
        await subscription.SubscribeAsync("original", "Order", _ => Task.CompletedTask, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        A.CallTo(() => store.GetService(typeof(IEventStoreStreamReader))).Returns(null);
        options.StartPosition = SubscriptionStartPosition.End;
        await Should.ThrowAsync<NotSupportedException>(() => subscription.SubscribeAsync("replacement", "Order", _ => Task.CompletedTask, CancellationToken.None));
        Volatile.Write(ref refused, true);
        await stillPolling.Task.WaitAsync(TimeSpan.FromSeconds(30));
        A.CallTo(() => reader.LoadPageAsync(A<KeyedTenantPartition>._, "replacement", "Order", A<long>._, A<int>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    private static EventStoreLiveSubscription Create(IEventStore store, IEventSerializer serializer, SubscriptionStartPosition mode) => new(
        store, serializer, new EventSubscriptionOptions { StartPosition = mode, StartPositionValue = 0, PollingInterval = TimeSpan.FromMilliseconds(1) },
        NullLogger<EventStoreLiveSubscription>.Instance, UntenantedContext.Instance);
}

[MessageName("Subscription.Observed")]
internal sealed record SubscriptionObserved(string Value) : DomainEvent;

[JsonSerializable(typeof(SubscriptionObserved))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class LiveSubscriptionJson : JsonSerializerContext;
