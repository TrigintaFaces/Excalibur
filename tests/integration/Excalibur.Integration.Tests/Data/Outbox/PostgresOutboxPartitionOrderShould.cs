// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.Outbox.Postgres;

using FakeItEasy;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// Real-Postgres lock for opt-in head-of-line ordering: sequence 2 of a partition key is never claimed while
/// sequence 1 of the same key is still undelivered, and other keys are not held back by it.
/// </summary>
[Collection(PostgresOutboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "Postgres")]
[Trait("Component", "Core")]
public sealed class PostgresOutboxPartitionOrderShould : IClassFixture<PostgresOutboxStoreContainerFixture>
{
	private readonly PostgresOutboxStoreContainerFixture _fixture;

	public PostgresOutboxPartitionOrderShould(PostgresOutboxStoreContainerFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task NotClaimSequenceTwo_WhileSequenceOneOfTheSameKeyIsUndelivered()
	{
		var store = await CreateStoreAsync(enforcePartitionOrder: true).ConfigureAwait(false);
		await StageAsync(store, "k1-s1", "key-1", 1).ConfigureAwait(false);
		await StageAsync(store, "k1-s2", "key-1", 2).ConfigureAwait(false);
		await StageAsync(store, "k2-s1", "key-2", 1).ConfigureAwait(false);

		var first = (await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false)).Select(m => m.Id).ToList();
		first.ShouldBe(["k1-s1", "k2-s1"], ignoreOrder: true, "only the head of each key may be claimed");

		// Sequence 1 is leased; sequence 2 must still wait.
		(await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false))
			.ShouldNotContain(m => m.Id == "k1-s2", "sequence 2 must not overtake a leased sequence 1");

		// Liveness: once sequence 1 is delivered, sequence 2 is claimable.
		await store.MarkSentAsync("k1-s1", CancellationToken.None).ConfigureAwait(false);
		(await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false))
			.ShouldContain(m => m.Id == "k1-s2");
	}

	[Fact]
	public async Task ClaimEveryEligibleRow_WhenOrderingIsOff()
	{
		var store = await CreateStoreAsync(enforcePartitionOrder: false).ConfigureAwait(false);
		await StageAsync(store, "k1-s1", "key-1", 1).ConfigureAwait(false);
		await StageAsync(store, "k1-s2", "key-1", 2).ConfigureAwait(false);

		(await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false)).Count().ShouldBe(2);
	}

	private static ValueTask StageAsync(PostgresOutboxStore store, string id, string key, long sequence) =>
		store.StageMessageAsync(
			new OutboundMessage { Id = id, MessageType = "T", Payload = [1], Destination = "dest", PartitionKey = key, SequenceNumber = sequence },
			CancellationToken.None);

	private async Task<PostgresOutboxStore> CreateStoreAsync(bool enforcePartitionOrder)
	{
		_fixture.DockerAvailable.ShouldBeTrue("Postgres container must be available - this real-infra lock is never skipped.");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);

		var db = A.Fake<IDb>();
		_ = A.CallTo(() => db.Connection).ReturnsLazily(() => _fixture.CreateConnection());

		return new PostgresOutboxStore(db, Options.Create(new PostgresOutboxStoreOptions
		{
			SchemaName = _fixture.SchemaName,
			OutboxTableName = _fixture.OutboxTableName,
			DeadLetterTableName = _fixture.DeadLetterTableName,
			ReservationTimeout = 300,
			EnforcePartitionOrder = enforcePartitionOrder,
		}), NullLogger<PostgresOutboxStore>.Instance);
	}
}
