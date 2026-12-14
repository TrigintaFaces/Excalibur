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

/// <summary>Real keyed managers and broker evidence; no replacement writer, reader, or receipt registry.</summary>
internal static class KafkaDeadLetterEndpointIsolationExercise
{
	private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

	internal static async Task<Result> RunAsync(string brokerA, string brokerB, CancellationToken cancellationToken)
	{
		var checks = new Checks();
		checks.Check(!string.Equals(brokerA, brokerB, StringComparison.Ordinal), "Two distinct broker endpoints are required.");
		var id = Guid.NewGuid().ToString("N");
		var source = "endpoint-source-" + id;
		var dlq = source + ".dead-letter";
		var nameA = "orders-" + id;
		var nameB = "audit-" + id;
		var groupA = "dlq-a-" + id;
		var groupB = "dlq-b-" + id;
		await CreateTopicsAsync(brokerA, source, dlq, cancellationToken).ConfigureAwait(false);
		await CreateTopicsAsync(brokerB, source, dlq, cancellationToken).ConfigureAwait(false);

		var services = new ServiceCollection();
		services.AddLogging();
		Register(services, nameA, brokerA, source, groupA);
		Register(services, nameB, brokerB, source, groupB);
		// Both endpoints intentionally have the same topic ID. Preserve that shared unnamed topic
		// for the old implementation's B-positive control, without giving A B's named connectivity.
		services.Configure<KafkaOptions>(options => options.Topic = source);
		await using var provider = services.BuildServiceProvider();
		var a = provider.GetRequiredKeyedService<IDeadLetterQueueManager>(nameA);
		var b = provider.GetRequiredKeyedService<IDeadLetterQueueManager>(nameB);
		using var rawA = Observer(brokerA, "observe-a-" + id, dlq);
		using var rawB = Observer(brokerB, "observe-b-" + id, dlq);
		using var destinationA = Observer(brokerA, "destination-a-" + id, source);
		using var destinationB = Observer(brokerB, "destination-b-" + id, source);
		// These clients never subscribe or assign; querying commits must not join/rebalance a group.
		using var ownA = CheckpointObserver(brokerA, groupA);
		using var ownB = CheckpointObserver(brokerB, groupB);
		using var foreignA = CheckpointObserver(brokerB, groupA);
		using var foreignB = CheckpointObserver(brokerA, groupB);

		// B is registered last. Its successful copy/read establishes a positive control before
		// testing whether the old unnamed fallback silently routes A onto B's broker as well.
		var locationB = await MoveAsync(b, "b-first", "reason-b", cancellationToken).ConfigureAwait(false);
		AssertCopy(checks, ReadRecord(rawB, cancellationToken), "b-first", source, locationB);
		var firstB = await ReadOneAsync(b, "b-first", cancellationToken).ConfigureAwait(false);
		AssertStats(checks, await b.GetStatisticsAsync(cancellationToken).ConfigureAwait(false), "reason-b", "b-first");
		AssertCommit(checks, ownB, dlq, Offset.Unset, "B inspection cannot earn removal.");

		var locationA = await MoveAsync(a, "a-first", "reason-a", cancellationToken).ConfigureAwait(false);
		AssertCopy(checks, ReadRecord(rawA, cancellationToken), "a-first", source, locationA);
		var firstA = await ReadOneAsync(a, "a-first", cancellationToken).ConfigureAwait(false);
		AssertStats(checks, await a.GetStatisticsAsync(cancellationToken).ConfigureAwait(false), "reason-a", "a-first");
		checks.Check(!ReferenceEquals(a, b), "Distinct keys cannot alias one disposable framework manager.");
		checks.Check(firstA.Metadata["kafka_topic"] == firstB.Metadata["kafka_topic"]
			&& firstA.Metadata["kafka_partition"] == firstB.Metadata["kafka_partition"]
			&& firstA.Metadata["kafka_offset"] == firstB.Metadata["kafka_offset"],
			"The foreign-receipt control requires identical public coordinates on the two brokers.");
		AssertCommit(checks, ownA, dlq, Offset.Unset, "A inspection cannot earn removal.");
		AssertCommit(checks, foreignA, dlq, Offset.Unset, "A's group must not be used on B's broker.");
		AssertCommit(checks, foreignB, dlq, Offset.Unset, "B's group must not be used on A's broker.");

		// B has observed its own first record but has earned no pending commit. Each imported
		// request below deliberately publishes a copy; only authority to remove is refused.
		var imported = await b.ReprocessDeadLetterMessagesAsync([Clone(firstA)],
			new ReprocessOptions { RemoveFromDlq = false }, cancellationToken).ConfigureAwait(false);
		AssertResult(checks, imported, 1, 0);
		checks.Check(ReadBody(destinationB, cancellationToken) == "a-first", "Imported publication must target B's configured broker.");
		AssertCommit(checks, ownB, dlq, Offset.Unset, "Imported publication without removal cannot commit B's own record.");
		AssertCommit(checks, ownA, dlq, Offset.Unset, "B publication cannot consume A's original receipt.");

		var foreignRemoval = await b.ReprocessDeadLetterMessagesAsync([Clone(firstA)],
			new ReprocessOptions { RemoveFromDlq = true }, cancellationToken).ConfigureAwait(false);
		AssertResult(checks, foreignRemoval, 0, 1);
		checks.Check(foreignRemoval.Failures.Count == 1
			&& foreignRemoval.Failures.Single().Reason.Contains("copy may exist", StringComparison.OrdinalIgnoreCase)
			&& foreignRemoval.Failures.Single().Reason.Contains("removal was not confirmed", StringComparison.OrdinalIgnoreCase),
			"Foreign authority must report exactly one explanatory partial outcome.");
		checks.Check(ReadBody(destinationB, cancellationToken) == "a-first", "The foreign-removal request still publishes its one explicit copy.");
		AssertCommit(checks, ownB, dlq, Offset.Unset, "A's opaque receipt cannot remove B's equal-coordinate record.");
		AssertCommit(checks, ownA, dlq, Offset.Unset, "A's original receipt remains live after foreign removal refusal.");

		var ownClone = await b.ReprocessDeadLetterMessagesAsync([Clone(firstB)],
			new ReprocessOptions { RemoveFromDlq = true }, cancellationToken).ConfigureAwait(false);
		AssertResult(checks, ownClone, 1, 0);
		checks.Check(ReadBody(destinationB, cancellationToken) == "b-first", "A full metadata clone retains its own manager's authority.");
		AssertCommit(checks, ownB, dlq, new Offset(1), "B must confirm its own first record.");
		AssertCommit(checks, ownA, dlq, Offset.Unset, "B's successful replay must leave A pending.");
		var stillA = await ReadOneAsync(a, "a-first", cancellationToken).ConfigureAwait(false);
		checks.Check(stillA.Metadata["kafka_offset"] == firstA.Metadata["kafka_offset"], "A's outstanding record must remain readable at the same position.");
		var ownOriginal = await a.ReprocessDeadLetterMessagesAsync([firstA],
			new ReprocessOptions { RemoveFromDlq = true }, cancellationToken).ConfigureAwait(false);
		AssertResult(checks, ownOriginal, 1, 0);
		checks.Check(ReadBody(destinationA, cancellationToken) == "a-first", "A must publish on its own source topic and broker.");
		AssertCommit(checks, ownA, dlq, new Offset(1), "A's original receipt must still authorize progress.");

		var secondLocationA = await MoveAsync(a, "a-purge", "reason-a-purge", cancellationToken).ConfigureAwait(false);
		AssertCopy(checks, ReadRecord(rawA, cancellationToken), "a-purge", source, secondLocationA);
		_ = await ReadOneAsync(a, "a-purge", cancellationToken).ConfigureAwait(false);
		var secondLocationB = await MoveAsync(b, "b-retained", "reason-b-retained", cancellationToken).ConfigureAwait(false);
		AssertCopy(checks, ReadRecord(rawB, cancellationToken), "b-retained", source, secondLocationB);
		var retainedB = await ReadOneAsync(b, "b-retained", cancellationToken).ConfigureAwait(false);
		checks.Check(await a.PurgeAllTenantsDeadLetterQueueAsync(cancellationToken).ConfigureAwait(false) == 1,
			"A purge must discard exactly its one new owned record.");
		AssertCommit(checks, ownA, dlq, new Offset(2), "A purge must confirm A's new prefix.");
		AssertCommit(checks, ownB, dlq, new Offset(1), "A purge must leave B's unprocessed record pending.");
		checks.Check((await a.GetStatisticsAsync(cancellationToken).ConfigureAwait(false)).MessageCount == 0,
			"A's inspected queue must be drained after its purge.");
		AssertStats(checks, await b.GetStatisticsAsync(cancellationToken).ConfigureAwait(false), "reason-b-retained", "b-retained");
		var retainedReplay = await b.ReprocessDeadLetterMessagesAsync([retainedB],
			new ReprocessOptions { RemoveFromDlq = true }, cancellationToken).ConfigureAwait(false);
		AssertResult(checks, retainedReplay, 1, 0);
		checks.Check(ReadBody(destinationB, cancellationToken) == "b-retained", "B's retained copy must remain replayable after A purge.");
		AssertCommit(checks, ownB, dlq, new Offset(2), "B must confirm its independent second prefix.");

		// All operations have completed. This proves sibling lifetime isolation, not active-operation drain.
		checks.Check(a is IDisposable, "The framework manager must expose its owned-resource cleanup.");
		((IDisposable)a).Dispose();
		var lastLocation = await MoveAsync(b, "b-after-a-stop", "reason-b-live", cancellationToken).ConfigureAwait(false);
		AssertCopy(checks, ReadRecord(rawB, cancellationToken), "b-after-a-stop", source, lastLocation);
		var afterStop = await ReadOneAsync(b, "b-after-a-stop", cancellationToken).ConfigureAwait(false);
		AssertResult(checks, await b.ReprocessDeadLetterMessagesAsync([afterStop],
			new ReprocessOptions { RemoveFromDlq = true }, cancellationToken).ConfigureAwait(false), 1, 0);
		checks.Check(ReadBody(destinationB, cancellationToken) == "b-after-a-stop", "B must copy/read/replay after A's explicit disposal.");
		AssertCommit(checks, ownB, dlq, new Offset(3), "B must confirm fresh work after sibling disposal.");
		AssertCommit(checks, ownA, dlq, new Offset(2), "B liveness must not change A's final prefix.");
		AssertCommit(checks, foreignA, dlq, Offset.Unset, "A's group must remain unused on B's broker.");
		AssertCommit(checks, foreignB, dlq, Offset.Unset, "B's group must remain unused on A's broker.");
		// These fresh single-partition targets have no transactions, control records or other writers.
		// Every explicit publication was consumed and checked above: A=[a-first], B=[a-first,a-first,
		// b-first,b-retained,b-after-a-stop]. Positive watermark and position checks exclude extra copies.
		AssertPublicationCount(checks, destinationA, source, 1);
		AssertPublicationCount(checks, destinationB, source, 5);
		return new Result(checks.Count);
	}

	private static void Register(IServiceCollection services, string name, string bootstrap, string source, string group)
	{
		services.AddKafkaTransport(name, kafka => kafka.BootstrapServers(bootstrap).RequireTls(false)
			.ConfigureConsumer(consumer => consumer.GroupId("business-" + group).EnableAutoCommit(false)));
		services.Configure<KafkaOptions>(name, options => options.Topic = source);
		services.AddKafkaDeadLetterQueue(name, options =>
		{
			options.ConsumerGroupId = group;
			options.ConsumeTimeout = TimeSpan.FromMilliseconds(100);
		});
	}

	private static async Task CreateTopicsAsync(string bootstrap, string source, string dlq, CancellationToken cancellationToken)
	{
		using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
		await admin.CreateTopicsAsync(new[] { source, dlq }.Select(topic => new global::Confluent.Kafka.Admin.TopicSpecification
		{
			Name = topic, NumPartitions = 1, ReplicationFactor = 1,
		}), new CreateTopicsOptions { RequestTimeout = Deadline, OperationTimeout = Deadline })
			.WaitAsync(Deadline, cancellationToken).ConfigureAwait(false);
	}

	private static Task<string> MoveAsync(IDeadLetterQueueManager manager, string body, string reason, CancellationToken cancellationToken) =>
		manager.MoveToDeadLetterAsync(new TransportMessage { Id = body, Body = Encoding.UTF8.GetBytes(body) }, reason, null, cancellationToken)
			.WaitAsync(Deadline, cancellationToken);

	private static IConsumer<string, byte[]> Observer(string bootstrap, string group, string topic)
	{
		var observer = CheckpointObserver(bootstrap, group);
		try
		{
			observer.Assign(new TopicPartitionOffset(topic, new Partition(0), Offset.Beginning));
			return observer;
		}
		catch { observer.Dispose(); throw; }
	}

	private static IConsumer<string, byte[]> CheckpointObserver(string bootstrap, string group) =>
		new ConsumerBuilder<string, byte[]>(new ConsumerConfig
		{
			BootstrapServers = bootstrap, GroupId = group, EnableAutoCommit = false,
			EnableAutoOffsetStore = false, IsolationLevel = IsolationLevel.ReadCommitted,
		}).Build();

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

	private static string ReadBody(IConsumer<string, byte[]> observer, CancellationToken cancellationToken) =>
		Encoding.UTF8.GetString(ReadRecord(observer, cancellationToken).Message.Value);

	private static async Task<DeadLetterMessage> ReadOneAsync(IDeadLetterQueueManager manager, string body, CancellationToken cancellationToken)
	{
		using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		budget.CancelAfter(Deadline);
		while (true)
		{
			budget.Token.ThrowIfCancellationRequested();
			var messages = await manager.GetDeadLetterMessagesAsync(2, budget.Token).ConfigureAwait(false);
			if (messages.Count == 0) continue;
			if (messages.Count != 1 || Encoding.UTF8.GetString(messages[0].OriginalMessage.Body.Span) != body)
				throw new InvalidOperationException($"Expected one owned DLQ body '{body}', observed [{string.Join(',', messages.Select(message => Encoding.UTF8.GetString(message.OriginalMessage.Body.Span)))}].");
			return messages[0];
		}
	}

	private static DeadLetterMessage Clone(DeadLetterMessage message) => new()
	{
		OriginalMessage = new TransportMessage
		{
			Id = message.OriginalMessage.Id, Body = message.OriginalMessage.Body.ToArray(), ContentType = message.OriginalMessage.ContentType,
			Properties = new Dictionary<string, object>(message.OriginalMessage.Properties, StringComparer.Ordinal),
		},
		OriginalSource = message.OriginalSource, Reason = message.Reason, DeliveryAttempts = message.DeliveryAttempts,
		DeadLetteredAt = message.DeadLetteredAt, Metadata = new Dictionary<string, string>(message.Metadata, StringComparer.Ordinal),
	};

	private static void AssertCopy(Checks checks, KafkaRecord record, string body, string source, string location)
	{
		checks.Check(record.Message.Value.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(body)), "The copy's exact bytes must belong to its configured endpoint.");
		checks.Check(record.Message.Key == body, "The copy must retain the original message key.");
		checks.Check(Encoding.UTF8.GetString(record.Message.Headers.GetLastBytes("dlq_original_topic")) == source, "The copy must retain its source-topic header.");
		checks.Check(location == $"{record.Topic}:0:{record.Offset.Value}", "The confirmed location must name the observed copy.");
	}

	private static void AssertStats(Checks checks, DeadLetterStatistics stats, string reason, string body)
	{
		checks.Check(stats.MessageCount == 1 && stats.ReasonBreakdown.Count == 1
			&& stats.ReasonBreakdown.TryGetValue(reason, out var count) && count == 1,
			"Statistics must describe exactly the endpoint's one owned reason.");
		checks.Check(stats.SizeInBytes == Encoding.UTF8.GetByteCount(body), "Statistics must account for only the endpoint's owned body.");
	}

	private static void AssertResult(Checks checks, ReprocessResult result, int success, int failure) =>
		checks.Check(result.SuccessCount == success && result.FailureCount == failure && result.SkippedCount == 0 && result.TotalCount == 1,
			$"Expected replay success={success}, failure={failure}; actual success={result.SuccessCount}, failure={result.FailureCount}, skipped={result.SkippedCount}.");

	private static void AssertCommit(Checks checks, IConsumer<string, byte[]> observer, string topic, Offset expected, string message) =>
		checks.Check(observer.Committed([new TopicPartition(topic, 0)], Deadline).Single().Offset == expected, message);

	private static void AssertPublicationCount(Checks checks, IConsumer<string, byte[]> observer, string topic, long expected)
	{
		var partition = new TopicPartition(topic, 0);
		checks.Check(observer.QueryWatermarkOffsets(partition, Deadline).High.Value == expected, "Unexpected extra destination publication.");
		checks.Check(observer.Position(partition).Value == expected, "Every expected destination publication must have been observed.");
	}

	internal readonly record struct Result(int Checks);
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
