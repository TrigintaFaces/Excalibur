// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Amazon.DynamoDBStreams;
using Amazon.DynamoDBv2;

using Excalibur.Dispatch;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.Tests.DynamoDb.Cdc;

/// <summary>
/// The confirm path must gate its in-memory advance on the outcome the store answers with, not on the save
/// merely returning.
/// </summary>
/// <remarks>
/// <para>
/// This store's typed save carries a monotonic guard: a position that does not dominate the stored one on
/// every shard it names is <b>not written</b>, and the save returns. While that save returned plain
/// <c>Task</c> the refusal and the write were the same observation, so the processor recorded a position the
/// store does not hold -- and that position is what later shard reads extend
/// (<c>_currentPosition.WithShardPosition(...)</c>), so every subsequent checkpoint is built on a shard map
/// that was never durable.
/// </para>
/// <para>
/// <b>The first confirm is load-bearing, not setup.</b> Against a processor that has confirmed nothing the
/// field is null, so "declined to advance" and "advanced to the first position" are distinguishable only
/// because an earlier confirm put a REAL position there. Without it the arm passes with no gate in the code.
/// </para>
/// </remarks>
[Trait("Category", TestCategories.Unit)]
[Trait("Component", "DynamoDb")]
[Trait(TraitNames.Feature, TestFeatures.CDC)]
public sealed class DynamoDbCdcDeclinedCheckpointShould
{
	private const string StreamArn =
		"arn:aws:dynamodb:us-east-1:000000000000:table/Excalibur/stream/2026-01-01T00:00:00.000";

	private static readonly FieldInfo CurrentPositionField =
		typeof(DynamoDbCdcProcessor)
			.GetField("_currentPosition", BindingFlags.NonPublic | BindingFlags.Instance)
		?? throw new InvalidOperationException(
			"'_currentPosition' field not found -- the position seam moved; update this lock. "
			+ "GetCurrentPositionAsync reports the live shard map rather than this field, so the field is the "
			+ "only place the confirm decision is observable.");

	/// <summary>
	/// SAFETY: an outcome other than <see cref="CdcPositionSaveOutcome.Advanced"/> leaves the recorded position
	/// where it was.
	/// </summary>
	/// <remarks>
	/// The mutation that reddens it: test the outcome as "not a refusal" rather than for
	/// <see cref="CdcPositionSaveOutcome.Advanced"/> by name (which readmits
	/// <see cref="CdcPositionSaveOutcome.Unknown"/>), or drop the gate entirely.
	/// </remarks>
	[Theory]
	[InlineData(CdcPositionSaveOutcome.Unknown)]
	[InlineData(CdcPositionSaveOutcome.Contended)]
	[InlineData(CdcPositionSaveOutcome.RefusedAsStale)]
	public async Task Not_record_a_position_the_store_declined_to_write(CdcPositionSaveOutcome declined)
	{
		var outcome = CdcPositionSaveOutcome.Advanced;
		var store = A.Fake<IDynamoDbCdcStateStore>();
		A.CallTo(() => store.SavePositionAsync(A<string>._, A<DynamoDbCdcPosition>._, A<CancellationToken>._))
			.ReturnsLazily(() => Task.FromResult(outcome));

		await using var processor = BuildProcessor(store);
		var taken = DynamoDbCdcPosition.FromShardPositions(
			StreamArn,
			new Dictionary<string, string>(StringComparer.Ordinal) { ["shardId-000000000001"] = "100" });
		var declinedPosition = DynamoDbCdcPosition.FromShardPositions(
			StreamArn,
			new Dictionary<string, string>(StringComparer.Ordinal) { ["shardId-000000000001"] = "200" });

		await processor.ConfirmPositionAsync(taken, CancellationToken.None);
		outcome = declined;
		await processor.ConfirmPositionAsync(declinedPosition, CancellationToken.None);

		var recorded = (DynamoDbCdcPosition?)CurrentPositionField.GetValue(processor);

		recorded!.ShardPositions["shardId-000000000001"].ShouldBe(
			"100",
			$"the store answered {declined}, so it still holds sequence 100 and not 200. Recording 200 asserts a "
			+ "checkpoint that was never written, and every later shard position is then extended from it.");
	}

	/// <summary>
	/// LIVENESS: <see cref="CdcPositionSaveOutcome.Advanced"/> DOES record the position. Without this the gate
	/// could refuse everything and the safety arm above would still pass.
	/// </summary>
	[Fact]
	public async Task Record_the_position_when_the_store_reports_it_advanced()
	{
		var store = A.Fake<IDynamoDbCdcStateStore>();
		A.CallTo(() => store.SavePositionAsync(A<string>._, A<DynamoDbCdcPosition>._, A<CancellationToken>._))
			.Returns(CdcPositionSaveOutcome.Advanced);

		await using var processor = BuildProcessor(store);
		var taken = DynamoDbCdcPosition.FromShardPositions(
			StreamArn,
			new Dictionary<string, string>(StringComparer.Ordinal) { ["shardId-000000000001"] = "100" });

		await processor.ConfirmPositionAsync(taken, CancellationToken.None);

		var recorded = (DynamoDbCdcPosition?)CurrentPositionField.GetValue(processor);

		recorded!.ShardPositions["shardId-000000000001"].ShouldBe(
			"100",
			"a store that took the checkpoint must leave the processor recording it. A gate that refuses every "
			+ "outcome satisfies the safety arm and ships a processor whose position never moves.");
	}

	private static DynamoDbCdcProcessor BuildProcessor(IDynamoDbCdcStateStore store) =>
		new(
			A.Fake<IAmazonDynamoDB>(),
			A.Fake<IAmazonDynamoDBStreams>(),
			store,
			Options.Create(new DynamoDbCdcOptions
			{
				StreamArn = StreamArn,
				ProcessorName = "declined-checkpoint-arm",
				AutoDiscoverShards = false,
			}),
			NullLogger<DynamoDbCdcProcessor>.Instance);
}
