// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Linq.Expressions;
using System.Text;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using KafkaRecord = global::Confluent.Kafka.ConsumeResult<string, byte[]>;

namespace Excalibur.Dispatch.Transport.Tests.Kafka.DeadLetter;

/// <summary>Public composition controls; native-client substitutes are unit fault seams, not broker evidence.</summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
[Trait("Pattern", "Registration")]
public sealed class KafkaDeadLetterEndpointIsolationShould
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void KeepNamedDeadLetterConfigurationOutOfOtherNamesAndTheLegacyNamespace(bool configurationSection)
	{
		var services = new ServiceCollection();
		services.AddKafkaDeadLetterQueue(options =>
		{
			options.TopicSuffix = ".legacy";
			options.ConsumerGroupId = "legacy-group";
			options.MaxDeliveryAttempts = 17;
		});
		Register(services, "orders", ".orders", "orders-group", 7, configurationSection);
		Register(services, "audit", ".audit", "audit-group", 11, configurationSection);
		using var provider = services.BuildServiceProvider();
		var monitor = provider.GetRequiredService<IOptionsMonitor<KafkaDeadLetterOptions>>();
		AssertOptions(monitor.Get("orders"), ".orders", "orders-group", 7);
		AssertOptions(monitor.Get("audit"), ".audit", "audit-group", 11);
		AssertOptions(provider.GetRequiredService<IOptions<KafkaDeadLetterOptions>>().Value, ".legacy", "legacy-group", 17);
	}

	[Fact]
	public void PreserveExactCaseSensitiveEndpointNames()
	{
		var services = new ServiceCollection();
		Register(services, "orders", ".lower", "lower-group", 3, false);
		Register(services, "Orders", ".upper", "upper-group", 9, false);
		using var provider = services.BuildServiceProvider();
		var options = provider.GetRequiredService<IOptionsMonitor<KafkaDeadLetterOptions>>();
		AssertOptions(options.Get("orders"), ".lower", "lower-group", 3);
		AssertOptions(options.Get("Orders"), ".upper", "upper-group", 9);
	}

	[Fact]
	public void RetainRepeatedNamedConfigurationWithoutAddingDisposableManagerAliases()
	{
		var services = new ServiceCollection();
		services.AddKafkaDeadLetterQueue("orders", options => options.TopicSuffix = ".retained");
		services.AddKafkaDeadLetterQueue("orders", options => options.ConsumerGroupId = "later-group");
		using var provider = services.BuildServiceProvider();
		var namedOptions = provider.GetRequiredService<IOptionsMonitor<KafkaDeadLetterOptions>>().Get("orders");
		namedOptions.TopicSuffix.ShouldBe(".retained");
		namedOptions.ConsumerGroupId.ShouldBe("later-group");
		services.Count(descriptor => descriptor.IsKeyedService
			&& descriptor.ServiceType == typeof(IDeadLetterQueueManager)
			&& Equals(descriptor.ServiceKey, "orders")).ShouldBe(1);
	}

	[Theory]
	[InlineData("before", false)]
	[InlineData("between", false)]
	[InlineData("after", false)]
	[InlineData("before", true)]
	[InlineData("between", true)]
	[InlineData("after", true)]
	public void PreserveAnExplicitCustomManagerAtItsExactKey(string position, bool configurationSection)
	{
		var services = new ServiceCollection();
		var custom = A.Fake<IDeadLetterQueueManager>();
		// The old framework alias resolves this unkeyed service. A positive custom-resolution test
		// must never reach it, and this trap avoids accidentally constructing a native Kafka client.
		services.AddSingleton<KafkaDeadLetterQueueManager>(_ =>
			throw new InvalidOperationException("The framework selected its unkeyed manager instead of the explicit keyed custom manager."));
		if (position == "before") services.AddKeyedSingleton("orders", custom);
		Register(services, "orders", ".first", "first-group", 3, configurationSection);
		if (position == "between") services.AddKeyedSingleton("orders", custom);
		Register(services, "orders", ".second", "second-group", 5, configurationSection);
		if (position == "after") services.AddKeyedSingleton("orders", custom);
		using var provider = services.BuildServiceProvider();
		provider.GetRequiredKeyedService<IDeadLetterQueueManager>("orders").ShouldBeSameAs(custom);
		provider.GetKeyedService<IDeadLetterQueueManager>("Orders").ShouldBeNull();
	}

	[Fact]
	public void CarryTheFluentCloudEventCallbackToEachNameBeforeCoreProducerConfiguration()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddKafkaTransport("orders", kafka => kafka.BootstrapServers("orders-broker:9092")
			.ConfigureCloudEvents(options =>
			{
				options.Producer.EnableCompression = false;
				options.Producer.MaxMessageSizeBytes = 32_768;
				options.Producer.CompressionType = KafkaCompressionType.Snappy;
				options.Producer.AcknowledgmentLevel = KafkaAckLevel.Leader;
				options.Producer.RetrySettings.MaxRetryAttempts = 7;
				options.Producer.RetrySettings.RetryDelay = TimeSpan.FromMilliseconds(123);
				options.Producer.RetrySettings.UseJitter = false;
			})
			.ConfigureProducer(producer => producer.CompressionType(KafkaCompressionType.Gzip).Acks(KafkaAckLevel.All)));
		services.AddKafkaTransport("audit", kafka => kafka.BootstrapServers("audit-broker:9092")
			.ConfigureCloudEvents(options =>
			{
				options.Producer.EnableCompression = true;
				options.Producer.MaxMessageSizeBytes = 65_536;
				options.Producer.CompressionType = KafkaCompressionType.Snappy;
				options.Producer.RetrySettings.MaxRetryAttempts = 9;
				options.Producer.RetrySettings.RetryDelay = TimeSpan.FromMilliseconds(234);
			})
			.ConfigureProducer(producer => producer.CompressionType(KafkaCompressionType.Lz4)));
		using var provider = services.BuildServiceProvider();
		var monitor = provider.GetRequiredService<IOptionsMonitor<KafkaCloudEventOptions>>();
		var orders = monitor.Get("orders").Producer;
		orders.EnableCompression.ShouldBeFalse();
		orders.MaxMessageSizeBytes.ShouldBe(32_768);
		orders.RetrySettings.MaxRetryAttempts.ShouldBe(7);
		orders.RetrySettings.RetryDelay.ShouldBe(TimeSpan.FromMilliseconds(123));
		orders.RetrySettings.UseJitter.ShouldBeFalse();
		orders.CompressionType.ShouldBe(KafkaCompressionType.Gzip, "the later core producer configuration keeps precedence");
		orders.AcknowledgmentLevel.ShouldBe(KafkaAckLevel.All);
		var audit = monitor.Get("audit").Producer;
		audit.EnableCompression.ShouldBeTrue();
		audit.MaxMessageSizeBytes.ShouldBe(65_536);
		audit.RetrySettings.MaxRetryAttempts.ShouldBe(9);
		audit.RetrySettings.RetryDelay.ShouldBe(TimeSpan.FromMilliseconds(234));
		audit.CompressionType.ShouldBe(KafkaCompressionType.Lz4);
		var unnamed = provider.GetRequiredService<IOptions<KafkaCloudEventOptions>>().Value.Producer;
		unnamed.MaxMessageSizeBytes.ShouldBe(65_536, "the retained unnamed callback still follows registration order");
		unnamed.CompressionType.ShouldBe(KafkaCompressionType.Lz4);
	}

	[Fact]
	public void RetainLegacyUnnamedDeadLetterConfigurationAsAPositiveControl()
	{
		var services = new ServiceCollection();
		services.AddKafkaDeadLetterQueue(options =>
		{
			options.TopicSuffix = ".legacy";
			options.ConsumerGroupId = "legacy-group";
			options.MaxDeliveryAttempts = 17;
		});
		using var provider = services.BuildServiceProvider();
		AssertOptions(provider.GetRequiredService<IOptions<KafkaDeadLetterOptions>>().Value, ".legacy", "legacy-group", 17);
	}

	[Fact]
	public async Task FreezeBothClientConfigurationsAndRetainedPolicyBeforeTheFirstNativeBuild()
	{
		var clients = new NativeClients();
		var services = ClientServices(clients);
		ConfigureNamespace(services, "orders", "original", KafkaCompressionType.Gzip);
		services.AddKafkaDeadLetterQueue("orders", options =>
		{
			options.TopicSuffix = ".original";
			options.ConsumerGroupId = "original-dlq";
			options.MaxTrackedRecords = 1;
			options.ConsumeTimeout = TimeSpan.FromMilliseconds(13);
		});
		services.Configure<KafkaRetryOptions>(options =>
		{
			options.UseExponentialBackoff = true;
			options.UseJitter = false;
			options.RetryDelay = TimeSpan.FromMilliseconds(1);
			options.MaxRetryDelay = TimeSpan.FromMilliseconds(1);
		});
		using var provider = services.BuildServiceProvider();
		var connection = provider.GetRequiredService<IOptionsMonitor<KafkaOptions>>().Get("orders");
		var publishing = provider.GetRequiredService<IOptionsMonitor<KafkaCloudEventOptions>>().Get("orders");
		var policy = provider.GetRequiredService<IOptionsMonitor<KafkaDeadLetterOptions>>().Get("orders");
		var retry = provider.GetRequiredService<IOptions<KafkaRetryOptions>>().Value;
		clients.AfterProducerBuild = () =>
		{
			connection.BootstrapServers = "mutated:9092";
			connection.Topic = "mutated-source";
			connection.AdditionalConfig["client.id"] = "mutated-client";
			publishing.Producer.CompressionType = KafkaCompressionType.Lz4;
			publishing.Producer.MaxMessageSizeBytes = 16_384;
			policy.TopicSuffix = ".mutated";
			policy.ConsumerGroupId = "mutated-group";
			policy.MaxTrackedRecords = 100;
			policy.ConsumeTimeout = TimeSpan.FromSeconds(8);
			retry.RetryDelay = TimeSpan.FromMilliseconds(-1);
		};
		var manager = provider.GetRequiredKeyedService<IDeadLetterQueueManager>("orders");
		connection.Topic.ShouldBe("mutated-source", "the adversarial factory callback must actually run");
		retry.RetryDelay.ShouldBe(TimeSpan.FromMilliseconds(-1), "the original policy must really become invalid after capture");
		clients.ProducerConfigurations.ShouldHaveSingleItem().BootstrapServers.ShouldBe("original:9092");
		clients.ProducerConfigurations[0].CompressionType.ShouldBe(CompressionType.Gzip);
		clients.ConsumerConfigurations.ShouldHaveSingleItem().BootstrapServers.ShouldBe("original:9092");
		clients.ConsumerConfigurations[0].ClientId.ShouldBe("original-client");
		clients.ConsumerConfigurations[0].GroupId.ShouldBe("original-dlq");
		await manager.MoveToDeadLetterAsync(Message("copy"), "reason", null, TestContext.Current.CancellationToken);
		clients.Publications.ShouldHaveSingleItem().Topic.ShouldBe("original-source.original");
		clients.Records.Enqueue(Record("original-source.original", "original-source", 0));
		clients.Records.Enqueue(Record("original-source.original", "original-source", 1));
		var first = (await manager.GetDeadLetterMessagesAsync(2, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
		clients.Polls.ShouldHaveSingleItem().ShouldBe(TimeSpan.FromMilliseconds(13));
		(await manager.GetDeadLetterMessagesAsync(2, TestContext.Current.CancellationToken)).ShouldHaveSingleItem()
			.OriginalMessage.Id.ShouldBe(first.OriginalMessage.Id);
		clients.Polls.Count.ShouldBe(1, "the captured capacity must prevent another poll while the first record remains owed");
		var replay = await manager.ReprocessDeadLetterMessagesAsync([first], new ReprocessOptions
		{
			RemoveFromDlq = false,
			RetryDelay = TimeSpan.FromMilliseconds(1),
		}, TestContext.Current.CancellationToken);
		replay.SuccessCount.ShouldBe(1, "the captured valid retry policy must survive mutation to a rejected negative base delay");
		replay.FailureCount.ShouldBe(0);
		clients.Publications.Last().Topic.ShouldBe("original-source");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task SelectTheLastRegistrationModeAsOneCoherentNamespace(bool legacyLast)
	{
		var clients = new NativeClients();
		var services = ClientServices(clients);
		ConfigureNamespace(services, Microsoft.Extensions.Options.Options.DefaultName, "legacy", KafkaCompressionType.Gzip);
		ConfigureNamespace(services, "default", "named", KafkaCompressionType.Lz4);
		RegisterMode(services, !legacyLast);
		RegisterMode(services, legacyLast);
		RegisterMode(services, legacyLast);
		using var provider = services.BuildServiceProvider();
		var manager = provider.GetRequiredKeyedService<IDeadLetterQueueManager>("default");
		var expected = legacyLast ? "legacy" : "named";
		await manager.MoveToDeadLetterAsync(Message("mode"), "reason", null, TestContext.Current.CancellationToken);
		await manager.GetDeadLetterMessagesAsync(1, TestContext.Current.CancellationToken);
		AssertNamespace(clients, expected, legacyLast ? CompressionType.Gzip : CompressionType.Lz4);
		services.Count(descriptor => descriptor.IsKeyedService && descriptor.ServiceType == typeof(IDeadLetterQueueManager)
			&& Equals(descriptor.ServiceKey, "default")).ShouldBe(1);
		provider.GetService<KafkaDeadLetterQueueManager>().ShouldBeNull();
		provider.GetService<KafkaDeadLetterProducer>().ShouldBeNull();
		provider.GetService<KafkaDeadLetterConsumer>().ShouldBeNull();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PreserveAnAlreadyBuiltProviderWhenTheServiceCollectionLaterChangesMode(bool firstLegacy)
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSingleton(static _ => new NativeClients());
		services.AddSingleton(provider => provider.GetRequiredService<NativeClients>().Factory);
		ConfigureNamespace(services, Microsoft.Extensions.Options.Options.DefaultName, "old-legacy", KafkaCompressionType.Gzip);
		ConfigureNamespace(services, "default", "old-named", KafkaCompressionType.Lz4);
		RegisterMode(services, firstLegacy);
		using var firstProvider = services.BuildServiceProvider();
		// Providers snapshot descriptors. These new actions contain independent immutable string values.
		ConfigureNamespace(services, Microsoft.Extensions.Options.Options.DefaultName, "new-legacy", KafkaCompressionType.Gzip);
		ConfigureNamespace(services, "default", "new-named", KafkaCompressionType.Lz4);
		RegisterMode(services, !firstLegacy);
		using var secondProvider = services.BuildServiceProvider();
		var second = secondProvider.GetRequiredKeyedService<IDeadLetterQueueManager>("default");
		var first = firstProvider.GetRequiredKeyedService<IDeadLetterQueueManager>("default");
		await second.MoveToDeadLetterAsync(Message("second"), "reason", null, TestContext.Current.CancellationToken);
		await first.MoveToDeadLetterAsync(Message("first"), "reason", null, TestContext.Current.CancellationToken);
		var firstClients = firstProvider.GetRequiredService<NativeClients>();
		var secondClients = secondProvider.GetRequiredService<NativeClients>();
		firstClients.ShouldNotBeSameAs(secondClients);
		firstClients.ProducerConfigurations.ShouldHaveSingleItem().BootstrapServers.ShouldBe(firstLegacy ? "old-legacy:9092" : "old-named:9092");
		secondClients.ProducerConfigurations.ShouldHaveSingleItem().BootstrapServers.ShouldBe(firstLegacy ? "new-named:9092" : "new-legacy:9092");
		firstClients.ConsumerConfigurations.ShouldHaveSingleItem().GroupId.ShouldBe(firstLegacy ? "legacy-dlq" : "named-dlq");
		secondClients.ConsumerConfigurations.ShouldHaveSingleItem().GroupId.ShouldBe(firstLegacy ? "named-dlq" : "legacy-dlq");
		firstClients.Publications.ShouldHaveSingleItem().Topic.ShouldBe(firstLegacy ? "old-legacy-source.legacy" : "old-named-source.named");
		secondClients.Publications.ShouldHaveSingleItem().Topic.ShouldBe(firstLegacy ? "new-named-source.named" : "new-legacy-source.legacy");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void RetainTheOtherModesStartupValidationWhenTheSelectedModeIsValid(bool invalidLegacy)
	{
		var clients = new NativeClients();
		var services = ClientServices(clients);
		ConfigureNamespace(services, Microsoft.Extensions.Options.Options.DefaultName, "legacy", KafkaCompressionType.Gzip);
		ConfigureNamespace(services, "default", "named", KafkaCompressionType.Lz4);
		if (invalidLegacy) services.AddKafkaDeadLetterQueue(options => options.MaxTrackedRecords = 0);
		else services.AddKafkaDeadLetterQueue("default", options => options.MaxTrackedRecords = 0);
		RegisterMode(services, !invalidLegacy);
		using var provider = services.BuildServiceProvider();
		provider.GetRequiredKeyedService<IDeadLetterQueueManager>("default").ShouldNotBeNull();
		clients.ProducerBuilds.ShouldBe(1);
		Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RefuseLegacyDefaultOnReceiveBeforeResolvingTheSourceClient(bool subscriber)
	{
		var clients = new NativeClients();
		var services = ClientServices(clients);
		var sourceResolutions = 0;
		services.AddSingleton<IConsumer<string, byte[]>>(_ =>
		{
			sourceResolutions++;
			throw new InvalidOperationException("The source client must remain unresolved behind the default-mode guard.");
		});
		services.AddKafkaTransport("default", kafka => kafka.BootstrapServers("unused:9092").RequireTls(false)
			.ConfigureConsumer(consumer => consumer.GroupId("source-group")));
		services.Configure<KafkaOptions>(options => options.Topic = "legacy-source");
		services.AddKafkaDeadLetterQueue();
		await using var provider = services.BuildServiceProvider();
		var failure = subscriber
			? Should.Throw<InvalidOperationException>(() => provider.GetRequiredKeyedService<ITransportSubscriber>("default"))
			: Should.Throw<InvalidOperationException>(() => provider.GetRequiredKeyedService<ITransportReceiver>("default"));
		failure.Message.ShouldContain("AddKafkaDeadLetterQueue(\"default\"");
		sourceResolutions.ShouldBe(0);
		clients.Polls.ShouldBeEmpty();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PermitExplicitNamedOrOpaqueCustomDefaultAndReachActualReceive(bool customManager)
	{
		var clients = new NativeClients();
		var services = ClientServices(clients);
		var native = A.Fake<IConsumer<string, byte[]>>();
		services.AddSingleton<IConsumer<string, byte[]>>(_ => native);
		services.AddKafkaTransport("default", kafka => kafka.BootstrapServers("unused:9092").RequireTls(false)
			.ConfigureConsumer(consumer => consumer.GroupId("source-group")));
		services.Configure<KafkaOptions>("default", options => options.Topic = "source-topic");
		services.AddKafkaDeadLetterQueue();
		var custom = A.Fake<IDeadLetterQueueManager>();
		if (customManager) services.AddKeyedSingleton("default", custom);
		else services.AddKafkaDeadLetterQueue("default");
		var records = new Queue<KafkaRecord>([Record("source-topic", "source-topic", 7)]);
		A.CallTo<KafkaRecord?>(() => native.Consume(A<TimeSpan>._))
			.ReturnsLazily(() => records.TryDequeue(out var record) ? record : null);
		await using var provider = services.BuildServiceProvider();
		var manager = provider.GetRequiredKeyedService<IDeadLetterQueueManager>("default");
		if (customManager) manager.ShouldBeSameAs(custom);
		else clients.ProducerBuilds.ShouldBe(1, "the explicit named manager must be genuinely constructed");
		var receiver = provider.GetRequiredKeyedService<ITransportReceiver>("default");
		var message = (await receiver.ReceiveAsync(1, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
		message.Source.ShouldBe("source-topic");
		message.MessageId.ShouldBe("source-topic:0:7");
		message.Body.ToArray().ShouldBe(Encoding.UTF8.GetBytes("record-7"));
		A.CallTo(() => native.Consume(A<TimeSpan>._)).MustHaveHappenedOnceExactly();
	}

	[Theory]
	[InlineData("producer-throw")]
	[InlineData("producer-null")]
	[InlineData("builder-throw")]
	[InlineData("builder-null")]
	[InlineData("consumer-throw")]
	[InlineData("consumer-null")]
	[InlineData("reader-log")]
	[InlineData("manager-log")]
	public void RollBackOnlyAcquiredPrivateHandlesAndPreserveTheConstructionFailure(string fault)
	{
		var clients = new NativeClients { Fault = fault };
		var failure = clients.ConstructionFailure;
		var readerLogger = new FaultLogger<KafkaDeadLetterConsumer>();
		var managerLogger = new FaultLogger<KafkaDeadLetterQueueManager>();
		if (fault == "reader-log") readerLogger.StartupFailure = failure;
		if (fault == "manager-log") managerLogger.StartupFailure = failure;
		// Cleanup is independently fallible, including its diagnostics. None may replace acquisition failure.
		A.CallTo(() => clients.Producer.Dispose()).Throws(new InvalidOperationException("writer cleanup"));
		A.CallTo(() => clients.Consumer.Close()).Throws(new InvalidOperationException("reader close"));
		A.CallTo(() => clients.Consumer.Dispose()).Throws(new InvalidOperationException("reader dispose"));
		readerLogger.ThrowCleanup = true;
		var services = ClientServices(clients);
		services.AddSingleton<ILogger<KafkaDeadLetterConsumer>>(readerLogger);
		services.AddSingleton<ILogger<KafkaDeadLetterQueueManager>>(managerLogger);
		ConfigureNamespace(services, "orders", "named", KafkaCompressionType.Gzip);
		services.AddKafkaDeadLetterQueue("orders");
		using var provider = services.BuildServiceProvider();
		var observed = Should.Throw<InvalidOperationException>(() => provider.GetRequiredKeyedService<IDeadLetterQueueManager>("orders"));
		clients.ProducerBuilds.ShouldBe(1);
		if (fault.EndsWith("null", StringComparison.Ordinal)) observed.Message.ShouldContain("returned no");
		else observed.ShouldBeSameAs(failure);
		var acquiredProducer = !fault.StartsWith("producer-", StringComparison.Ordinal);
		var acquiredConsumer = fault is "reader-log" or "manager-log";
		clients.ConsumerBuilderCalls.ShouldBe(acquiredProducer ? 1 : 0);
		clients.ConsumerBuilds.ShouldBe(fault is "consumer-throw" or "consumer-null" or "reader-log" or "manager-log" ? 1 : 0);
		AssertCalls(() => clients.Producer.Dispose(), acquiredProducer);
		AssertCalls(() => clients.Consumer.Close(), acquiredConsumer);
		AssertCalls(() => clients.Consumer.Dispose(), acquiredConsumer);
		A.CallTo(() => clients.Consumer.Unsubscribe()).MustNotHaveHappened();
		if (acquiredConsumer) readerLogger.CleanupAttempts.ShouldBe(2);
		if (fault == "reader-log") readerLogger.StartupAttempts.ShouldBe(1);
		if (fault == "manager-log") managerLogger.StartupAttempts.ShouldBe(1);
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public async Task FinishEveryOwnedCleanupAttemptAndUnrelatedDiDisposalExactlyOnce(bool asynchronous, bool loggingThrows)
	{
		var clients = new NativeClients();
		var readerLogger = new FaultLogger<KafkaDeadLetterConsumer> { ThrowCleanup = loggingThrows };
		var writerLogger = new FaultLogger<KafkaDeadLetterProducer> { ThrowCleanup = loggingThrows };
		var business = A.Fake<IProducer<string, byte[]>>();
		var services = ClientServices(clients);
		services.AddSingleton<IProducer<string, byte[]>>(_ => business);
		services.AddSingleton<ILogger<KafkaDeadLetterConsumer>>(readerLogger);
		services.AddSingleton<ILogger<KafkaDeadLetterProducer>>(writerLogger);
		ConfigureNamespace(services, "orders", "named", KafkaCompressionType.Gzip);
		services.AddKafkaDeadLetterQueue("orders");
		await using var provider = services.BuildServiceProvider();
		provider.GetRequiredService<IProducer<string, byte[]>>().ShouldBeSameAs(business);
		var manager = provider.GetRequiredKeyedService<IDeadLetterQueueManager>("orders");
		await manager.GetDeadLetterMessagesAsync(1, TestContext.Current.CancellationToken);
		clients.Subscriptions.ShouldHaveSingleItem().ShouldBe("named-source.dead-letter");
		clients.ProducerBuilds.ShouldBe(1);
		clients.ConsumerBuilds.ShouldBe(1);
		A.CallTo(() => clients.Consumer.Unsubscribe()).Throws(new InvalidOperationException("unsubscribe"));
		A.CallTo(() => clients.Consumer.Close()).Throws(new InvalidOperationException("close"));
		A.CallTo(() => clients.Consumer.Dispose()).Throws(new InvalidOperationException("reader dispose"));
		A.CallTo(() => clients.Producer.Dispose()).Throws(new InvalidOperationException("writer dispose"));
		if (asynchronous) await provider.DisposeAsync();
		else provider.Dispose();
		((IDisposable)manager).Dispose();
		A.CallTo(() => clients.Consumer.Unsubscribe()).MustHaveHappenedOnceExactly();
		A.CallTo(() => clients.Consumer.Close()).MustHaveHappenedOnceExactly();
		A.CallTo(() => clients.Consumer.Dispose()).MustHaveHappenedOnceExactly();
		A.CallTo(() => clients.Producer.Dispose()).MustHaveHappenedOnceExactly();
		A.CallTo(() => business.Dispose()).MustHaveHappenedOnceExactly();
		readerLogger.CleanupAttempts.ShouldBe(3);
		writerLogger.CleanupAttempts.ShouldBe(1);
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public async Task RouteDirectAdapterPoisonAndRejectThroughTheResolvedEndpointManager(bool subscriber, bool malformed)
	{
		var first = new NativeClients();
		var second = new NativeClients();
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSingleton(new KafkaDeadLetterClientFactory(
			config => (config.BootstrapServers == "first:9092" ? first : second).Factory.CreateProducer(config),
			config => (config.BootstrapServers == "first:9092" ? first : second).Factory.CreateConsumerBuilder(config)));
		ConfigureNamespace(services, "orders", "first", KafkaCompressionType.Gzip);
		ConfigureNamespace(services, "audit", "second", KafkaCompressionType.Lz4);
		services.AddKafkaDeadLetterQueue("orders", options => options.TopicSuffix = ".orders");
		services.AddKafkaDeadLetterQueue("audit", options => options.TopicSuffix = ".audit");
		using var provider = services.BuildServiceProvider();
		var a = provider.GetRequiredKeyedService<IDeadLetterQueueManager>("orders");
		var b = provider.GetRequiredKeyedService<IDeadLetterQueueManager>("audit");
		a.ShouldNotBeSameAs(b);
		await RouteDirectAsync(a, first, "first-body", subscriber, malformed);
		second.Publications.ShouldBeEmpty("routing endpoint A must not invoke endpoint B's writer");
		await RouteDirectAsync(b, second, "second-body", subscriber, malformed);
		var firstCopy = first.Publications.ShouldHaveSingleItem();
		var secondCopy = second.Publications.ShouldHaveSingleItem();
		firstCopy.Topic.ShouldBe("same-source.orders");
		secondCopy.Topic.ShouldBe("same-source.audit");
		firstCopy.Message.Value.ShouldBe(Encoding.UTF8.GetBytes("first-body"));
		secondCopy.Message.Value.ShouldBe(Encoding.UTF8.GetBytes("second-body"));
		Encoding.UTF8.GetString(firstCopy.Message.Headers.GetLastBytes("dlq_original_topic")).ShouldBe("same-source");
		Encoding.UTF8.GetString(secondCopy.Message.Headers.GetLastBytes("dlq_original_topic")).ShouldBe("same-source");
	}

	private static async Task RouteDirectAsync(IDeadLetterQueueManager manager, NativeClients destination,
		string body, bool subscriber, bool malformed)
	{
		var native = A.Fake<IConsumer<string, byte[]>>();
		var record = Record("same-source", "same-source", 10);
		record.Message.Value = Encoding.UTF8.GetBytes(body);
		if (malformed)
		{
			// The interval fits TimeSpan, but adding the Unix epoch exceeds DateTime.MaxValue.
			// This is a unit-native conversion fault, not a claim about the real broker's timestamp policy.
			record.Message.Timestamp = new Timestamp(DateTime.MaxValue.Ticks / TimeSpan.TicksPerMillisecond, TimestampType.CreateTime);
			Should.Throw<ArgumentOutOfRangeException>(() => _ = record.Message.Timestamp.UtcDateTime);
		}
		var available = new Queue<KafkaRecord>([record]);
		A.CallTo<KafkaRecord?>(() => native.Consume(A<TimeSpan>._))
			.ReturnsLazily(() => available.TryDequeue(out var value) ? value : null);
		using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
		stop.CancelAfter(TimeSpan.FromSeconds(10));
		var commits = new List<long>();
		var copiesAtCommit = new List<int>();
		A.CallTo(() => native.Commit(A<IEnumerable<TopicPartitionOffset>>._)).Invokes((IEnumerable<TopicPartitionOffset> offsets) =>
		{
			commits.AddRange(offsets.Select(offset => offset.Offset.Value));
			copiesAtCommit.Add(destination.Publications.Count);
			stop.Cancel();
		});
		var progress = new KafkaPartitionProgress();
		progress.OnPartitionsAssigned([record.TopicPartition]);
		var router = new KafkaPoisonRecordRouter(manager, null, "direct-adapter", NullLogger.Instance);
		KafkaTransportReceiver? receiver = null;
		KafkaTransportSubscriber? push = null;
		Task? subscription = null;
		var delivered = 0;
		try
		{
			if (subscriber)
			{
				push = new KafkaTransportSubscriber(native, "direct-adapter", NullLogger<KafkaTransportSubscriber>.Instance,
					progress: progress, poison: router);
				subscription = push.SubscribeAsync((message, _) =>
				{
					delivered++;
					message.Body.ToArray().ShouldBe(Encoding.UTF8.GetBytes(body));
					return Task.FromResult(MessageAction.Reject);
				}, stop.Token);
				await subscription.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
			}
			else
			{
				receiver = new KafkaTransportReceiver(native, "direct-adapter", NullLogger<KafkaTransportReceiver>.Instance,
					progress: progress, poison: router);
				var received = await receiver.ReceiveAsync(1, TestContext.Current.CancellationToken);
				if (malformed) received.ShouldBeEmpty();
				else
				{
					var message = received.ShouldHaveSingleItem();
					delivered++;
					await receiver.RejectAsync(message, "explicit rejection", false, TestContext.Current.CancellationToken);
				}
			}
			delivered.ShouldBe(malformed ? 0 : 1);
			commits.ShouldBe([11L]);
			copiesAtCommit.ShouldBe([1], "source progress requires the matching private producer's completed copy");
			if (malformed)
			{
				Encoding.UTF8.GetString(destination.Publications.ShouldHaveSingleItem().Message.Headers.GetLastBytes("dlq_exception_type"))
					.ShouldContain(nameof(ArgumentOutOfRangeException));
			}
		}
		finally
		{
			await stop.CancelAsync();
			if (receiver is not null) await receiver.DisposeAsync();
			if (push is not null) await push.DisposeAsync();
			else native.Dispose(); // The direct receiver borrows; the direct subscriber owns its native client.
			if (subscription is not null)
				await subscription.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
		}
	}

	private static ServiceCollection ClientServices(NativeClients clients)
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSingleton(clients.Factory);
		return services;
	}

	private static void ConfigureNamespace(IServiceCollection services, string name, string prefix, KafkaCompressionType compression)
	{
		services.Configure<KafkaOptions>(name, options =>
		{
			options.BootstrapServers = prefix + ":9092";
			options.Topic = prefix + "-source";
			options.RequireTls = false;
			options.AdditionalConfig["client.id"] = prefix + "-client";
		});
		services.Configure<KafkaCloudEventOptions>(name, options =>
		{
			options.Producer.EnableCompression = true;
			options.Producer.CompressionType = compression;
		});
	}

	private static void RegisterMode(IServiceCollection services, bool legacy)
	{
		if (legacy)
		{
			services.AddKafkaDeadLetterQueue(options =>
			{
				options.TopicSuffix = ".legacy";
				options.ConsumerGroupId = "legacy-dlq";
			});
		}
		else
		{
			services.AddKafkaDeadLetterQueue("default", options =>
			{
				options.TopicSuffix = ".named";
				options.ConsumerGroupId = "named-dlq";
			});
		}
	}

	private static void AssertNamespace(NativeClients clients, string expected, CompressionType compression)
	{
		clients.ProducerConfigurations.ShouldHaveSingleItem().BootstrapServers.ShouldBe(expected + ":9092");
		clients.ProducerConfigurations[0].CompressionType.ShouldBe(compression);
		clients.ConsumerConfigurations.ShouldHaveSingleItem().BootstrapServers.ShouldBe(expected + ":9092");
		clients.ConsumerConfigurations[0].GroupId.ShouldBe(expected + "-dlq");
		clients.Publications.ShouldHaveSingleItem().Topic.ShouldBe(expected + "-source." + expected);
		clients.Subscriptions.ShouldHaveSingleItem().ShouldBe(expected + "-source." + expected);
	}

	private static TransportMessage Message(string id) => new() { Id = id, Body = Encoding.UTF8.GetBytes(id) };

	private static KafkaRecord Record(string topic, string originalSource, long offset) => new()
	{
		Topic = topic,
		Partition = new Partition(0),
		Offset = new Offset(offset),
		Message = new Message<string, byte[]>
		{
			Key = "record-" + offset,
			Value = Encoding.UTF8.GetBytes("record-" + offset),
			Headers = new Headers { { "dlq_original_topic", Encoding.UTF8.GetBytes(originalSource) } },
		},
	};

	private static void AssertCalls(Expression<Action> call, bool once)
	{
		if (once) A.CallTo(call).MustHaveHappenedOnceExactly();
		else A.CallTo(call).MustNotHaveHappened();
	}

	private sealed class NativeClients
	{
		private readonly List<TopicPartition> _assignment = [];
		private CallbackConsumerBuilder? _builder;

		internal NativeClients()
		{
			Factory = new KafkaDeadLetterClientFactory(BuildProducer, BuildConsumerBuilder);
			A.CallTo(() => Producer.ProduceAsync(A<string>._, A<Message<string, byte[]>>._, A<CancellationToken>._))
				.ReturnsLazily((string topic, Message<string, byte[]> message, CancellationToken _) =>
				{
					Publications.Add((topic, message));
					return Task.FromResult(new DeliveryResult<string, byte[]>
					{
						Topic = topic, Partition = new Partition(0), Offset = new Offset(Publications.Count - 1),
						Status = PersistenceStatus.Persisted, Message = message,
					});
				});
			A.CallTo(() => Consumer.Assignment).ReturnsLazily(() => _assignment.ToList());
			A.CallTo(() => Consumer.Position(A<TopicPartition>._)).Returns(new Offset(0));
			A.CallTo(() => Consumer.Committed(A<IEnumerable<TopicPartition>>._, A<TimeSpan>._))
				.ReturnsLazily((IEnumerable<TopicPartition> partitions, TimeSpan _) =>
					partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset)).ToList());
			A.CallTo(() => Consumer.Subscribe(A<string>._)).Invokes((string topic) =>
			{
				Subscriptions.Add(topic);
				var partitions = new List<TopicPartition> { new(topic, new Partition(0)) };
				(_builder ?? throw new InvalidOperationException("The production reader must install its callbacks before subscribing."))
					.Assign(Consumer, partitions);
				_assignment.AddRange(partitions);
			});
			A.CallTo<KafkaRecord?>(() => Consumer.Consume(A<TimeSpan>._)).ReturnsLazily((TimeSpan timeout) =>
			{
				Polls.Add(timeout);
				return Records.TryDequeue(out var record) ? record : null;
			});
		}

		internal KafkaDeadLetterClientFactory Factory { get; }
		internal IProducer<string, byte[]> Producer { get; } = A.Fake<IProducer<string, byte[]>>();
		internal IConsumer<string, byte[]> Consumer { get; } = A.Fake<IConsumer<string, byte[]>>();
		internal List<ProducerConfig> ProducerConfigurations { get; } = [];
		internal List<ConsumerConfig> ConsumerConfigurations { get; } = [];
		internal List<(string Topic, Message<string, byte[]> Message)> Publications { get; } = [];
		internal List<string> Subscriptions { get; } = [];
		internal List<TimeSpan> Polls { get; } = [];
		internal Queue<KafkaRecord> Records { get; } = new();
		internal Action? AfterProducerBuild { get; set; }
		internal string? Fault { get; init; }
		internal InvalidOperationException ConstructionFailure { get; } = new("native construction failed");
		internal int ProducerBuilds { get; private set; }
		internal int ConsumerBuilderCalls { get; private set; }
		internal int ConsumerBuilds { get; private set; }

		private IProducer<string, byte[]> BuildProducer(ProducerConfig config)
		{
			ProducerBuilds++;
			ProducerConfigurations.Add(new ProducerConfig(config.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)));
			if (Fault == "producer-throw") throw ConstructionFailure;
			if (Fault == "producer-null") return null!;
			AfterProducerBuild?.Invoke();
			return Producer;
		}

		private ConsumerBuilder<string, byte[]> BuildConsumerBuilder(ConsumerConfig config)
		{
			ConsumerBuilderCalls++;
			ConsumerConfigurations.Add(new ConsumerConfig(config.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)));
			if (Fault == "builder-throw") throw ConstructionFailure;
			if (Fault == "builder-null") return null!;
			_builder = new CallbackConsumerBuilder(config, () =>
			{
				ConsumerBuilds++;
				if (Fault == "consumer-throw") throw ConstructionFailure;
				return Fault == "consumer-null" ? null! : Consumer;
			});
			return _builder;
		}
	}

	private sealed class CallbackConsumerBuilder(ConsumerConfig config, Func<IConsumer<string, byte[]>> build)
		: ConsumerBuilder<string, byte[]>(config)
	{
		public override IConsumer<string, byte[]> Build()
		{
			PartitionsAssignedHandler.ShouldNotBeNull();
			PartitionsRevokedHandler.ShouldNotBeNull();
			PartitionsLostHandler.ShouldNotBeNull();
			return build();
		}

		internal void Assign(IConsumer<string, byte[]> consumer, List<TopicPartition> partitions) =>
			_ = PartitionsAssignedHandler(consumer, partitions);
	}

	private sealed class FaultLogger<T> : ILogger<T>
	{
		internal Exception? StartupFailure { get; set; }
		internal bool ThrowCleanup { get; set; }
		internal int StartupAttempts { get; private set; }
		internal int CleanupAttempts { get; private set; }
		public bool IsEnabled(LogLevel logLevel) => true;
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			if (exception is not null)
			{
				CleanupAttempts++;
				if (ThrowCleanup) throw new InvalidOperationException("cleanup diagnostic failed");
			}
			else
			{
				StartupAttempts++;
				if (StartupFailure is not null) throw StartupFailure;
			}
		}
	}

	private static void AssertOptions(KafkaDeadLetterOptions options, string suffix, string group, int attempts)
	{
		options.TopicSuffix.ShouldBe(suffix);
		options.ConsumerGroupId.ShouldBe(group);
		options.MaxDeliveryAttempts.ShouldBe(attempts);
	}

	private static void Register(IServiceCollection services, string name, string suffix, string group, int attempts, bool configurationSection)
	{
		if (configurationSection)
		{
			var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
			{
				[nameof(KafkaDeadLetterOptions.TopicSuffix)] = suffix,
				[nameof(KafkaDeadLetterOptions.ConsumerGroupId)] = group,
				[nameof(KafkaDeadLetterOptions.MaxDeliveryAttempts)] = attempts.ToString(System.Globalization.CultureInfo.InvariantCulture),
			}).Build();
			services.AddKafkaDeadLetterQueue(name, configuration);
		}
		else
		{
			services.AddKafkaDeadLetterQueue(name, options =>
			{
				options.TopicSuffix = suffix;
				options.ConsumerGroupId = group;
				options.MaxDeliveryAttempts = attempts;
			});
		}
	}
}
