// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Shouldly;

using KafkaRecord = global::Confluent.Kafka.ConsumeResult<string, byte[]>;

namespace Excalibur.Dispatch.Transport.Tests.Kafka;

/// <summary>Public DI acceptance tests. Fake native clients are not real-broker evidence.</summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Registration")]
public sealed class KafkaNamedReceiveRegistrationShould
{
    [Fact]
    public void RefuseANameAlreadyRegisteredByAnotherTransport()
    {
        var services = Services();
        services.AddRabbitMQTransport("shared", rabbit => rabbit.ConnectionString("amqps://broker.invalid/"));

        Should.Throw<InvalidOperationException>(() => Add(services, "shared", "group", "topic"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task HonorTheLaterEndpointsKeyedOverrideBeforeBetweenAndAfterRegistrations(int position)
    {
        var a = new NativeFixture();
        var b = new NativeFixture();
        var services = Services();
        services.AddSingleton(a.Consumer);
        if (position == 0)
        {
            services.AddKeyedSingleton("audit", b.Consumer);
        }
        Add(services, "orders", "orders-group", "orders-topic");
        if (position == 1)
        {
            services.AddKeyedSingleton("audit", b.Consumer);
        }
        Add(services, "audit", "audit-group", "audit-topic");
        if (position == 2)
        {
            services.AddKeyedSingleton("audit", b.Consumer);
        }
        await using var provider = services.BuildServiceProvider();

        var receiverB = provider.GetRequiredKeyedService<ITransportReceiver>("audit");
        receiverB.GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(b.Consumer);
        var receiverA = provider.GetRequiredKeyedService<ITransportReceiver>("orders");
        receiverA.GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(a.Consumer);
        b.Enqueue("audit-topic", 10, [2]);
        var received = (await receiverB.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();
        received.Body.ToArray().ShouldBe([2]);
        received.Source.ShouldBe("audit-topic");
        b.Subscriptions.ShouldHaveSingleItem().ShouldBe(["audit-topic"]);
        a.Subscriptions.ShouldBeEmpty();
        A.CallTo(() => a.Consumer.Consume(A<TimeSpan>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ApplyLegacyUnkeyedOverridesOnlyToTheFirstEndpoint(int position)
    {
        var legacy = new NativeFixture();
        var later = new NativeFixture();
        var services = Services();
        if (position == 0)
        {
            services.AddSingleton(legacy.Consumer);
        }
        Add(services, "first", "first-group", "first-topic");
        if (position == 1)
        {
            services.AddSingleton(legacy.Consumer);
        }
        Add(services, "later", "later-group", "later-topic");
        if (position == 2)
        {
            services.AddSingleton(legacy.Consumer);
        }
        services.AddKeyedSingleton("later", later.Consumer);
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IConsumer<string, byte[]>>().ShouldBeSameAs(legacy.Consumer);
        provider.GetRequiredKeyedService<ITransportReceiver>("first")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(legacy.Consumer);
        provider.GetRequiredKeyedService<ITransportSubscriber>("later")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(later.Consumer);
    }

    [Fact]
    public async Task KeepTheFirstEndpointOnItsCanonicalUnkeyedSlotEvenWhenItsNameHasAKeyedOverride()
    {
        var legacy = new NativeFixture();
        var keyedCalls = 0;
        var services = Services();
        services.AddSingleton(legacy.Consumer);
        services.AddKeyedSingleton<IConsumer<string, byte[]>>("first", (_, _) =>
        {
            Interlocked.Increment(ref keyedCalls);
            throw new InvalidOperationException("The first endpoint must not resolve its keyed slot.");
        });
        Add(services, "first", "first-group", "first-topic");
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredKeyedService<ITransportReceiver>("first")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(legacy.Consumer);
        provider.GetRequiredKeyedService<ITransportSubscriber>("first")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(legacy.Consumer);
        keyedCalls.ShouldBe(0);
    }

    [Fact]
    public async Task TreatTransportNameCaseAsSignificant()
    {
        var lower = new NativeFixture();
        var upper = new NativeFixture();
        var services = Services();
        services.AddSingleton(lower.Consumer);
        Add(services, "orders", "lower-group", "lower-topic");
        Add(services, "Orders", "upper-group", "upper-topic");
        services.AddKeyedSingleton("Orders", upper.Consumer);
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredKeyedService<ITransportReceiver>("orders")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(lower.Consumer);
        provider.GetRequiredKeyedService<ITransportReceiver>("Orders")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(upper.Consumer);
        provider.GetRequiredKeyedService<ITransportReceiver>("Orders").Source.ShouldBe("upper-group");
    }

    [Fact]
    public async Task ShareOneNativeClientAndSubscriptionBetweenBothAdaptersOfTheSameName()
    {
        var first = new NativeFixture();
        var later = new NativeFixture();
        var services = Services();
        services.AddSingleton(first.Consumer);
        Add(services, "first", "first-group", "first-topic");
        Add(services, "later", "later-group", "later-topic");
        services.AddKeyedSingleton("later", later.Consumer);
        await using var provider = services.BuildServiceProvider();
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>("later");
        var subscriber = provider.GetRequiredKeyedService<ITransportSubscriber>("later");
        receiver.GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(later.Consumer);
        subscriber.GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(later.Consumer);

        _ = await receiver.ReceiveAsync(1, CancellationToken.None);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        later.OnEmpty = stop.Cancel;
        await subscriber.SubscribeAsync((_, _) => throw new InvalidOperationException("No record was supplied."), stop.Token);
        later.Subscriptions.ShouldHaveSingleItem().ShouldBe(["later-topic"]);
        first.Subscriptions.ShouldBeEmpty();
    }

    [Fact]
    public async Task PreserveRepeatedNameSourceAndTopicPrecedenceWhileComposingNamedOptions()
    {
        var first = new NativeFixture();
        var later = new NativeFixture();
        var services = Services();
        services.AddSingleton(first.Consumer);
        Add(services, "first", "unused-first", "unused-first-topic");
        Add(services, "later", "receiver-first-group", "first-mapping");
        Add(services, "later", "subscriber-last-group", "last-mapping", useFraming: true);
        services.Configure<KafkaOptions>("later", options => options.Topic = "final-topic");
        services.AddKeyedSingleton("later", later.Consumer);
        await using var provider = services.BuildServiceProvider();
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>("later");
        var subscriber = provider.GetRequiredKeyedService<ITransportSubscriber>("later");

        receiver.Source.ShouldBe("receiver-first-group");
        subscriber.Source.ShouldBe("subscriber-last-group");
        provider.GetRequiredService<IOptionsMonitor<KafkaOptions>>().Get("later").ConsumerGroup
            .ShouldBe("subscriber-last-group");
        receiver.GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(later.Consumer);
        subscriber.GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(later.Consumer);
        byte[] framed = [0, 0, 0, 0, 1, 42];
        later.Enqueue("first-mapping", 0, framed);
        var received = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();
        received.Body.ToArray().ShouldBe(framed);
        await receiver.AcknowledgeAsync(received, CancellationToken.None);
        later.Enqueue("first-mapping", 1, framed);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        byte[]? subscriberBody = null;
        await subscriber.SubscribeAsync((message, _) =>
        {
            subscriberBody = message.Body.ToArray();
            stop.Cancel();
            return Task.FromResult(MessageAction.Acknowledge);
        }, stop.Token);
        subscriberBody.ShouldBe([42]);
        later.Subscriptions.ShouldHaveSingleItem().ShouldBe(["first-mapping", "final-topic"]);
    }

    [Fact]
    public async Task FollowNormalLastRegistrationPrecedenceForTheLaterRawSlot()
    {
        var first = new NativeFixture();
        var discarded = new NativeFixture();
        var selected = new NativeFixture();
        var services = Services();
        services.AddSingleton(first.Consumer);
        services.AddKeyedSingleton("later", discarded.Consumer);
        Add(services, "first", "first-group", "first-topic");
        Add(services, "later", "later-group", "later-topic");
        services.AddKeyedSingleton("later", selected.Consumer);
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredKeyedService<ITransportReceiver>("later")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(selected.Consumer);
        A.CallTo(() => discarded.Consumer.Subscribe(A<IEnumerable<string>>._)).MustNotHaveHappened();
        A.CallTo(() => discarded.Consumer.Consume(A<TimeSpan>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task ResolveAndPollTheLaterEndpointWithoutConstructingTheEarlierTrapFactory()
    {
        var trapCalls = 0;
        var later = new NativeFixture();
        var services = Services();
        services.AddSingleton<IConsumer<string, byte[]>>(_ =>
        {
            Interlocked.Increment(ref trapCalls);
            throw new InvalidOperationException("Earlier endpoint must remain lazy.");
        });
        Add(services, "first", "first-group", "first-topic");
        Add(services, "later", "later-group", "later-topic");
        services.AddKeyedSingleton("later", later.Consumer);
        await using var provider = services.BuildServiceProvider();
        later.Enqueue("later-topic", 4, [4]);

        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>("later");
        (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem().Body.ToArray().ShouldBe([4]);
        provider.GetRequiredKeyedService<ITransportSubscriber>("later")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(later.Consumer);
        trapCalls.ShouldBe(0);
    }

    [Fact]
    public async Task ResolveEachProvidersCapturedRawDescriptorsAfterTheCollectionChanges()
    {
        var oldFirst = new NativeFixture();
        var oldLater = new NativeFixture();
        var newFirst = new NativeFixture();
        var newLater = new NativeFixture();
        var services = Services();
        services.AddSingleton(oldFirst.Consumer);
        Add(services, "first", "first-group", "first-topic");
        Add(services, "later", "later-group", "later-topic");
        services.AddKeyedSingleton("later", oldLater.Consumer);
        await using var oldProvider = services.BuildServiceProvider();
        services.AddSingleton(newFirst.Consumer);
        services.AddKeyedSingleton("later", newLater.Consumer);
        await using var newProvider = services.BuildServiceProvider();

        oldProvider.GetRequiredKeyedService<ITransportReceiver>("later")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(oldLater.Consumer);
        oldProvider.GetRequiredKeyedService<ITransportReceiver>("first")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(oldFirst.Consumer);
        newProvider.GetRequiredKeyedService<ITransportReceiver>("later")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(newLater.Consumer);
        newProvider.GetRequiredKeyedService<ITransportReceiver>("first")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(newFirst.Consumer);
    }

    [Fact]
    public async Task KeepNamesAddedAfterAnEarlierProviderOutOfThatProvidersSnapshot()
    {
        var first = new NativeFixture();
        var later = new NativeFixture();
        var services = Services();
        services.AddSingleton(first.Consumer);
        Add(services, "first", "first-group", "first-topic");
        await using var oldProvider = services.BuildServiceProvider();
        Add(services, "later", "later-group", "later-topic");
        services.AddKeyedSingleton("later", later.Consumer);
        await using var newProvider = services.BuildServiceProvider();

        oldProvider.GetKeyedService<ITransportReceiver>("later").ShouldBeNull();
        oldProvider.GetRequiredKeyedService<ITransportReceiver>("first")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(first.Consumer);
        newProvider.GetRequiredKeyedService<ITransportReceiver>("later")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(later.Consumer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeavePreconstructedRawClientsToTheirCaller(bool laterEndpoint)
    {
        var first = new NativeFixture();
        var later = new NativeFixture();
        var services = Services();
        services.AddSingleton(first.Consumer);
        Add(services, "first", "first-group", "first-topic");
        Add(services, "later", "later-group", "later-topic");
        services.AddKeyedSingleton("later", later.Consumer);
        await using var provider = services.BuildServiceProvider();
        var name = laterEndpoint ? "later" : "first";
        var selected = laterEndpoint ? later : first;
        provider.GetRequiredKeyedService<ITransportReceiver>(name)
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(selected.Consumer);
        _ = provider.GetRequiredKeyedService<ITransportSubscriber>(name);
        await provider.DisposeAsync();

        A.CallTo(() => selected.Consumer.Close()).MustNotHaveHappened();
        A.CallTo(() => selected.Consumer.Dispose()).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LetDiDisposeFactoryResultsOnceWithoutFrameworkClose(bool laterEndpoint)
    {
        var first = new NativeFixture();
        var later = new NativeFixture();
        var services = Services();
        services.AddSingleton<IConsumer<string, byte[]>>(_ => first.Consumer);
        Add(services, "first", "first-group", "first-topic");
        Add(services, "later", "later-group", "later-topic");
        services.AddKeyedSingleton<IConsumer<string, byte[]>>("later", (_, _) => later.Consumer);
        await using var provider = services.BuildServiceProvider();
        var name = laterEndpoint ? "later" : "first";
        var selected = laterEndpoint ? later : first;
        provider.GetRequiredKeyedService<ITransportReceiver>(name)
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(selected.Consumer);
        _ = provider.GetRequiredKeyedService<ITransportSubscriber>(name);
        await provider.DisposeAsync();
        await provider.DisposeAsync();

        A.CallTo(() => selected.Consumer.Close()).MustNotHaveHappened();
        A.CallTo(() => selected.Consumer.Dispose()).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefuseTheSecondNameForAnAliasedExternalHandleWithoutTouchingItsWinner(bool laterWins)
    {
        var shared = new NativeFixture();
        var services = AliasedServices(shared.Consumer);
        await using var provider = services.BuildServiceProvider();
        var winnerName = laterWins ? "later" : "first";
        var loserName = laterWins ? "first" : "later";
        var winner = provider.GetRequiredKeyedService<ITransportReceiver>(winnerName);

        Should.Throw<InvalidOperationException>(() => provider.GetRequiredKeyedService<ITransportReceiver>(loserName));
        shared.Subscriptions.ShouldBeEmpty();
        A.CallTo(() => shared.Consumer.Consume(A<TimeSpan>._)).MustNotHaveHappened();
        A.CallTo(() => shared.Consumer.Close()).MustNotHaveHappened();
        A.CallTo(() => shared.Consumer.Dispose()).MustNotHaveHappened();
        shared.Enqueue("shared-topic", 7, [7]);
        (await winner.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem().Body.ToArray().ShouldBe([7]);
    }

    [Fact]
    public async Task RetainAHandleBindingAfterOneAdapterStops()
    {
        var shared = new NativeFixture();
        await using var provider = AliasedServices(shared.Consumer).BuildServiceProvider();
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>("first");
        var subscriber = provider.GetRequiredKeyedService<ITransportSubscriber>("first");
        await receiver.DisposeAsync();

        Should.Throw<InvalidOperationException>(() => provider.GetRequiredKeyedService<ITransportReceiver>("later"));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        shared.Enqueue("shared-topic", 9, [9]);
        var handled = 0;
        await subscriber.SubscribeAsync((message, _) =>
        {
            message.Body.ToArray().ShouldBe([9]);
            Interlocked.Increment(ref handled);
            stop.Cancel();
            return Task.FromResult(MessageAction.Acknowledge);
        }, stop.Token);
        handled.ShouldBe(1);
        A.CallTo(() => shared.Consumer.Close()).MustNotHaveHappened();
        A.CallTo(() => shared.Consumer.Dispose()).MustNotHaveHappened();
    }

    [Fact]
    public async Task AllowExactlyOneConcurrentNameToBindAnExternalHandleAndLeaveItUsable()
    {
        var shared = new NativeFixture();
        await using var provider = AliasedServices(shared.Consumer).BuildServiceProvider();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Resolution> Resolve(string name)
        {
            await start.Task;
            try
            {
                return new Resolution(provider.GetRequiredKeyedService<ITransportReceiver>(name), null);
            }
            catch (InvalidOperationException error)
            {
                return new Resolution(null, error);
            }
        }
        var first = Task.Run(() => Resolve("first"));
        var later = Task.Run(() => Resolve("later"));
        start.SetResult();
        var results = await Task.WhenAll(first, later).WaitAsync(TimeSpan.FromSeconds(10));
        var winner = results.Where(result => result.Receiver is not null).ShouldHaveSingleItem().Receiver!;
        results.Where(result => result.Error is not null).ShouldHaveSingleItem();
        shared.Subscriptions.ShouldBeEmpty();
        A.CallTo(() => shared.Consumer.Close()).MustNotHaveHappened();
        A.CallTo(() => shared.Consumer.Dispose()).MustNotHaveHappened();
        shared.Enqueue("shared-topic", 11, [11]);
        (await winner.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem().Body.ToArray().ShouldBe([11]);
    }

    [Fact]
    public async Task LimitAliasExclusionToOneProvider()
    {
        var shared = new NativeFixture();
        var firstServices = Services();
        firstServices.AddSingleton(shared.Consumer);
        Add(firstServices, "first-provider-name", "first-group", "shared-topic");
        var secondServices = Services();
        secondServices.AddSingleton(shared.Consumer);
        Add(secondServices, "second-provider-name", "second-group", "shared-topic");
        await using var first = firstServices.BuildServiceProvider();
        await using var second = secondServices.BuildServiceProvider();

        first.GetRequiredKeyedService<ITransportReceiver>("first-provider-name")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(shared.Consumer);
        second.GetRequiredKeyedService<ITransportReceiver>("second-provider-name")
            .GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(shared.Consumer);
        // Constructibility is the provider-local contract; concurrent polling across providers is not promised.
        await first.DisposeAsync();
        await second.DisposeAsync();
        A.CallTo(() => shared.Consumer.Close()).MustNotHaveHappened();
        A.CallTo(() => shared.Consumer.Dispose()).MustNotHaveHappened();
    }

    [Fact]
    public async Task KeepTheFirstEndpointUsableWhenALaterRawFactoryFails()
    {
        var first = new NativeFixture();
        var expected = new InvalidOperationException("Later raw factory failed.");
        var services = Services();
        services.AddSingleton(first.Consumer);
        Add(services, "first", "first-group", "first-topic");
        Add(services, "later", "later-group", "later-topic");
        services.AddKeyedSingleton<IConsumer<string, byte[]>>("later", (_, _) => throw expected);
        await using var provider = services.BuildServiceProvider();

        Should.Throw<InvalidOperationException>(() => provider.GetRequiredKeyedService<ITransportReceiver>("later"))
            .ShouldBeSameAs(expected);
        first.Enqueue("first-topic", 1, [1]);
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>("first");
        (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem().Body.ToArray().ShouldBe([1]);
    }

    [Fact]
    public async Task RetainRawOwnershipAfterSessionConstructionFailsAndRetryTheOriginalEndpoint()
    {
        var shared = new NativeFixture();
        var rawFactoryCalls = 0;
        var loggerFailurePending = 1;
        var expected = new InvalidOperationException("The session logger failed after raw construction.");
        var loggerFactory = A.Fake<ILoggerFactory>();
        A.CallTo(() => loggerFactory.CreateLogger(A<string>._)).ReturnsLazily((string category) =>
        {
            if (category.EndsWith(".KafkaConsumerSession", StringComparison.Ordinal)
                && Volatile.Read(ref rawFactoryCalls) == 1
                && Interlocked.Exchange(ref loggerFailurePending, 0) == 1)
            {
                throw expected;
            }
            return A.Fake<ILogger>();
        });
        var services = Services();
        services.AddSingleton(loggerFactory);
        services.AddSingleton<IConsumer<string, byte[]>>(_ =>
        {
            Interlocked.Increment(ref rawFactoryCalls);
            return shared.Consumer;
        });
        Add(services, "first", "first-group", "shared-topic");
        Add(services, "later", "later-group", "shared-topic");
        services.AddKeyedSingleton("later", shared.Consumer);
        await using var provider = services.BuildServiceProvider();

        Should.Throw<InvalidOperationException>(() => provider.GetRequiredKeyedService<ITransportReceiver>("first"))
            .ShouldBeSameAs(expected);
        rawFactoryCalls.ShouldBe(1);
        loggerFailurePending.ShouldBe(0);
        Should.Throw<InvalidOperationException>(() => provider.GetRequiredKeyedService<ITransportReceiver>("later"));
        shared.Subscriptions.ShouldBeEmpty();
        A.CallTo(() => shared.Consumer.Consume(A<TimeSpan>._)).MustNotHaveHappened();
        A.CallTo(() => shared.Consumer.Close()).MustNotHaveHappened();
        A.CallTo(() => shared.Consumer.Dispose()).MustNotHaveHappened();

        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>("first");
        receiver.GetService(typeof(IConsumer<string, byte[]>)).ShouldBeSameAs(shared.Consumer);
        shared.Enqueue("shared-topic", 12, [12]);
        var message = (await receiver.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();
        message.Body.ToArray().ShouldBe([12]);
        await receiver.AcknowledgeAsync(message, CancellationToken.None);
        shared.Commits.ShouldHaveSingleItem().ShouldBe([new TopicPartitionOffset("shared-topic", 0, 13)]);
        rawFactoryCalls.ShouldBe(1);
        A.CallTo(() => shared.Consumer.Close()).MustNotHaveHappened();
        A.CallTo(() => shared.Consumer.Dispose()).MustNotHaveHappened();
    }

    [Fact]
    public async Task CaptureTopicAndConsumerLimitsBeforeCallingAnExternalNativeFactory()
    {
        var first = new NativeFixture();
        var later = new NativeFixture();
        var factoryCalls = 0;
        var services = Services();
        services.AddSingleton(first.Consumer);
        Add(services, "first", "first-group", "first-topic");
        Add(services, "later", "later-group", "captured-topic");
        services.Configure<KafkaOptions>("later", options =>
        {
            options.Consumer.MaxPayloadBytes = 4;
            options.Consumer.MaxBatchSize = 2;
            // Only the supplied native client owns its native configuration. Framework default-client
            // validation must not be newly applied to an external consumer on this receive path.
            options.AdditionalConfig["security.protocol"] = "not-a-native-protocol";
        });
        services.AddKeyedSingleton<IConsumer<string, byte[]>>("later", (sp, _) =>
        {
            Interlocked.Increment(ref factoryCalls);
            var original = sp.GetRequiredService<IOptionsMonitor<KafkaOptions>>().Get("later");
            original.Topic = "mutated-topic";
            original.Consumer.MaxPayloadBytes = 1;
            original.Consumer.MaxBatchSize = 1;
            original.AdditionalConfig["security.protocol"] = "still-not-a-native-protocol";
            return later.Consumer;
        });
        await using var provider = services.BuildServiceProvider();
        var originalOptions = provider.GetRequiredService<IOptionsMonitor<KafkaOptions>>().Get("later");
        originalOptions.Topic.ShouldBe("captured-topic");
        originalOptions.Consumer.MaxPayloadBytes.ShouldBe(4);
        originalOptions.Consumer.MaxBatchSize.ShouldBe(2);
        var receiver = provider.GetRequiredKeyedService<ITransportReceiver>("later");
        factoryCalls.ShouldBe(1);
        originalOptions.Topic.ShouldBe("mutated-topic");
        originalOptions.Consumer.MaxPayloadBytes.ShouldBe(1);
        originalOptions.Consumer.MaxBatchSize.ShouldBe(1);
        originalOptions.AdditionalConfig["security.protocol"].ShouldBe("still-not-a-native-protocol");

        later.Enqueue("captured-topic", 0, [1, 2]);
        later.Enqueue("captured-topic", 1, [3, 4]);
        var batch = await receiver.ReceiveAsync(2, CancellationToken.None);
        batch.Count.ShouldBe(2);
        batch[0].Body.ToArray().ShouldBe([1, 2]);
        batch[1].Body.ToArray().ShouldBe([3, 4]);
        later.Subscriptions.ShouldHaveSingleItem().ShouldBe(["captured-topic"]);
        await receiver.AcknowledgeAsync(batch[0], CancellationToken.None);
        await receiver.AcknowledgeAsync(batch[1], CancellationToken.None);
        var subscriber = provider.GetRequiredKeyedService<ITransportSubscriber>("later");
        later.Enqueue("captured-topic", 2, [5, 6]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        later.OnEmpty = stop.Cancel;
        byte[]? subscriberBody = null;
        await subscriber.SubscribeAsync((message, _) =>
        {
            subscriberBody = message.Body.ToArray();
            stop.Cancel();
            return Task.FromResult(MessageAction.Acknowledge);
        }, stop.Token);
        subscriberBody.ShouldBe([5, 6]);
        factoryCalls.ShouldBe(1);
    }

    [Fact]
    public async Task KeepProgressIndependentWhenTwoNativeClientsReturnIdenticalCoordinates()
    {
        var first = new NativeFixture();
        var later = new NativeFixture();
        var services = Services();
        services.AddSingleton(first.Consumer);
        Add(services, "first", "first-group", "shared-topic");
        Add(services, "later", "later-group", "shared-topic");
        services.AddKeyedSingleton("later", later.Consumer);
        await using var provider = services.BuildServiceProvider();
        var a = provider.GetRequiredKeyedService<ITransportReceiver>("first");
        var b = provider.GetRequiredKeyedService<ITransportReceiver>("later");
        first.Enqueue("shared-topic", 10, [1]);
        later.Enqueue("shared-topic", 10, [2]);
        var messageA = (await a.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();
        var messageB = (await b.ReceiveAsync(1, CancellationToken.None)).ShouldHaveSingleItem();
        messageA.MessageId.ShouldBe(messageB.MessageId);
        messageA.Body.ToArray().ShouldBe([1]);
        messageB.Body.ToArray().ShouldBe([2]);

        await b.AcknowledgeAsync(messageB, CancellationToken.None);
        first.Commits.ShouldBeEmpty();
        later.Commits.ShouldHaveSingleItem().ShouldBe([new TopicPartitionOffset("shared-topic", 0, 11)]);
        await a.AcknowledgeAsync(messageA, CancellationToken.None);
        first.Commits.ShouldHaveSingleItem().ShouldBe([new TopicPartitionOffset("shared-topic", 0, 11)]);
    }

    private static ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        return services;
    }

    private static void Add(ServiceCollection services, string name, string group, string topic, bool useFraming = false)
    {
        services.AddKafkaTransport(name, builder =>
        {
            builder.BootstrapServers("unused:9092")
                .RequireTls(false)
                .ConfigureConsumer(consumer => consumer.GroupId(group).EnableAutoCommit(false))
                .MapTopic<MappedMessage>(topic);
            if (useFraming)
            {
                builder.UseSchemaRegistry();
            }
        });
        services.Configure<KafkaOptions>(name, options => options.Topic = topic);
    }

    private static ServiceCollection AliasedServices(IConsumer<string, byte[]> shared)
    {
        var services = Services();
        services.AddSingleton(shared);
        Add(services, "first", "first-group", "shared-topic");
        Add(services, "later", "later-group", "shared-topic");
        services.AddKeyedSingleton("later", shared);
        return services;
    }

    private sealed class MappedMessage;
    private sealed record Resolution(ITransportReceiver? Receiver, InvalidOperationException? Error);

    private sealed class NativeFixture
    {
        private readonly ConcurrentQueue<KafkaRecord> _records = new();
        internal IConsumer<string, byte[]> Consumer { get; } = A.Fake<IConsumer<string, byte[]>>();
        internal ConcurrentQueue<string[]> Subscriptions { get; } = new();
        internal ConcurrentQueue<TopicPartitionOffset[]> Commits { get; } = new();
        internal Action? OnEmpty { get; set; }

        internal NativeFixture()
        {
            A.CallTo(() => Consumer.Subscribe(A<IEnumerable<string>>._))
                .Invokes((IEnumerable<string> topics) => Subscriptions.Enqueue(topics.ToArray()));
            A.CallTo(() => Consumer.Subscribe(A<string>._))
                .Invokes((string topic) => Subscriptions.Enqueue([topic]));
            A.CallTo<KafkaRecord?>(() => Consumer.Consume(A<TimeSpan>._)).ReturnsLazily(() =>
            {
                if (_records.TryDequeue(out var record))
                {
                    return record;
                }
                OnEmpty?.Invoke();
                return null;
            });
            A.CallTo(() => Consumer.Commit(A<IEnumerable<TopicPartitionOffset>>._))
                .Invokes((IEnumerable<TopicPartitionOffset> positions) => Commits.Enqueue(positions.ToArray()));
        }

        internal void Enqueue(string topic, long offset, byte[] body) => _records.Enqueue(new KafkaRecord
        {
            Topic = topic,
            Partition = new Partition(0),
            Offset = new Offset(offset),
            Message = new Message<string, byte[]> { Key = "record", Value = body, Headers = new Headers() },
        });
    }
}
