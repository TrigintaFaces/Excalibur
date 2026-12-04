// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing;
using Excalibur.EventSourcing.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(SqlServerEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "FaultInjection")]
public sealed class SqlServerEventStoreBatchIdentityShould(SqlServerEventStoreContainerFixture fixture)
{
	[Theory]
	[InlineData("partial", false)]
	[InlineData("partial", true)]
	[InlineData("reordered", false)]
	[InlineData("reordered", true)]
	[InlineData("gap", false)]
	[InlineData("gap", true)]
	[InlineData("foreign-stream", false)]
	[InlineData("foreign-stream", true)]
	[InlineData("foreign-type", false)]
	[InlineData("foreign-type", true)]
	[InlineData("subset", false)]
	[InlineData("subset", true)]
	[InlineData("separate-batches", false)]
	[InlineData("separate-batches", true)]
	[InlineData("current-head-overlap", false)]
	[InlineData("current-head-overlap", true)]
	[InlineData("cross-kind", true)]
	public async Task RejectRowsThatDoNotProveTheRequestedBatch(string scenario, bool withOutbox)
	{
		fixture.DockerAvailable.ShouldBeTrue("Batch identity requires real SQL Server; never skip.");
		await fixture.EnsureInitializedAsync().ConfigureAwait(true);
		var store = new SqlServerEventStore(fixture.ConnectionString,
			NullLogger<SqlServerEventStore>.Instance, SingleTenantTestContext.Instance);
		var stream = Guid.NewGuid().ToString("N");
		const string Type = "BatchIdentity";
		var a = new TestDomainEvent { AggregateId = stream, Data = "A" };
		var b = new TestDomainEvent { AggregateId = stream, Data = "B" };
		var x = new TestDomainEvent { AggregateId = stream, Data = "X" };
		TestDomainEvent[] stored = scenario switch
		{
			"partial" or "separate-batches" => [a],
			"gap" => [a, x, b],
			_ => [a, b],
		};
		var sourceStream = scenario == "foreign-stream" ? stream + "-source" : stream;
		var sourceType = scenario == "foreign-type" ? Type + "Source" : Type;
		var seedWithOutbox = withOutbox && scenario != "cross-kind";
		var seeded = seedWithOutbox
			? await store.AppendWithOutboxStagingAsync(sourceStream, sourceType, stored, -1,
				(_, _) => ValueTask.CompletedTask, CancellationToken.None).ConfigureAwait(true)
			: await store.AppendAsync(sourceStream, sourceType, stored, -1, CancellationToken.None).ConfigureAwait(true);
		seeded.Outcome.ShouldBe(AppendOutcome.Committed);
		if (scenario == "separate-batches")
		{
			var second = seedWithOutbox
				? await store.AppendWithOutboxStagingAsync(stream, Type, [b], 0,
					(_, _) => ValueTask.CompletedTask, CancellationToken.None).ConfigureAwait(true)
				: await store.AppendAsync(stream, Type, [b], 0, CancellationToken.None).ConfigureAwait(true);
			second.Outcome.ShouldBe(AppendOutcome.Committed);
		}
		if (sourceStream != stream || sourceType != Type)
		{
			var target = await store.AppendAsync(stream, Type, [x], -1, CancellationToken.None).ConfigureAwait(true);
			target.Outcome.ShouldBe(AppendOutcome.Committed);
		}

		var before = await store.LoadAsync(stream, Type, CancellationToken.None).ConfigureAwait(true);
		TestDomainEvent[] requested = scenario switch
		{
			"reordered" => [b, a],
			"subset" => [a],
			"current-head-overlap" => [x, b],
			_ => [a, b],
		};
		var staged = 0;
		var expectedVersion = scenario == "current-head-overlap" ? 1 : -1;
		var result = withOutbox
			? await store.AppendWithOutboxStagingAsync(stream, Type, requested, expectedVersion,
				(_, _) => { staged++; return ValueTask.CompletedTask; }, CancellationToken.None).ConfigureAwait(true)
			: await store.AppendAsync(stream, Type, requested, expectedVersion, CancellationToken.None).ConfigureAwait(true);

		if (scenario == "current-head-overlap")
		{
			result.Outcome.ShouldBe(AppendOutcome.Failed, "Identity reuse is rejected even when the version precondition holds.");
		}
		else
		{
			result.IsConcurrencyConflict.ShouldBeTrue("The stale version has no matching original batch witness.");
		}
		result.Outcome.ShouldNotBe(AppendOutcome.AlreadyCommitted);
		staged.ShouldBe(0);
		var after = await store.LoadAsync(stream, Type, CancellationToken.None).ConfigureAwait(true);
		after.Select(e => e.EventId).ShouldBe(before.Select(e => e.EventId));
	}

	[Theory]
	[InlineData(2)]
	[InlineData(500)]
	public async Task RecognizeTheExactBatchAfterLaterAppends(int count)
	{
		fixture.DockerAvailable.ShouldBeTrue("Batch identity requires real SQL Server; never skip.");
		await fixture.EnsureInitializedAsync().ConfigureAwait(true);
		var store = new SqlServerEventStore(fixture.ConnectionString,
			NullLogger<SqlServerEventStore>.Instance, SingleTenantTestContext.Instance);
		var stream = Guid.NewGuid().ToString("N");
		const string Type = "BatchIdentity";
		var batch = Enumerable.Range(0, count)
			.Select(i => new TestDomainEvent { AggregateId = stream, Data = i.ToString(System.Globalization.CultureInfo.InvariantCulture) })
			.ToArray();
		var first = await store.AppendAsync(stream, Type, batch, -1, CancellationToken.None).ConfigureAwait(true);
		first.Outcome.ShouldBe(AppendOutcome.Committed);
		var later = await store.AppendAsync(stream, Type,
			[new TestDomainEvent { AggregateId = stream, Data = "C" }], count - 1, CancellationToken.None).ConfigureAwait(true);
		later.Outcome.ShouldBe(AppendOutcome.Committed);
		var retry = await store.AppendAsync(stream, Type, batch, -1, CancellationToken.None).ConfigureAwait(true);
		retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
		retry.NextExpectedVersion.ShouldBe(count - 1);
		retry.FirstEventPosition.ShouldBe(first.FirstEventPosition);
		retry.LastEventPosition.ShouldBe(first.LastEventPosition);
		var loaded = await store.LoadAsync(stream, Type, CancellationToken.None).ConfigureAwait(true);
		loaded.Count.ShouldBe(count + 1);
	}

	/// <summary>
	/// A padded event id is refused on the real store path, and an unpadded batch still commits.
	/// </summary>
	/// <remarks>
	/// This arm read <c>PreserveOrdinalEventIdsWithTrailingSpaces</c> and asserted that <c>id</c> and
	/// <c>id + " "</c> both persisted and stayed distinct, relying on ordinal comparison to keep SQL from
	/// merging them. That scenario is now unreachable: a stream-key part carrying leading or trailing
	/// whitespace is REFUSED rather than trimmed, precisely because SQL comparison pads the shorter
	/// operand, so a padded id either addresses a different stream than the caller intended or merges two
	/// of them. Refusing the input is the stronger guarantee, so the arm asserts the refusal instead of
	/// the old preservation.
	/// <para>
	/// It is not a duplicate of the unit coverage. StreamIdentityRefusesPaddedIdentifiersShould constructs
	/// <c>EventData</c> directly; this establishes that the guard is actually WIRED on the real
	/// SqlServerEventStore write path, which no unit arm can show.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task RefuseAPaddedEventIdOnTheRealStorePath_AndStillCommitAnUnpaddedBatch()
	{
		fixture.DockerAvailable.ShouldBeTrue("Ordinal identity requires real SQL Server; never skip.");
		await fixture.EnsureInitializedAsync().ConfigureAwait(true);
		var store = new SqlServerEventStore(fixture.ConnectionString,
			NullLogger<SqlServerEventStore>.Instance, SingleTenantTestContext.Instance);
		var stream = Guid.NewGuid().ToString("N");
		var id = Guid.NewGuid().ToString("N");

		// SAFETY: the padded id never reaches SQL at all.
		TestDomainEvent[] padded =
		[
			new() { AggregateId = stream, EventId = id, Data = "A" },
			new() { AggregateId = stream, EventId = id + " ", Data = "B" },
		];
		// Awaited inside the lambda rather than returned: AppendAsync gives a ValueTask, which must be
		// consumed exactly once and directly (CA2012), and Should.ThrowAsync wants a Func<Task>.
		var refused = await Should.ThrowAsync<ArgumentException>(
			async () => _ = await store.AppendAsync(stream, "OrdinalIdentity", padded, -1, CancellationToken.None)
				.ConfigureAwait(true));
		refused.Message.ShouldContain("leading or trailing whitespace");

		// LIVENESS, and it is the arm that matters: without it a store that refused EVERY append would
		// satisfy the assertion above and this file would report a working guard over a dead write path.
		TestDomainEvent[] clean =
		[
			new() { AggregateId = stream, EventId = id, Data = "A" },
			new() { AggregateId = stream, EventId = Guid.NewGuid().ToString("N"), Data = "B" },
		];
		var first = await store.AppendAsync(stream, "OrdinalIdentity", clean, -1, CancellationToken.None).ConfigureAwait(true);
		first.Outcome.ShouldBe(AppendOutcome.Committed);
		var retry = await store.AppendAsync(stream, "OrdinalIdentity", clean, -1, CancellationToken.None).ConfigureAwait(true);
		retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
		var loaded = await store.LoadAsync(stream, "OrdinalIdentity", CancellationToken.None).ConfigureAwait(true);
		loaded.Select(e => e.EventId).ShouldBe(clean.Select(e => e.EventId));
	}

	[Fact]
	public async Task RecognizeAnOutboxRetryWithoutRunningItsCallbackAgain()
	{
		await InitializeOutboxAsync().ConfigureAwait(true);
		var store = new SqlServerEventStore(fixture.ConnectionString,
			NullLogger<SqlServerEventStore>.Instance, SingleTenantTestContext.Instance);
		var stream = Guid.NewGuid().ToString("N");
		var marker = Guid.NewGuid();
		TestDomainEvent[] batch = [new() { AggregateId = stream }, new() { AggregateId = stream }];
		var callbacks = 0;
		async ValueTask Stage(System.Data.IDbTransaction transaction, CancellationToken token)
		{
			callbacks++;
			await WriteOutboxAsync(transaction, marker, token).ConfigureAwait(false);
		}
		var first = await store.AppendWithOutboxStagingAsync(stream, "OutboxBatch", batch, -1, Stage, CancellationToken.None)
			.ConfigureAwait(true);
		first.Outcome.ShouldBe(AppendOutcome.Committed);
		// Current head deliberately equals the supplied version: identity must be checked before callback.
		var retry = await store.AppendWithOutboxStagingAsync(stream, "OutboxBatch", batch, 1, Stage, CancellationToken.None)
			.ConfigureAwait(true);
		retry.Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
		retry.LastEventPosition.ShouldBe(first.LastEventPosition);
		callbacks.ShouldBe(1);
		(await CountOutboxAsync(marker).ConfigureAwait(true)).ShouldBe(1);
	}

	[Fact]
	public async Task RollBackTheLosingOutboxWhenTwoStreamsRaceForAnEventId()
	{
		await InitializeOutboxAsync().ConfigureAwait(true);
		var store = new SqlServerEventStore(fixture.ConnectionString,
			NullLogger<SqlServerEventStore>.Instance, SingleTenantTestContext.Instance);
		var sharedId = Guid.NewGuid().ToString("N");
		var streams = new[] { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") };
		var markers = new[] { Guid.NewGuid(), Guid.NewGuid() };
		var arrived = 0;
		var bothStaged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var before = await ReadPositionAsync().ConfigureAwait(true);
		async Task<AppendResult> AppendAsync(int index)
		{
			TestDomainEvent[] batch =
			[
				new() { AggregateId = streams[index] },
				new() { AggregateId = streams[index], EventId = sharedId },
			];
			return await store.AppendWithOutboxStagingAsync(streams[index], "RacingBatch", batch, -1,
				async (transaction, token) =>
				{
					await WriteOutboxAsync(transaction, markers[index], token).ConfigureAwait(false);
					if (Interlocked.Increment(ref arrived) == 2) { bothStaged.SetResult(); }
					await bothStaged.Task.WaitAsync(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
				}, CancellationToken.None).ConfigureAwait(false);
		}
		var results = await Task.WhenAll(AppendAsync(0), AppendAsync(1)).ConfigureAwait(true);
		results.Count(r => r.Outcome == AppendOutcome.Committed).ShouldBe(1);
		results.Count(r => r.Outcome == AppendOutcome.Failed).ShouldBe(1);
		results.Count(r => r.Outcome == AppendOutcome.AlreadyCommitted).ShouldBe(0);
		for (var i = 0; i < results.Length; i++)
		{
			var won = results[i].Outcome == AppendOutcome.Committed;
			var rows = await store.LoadAsync(streams[i], "RacingBatch", CancellationToken.None).ConfigureAwait(true);
			rows.Count.ShouldBe(won ? 2 : 0);
			(await CountOutboxAsync(markers[i]).ConfigureAwait(true)).ShouldBe(won ? 1 : 0);
		}
		(await ReadPositionAsync().ConfigureAwait(true)).ShouldBe(before + 2);
	}

	private async Task InitializeOutboxAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("Transactional evidence requires real SQL Server; never skip.");
		await fixture.EnsureInitializedAsync().ConfigureAwait(true);
		await using var connection = fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(true);
		await using var command = new SqlCommand("IF OBJECT_ID('dbo.BatchIdentityOutbox', 'U') IS NULL CREATE TABLE dbo.BatchIdentityOutbox (Id uniqueidentifier NOT NULL PRIMARY KEY);", connection);
		_ = await command.ExecuteNonQueryAsync().ConfigureAwait(true);
	}

	private static async Task WriteOutboxAsync(System.Data.IDbTransaction transaction, Guid id, CancellationToken token)
	{
		await using var command = new SqlCommand("INSERT INTO dbo.BatchIdentityOutbox (Id) VALUES (@id);",
			(SqlConnection)transaction.Connection!, (SqlTransaction)transaction);
		_ = command.Parameters.Add("@id", System.Data.SqlDbType.UniqueIdentifier).Value = id;
		_ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
	}

	private async Task<int> CountOutboxAsync(Guid id)
	{
		await using var connection = fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(true);
		await using var command = new SqlCommand("SELECT COUNT(*) FROM dbo.BatchIdentityOutbox WHERE Id = @id;", connection);
		_ = command.Parameters.Add("@id", System.Data.SqlDbType.UniqueIdentifier).Value = id;
		return (int)(await command.ExecuteScalarAsync().ConfigureAwait(true))!;
	}

	private async Task<long> ReadPositionAsync()
	{
		await using var connection = fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(true);
		await using var command = new SqlCommand("SELECT Value FROM dbo.EventStoreEventsPosition WHERE Id = 1;", connection);
		return (long)(await command.ExecuteScalarAsync().ConfigureAwait(true))!;
	}
}
