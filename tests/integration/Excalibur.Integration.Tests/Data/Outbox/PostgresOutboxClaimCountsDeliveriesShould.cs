// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.Outbox.Postgres;

using FakeItEasy;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Tests.Shared.Infrastructure;

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// Real-Postgres lock: every claim is a delivery. A claim whose publish never reports back, as when the
/// process dies mid-publish, must still count, so the drain can dead-letter a message that keeps killing it.
/// </summary>
[Collection(PostgresOutboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "Postgres")]
[Trait("Component", "Core")]
public sealed class PostgresOutboxClaimCountsDeliveriesShould : IClassFixture<PostgresOutboxStoreContainerFixture>
{
	private readonly PostgresOutboxStoreContainerFixture _fixture;

	public PostgresOutboxClaimCountsDeliveriesShould(PostgresOutboxStoreContainerFixture fixture)
	{
		_fixture = fixture;
	}

	[Fact]
	public async Task CountEveryClaim_WithoutTouchingTheFailureRetryColumn()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		const string messageId = "outbox-claim-counts-deliveries";

		await store.StageMessageAsync(
			new OutboundMessage { Id = messageId, MessageType = "T", Payload = [1], Destination = "dest" },
			CancellationToken.None).ConfigureAwait(false);

		(await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false))
			.Single(m => m.Id == messageId).DeliveryCount.ShouldBe(1);

		// The first claim is abandoned: nothing is recorded, and the row returns when its reservation lapses.
		OutboundMessage? reclaimed = null;
		_ = await WaitHelpers.WaitUntilAsync(
			async () =>
			{
				reclaimed = (await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false))
					.FirstOrDefault(m => m.Id == messageId);
				return reclaimed is not null;
			},
			TimeSpan.FromSeconds(20),
			TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);

		reclaimed.ShouldNotBeNull("the abandoned claim's reservation must lapse and return the row");
		reclaimed!.DeliveryCount.ShouldBe(2, "an abandoned claim is still a delivery");
		reclaimed.RetryCount.ShouldBe(0, "a claim is not a recorded failure");

		await using var connection = _fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(false);
		(await connection.ExecuteScalarAsync<int>(
			$"SELECT delivery_count FROM {_fixture.SchemaName}.{_fixture.OutboxTableName} WHERE message_id = @Id",
			new { Id = messageId }).ConfigureAwait(false)).ShouldBe(2, "the count is the stored column, not a client-side tally");
	}

	private async Task<PostgresOutboxStore> CreateStoreAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"Postgres container must be available - the real-infra delivery-count lock is never skipped.");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);

		var db = A.Fake<IDb>();
		_ = A.CallTo(() => db.Connection).ReturnsLazily(() => _fixture.CreateConnection());

		var options = Options.Create(new PostgresOutboxStoreOptions
		{
			SchemaName = _fixture.SchemaName,
			OutboxTableName = _fixture.OutboxTableName,
			DeadLetterTableName = _fixture.DeadLetterTableName,
			// The smallest legal reservation, so the abandoned claim lapses inside the test window.
			ReservationTimeout = 1,
		});

		return new PostgresOutboxStore(db, options, NullLogger<PostgresOutboxStore>.Instance);
	}
}
