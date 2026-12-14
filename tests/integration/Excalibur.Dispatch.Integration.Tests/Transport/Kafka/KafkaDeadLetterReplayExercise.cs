// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.InteropServices;
using System.Text;

using Confluent.Kafka;
using Confluent.Kafka.Admin;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

/// <summary>Public-manager exercises with actual source records, publications and broker checkpoints.</summary>
internal static class KafkaDeadLetterReplayExercise
{
	private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

	internal static async Task SelectedGapAsync(string bootstrapServers, CancellationToken cancellationToken)
	{
		using var fixture = await BrokerFixture.CreateAsync(bootstrapServers, cancellationToken).ConfigureAwait(false);
		await using var provider = fixture.BuildProvider();
		var manager = provider.GetRequiredKeyedService<IDeadLetterQueueManager>(fixture.Name);
		var messages = await ReadPairAsync(manager, cancellationToken).ConfigureAwait(false);
		fixture.AssertPair(messages);

		var partial = await manager.ReprocessDeadLetterMessagesAsync([messages[1]],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, cancellationToken).ConfigureAwait(false);
		var copied = fixture.ReadPublished(1, cancellationToken);
		copied.ShouldBe(["second"], "the later destination copy must actually exist before asserting source custody");
		var committed = fixture.Committed();
		(committed == Offset.Unset || committed.Value <= fixture.FirstOffset).ShouldBeTrue(
			"selecting the later record cannot commit past the omitted earlier record");
		partial.SuccessCount.ShouldBe(0);
		partial.FailureCount.ShouldBe(1);
		partial.TotalCount.ShouldBe(1);

		var replay = await manager.GetDeadLetterMessagesAsync(2, cancellationToken).ConfigureAwait(false);
		fixture.AssertPair(replay);
		var completed = await manager.ReprocessDeadLetterMessagesAsync([replay[0]],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, cancellationToken).ConfigureAwait(false);
		completed.SuccessCount.ShouldBe(1);
		fixture.Committed().Value.ShouldBe(fixture.SecondOffset + 1);
		fixture.ReadPublished(1, cancellationToken).ShouldBe(["first"], "hole closure must not republish the already terminal later record");
		fixture.AssertExactlyTwoDestinationCopies();
		partial.SuccessCount.ShouldBe(0, "a later successful call cannot rewrite the earlier partial result");
	}

	internal static async Task SameManagerReplayAsync(string bootstrapServers, CancellationToken cancellationToken)
	{
		using var fixture = await BrokerFixture.CreateAsync(bootstrapServers, cancellationToken).ConfigureAwait(false);
		await using var provider = fixture.BuildProvider(options =>
		{
			options.MaxTrackedRecords = 2;
			options.MaxRetainedBytes = 8192;
			options.MaxRetainedRecordBytes = 2048;
		});
		var manager = provider.GetRequiredKeyedService<IDeadLetterQueueManager>(fixture.Name);
		var first = await ReadPairAsync(manager, cancellationToken).ConfigureAwait(false);
		fixture.AssertPair(first);
		MemoryMarshal.TryGetArray(first[0].OriginalMessage.Body, out var buffer).ShouldBeTrue();
		buffer.Count.ShouldBeGreaterThan(0);
		buffer.Array.ShouldNotBeNull();
		buffer.Array[buffer.Offset] = (byte)'X';
		first[0].OriginalMessage.Body.Span[0].ShouldBe((byte)'X');
		first[0].OriginalMessage.Body = Encoding.UTF8.GetBytes("caller-mutated");
		first[0].Metadata["kafka_offset"] = "999999";

		var replay = await manager.GetDeadLetterMessagesAsync(2, cancellationToken).ConfigureAwait(false);
		fixture.AssertPair(replay);
		replay[0].ShouldNotBeSameAs(first[0]);
		var inventory = await manager.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);
		inventory.MessageCount.ShouldBe(2);
		fixture.Committed().ShouldBe(Offset.Unset);

		var result = await manager.ReprocessDeadLetterMessagesAsync(replay,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, cancellationToken).ConfigureAwait(false);
		result.SuccessCount.ShouldBe(2);
		fixture.Committed().Value.ShouldBe(fixture.SecondOffset + 1);
		fixture.ReadPublished(2, cancellationToken).ShouldBe(["first", "second"]);
		fixture.AssertExactlyTwoDestinationCopies();
	}

	internal static async Task ReorderedSuccessAsync(string bootstrapServers, CancellationToken cancellationToken)
	{
		using var fixture = await BrokerFixture.CreateAsync(bootstrapServers, cancellationToken).ConfigureAwait(false);
		await using var provider = fixture.BuildProvider();
		var manager = provider.GetRequiredKeyedService<IDeadLetterQueueManager>(fixture.Name);
		var messages = await ReadPairAsync(manager, cancellationToken).ConfigureAwait(false);
		fixture.AssertPair(messages);
		var result = await manager.ReprocessDeadLetterMessagesAsync([messages[1], messages[0]],
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, cancellationToken).ConfigureAwait(false);
		result.SuccessCount.ShouldBe(2);
		result.FailureCount.ShouldBe(0);
		result.TotalCount.ShouldBe(2);
		fixture.Committed().Value.ShouldBe(fixture.SecondOffset + 1);
		fixture.ReadPublished(2, cancellationToken).ShouldBe(["second", "first"]);
		fixture.AssertExactlyTwoDestinationCopies();
	}

	internal static async Task FreshGroupReplayAsync(string bootstrapServers, CancellationToken cancellationToken)
	{
		using var fixture = await BrokerFixture.CreateAsync(bootstrapServers, cancellationToken).ConfigureAwait(false);
		await using (var firstProvider = fixture.BuildProvider())
		{
			var manager = firstProvider.GetRequiredKeyedService<IDeadLetterQueueManager>(fixture.Name);
			fixture.AssertPair(await ReadPairAsync(manager, cancellationToken).ConfigureAwait(false));
			fixture.Committed().ShouldBe(Offset.Unset);
		}
		await using var restartedProvider = fixture.BuildProvider();
		var restarted = restartedProvider.GetRequiredKeyedService<IDeadLetterQueueManager>(fixture.Name);
		var replay = await ReadPairAsync(restarted, cancellationToken).ConfigureAwait(false);
		fixture.AssertPair(replay);
		var result = await restarted.ReprocessDeadLetterMessagesAsync(replay,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, cancellationToken).ConfigureAwait(false);
		result.SuccessCount.ShouldBe(2);
		fixture.Committed().Value.ShouldBe(fixture.SecondOffset + 1);
		fixture.ReadPublished(2, cancellationToken).ShouldBe(["first", "second"]);
		fixture.AssertExactlyTwoDestinationCopies();
	}

	internal static async Task FaultAndRawPurgeAsync(string bootstrapServers, string shape, CancellationToken cancellationToken)
	{
		using var fixture = await BrokerFixture.CreateAsync(bootstrapServers, cancellationToken, shape).ConfigureAwait(false);
		await using (var provider = fixture.BuildProvider(options =>
		{
			options.MaxTrackedRecords = 1;
			options.MaxRetainedBytes = 4096;
			options.MaxRetainedRecordBytes = 1024;
		}))
		{
			var manager = provider.GetRequiredKeyedService<IDeadLetterQueueManager>(fixture.Name);
			using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			budget.CancelAfter(Deadline);
			Exception? refusal = null;
			while (refusal is null)
			{
				budget.Token.ThrowIfCancellationRequested();
				try
				{
					(await manager.GetDeadLetterMessagesAsync(1, budget.Token).ConfigureAwait(false)).ShouldBeEmpty();
				}
				catch (FormatException exception) when (shape == "malformed") { refusal = exception; }
				catch (InvalidOperationException exception) when (shape == "oversize") { refusal = exception; }
			}
			fixture.Committed().ShouldBe(Offset.Unset);
			(await manager.PurgeAllTenantsDeadLetterQueueAsync(budget.Token).ConfigureAwait(false)).ShouldBe(2);
			fixture.Committed().Value.ShouldBe(fixture.SecondOffset + 1);
		}
		fixture.AssertFreshGroupIsAtEnd(cancellationToken);
		fixture.AssertDestinationEmpty();
	}

	internal static async Task SparseCommittedOffsetsAsync(string bootstrapServers, CancellationToken cancellationToken)
	{
		using var fixture = await BrokerFixture.CreateAsync(bootstrapServers, cancellationToken, "sparse").ConfigureAwait(false);
		fixture.SecondOffset.ShouldBeGreaterThan(fixture.FirstOffset + 1, "a real transaction control record must separate the visible source records");
		fixture.AssertReadCommittedSource(cancellationToken);
		await using var provider = fixture.BuildProvider();
		var manager = provider.GetRequiredKeyedService<IDeadLetterQueueManager>(fixture.Name);
		var messages = await ReadPairAsync(manager, cancellationToken).ConfigureAwait(false);
		fixture.AssertPair(messages);
		var result = await manager.ReprocessDeadLetterMessagesAsync(messages,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, cancellationToken).ConfigureAwait(false);
		result.SuccessCount.ShouldBe(2);
		fixture.Committed().Value.ShouldBe(fixture.SecondOffset + 1);
		fixture.ReadPublished(2, cancellationToken).ShouldBe(["first", "second"]);
		fixture.AssertExactlyTwoDestinationCopies();
	}

	internal static async Task FullCapacityEvictionRecoveryAsync(string bootstrapServers, CancellationToken cancellationToken)
	{
		using var fixture = await BrokerFixture.CreateAsync(bootstrapServers, cancellationToken).ConfigureAwait(false);
		await using var provider = fixture.BuildProvider(options =>
		{
			options.MaxTrackedRecords = 2;
			options.MaxRetainedBytes = 8192;
			options.MaxRetainedRecordBytes = 2048;
		}, options =>
		{
			options.Consumer.MaxPollIntervalMs = 10_000;
			options.Consumer.SessionTimeoutMs = 6_000;
		});
		var manager = provider.GetRequiredKeyedService<IDeadLetterQueueManager>(fixture.Name);
		var original = await ReadPairAsync(manager, cancellationToken).ConfigureAwait(false);
		fixture.AssertPair(original);
		// delay-ok: exceed the pinned real-client max.poll.interval; the failed commit below is the positive eviction witness.
		await Task.Delay(TimeSpan.FromSeconds(16), cancellationToken).ConfigureAwait(false);
		var failed = await manager.ReprocessDeadLetterMessagesAsync(original,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, cancellationToken).ConfigureAwait(false);
		failed.SuccessCount.ShouldBe(0);
		failed.FailureCount.ShouldBe(2);
		failed.Failures.Any(failure => failure.Exception is KafkaException).ShouldBeTrue("a real failed broker commit must stimulate recovery");
		fixture.Committed().ShouldBe(Offset.Unset);
		fixture.ReadPublished(2, cancellationToken).ShouldBe(["first", "second"]);
		fixture.AssertExactlyTwoDestinationCopies();

		using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		budget.CancelAfter(TimeSpan.FromSeconds(60));
		var observed = new Dictionary<string, DeadLetterMessage>(StringComparer.Ordinal);
		while (observed.Count < 2)
		{
			budget.Token.ThrowIfCancellationRequested();
			try
			{
				foreach (var message in await manager.GetDeadLetterMessagesAsync(2, budget.Token).ConfigureAwait(false))
					observed.TryAdd(message.OriginalMessage.Id, message);
			}
			catch (ConsumeException exception) when (exception.Error.Code == ErrorCode.Local_MaxPollExceeded)
			{
				// The pinned client may report this before it dispatches the lost/revoked callback.
			}
			catch (TimeoutException exception) when (exception.Message.Contains("still retiring its previous assignment", StringComparison.Ordinal))
			{
				// Release is bounded and remains pending; the same manager must make progress on a later call.
			}
		}
		var replay = observed.Values.OrderBy(message => long.Parse(message.Metadata["kafka_offset"], System.Globalization.CultureInfo.InvariantCulture)).ToArray();
		fixture.AssertPair(replay);
		var completed = await manager.ReprocessDeadLetterMessagesAsync(replay,
			new ReprocessOptions { RetryDelay = TimeSpan.Zero }, budget.Token).ConfigureAwait(false);
		completed.SuccessCount.ShouldBe(2);
		completed.FailureCount.ShouldBe(0);
		fixture.Committed().Value.ShouldBe(fixture.SecondOffset + 1);
		fixture.ReadPublished(2, budget.Token).ShouldBe(["first", "second"]);
		fixture.AssertDestinationCopies(4);
		failed.SuccessCount.ShouldBe(0);
	}

	private static async Task<IReadOnlyList<DeadLetterMessage>> ReadPairAsync(IDeadLetterQueueManager manager, CancellationToken cancellationToken)
	{
		using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		budget.CancelAfter(Deadline);
		var observed = new Dictionary<string, DeadLetterMessage>(StringComparer.Ordinal);
		while (observed.Count < 2)
		{
			budget.Token.ThrowIfCancellationRequested();
			foreach (var message in await manager.GetDeadLetterMessagesAsync(2, budget.Token).ConfigureAwait(false))
			{
				observed.TryAdd(message.OriginalMessage.Id, message);
			}
		}
		return observed.Values.OrderBy(message => long.Parse(message.Metadata["kafka_offset"], System.Globalization.CultureInfo.InvariantCulture)).ToArray();
	}

	private sealed class BrokerFixture : IDisposable
	{
		private readonly string _bootstrapServers;
		private readonly IConsumer<string, byte[]> _observer;
		private readonly IConsumer<string, byte[]> _destination;
		private readonly TopicPartition _sourcePartition;

		private BrokerFixture(string bootstrapServers, string name, string sourceTopic, string group, long firstOffset, long secondOffset)
		{
			_bootstrapServers = bootstrapServers;
			Name = name;
			SourceTopic = sourceTopic;
			Group = group;
			FirstOffset = firstOffset;
			SecondOffset = secondOffset;
			_sourcePartition = new TopicPartition(sourceTopic + ".dead-letter", new Partition(0));
			_observer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
			{
				BootstrapServers = bootstrapServers, GroupId = group, EnableAutoCommit = false, EnableAutoOffsetStore = false,
			}).Build();
			_destination = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
			{
				BootstrapServers = bootstrapServers, GroupId = "observe-" + name, EnableAutoCommit = false, EnableAutoOffsetStore = false,
			}).Build();
			_destination.Assign(new TopicPartitionOffset(sourceTopic, new Partition(0), Offset.Beginning));
		}

		internal string Name { get; }
		internal string SourceTopic { get; }
		internal string Group { get; }
		internal long FirstOffset { get; }
		internal long SecondOffset { get; }

		internal static async Task<BrokerFixture> CreateAsync(string bootstrapServers, CancellationToken cancellationToken, string shape = "ordinary")
		{
			var id = Guid.NewGuid().ToString("N");
			var source = "dlq-replay-" + id;
			var dlq = source + ".dead-letter";
			using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();
			await admin.CreateTopicsAsync(
				[new global::Confluent.Kafka.Admin.TopicSpecification { Name = source, NumPartitions = 1, ReplicationFactor = 1 },
				 new global::Confluent.Kafka.Admin.TopicSpecification { Name = dlq, NumPartitions = 1, ReplicationFactor = 1 }],
				new CreateTopicsOptions { RequestTimeout = Deadline, OperationTimeout = Deadline })
				.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
			var config = new ProducerConfig { BootstrapServers = bootstrapServers };
			if (shape == "sparse")
			{
				config.TransactionalId = "sparse-" + id;
				config.TransactionTimeoutMs = 10_000;
			}
			using var producer = new ProducerBuilder<string, byte[]>(config).Build();
			if (shape == "sparse") { producer.InitTransactions(Deadline); producer.BeginTransaction(); }
			var first = await ProduceAsync(producer, dlq, source, "first", cancellationToken, shape).ConfigureAwait(false);
			if (shape == "sparse") { producer.CommitTransaction(); producer.BeginTransaction(); }
			var second = await ProduceAsync(producer, dlq, source, "second", cancellationToken).ConfigureAwait(false);
			if (shape == "sparse") producer.CommitTransaction();
			else second.Offset.Value.ShouldBe(first.Offset.Value + 1);
			return new BrokerFixture(bootstrapServers, "dlq-" + id, source, "dlq-group-" + id, first.Offset.Value, second.Offset.Value);
		}

		internal ServiceProvider BuildProvider(Action<KafkaDeadLetterOptions>? configureDlq = null, Action<KafkaOptions>? configureKafka = null)
		{
			var services = new ServiceCollection();
			services.AddLogging();
			services.AddKafkaTransport(Name, kafka => kafka.BootstrapServers(_bootstrapServers).RequireTls(false)
				.ConfigureConsumer(consumer => consumer.GroupId("main-" + Group).AutoOffsetReset(KafkaOffsetReset.Earliest).EnableAutoCommit(false)));
			// Current DLQ constructors consume unnamed options. Keep both copies identical in this one-endpoint
			// exercise; named-selector isolation is a separately tracked contract, not its prefix test seam.
			services.Configure<KafkaOptions>(Name, options => { options.Topic = SourceTopic; configureKafka?.Invoke(options); });
			services.Configure<KafkaOptions>(options => { options.Topic = SourceTopic; configureKafka?.Invoke(options); });
			services.AddKafkaDeadLetterQueue(Name, options =>
			{
				options.ConsumerGroupId = Group;
				options.ConsumeTimeout = TimeSpan.FromMilliseconds(100);
				configureDlq?.Invoke(options);
			});
			return services.BuildServiceProvider();
		}

		internal Offset Committed() => _observer.Committed([_sourcePartition], TimeSpan.FromSeconds(10)).Single().Offset;

		internal void AssertExactlyTwoDestinationCopies() => AssertDestinationCopies(2);

		internal void AssertDestinationCopies(int expected)
		{
			// This fixture owns a fresh single-partition destination with no transaction/control records
			// and no other writer. All expected publications have completed before this positive broker query.
			var destination = new TopicPartition(SourceTopic, new Partition(0));
			_destination.QueryWatermarkOffsets(destination, TimeSpan.FromSeconds(10)).High.Value.ShouldBe(expected);
			_destination.Position(destination).Value.ShouldBe(expected);
		}

		internal void AssertDestinationEmpty() => _destination.QueryWatermarkOffsets(
			new TopicPartition(SourceTopic, new Partition(0)), TimeSpan.FromSeconds(10)).High.Value.ShouldBe(0);

		internal void AssertFreshGroupIsAtEnd(CancellationToken cancellationToken)
		{
			using var reader = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
			{
				BootstrapServers = _bootstrapServers, GroupId = Group, AutoOffsetReset = AutoOffsetReset.Earliest,
				EnableAutoCommit = false, EnableAutoOffsetStore = false, EnablePartitionEof = true,
			}).Build();
			reader.Subscribe(_sourcePartition.Topic);
			using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			budget.CancelAfter(Deadline);
			while (true)
			{
				budget.Token.ThrowIfCancellationRequested();
				var record = reader.Consume(TimeSpan.FromMilliseconds(100));
				if (record is null) continue;
				record.IsPartitionEOF.ShouldBeTrue("a fresh same-group reader must not rediscover deliberately purged records");
				record.Offset.Value.ShouldBe(SecondOffset + 1);
				return;
			}
		}

		internal void AssertReadCommittedSource(CancellationToken cancellationToken)
		{
			using var reader = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
			{
				BootstrapServers = _bootstrapServers, GroupId = "committed-observer-" + Name,
				EnableAutoCommit = false, EnableAutoOffsetStore = false, IsolationLevel = IsolationLevel.ReadCommitted,
			}).Build();
			reader.Assign(new TopicPartitionOffset(_sourcePartition, Offset.Beginning));
			using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			budget.CancelAfter(Deadline);
			var records = new List<global::Confluent.Kafka.ConsumeResult<string, byte[]>>();
			while (records.Count < 2)
			{
				budget.Token.ThrowIfCancellationRequested();
				var record = reader.Consume(TimeSpan.FromMilliseconds(100));
				if (record is not null && !record.IsPartitionEOF) records.Add(record);
			}
			records.Select(record => record.Offset.Value).ShouldBe([FirstOffset, SecondOffset]);
			records.Select(record => Encoding.UTF8.GetString(record.Message.Value)).ShouldBe(["first", "second"]);
		}

		internal void AssertPair(IReadOnlyList<DeadLetterMessage> messages)
		{
			messages.Count.ShouldBe(2);
			AssertRecord(messages[0], FirstOffset, "first");
			AssertRecord(messages[1], SecondOffset, "second");
		}

		internal IReadOnlyList<string> ReadPublished(int count, CancellationToken cancellationToken)
		{
			using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			budget.CancelAfter(Deadline);
			var bodies = new List<string>();
			while (bodies.Count < count)
			{
				budget.Token.ThrowIfCancellationRequested();
				var record = _destination.Consume(TimeSpan.FromMilliseconds(100));
				if (record is not null && !record.IsPartitionEOF) bodies.Add(Encoding.UTF8.GetString(record.Message.Value));
			}
			return bodies;
		}

		public void Dispose()
		{
			_destination.Dispose();
			_observer.Dispose();
		}

		private void AssertRecord(DeadLetterMessage message, long offset, string body)
		{
			message.OriginalMessage.Id.ShouldBe($"{_sourcePartition.Topic}:0:{offset}");
			message.Metadata["kafka_topic"].ShouldBe(_sourcePartition.Topic);
			message.Metadata["kafka_partition"].ShouldBe("0");
			message.Metadata["kafka_offset"].ShouldBe(offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
			Encoding.UTF8.GetString(message.OriginalMessage.Body.Span).ShouldBe(body);
			message.OriginalSource.ShouldBe(SourceTopic);
		}

		private static async Task<DeliveryResult<string, byte[]>> ProduceAsync(IProducer<string, byte[]> producer,
			string dlq, string source, string text, CancellationToken cancellationToken, string shape = "ordinary")
		{
			var headers = new Headers { { "dlq_original_topic", Encoding.UTF8.GetBytes(source) }, { "dlq_reason", Encoding.UTF8.GetBytes("replay-control") } };
			if (shape == "malformed") headers.Add("dlq_attempt_count", Encoding.UTF8.GetBytes("not-an-integer"));
			var result = await producer.ProduceAsync(new TopicPartition(dlq, new Partition(0)), new Message<string, byte[]>
			{
				Key = "source-key", Value = shape == "oversize" ? new byte[4096] : Encoding.UTF8.GetBytes(text), Headers = headers,
			}, cancellationToken).WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
			result.Status.ShouldBe(PersistenceStatus.Persisted);
			return result;
		}
	}
}
