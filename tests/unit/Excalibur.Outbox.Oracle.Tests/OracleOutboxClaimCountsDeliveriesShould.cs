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
/// Real-Oracle lock: every claim is a delivery, so a claim whose publish never reports back still counts.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "Oracle")]
[Collection(OracleOutboxCollection.Name)]
public sealed class OracleOutboxClaimCountsDeliveriesShould
{
	private readonly OracleOutboxStoreContainerFixture _fixture;

	public OracleOutboxClaimCountsDeliveriesShould(OracleOutboxStoreContainerFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task CountEveryClaim_WithoutTouchingTheFailureRetryColumn()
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
				// The smallest legal reservation, so the abandoned claim lapses inside the test window.
				ReservationTimeout = 1,
				MaxAttempts = 10,
			}),
			NullLogger<OracleOutboxStore>.Instance,
			workerConnections: OracleWorkerConnectionSource.FromConnectionString(_fixture.ConnectionString));

		try
		{
			var message = new OutboundMessage("Test.Deliveries", "payload"u8.ToArray(), "test-queue");
			await store.StageMessageAsync(message, CancellationToken.None).ConfigureAwait(false);

			(await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false))
				.Single(m => m.Id == message.Id).DeliveryCount.ShouldBe(1);

			// The first claim is abandoned; poll until its reservation lapses on the server clock.
			OutboundMessage? reclaimed = null;
			var deadline = DateTime.UtcNow.AddSeconds(20);
			while (reclaimed is null && DateTime.UtcNow < deadline)
			{
				await Task.Delay(200).ConfigureAwait(false);
				reclaimed = (await store.GetUnsentMessagesAsync(10, CancellationToken.None).ConfigureAwait(false))
					.FirstOrDefault(m => m.Id == message.Id);
			}

			reclaimed.ShouldNotBeNull("the abandoned claim's reservation must lapse and return the row");
			reclaimed!.DeliveryCount.ShouldBe(2, "an abandoned claim is still a delivery");
			reclaimed.RetryCount.ShouldBe(0, "a claim is not a recorded failure");
		}
		finally
		{
			await _fixture.CleanupTableAsync().ConfigureAwait(false);
		}
	}
}
