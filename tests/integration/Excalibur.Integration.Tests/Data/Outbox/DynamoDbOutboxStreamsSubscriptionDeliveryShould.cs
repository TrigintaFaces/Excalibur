// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.DynamoDBStreams;
using Amazon.DynamoDBStreams.Model;
using Amazon.Runtime;

using Excalibur.Data.CloudNative;
using Excalibur.Dispatch;
using Excalibur.Outbox.DynamoDb;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// What the DynamoDB outbox Streams subscription delivers and what it does not, against a real DynamoDB
/// endpoint (LocalStack). The arms named <c>KnownGap_</c> pin a loss the package documents; they are
/// expected to change when delivery is rebuilt on the claim.
/// </summary>
/// <remarks>NOT skip-gated. A Docker-unavailable run fails rather than passing vacuously.</remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Outbox")]
[Trait("Database", "DynamoDb")]
public sealed class DynamoDbOutboxStreamsSubscriptionDeliveryShould
	: IClassFixture<DynamoDbOutboxStoreContainerFixture>, IAsyncLifetime
{
	private readonly DynamoDbOutboxStoreContainerFixture _fixture;
	private readonly List<(DynamoDbOutboxStore Store, string TableName)> _created = [];

	public DynamoDbOutboxStreamsSubscriptionDeliveryShould(DynamoDbOutboxStoreContainerFixture fixture) => _fixture = fixture;

	public ValueTask InitializeAsync() => ValueTask.CompletedTask;

	public async ValueTask DisposeAsync()
	{
		var tables = new HashSet<string>(StringComparer.Ordinal);
		foreach (var (store, table) in _created)
		{
			await store.DisposeAsync().ConfigureAwait(false);
			_ = tables.Add(table);
		}

		foreach (var table in tables)
		{
			await _fixture.DeleteTableAsync(table, CancellationToken.None).ConfigureAwait(false);
		}
	}

	[Fact]
	public async Task DeliverRowsStoredBeforeASubscription_OnDefaultOptions()
	{
		var store = await CreateStoreAsync(null).ConfigureAwait(false);

		var (stored, delivered) = await CloudOutboxPushDeliveryProbe
			.RowsStoredBeforeSubscribingAsync(store, options: null, TestContext.Current.CancellationToken).ConfigureAwait(false);

		stored.ShouldBe(CloudOutboxPushDeliveryProbe.Staged, "every staged row must still be unpublished in the table");
		delivered.ShouldBe(
			CloudOutboxPushDeliveryProbe.Staged,
			"the default start position reads each shard from TRIM_HORIZON, so rows written before the "
			+ "subscription are delivered while the stream retains them. A default of LATEST would lose them "
			+ "with no way to recover from the stream. RED-detects ChangeFeedOptions.StartPosition reverting "
			+ "to Now.");
	}

	[Fact]
	public async Task NotDeliverRowsStoredBeforeASubscription_WhenStartedFromNow()
	{
		var store = await CreateStoreAsync(null).ConfigureAwait(false);

		var (stored, delivered) = await CloudOutboxPushDeliveryProbe.RowsStoredBeforeSubscribingAsync(
			store,
			new ChangeFeedOptions { Position = ChangeFeedPosition.Now },
			TestContext.Current.CancellationToken).ConfigureAwait(false);

		stored.ShouldBe(CloudOutboxPushDeliveryProbe.Staged);
		delivered.ShouldBe(
			0,
			"Now maps to LATEST, which is the opt-in that skips the retained window; this is the other side "
			+ "of the default arm above, and without it a subscription ignoring StartPosition entirely would "
			+ "pass both.");
	}

	[Fact]
	public async Task RedeliverARow_WhenItsFailedSendIsRecorded_AndNotOtherwise()
	{
		var store = await CreateStoreAsync(null).ConfigureAwait(false);

		var (notRecorded, recorded) = await CloudOutboxPushDeliveryProbe
			.DeliveriesAfterAFailedSendAsync(store, TestContext.Current.CancellationToken).ConfigureAwait(false);

		recorded.ShouldBe(
			2,
			"recording a failure with IncrementRetryCountAsync rewrites the item, and that MODIFY record must "
			+ "put the still-unpublished row back on the feed. A filter that admits INSERT only delivers it once.");
		notRecorded.ShouldBe(
			1,
			"a failed send that is never recorded writes nothing, so the stream has nothing to deliver again. "
			+ "This is the documented gap; GetPendingAsync is how such a row is found.");
	}

	[Fact]
	public async Task NotDeliverARowAgain_WhenItIsMarkedPublished()
	{
		var store = await CreateStoreAsync(null).ConfigureAwait(false);

		var deliveries = await CloudOutboxPushDeliveryProbe
			.DeliveriesOfAPublishedRowAsync(store, TestContext.Current.CancellationToken).ConfigureAwait(false);

		deliveries.ShouldBe(1, "the MODIFY record written by MarkAsPublishedAsync carries a published image and must not be delivered");
	}

	[Fact]
	public async Task KnownGap_DeliverEveryRowToBothOfTwoSubscribers()
	{
		var table = $"outbox_{Guid.NewGuid():N}";
		var first = await CreateStoreAsync(table).ConfigureAwait(false);
		var second = await CreateStoreAsync(table).ConfigureAwait(false);

		var (toFirst, toSecond) = await CloudOutboxPushDeliveryProbe
			.RowsDeliveredToTwoSubscribersAsync(first, second, TestContext.Current.CancellationToken).ConfigureAwait(false);

		toFirst.ShouldBe(CloudOutboxPushDeliveryProbe.Staged);
		toSecond.ShouldBe(
			CloudOutboxPushDeliveryProbe.Staged,
			"the subscription holds no lease, so two subscribers on one table each deliver every row");
	}

	/// <summary>
	/// The stream keeps the insert record of a message that has since been published, and that record's
	/// image is unpublished. A subscription started from the beginning therefore delivers it again.
	/// </summary>
	[Fact]
	public async Task KnownGap_RedeliverAPublishedRow_WhenStartedFromTheBeginning()
	{
		var ct = TestContext.Current.CancellationToken;
		var store = await CreateStoreAsync(null).ConfigureAwait(false);
		var partitionKey = new PartitionKey($"pk-{Guid.NewGuid():N}");

		var row = await CloudOutboxPushDeliveryProbe.StageAsync(store, "published-", partitionKey, ct).ConfigureAwait(false);
		(await store.MarkAsPublishedAsync(row, partitionKey, ct).ConfigureAwait(false)).Success.ShouldBeTrue();

		var subscription = await store.SubscribeToNewMessagesAsync(ChangeFeedOptions.FromBeginning, ct).ConfigureAwait(false);
		await using (subscription.ConfigureAwait(false))
		{
			var tap = new OutboxFeedTap(subscription);
			await using (tap.ConfigureAwait(false))
			{
				await CloudOutboxPushDeliveryProbe.SynchroniseAsync(store, partitionKey, "live-", ct, tap).ConfigureAwait(false);

				tap.Deliveries(row).ShouldBe(
					1,
					"the insert record replayed from the start of the stream carries the unpublished image, so the "
					+ "published message is delivered once more. If this is now 0, the documented duplicate on a "
					+ "from-the-beginning start is closed: update the README and this arm together.");
			}
		}
	}

	/// <summary>
	/// The scan the documentation gives a consumer for finding stored-but-unpublished rows.
	/// </summary>
	[Fact]
	public async Task FindStoredButUnpublishedRows_WithTheDocumentedIndexScan()
	{
		var ct = TestContext.Current.CancellationToken;
		var store = await CreateStoreAsync(null).ConfigureAwait(false);
		var table = _created[^1].TableName;
		var partitionKey = new PartitionKey($"pk-{Guid.NewGuid():N}");

		var unpublished = new List<string>
		{
			await CloudOutboxPushDeliveryProbe.StageAsync(store, "row-", partitionKey, ct).ConfigureAwait(false),
			await CloudOutboxPushDeliveryProbe.StageAsync(store, "row-", partitionKey, ct).ConfigureAwait(false)
		};
		var published = await CloudOutboxPushDeliveryProbe.StageAsync(store, "row-", partitionKey, ct).ConfigureAwait(false);
		(await store.MarkAsPublishedAsync(published, partitionKey, ct).ConfigureAwait(false)).Success.ShouldBeTrue();

		// The index is eventually consistent, so the scan is repeated until it settles on the expected set.
		List<string> found = [];
		for (var attempt = 0; attempt < 100; attempt++)
		{
			found = [];
			Dictionary<string, Amazon.DynamoDBv2.Model.AttributeValue>? startKey = null;
			do
			{
				var page = await _fixture.Client.ScanAsync(
					new Amazon.DynamoDBv2.Model.ScanRequest
					{
						TableName = table,
						IndexName = "ix_pk_createdAt",
						FilterExpression = "isPublished = :f",
						ExpressionAttributeValues = new Dictionary<string, Amazon.DynamoDBv2.Model.AttributeValue> { [":f"] = new() { BOOL = false } },
						ExclusiveStartKey = startKey
					},
					ct).ConfigureAwait(false);
				found.AddRange(page.Items.Select(static item => item["sk"].S));
				startKey = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
			}
			while (startKey is not null);

			if (found.Count == unpublished.Count)
			{
				break;
			}

			await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false); // delay-ok: poll pacing; the loop exits when the index has caught up
		}

		found.Order(StringComparer.Ordinal).ShouldBe(unpublished.Order(StringComparer.Ordinal));
	}

	private async Task<DynamoDbOutboxStore> CreateStoreAsync(string? table)
	{
		_fixture.DockerAvailable.ShouldBeTrue("LocalStack DynamoDB must be available -- never skipped.");

		table ??= $"outbox_{Guid.NewGuid():N}";
		var options = new DynamoDbOutboxOptions
		{
			TableName = table,
			CreateTableIfNotExists = true,
			EnableStreams = true,
			Connection = new DynamoDbOutboxConnectionOptions
			{
				ServiceUrl = _fixture.ServiceUrl,
				AccessKey = "test",
				SecretKey = "test"
			}
		};

		var store = new DynamoDbOutboxStore(Options.Create(options), NullLogger<DynamoDbOutboxStore>.Instance);
		await store.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
		_created.Add((store, table));

		// LocalStack reports the table ACTIVE while its stream is still ENABLING, and a write in that window
		// never reaches the stream.
		using var streams = new AmazonDynamoDBStreamsClient(
			new BasicAWSCredentials("test", "test"),
			new AmazonDynamoDBStreamsConfig { ServiceURL = _fixture.ServiceUrl });
		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));

		while (true)
		{
			var described = await _fixture.Client.DescribeTableAsync(table, cts.Token).ConfigureAwait(false);
			var arn = described.Table.LatestStreamArn;
			if (!string.IsNullOrEmpty(arn))
			{
				var stream = await streams.DescribeStreamAsync(
					new DescribeStreamRequest { StreamArn = arn }, cts.Token).ConfigureAwait(false);
				if (stream.StreamDescription.StreamStatus == StreamStatus.ENABLED)
				{
					return store;
				}
			}

			await Task.Delay(TimeSpan.FromMilliseconds(250), cts.Token).ConfigureAwait(false); // delay-ok: poll pacing; the loop exits on StreamStatus.ENABLED, not on elapsed time
		}
	}
}
