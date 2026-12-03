// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;
using Excalibur.Dispatch;

using FakeItEasy;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

using Xunit;

#pragma warning disable CA1812 // Instantiated by xUnit.

namespace Excalibur.Outbox.Oracle.Tests;

/// <summary>
/// Real-Oracle lock for opt-in head-of-line ordering: sequence 2 of a partition key is not claimed while
/// sequence 1 of the same key is undelivered; other keys are unaffected; off, both are claimed.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "Oracle")]
[Collection(OracleOutboxCollection.Name)]
public sealed class OracleOutboxPartitionOrderShould
{
	private readonly OracleOutboxStoreContainerFixture _fixture;

	public OracleOutboxPartitionOrderShould(OracleOutboxStoreContainerFixture fixture) => _fixture = fixture;

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task HoldSequenceTwoBehindSequenceOne_OnlyWhenPartitionOrderIsEnforced(bool enforce)
	{
		_fixture.DockerAvailable.ShouldBeTrue("Oracle container must be available - this real-infra arm is never skipped.");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);

		var db = A.Fake<IDb>();
		_ = A.CallTo(() => db.Connection).ReturnsLazily(() => _fixture.CreateConnection());
		var store = new OracleOutboxStore(db,
			Options.Create(new OracleOutboxStoreOptions
			{
				SchemaName = _fixture.SchemaName,
				OutboxTableName = _fixture.OutboxTableName,
				DeadLetterTableName = _fixture.DeadLetterTableName,
				ReservationTimeout = 300,
				MaxAttempts = 10,
				EnforcePartitionOrder = enforce,
			}),
			NullLogger<OracleOutboxStore>.Instance,
			workerConnections: OracleWorkerConnectionSource.FromConnectionString(_fixture.ConnectionString));

		try
		{
			foreach (var (id, key, sequence) in new[] { ("k1-s1", "key-1", 1L), ("k1-s2", "key-1", 2L), ("k2-s1", "key-2", 1L) })
			{
				await store.StageMessageAsync(
					new OutboundMessage("Test.Order", "payload"u8.ToArray(), "test-queue") { Id = id, PartitionKey = key, SequenceNumber = sequence },
					CancellationToken.None).ConfigureAwait(false);
			}

			var first = (await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false)).Select(m => m.Id).ToList();
			if (!enforce)
			{
				first.Count.ShouldBe(3, "with the option off every eligible row is claimed");
				return;
			}

			first.ShouldBe(["k1-s1", "k2-s1"], ignoreOrder: true, "only the head of each key may be claimed");
			(await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false))
				.ShouldNotContain(m => m.Id == "k1-s2", "sequence 2 must not overtake a leased sequence 1");

			await store.MarkSentAsync("k1-s1", CancellationToken.None).ConfigureAwait(false);
			(await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false))
				.ShouldContain(m => m.Id == "k1-s2", "once sequence 1 is delivered, sequence 2 is claimable");
		}
		finally
		{
			await _fixture.CleanupTableAsync().ConfigureAwait(false);
		}
	}
}
