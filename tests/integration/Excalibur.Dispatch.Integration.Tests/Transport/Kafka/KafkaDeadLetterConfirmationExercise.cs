// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Text;

using Confluent.Kafka;
using Confluent.Kafka.Admin;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.DependencyInjection;

using KafkaRecord = global::Confluent.Kafka.ConsumeResult<string, byte[]>;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

/// <summary>Public DI and real read-committed observers; no replacement manager, producer, or source ledger.</summary>
internal static class KafkaDeadLetterConfirmationExercise
{
	private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

	internal static async Task<Result> RunAsync(string bootstrapServers, bool transactionalBusiness, CancellationToken cancellationToken)
	{
		var checks = new Checks();
		ErrorCode? fencingCode = null;
		var id = Guid.NewGuid().ToString("N");
		var name = "confirmation-" + id;
		var source = "confirmation-source-" + id;
		var dlq = source + ".dead-letter";
		var businessTopic = "confirmation-business-" + id;
		var group = "confirmation-dlq-" + id;
		var transactionId = "business-transaction-" + id;
		using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();
		await admin.CreateTopicsAsync(
			new[] { source, dlq, businessTopic }.Select(topic => new global::Confluent.Kafka.Admin.TopicSpecification
			{
				Name = topic, NumPartitions = 1, ReplicationFactor = 1,
			}), new CreateTopicsOptions { RequestTimeout = Deadline, OperationTimeout = Deadline })
			.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);

		var services = new ServiceCollection();
		services.AddLogging();
		services.AddKafkaTransport(name, kafka => kafka.BootstrapServers(bootstrapServers).RequireTls(false)
			.ConfigureProducer(producer =>
			{
				producer.Acks(KafkaAckLevel.All);
				if (transactionalBusiness) producer.EnableTransactions(transactionId);
			})
			.ConfigureConsumer(consumer => consumer.GroupId("business-group-" + id).EnableAutoCommit(false)));
		// Existing DLQ composition reads unnamed options. This is deliberately a single endpoint with
		// identical named/default configuration; named routing isolation belongs to a separate contract.
		services.Configure<KafkaOptions>(name, ConfigureEndpoint);
		services.Configure<KafkaOptions>(ConfigureEndpoint);
		services.Configure<KafkaCloudEventOptions>(options =>
		{
			options.Producer.EnableTransactions = transactionalBusiness;
			options.Producer.TransactionalId = transactionId;
		});
		services.AddKafkaDeadLetterQueue(name, options =>
		{
			options.ConsumerGroupId = group;
			options.ConsumeTimeout = TimeSpan.FromMilliseconds(100);
		});
		await using var provider = services.BuildServiceProvider();
		var business = provider.GetRequiredService<IProducer<string, byte[]>>();
		var manager = provider.GetRequiredKeyedService<IDeadLetterQueueManager>(name);
		using var dlqObserver = Observer(bootstrapServers, "observe-dlq-" + id, dlq);
		using var destinationObserver = Observer(bootstrapServers, "observe-destination-" + id, source);
		using var checkpointObserver = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
		{
			BootstrapServers = bootstrapServers, GroupId = group, EnableAutoCommit = false, EnableAutoOffsetStore = false,
		}).Build();
		var transactionOpen = false;
		try
		{
			if (transactionalBusiness)
			{
				business.InitTransactions(Deadline);
				business.BeginTransaction();
				transactionOpen = true;
			}
			var businessWrite = await business.ProduceAsync(businessTopic,
				new Message<string, byte[]> { Key = "business", Value = Encoding.UTF8.GetBytes("business-body") }, cancellationToken)
				.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
			checks.Check(businessWrite.Status == PersistenceStatus.Persisted, "The business control write must be persisted.");

			var firstLocation = await manager.MoveToDeadLetterAsync(Message("first-copy"), "confirmation-control", null, cancellationToken)
				.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
			// This read MUST finish while the business transaction is still open. Persisted within that
			// transaction is insufficient: aborting it would erase a copy already trusted by settlement.
			var first = ReadRecord(dlqObserver, cancellationToken);
			AssertCopy(checks, first, "first-copy", source);
			checks.Check(firstLocation == $"{dlq}:0:{first.Offset.Value}", "The confirmed location must identify the observed first copy.");
			checks.Check(checkpointObserver.Committed([new TopicPartition(dlq, 0)], Deadline).Single().Offset == Offset.Unset,
				"A copy must not advance the DLQ replay group before reprocessing.");

			if (transactionalBusiness)
			{
				checks.Check(transactionOpen, "The first copy must be visible before aborting the active business transaction.");
				business.AbortTransaction();
				transactionOpen = false;
				// Positive readback after the business abort: the same copy remains committed and visible.
				dlqObserver.Seek(first.TopicPartitionOffset);
				var afterAbort = ReadRecord(dlqObserver, cancellationToken);
				checks.Check(afterAbort.TopicPartitionOffset.Equals(first.TopicPartitionOffset), "Business abort must retain the exact DLQ copy position.");
				checks.Check(afterAbort.Message.Value.AsSpan().SequenceEqual(first.Message.Value), "Business abort must retain the exact DLQ copy bytes.");

				using var fencer = new ProducerBuilder<string, byte[]>(new ProducerConfig
				{
					BootstrapServers = bootstrapServers, TransactionalId = transactionId, TransactionTimeoutMs = 60_000,
				}).Build();
				fencer.InitTransactions(Deadline);
				KafkaException? fenced = null;
				try
				{
					business.BeginTransaction();
					_ = await business.ProduceAsync(businessTopic,
						new Message<string, byte[]> { Key = "fenced", Value = [1] }, cancellationToken)
						.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
				}
				catch (KafkaException exception) { fenced = exception; }
				checks.Check(fenced is not null, "The competing transaction epoch must actually refuse the business producer.");
				// A delivery report can describe a purged message without exposing the producer's fatal flag.
				// The transaction API checks the fatal state under the same native lock used to set it.
				KafkaException? transactionFailure = null;
				try { business.BeginTransaction(); }
				catch (KafkaException exception) { transactionFailure = exception; }
				checks.Check(transactionFailure is not null, "The fenced producer must also refuse the separate transaction-state operation.");
				checks.Check(transactionFailure.Error.IsFatal,
					$"The transaction API must report the fatal producer state. Exception={transactionFailure.GetType().Name}; Code={transactionFailure.Error.Code}; IsFatal={transactionFailure.Error.IsFatal}; Reason={transactionFailure.Error.Reason}");
				fencingCode = transactionFailure.Error.Code;
				checks.Check(fencingCode is ErrorCode.Local_Fenced or ErrorCode.ProducerFenced,
					$"Expected transaction fencing, not an unrelated fatal error: {fencingCode}.");
			}

			var secondLocation = await manager.MoveToDeadLetterAsync(Message("second-copy"), "confirmation-control", null, cancellationToken)
				.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
			var second = ReadRecord(dlqObserver, cancellationToken);
			AssertCopy(checks, second, "second-copy", source);
			checks.Check(secondLocation == $"{dlq}:0:{second.Offset.Value}", "The confirmed location must identify the observed second copy.");
			var records = await ReadPairAsync(manager, cancellationToken).ConfigureAwait(false);
			checks.Check(records.Select(record => Encoding.UTF8.GetString(record.OriginalMessage.Body.Span)).SequenceEqual(["first-copy", "second-copy"]),
				"The actual manager must read both exact copied bodies in order.");
			checks.Check(records.All(record => record.OriginalSource == source), "Both copies must retain the original source topic.");
			var replayed = await manager.ReprocessDeadLetterMessagesAsync(records,
				new ReprocessOptions { RetryDelay = TimeSpan.Zero }, cancellationToken)
				.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
			checks.Check(replayed.SuccessCount == 2, "Both confirmed reprocess operations must succeed.");
			checks.Check(replayed.FailureCount == 0, "Neither independent reprocess operation may fail.");
			checks.Check(checkpointObserver.Committed([new TopicPartition(dlq, 0)], Deadline).Single().Offset.Value == second.Offset.Value + 1,
				"The broker checkpoint must follow the complete confirmed DLQ prefix.");
			checks.Check(ReadRecord(destinationObserver, cancellationToken).Message.Value.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes("first-copy")),
				"The first reprocessed body must reach the exact original topic.");
			checks.Check(ReadRecord(destinationObserver, cancellationToken).Message.Value.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes("second-copy")),
				"The second reprocessed body must reach the exact original topic.");
			// This fresh destination has no other writer and no transaction/control records.
			checks.Check(destinationObserver.QueryWatermarkOffsets(new TopicPartition(source, 0), Deadline).High.Value == 2,
				"The exclusively owned nontransactional destination must contain exactly two copies.");
			checks.Check(destinationObserver.Position(new TopicPartition(source, 0)).Value == 2, "The destination observer must consume both copies.");
		}
		finally
		{
			if (transactionOpen) business.AbortTransaction();
		}
		return new Result(checks.Count, transactionalBusiness, fencingCode);

		void ConfigureEndpoint(KafkaOptions options)
		{
			options.BootstrapServers = bootstrapServers;
			options.Topic = source;
			options.RequireTls = false;
			options.SecurityProtocol = SecurityProtocol.Plaintext;
		}
	}

	private static TransportMessage Message(string body) => new() { Id = body, Body = Encoding.UTF8.GetBytes(body) };

	private static IConsumer<string, byte[]> Observer(string bootstrapServers, string group, string topic)
	{
		var observer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
		{
			BootstrapServers = bootstrapServers, GroupId = group, EnableAutoCommit = false,
			EnableAutoOffsetStore = false, IsolationLevel = IsolationLevel.ReadCommitted,
		}).Build();
		observer.Assign(new TopicPartitionOffset(topic, new Partition(0), Offset.Beginning));
		return observer;
	}

	private static KafkaRecord ReadRecord(IConsumer<string, byte[]> observer, CancellationToken cancellationToken)
	{
		using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		budget.CancelAfter(Deadline);
		while (true)
		{
			budget.Token.ThrowIfCancellationRequested();
			var record = observer.Consume(TimeSpan.FromMilliseconds(100));
			if (record is not null && !record.IsPartitionEOF) return record;
		}
	}

	private static void AssertCopy(Checks checks, KafkaRecord record, string body, string source)
	{
		checks.Check(record.Message.Value.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(body)), "The DLQ copy bytes differ.");
		checks.Check(record.Message.Key == body, "The DLQ copy must retain its message key.");
		checks.Check(Encoding.UTF8.GetString(record.Message.Headers.GetLastBytes("dlq_original_topic")) == source,
			"The DLQ copy must retain its source-topic header.");
	}

	private static async Task<IReadOnlyList<DeadLetterMessage>> ReadPairAsync(IDeadLetterQueueManager manager, CancellationToken cancellationToken)
	{
		using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		budget.CancelAfter(Deadline);
		var observed = new Dictionary<string, DeadLetterMessage>(StringComparer.Ordinal);
		while (observed.Count < 2)
		{
			budget.Token.ThrowIfCancellationRequested();
			foreach (var record in await manager.GetDeadLetterMessagesAsync(2, budget.Token).ConfigureAwait(false))
				observed.TryAdd(record.OriginalMessage.Id, record);
		}
		return observed.Values.OrderBy(record => long.Parse(record.Metadata["kafka_offset"], System.Globalization.CultureInfo.InvariantCulture)).ToArray();
	}

	internal readonly record struct Result(int Checks, bool TransactionalBusiness, ErrorCode? FencingCode);

	private sealed class Checks
	{
		internal int Count { get; private set; }
		internal void Check([DoesNotReturnIf(false)] bool condition, string message)
		{
			if (!condition) throw new InvalidOperationException(message);
			Count++;
		}
	}
}
