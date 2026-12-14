// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;

using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;
using Excalibur.Outbox.DynamoDb;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// Real-DynamoDB (LocalStack) locks on the three ways this store could report success while losing or
/// mis-ordering a message. Every arm here covers a failure that produced NO error of any kind: the caller
/// was told the operation succeeded, and nothing downstream would ever contradict it.
/// </summary>
/// <remarks>
/// <para>
/// A mocked <c>IAmazonDynamoDB</c> cannot prove any of these. Two of the three are decided entirely by the
/// server: whether an <c>Update</c> with no condition creates the item it was asked to modify (it does —
/// that is an upsert), and how the service orders a global-secondary-index range key (lexicographically,
/// over the stored string). A mock returns what it was told and would certify all three defects.
/// </para>
/// <para>
/// NOT skip-gated. A Docker-unavailable run fails loudly rather than passing vacuously.
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Outbox")]
[Trait("Database", "DynamoDb")]
public sealed class DynamoDbOutboxStoreSilentFailureShould
	: IClassFixture<DynamoDbOutboxStoreContainerFixture>, IAsyncLifetime
{
	private readonly DynamoDbOutboxStoreContainerFixture _fixture;
	private readonly List<(DynamoDbOutboxStore Store, string TableName)> _created = [];
	private readonly List<string> _rawTables = [];

	public DynamoDbOutboxStoreSilentFailureShould(DynamoDbOutboxStoreContainerFixture fixture)
	{
		_fixture = fixture;
	}

	public ValueTask InitializeAsync() => ValueTask.CompletedTask;

	public async ValueTask DisposeAsync()
	{
		var tables = new HashSet<string>(StringComparer.Ordinal);

		foreach (var (store, tableName) in _created)
		{
			await store.DisposeAsync().ConfigureAwait(false);
			_ = tables.Add(tableName);
		}

		foreach (var tableName in _rawTables)
		{
			_ = tables.Add(tableName);
		}

		foreach (var tableName in tables)
		{
			await _fixture.DeleteTableAsync(tableName, CancellationToken.None).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// SAFETY: a batch mark-published naming an id that is not in the store must not fabricate a row for it,
	/// and must not report success.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// A DynamoDB <c>Update</c> is an upsert. With no condition, an id naming no stored message CREATES one
	/// — carrying only the key, <c>isPublished = true</c> and a publish instant, with no payload and no
	/// message type — and the batch reports that item as a success. The caller is told its message was
	/// delivered; the store now holds a row that was never staged; and the real message, if it exists under
	/// a different partition, was never marked. Nothing surfaces an error at any point.
	/// </para>
	/// <para>
	/// The single-message path has carried <c>attribute_exists</c> for exactly this reason, and said so in
	/// its own comment, while the batch path beside it carried no condition at all.
	/// </para>
	/// <para>
	/// RED input: remove the <c>ConditionExpression</c> from the transact item. The phantom-row assertion
	/// is the one that goes red first, and it is the assertion about data rather than about a return value.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task RefuseABatchMarkPublished_NamingAMessageThatWasNeverStaged()
	{
		var ct = TestContext.Current.CancellationToken;
		var table = await CreateTableNameAsync().ConfigureAwait(false);
		var partitionKey = new PartitionKey($"pk-{Guid.NewGuid():N}");
		var store = await CreateStoreAsync(table).ConfigureAwait(false);

		var staged = CreateMessage(partitionKey.Value, DateTimeOffset.UtcNow);
		(await store.AddAsync(staged, partitionKey, ct).ConfigureAwait(false)).Success.ShouldBeTrue();

		const string NeverStaged = "msg-this-id-was-never-staged";

		var result = await store
			.MarkBatchAsPublishedAsync([staged.MessageId, NeverStaged], partitionKey, ct)
			.ConfigureAwait(false);

		// THE ARM. The store must not be holding a row for an id nobody ever staged.
		var phantom = await RawItemAsync(table, partitionKey.Value, NeverStaged, ct).ConfigureAwait(false);
		phantom.ShouldBeNull(
			"marking an unknown id published created a row for it. An Update with no condition is an upsert, "
			+ "so the store now holds a payload-less row already marked published, and the batch reported "
			+ "that as success -- a message the caller believes was delivered and that never existed.");

		result.Success.ShouldBeFalse(
			"a batch naming an id that is not in the store must not report success.");

		// The refusal must name the id, or an operator cannot tell an unknown message from a throttle.
		string.Join(" | ", result.OperationResults.Select(static r => r.ErrorMessage))
			.Contains(NeverStaged, StringComparison.Ordinal)
			.ShouldBeTrue(
				"the failure must name the offending message id; a generic service message leaves the "
				+ "caller unable to tell an unknown id from a throughput rejection.");

		// TransactWriteItems is atomic, so the legitimate message in the same batch is still unpublished.
		(await store.GetPendingAsync(partitionKey, 10, ct).ConfigureAwait(false))
			.Documents.Select(static m => m.MessageId)
			.ShouldBe([staged.MessageId],
				"the batch is atomic: a rejected chunk must leave every message in it unpublished.");
	}

	/// <summary>
	/// LIVENESS, and the arm without which the one above is satisfied by a store that refuses every batch.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public async Task MarkAnEntireBatchPublished_WhenEveryMessageInItWasStaged()
	{
		var ct = TestContext.Current.CancellationToken;
		var table = await CreateTableNameAsync().ConfigureAwait(false);
		var partitionKey = new PartitionKey($"pk-{Guid.NewGuid():N}");
		var store = await CreateStoreAsync(table).ConfigureAwait(false);

		var ids = new List<string>();

		for (var i = 0; i < 3; i++)
		{
			var message = CreateMessage(partitionKey.Value, DateTimeOffset.UtcNow);
			(await store.AddAsync(message, partitionKey, ct).ConfigureAwait(false)).Success.ShouldBeTrue();
			ids.Add(message.MessageId);
		}

		var result = await store.MarkBatchAsPublishedAsync(ids, partitionKey, ct).ConfigureAwait(false);

		result.Success.ShouldBeTrue(
			"a batch of genuinely staged messages must still be marked -- an existence condition that "
			+ "rejects everything is not a fix, it is a total outbox stall.");

		(await store.GetPendingAsync(partitionKey, 10, ct).ConfigureAwait(false))
			.Documents.ShouldBeEmpty("every message in the batch must have left the pending index.");
	}

	/// <summary>
	/// SAFETY: the pending index must order messages by their true creation instant, whatever time-zone
	/// offset the staging host expressed it in.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// The index's range key is a string and DynamoDB orders it lexicographically. A
	/// <see cref="DateTimeOffset"/> renders its own offset under the round-trip format, so an instant
	/// written by a host at +05:00 and a later instant written at +00:00 produce strings whose order is the
	/// reverse of their chronology. The store's FIFO guarantee is then false for any deployment whose hosts
	/// do not all run in UTC — and the messages still all get delivered, so nothing reports it.
	/// </para>
	/// <para>
	/// THE FIXTURE STATE IS THE WHOLE ARM. Every other test in this directory stages with
	/// <c>DateTimeOffset.UtcNow</c>, which already carries a zero offset, so the defect is unreachable from
	/// them: they pass identically whether or not the instant is normalised. This arm constructs the one
	/// state that discriminates — two messages whose offsets differ — and asserts the order.
	/// </para>
	/// <para>
	/// RED input: write the index key as <c>CreatedAt.ToString("o")</c> instead of normalising to UTC first.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task OrderThePendingReadByTrueCreationInstant_WhenStagingHostsUseDifferentOffsets()
	{
		var ct = TestContext.Current.CancellationToken;
		var table = await CreateTableNameAsync().ConfigureAwait(false);
		var partitionKey = new PartitionKey($"pk-{Guid.NewGuid():N}");
		var store = await CreateStoreAsync(table).ConfigureAwait(false);

		// 12:00Z, expressed by a host running at +05:00. Renders as "...T17:00:00...+05:00".
		var earlier = new DateTimeOffset(2026, 1, 1, 17, 0, 0, TimeSpan.FromHours(5));

		// 13:00Z — one hour LATER — expressed by a host running at UTC. Renders as "...T13:00:00...+00:00".
		var later = new DateTimeOffset(2026, 1, 1, 13, 0, 0, TimeSpan.Zero);

		// Control: the fixture really is the discriminating state. These are the two facts the arm rests on.
		earlier.UtcDateTime.ShouldBeLessThan(later.UtcDateTime, "the first message must be the earlier instant");
		string.CompareOrdinal(earlier.ToString("o"), later.ToString("o")).ShouldBeGreaterThan(0,
			"and un-normalised, the earlier instant's string must sort AFTER the later one -- otherwise this "
			+ "fixture cannot detect the defect and the arm is vacuous.");

		var earlierMessage = CreateMessage(partitionKey.Value, earlier);
		var laterMessage = CreateMessage(partitionKey.Value, later);

		// Staged later-first, so a store that simply returns insertion order also fails.
		(await store.AddAsync(laterMessage, partitionKey, ct).ConfigureAwait(false)).Success.ShouldBeTrue();
		(await store.AddAsync(earlierMessage, partitionKey, ct).ConfigureAwait(false)).Success.ShouldBeTrue();

		// The index is eventually consistent, so wait for both entries rather than reading once.
		var pending = await WaitForPendingCountAsync(store, partitionKey, 2, ct).ConfigureAwait(false);

		pending.Select(static m => m.MessageId).ShouldBe(
			[earlierMessage.MessageId, laterMessage.MessageId],
			"the pending read returned the messages newest-first. The index key keeps the staging host's "
			+ "offset, so it sorts as text rather than as time, and the store's FIFO guarantee does not hold "
			+ "across hosts in different time zones.");
	}

	/// <summary>
	/// SAFETY: an outbox table that has no pending index must be refused at initialisation, naming the index.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// The index is declared in exactly one place — the branch that creates the table. A table the consumer
	/// provisioned themselves takes the other branch, where nothing checked the index existed. The pending
	/// read then failed at query time against a missing index, caught the service exception, and returned an
	/// empty result: a permanently empty outbox, reported as a healthy one with nothing pending.
	/// </para>
	/// <para>
	/// RED input: skip the index check on the already-exists branch. Initialisation then succeeds and the
	/// pending read reports an empty partition that in fact holds an unsent message.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task RefuseToInitialise_AgainstATableWithNoPendingIndex()
	{
		var ct = TestContext.Current.CancellationToken;
		var table = await CreateTableNameAsync().ConfigureAwait(false);
		await CreateTableWithoutPendingIndexAsync(table, ct).ConfigureAwait(false);

		var store = CreateUninitialisedStore(table);

		var thrown = await Should.ThrowAsync<InvalidOperationException>(
			async () => await store.InitializeAsync(ct).ConfigureAwait(false)).ConfigureAwait(false);

		await store.DisposeAsync().ConfigureAwait(false);

		var defaults = new DynamoDbOutboxOptions();
		thrown.Message.Contains(defaults.CreatedAtIndexName, StringComparison.Ordinal).ShouldBeTrue(
			"the refusal must name the index that is missing, or the operator is told only that something "
			+ "is wrong with a table they provisioned correctly in every other respect.");
		thrown.Message.Contains(table, StringComparison.Ordinal).ShouldBeTrue("and it must name the table.");
	}

	/// <summary>
	/// LIVENESS: the store-provisioned table still initialises. Without this, refusing every table passes
	/// the arm above.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	[Fact]
	public async Task InitialiseNormally_AgainstATableItProvisionsItself()
	{
		var ct = TestContext.Current.CancellationToken;
		var table = await CreateTableNameAsync().ConfigureAwait(false);

		var store = await CreateStoreAsync(table).ConfigureAwait(false);
		var message = CreateMessage($"pk-{Guid.NewGuid():N}", DateTimeOffset.UtcNow);
		var partitionKey = new PartitionKey(message.PartitionKeyValue);

		(await store.AddAsync(message, partitionKey, ct).ConfigureAwait(false)).Success.ShouldBeTrue(
			"a table the store provisions itself must initialise and accept a message -- the index check "
			+ "must not reject the very schema the store creates.");

		(await WaitForPendingCountAsync(store, partitionKey, 1, ct).ConfigureAwait(false))
			.Select(static m => m.MessageId).ShouldBe([message.MessageId]);
	}

	/// <summary>
	/// SAFETY: a service fault on the pending read must surface, not be returned as an empty result.
	/// </summary>
	/// <returns>A task representing the arm.</returns>
	/// <remarks>
	/// <para>
	/// This read is the recovery path: it is how a message the change feed never surfaced is found again.
	/// Swallowing the fault made "the store is unreachable" and "this partition has nothing pending" the
	/// same observation, so a caller sweeping for unsent messages was told there were none and stopped
	/// looking. The sibling claim path already propagated; the two disagreed.
	/// </para>
	/// <para>
	/// The table is deleted under the store to produce an unambiguous fault. RED input: catch
	/// <c>AmazonDynamoDBException</c> and return an empty result.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task SurfaceAServiceFaultOnThePendingRead_RatherThanReportingAnEmptyPartition()
	{
		var ct = TestContext.Current.CancellationToken;
		var table = await CreateTableNameAsync().ConfigureAwait(false);
		var partitionKey = new PartitionKey($"pk-{Guid.NewGuid():N}");
		var store = await CreateStoreAsync(table).ConfigureAwait(false);

		var message = CreateMessage(partitionKey.Value, DateTimeOffset.UtcNow);
		(await store.AddAsync(message, partitionKey, ct).ConfigureAwait(false)).Success.ShouldBeTrue();

		// Control: while the table is there, the read works and finds the message. This is what makes the
		// assertion below about the FAULT rather than about an empty store.
		(await WaitForPendingCountAsync(store, partitionKey, 1, ct).ConfigureAwait(false))
			.Select(static m => m.MessageId).ShouldBe([message.MessageId]);

		await _fixture.DeleteTableAsync(table, ct).ConfigureAwait(false);

		_ = await Should.ThrowAsync<AmazonDynamoDBException>(
			async () => await store.GetPendingAsync(partitionKey, 10, ct).ConfigureAwait(false))
			.ConfigureAwait(false);
	}

	private static async Task<IReadOnlyList<CloudOutboxMessage>> WaitForPendingCountAsync(
		DynamoDbOutboxStore store,
		IPartitionKey partitionKey,
		int expected,
		CancellationToken cancellationToken)
	{
		var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
		IReadOnlyList<CloudOutboxMessage> documents = [];

		while (DateTimeOffset.UtcNow < deadline)
		{
			documents = (await store.GetPendingAsync(partitionKey, 50, cancellationToken).ConfigureAwait(false))
				.Documents;

			if (documents.Count >= expected)
			{
				return documents;
			}

			await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false); // delay-ok: polls the eventually consistent GSI for staged messages within the existing observation window.
		}

		documents.Count.ShouldBe(expected,
			"the pending index did not report the staged messages within the wait window.");
		return documents;
	}

	private static CloudOutboxMessage CreateMessage(string partitionKeyValue, DateTimeOffset createdAt) =>
		new()
		{
			MessageId = $"msg-{Guid.NewGuid():N}",
			MessageType = "TestMessageType",
			Payload = "test-payload"u8.ToArray(),
			CreatedAt = createdAt,
			PartitionKeyValue = partitionKeyValue
		};

	private AmazonDynamoDBClient CreateRawClient() =>
		new(new BasicAWSCredentials("test", "test"), new AmazonDynamoDBConfig { ServiceURL = _fixture.ServiceUrl });

	// Reads the base table directly, so what the store HOLDS is observed rather than inferred from a result.
	private async Task<Dictionary<string, AttributeValue>?> RawItemAsync(
		string table,
		string partitionKeyValue,
		string messageId,
		CancellationToken cancellationToken)
	{
		var defaults = new DynamoDbOutboxOptions();
		using var client = CreateRawClient();

		var response = await client.GetItemAsync(
			new GetItemRequest
			{
				TableName = table,
				ConsistentRead = true,
				Key = new Dictionary<string, AttributeValue>
				{
					[defaults.PartitionKeyAttribute] = new() { S = partitionKeyValue },
					[defaults.SortKeyAttribute] = new() { S = messageId }
				}
			},
			cancellationToken).ConfigureAwait(false);

		return response.IsItemSet ? response.Item : null;
	}

	// A table with the store's key schema and NO global secondary index -- the shape a consumer gets by
	// provisioning the table from their own infrastructure code without declaring the index.
	private async Task CreateTableWithoutPendingIndexAsync(string table, CancellationToken cancellationToken)
	{
		var defaults = new DynamoDbOutboxOptions();
		using var client = CreateRawClient();

		_ = await client.CreateTableAsync(
			new CreateTableRequest
			{
				TableName = table,
				KeySchema =
				[
					new() { AttributeName = defaults.PartitionKeyAttribute, KeyType = KeyType.HASH },
					new() { AttributeName = defaults.SortKeyAttribute, KeyType = KeyType.RANGE }
				],
				AttributeDefinitions =
				[
					new() { AttributeName = defaults.PartitionKeyAttribute, AttributeType = ScalarAttributeType.S },
					new() { AttributeName = defaults.SortKeyAttribute, AttributeType = ScalarAttributeType.S }
				],
				BillingMode = BillingMode.PAY_PER_REQUEST
			},
			cancellationToken).ConfigureAwait(false);

		_rawTables.Add(table);
	}

	private Task<string> CreateTableNameAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue("LocalStack DynamoDB must be available -- never skipped.");
		return Task.FromResult($"outbox_{Guid.NewGuid():N}");
	}

	private DynamoDbOutboxStore CreateUninitialisedStore(string table)
	{
		var opts = new DynamoDbOutboxOptions
		{
			TableName = table,
			CreateTableIfNotExists = true,
			EnableStreams = false,
			Connection = new DynamoDbOutboxConnectionOptions
			{
				ServiceUrl = _fixture.ServiceUrl,
				AccessKey = "test",
				SecretKey = "test"
			}
		};

		return new DynamoDbOutboxStore(Options.Create(opts), NullLogger<DynamoDbOutboxStore>.Instance);
	}

	private async Task<DynamoDbOutboxStore> CreateStoreAsync(string table)
	{
		var store = CreateUninitialisedStore(table);
		await store.InitializeAsync(CancellationToken.None).ConfigureAwait(false);

		_created.Add((store, table));
		return store;
	}
}
