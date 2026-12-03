// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Postgres;

using Microsoft.Extensions.Logging.Abstractions;

using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

/// <summary>
/// Real-Postgres lock: an event whose <c>OccurredAt</c> carries a non-zero offset is appended (Npgsql
/// refuses a non-UTC <see cref="DateTimeOffset"/> for <c>timestamptz</c>, so the event must reach the
/// store normalised to UTC) and loads back as the same instant.
/// </summary>
[Collection(PostgresEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "Postgres")]
public sealed class PostgresEventStoreNonUtcOccurredAtShould : IClassFixture<PostgresEventStoreContainerFixture>
{
	private readonly PostgresEventStoreContainerFixture _fixture;

	public PostgresEventStoreNonUtcOccurredAtShould(PostgresEventStoreContainerFixture fixture) => _fixture = fixture;

	// Offset 0 is the liveness arm: the UTC path that always worked must still append and round-trip.
	[Theory]
	[InlineData(5)]
	[InlineData(-8)]
	[InlineData(0)]
	public async Task Append_an_event_stamped_in_local_time_and_load_back_the_same_instant(int offsetHours)
	{
		_fixture.DockerAvailable.ShouldBeTrue("real-Postgres timestamp lock is never skipped");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);

		var store = new PostgresEventStore(_fixture.ConnectionString, NullLogger<PostgresEventStore>.Instance, SingleTenantTestContext.Instance);
		var aggregateId = Guid.NewGuid().ToString();
		const string aggregateType = "NonUtcOccurredAtAggregate";
		var occurredAt = new DateTimeOffset(2026, 3, 4, 10, 15, 30, 123, TimeSpan.FromHours(offsetHours));

		var result = await store.AppendAsync(
			aggregateId,
			aggregateType,
			new IDomainEvent[]
			{
				new TestDomainEvent { EventId = Guid.NewGuid().ToString(), AggregateId = aggregateId, OccurredAt = occurredAt, Data = "local-time" },
			},
			expectedVersion: -1,
			CancellationToken.None).ConfigureAwait(false);

		result.Success.ShouldBeTrue($"a non-UTC OccurredAt must append; the store reported: {result.ErrorMessage}");
		var loaded = await store.LoadAsync(aggregateId, aggregateType, CancellationToken.None).ConfigureAwait(false);
		loaded.Count.ShouldBe(1);
		loaded[0].Timestamp.UtcDateTime.ShouldBe(occurredAt.UtcDateTime);
	}
}
