// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

using Excalibur.Cdc.DynamoDb;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Integration.Tests.Cdc;

/// <summary>
/// Real-DynamoDB (LocalStack) lock for the monotonic checkpoint write. A DynamoDB position is a map of
/// shard id to sequence number, which is only partially ordered, so the store admits a save only when it
/// is at or beyond the stored position on EVERY shard the stored position names, and refuses it otherwise.
/// </summary>
/// <remarks>
/// RED against the unconditional <c>PutItem</c>: every refusal arm below observed <c>Advanced</c> and a
/// regressed read-back. Docker is a hard requirement; a missing container fails rather than skips.
/// </remarks>
[IntegrationTest]
[Trait("Infrastructure", TestInfrastructure.DynamoDb)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class DynamoDbCdcStateStoreMonotonicCheckpointShould : IClassFixture<DynamoDbCdcContainerFixture>
{
	private const string StreamArn = "arn:aws:dynamodb:us-east-1:000000000000:table/cdc-monotonic/stream/test";

	private readonly DynamoDbCdcContainerFixture _fixture;

	public DynamoDbCdcStateStoreMonotonicCheckpointShould(DynamoDbCdcContainerFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task RefuseAnOlderSequenceOnAShardAndKeepTheStoredPosition()
	{
		var (store, consumer) = await CreateStoreAsync();

		(await SaveAsync(store, consumer, Position(("s1", "200")))).ShouldBe(CdcPositionSaveOutcome.Advanced);
		(await SaveAsync(store, consumer, Position(("s1", "100")))).ShouldBe(CdcPositionSaveOutcome.RefusedAsStale);

		(await ReadAsync(store, consumer)).ShouldBe(new Dictionary<string, string> { ["s1"] = "200" });
	}

	[Fact]
	public async Task RefuseAPositionThatDropsAShardTheStoredPositionHolds()
	{
		var (store, consumer) = await CreateStoreAsync();

		_ = await SaveAsync(store, consumer, Position(("s1", "200"), ("s2", "50")));
		(await SaveAsync(store, consumer, Position(("s1", "300")))).ShouldBe(CdcPositionSaveOutcome.RefusedAsStale);

		(await ReadAsync(store, consumer)).ShouldBe(new Dictionary<string, string> { ["s1"] = "200", ["s2"] = "50" });
	}

	[Fact]
	public async Task RefuseAPositionThatIsAheadOnOneShardAndBehindOnAnother()
	{
		var (store, consumer) = await CreateStoreAsync();

		_ = await SaveAsync(store, consumer, Position(("s1", "200"), ("s2", "50")));
		(await SaveAsync(store, consumer, Position(("s1", "100"), ("s2", "90")))).ShouldBe(CdcPositionSaveOutcome.RefusedAsStale);

		(await ReadAsync(store, consumer)).ShouldBe(new Dictionary<string, string> { ["s1"] = "200", ["s2"] = "50" });
	}

	[Fact]
	public async Task AdmitProgressOnEveryShardANewShardAndTheSamePosition()
	{
		var (store, consumer) = await CreateStoreAsync();

		(await SaveAsync(store, consumer, Position(("s1", "200")))).ShouldBe(CdcPositionSaveOutcome.Advanced);
		(await SaveAsync(store, consumer, Position(("s1", "200")))).ShouldBe(CdcPositionSaveOutcome.Advanced);
		(await SaveAsync(store, consumer, Position(("s1", "300"), ("s2", "10")))).ShouldBe(CdcPositionSaveOutcome.Advanced);

		(await ReadAsync(store, consumer)).ShouldBe(new Dictionary<string, string> { ["s1"] = "300", ["s2"] = "10" });
	}

	[Fact]
	public async Task CompareSequenceNumbersNumericallyNotAsText()
	{
		// DynamoDB sequence numbers are decimal strings of varying length: "100" follows "99".
		var (store, consumer) = await CreateStoreAsync();

		_ = await SaveAsync(store, consumer, Position(("s1", "99")));
		(await SaveAsync(store, consumer, Position(("s1", "100")))).ShouldBe(CdcPositionSaveOutcome.Advanced);

		(await ReadAsync(store, consumer)).ShouldBe(new Dictionary<string, string> { ["s1"] = "100" });
	}

	[Fact]
	public async Task AdmitAPositionOnADifferentStream()
	{
		// A re-enabled stream has a new ARN and new shard ids; nothing in it is comparable to the old one.
		var (store, consumer) = await CreateStoreAsync();

		_ = await SaveAsync(store, consumer, Position(("s1", "900")));
		var other = DynamoDbCdcPosition.FromShardPositions(StreamArn + "-2", new Dictionary<string, string> { ["t1"] = "1" });
		(await SaveAsync(store, consumer, other)).ShouldBe(CdcPositionSaveOutcome.Advanced);
	}

	[Fact]
	public async Task NotThrowAndNotRegressThroughTheTypedOverload()
	{
		var (store, consumer) = await CreateStoreAsync();

		await store.SavePositionAsync(consumer, Position(("s1", "200")), CancellationToken.None);
		await store.SavePositionAsync(consumer, Position(("s1", "100")), CancellationToken.None);

		(await ReadAsync(store, consumer)).ShouldBe(new Dictionary<string, string> { ["s1"] = "200" });
	}

	private static DynamoDbCdcPosition Position(params (string Shard, string Sequence)[] shards) =>
		DynamoDbCdcPosition.FromShardPositions(StreamArn, shards.ToDictionary(s => s.Shard, s => s.Sequence));

	private static Task<CdcPositionSaveOutcome> SaveAsync(DynamoDbCdcStateStore store, string consumer, DynamoDbCdcPosition position) =>
		((ICdcStateStore)store).SavePositionAsync(consumer, position, CancellationToken.None);

	private static async Task<IReadOnlyDictionary<string, string>> ReadAsync(DynamoDbCdcStateStore store, string consumer)
	{
		var stored = await store.GetPositionAsync(consumer, CancellationToken.None);
		_ = stored.ShouldNotBeNull();
		return stored.ShardPositions;
	}

	private async Task<(DynamoDbCdcStateStore Store, string Consumer)> CreateStoreAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"a LocalStack DynamoDB container must be available - the monotonic checkpoint lock is never skipped.");

		var cancellationToken = TestContext.Current.CancellationToken;
		var tableName = $"cdc_mono_{Guid.NewGuid():N}";

		_ = await _fixture.Client.CreateTableAsync(
			new CreateTableRequest
			{
				TableName = tableName,
				KeySchema = [new KeySchemaElement("pk", KeyType.HASH)],
				AttributeDefinitions = [new AttributeDefinition("pk", ScalarAttributeType.S)],
				BillingMode = BillingMode.PAY_PER_REQUEST,
			},
			cancellationToken);

		for (var attempt = 0; attempt < 30; attempt++)
		{
			var description = await _fixture.Client.DescribeTableAsync(tableName, cancellationToken);
			if (description.Table.TableStatus == TableStatus.ACTIVE)
			{
				break;
			}

			await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
		}

		return (new DynamoDbCdcStateStore(_fixture.Client, tableName, NullLogger<DynamoDbCdcStateStore>.Instance), $"proc-{Guid.NewGuid():N}");
	}
}
