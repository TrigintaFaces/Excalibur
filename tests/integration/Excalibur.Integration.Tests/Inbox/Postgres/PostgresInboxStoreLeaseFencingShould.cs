// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Inbox.Postgres;
using Excalibur.Integration.Tests.Data.EventStore;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Npgsql;

using Tests.Shared.Infrastructure;

#pragma warning disable CA2100 // SQL strings use a compile-time const table name in a test fixture.

namespace Excalibur.Integration.Tests.Inbox.Postgres;

/// <summary>
/// Real-Postgres lock for the <b>fenced</b> half of the lease protocol: a caller whose lease has lapsed
/// must not be able to finalize the record of the caller that replaced it.
/// </summary>
/// <remarks>
/// Exercises real provider predicates and returned GUID identities. Expiry controls admission;
/// ownership identity controls failure. Direct deadline and legacy-token mutations make the
/// regression schedules deterministic, while the existing reclaim arms also exercise server time.
/// </remarks>
[Collection(PostgresEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "Postgres")]
[Trait("Component", "Inbox")]
[Trait("Pattern", "Inbox")]
public sealed class PostgresInboxStoreLeaseFencingShould : IClassFixture<PostgresEventStoreContainerFixture>
{
	private const string TableName = "inbox_lease_fencing_test";
	private static readonly TimeSpan ShortLease = TimeSpan.FromMilliseconds(750);
	private static readonly TimeSpan LongLease = TimeSpan.FromMinutes(5);
	private static readonly TimeSpan ReclaimDeadline = TimeSpan.FromSeconds(30);

	private readonly PostgresEventStoreContainerFixture _fixture;

	public PostgresInboxStoreLeaseFencingShould(PostgresEventStoreContainerFixture fixture) =>
		_fixture = fixture;

	/// <summary>
	/// Drives the two-caller lapse against the real store: A acquires under a short lease, the lease runs
	/// out on the SERVER clock, B reclaims. Returns both terms.
	/// </summary>
	private async Task<(PostgresInboxStore Store, string MessageId, string HandlerType, LeaseToken TermA, LeaseToken TermB)>
		LapsedReclaimAsync()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		var messageId = $"msg-{Guid.NewGuid():N}";
		var handlerType = $"handler-{Guid.NewGuid():N}";
		var ct = CancellationToken.None;

		var termA = (await store.TryAcquireLeaseAsync(messageId, handlerType, ShortLease, ct).ConfigureAwait(false))
			.ShouldNotBeNull("the first caller must be admitted on a key the store has never seen");

		// Poll until the SERVER clock has passed the expiry and B can reclaim. Bounded, never an upper-bound
		// timing assertion: a slow box only lengthens the poll.
		LeaseToken? reclaimed = null;
		var deadline = DateTime.UtcNow + ReclaimDeadline;

		while (DateTime.UtcNow < deadline)
		{
			reclaimed = await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false);

			if (reclaimed is not null)
			{
				break;
			}

			await Task.Delay(50, ct).ConfigureAwait(false);
		}

		var termB = reclaimed.ShouldNotBeNull(
			"an expired lease MUST be reclaimable, or a dead processor would block the message forever");

		return (store, messageId, handlerType, termA, termB);
	}

	// LIVENESS (headline) — the lapsed caller's completion is recorded: its effects have happened.
	[Fact]
	public async Task RecordTheProcessedMarkFromALapsedHolder()
	{
		var (store, messageId, handlerType, termA, _) = await LapsedReclaimAsync().ConfigureAwait(false);
		var ct = CancellationToken.None;

		// The handler's effects happened whoever holds the lease now, so A's completion is recorded.
		(await store.CompleteAsync(messageId, handlerType, termA, ct).ConfigureAwait(false)).ShouldBeTrue(
			"a lapsed holder's completion must still record the processed mark");

		(await store.IsProcessedAsync(messageId, handlerType, ct).ConfigureAwait(false)).ShouldBeTrue();

		var entry = await store.GetEntryAsync(messageId, handlerType, ct).ConfigureAwait(false);
		entry.ShouldNotBeNull();
		entry.Status.ShouldBe(InboxStatus.Processed, "the processed mark is recorded by whoever finishes");
	}

	// SAFETY — the failure path, which is the one that would resurrect a terminal entry.
	[Fact]
	public async Task RefuseToFailUnderALapsedTerm()
	{
		var (store, messageId, handlerType, termA, _) = await LapsedReclaimAsync().ConfigureAwait(false);
		var ct = CancellationToken.None;

		(await store.FailAsync(messageId, handlerType, termA, "A threw after losing its lease", ct).ConfigureAwait(false))
			.ShouldBeFalse("A's lease had lapsed, so its failure must not be recorded against B's entry");

		var entry = await store.GetEntryAsync(messageId, handlerType, ct).ConfigureAwait(false);
		entry.ShouldNotBeNull();
		entry.Status.ShouldBe(InboxStatus.Processing, "B is still processing; A must not have marked it Failed");
	}

	// LIVENESS — the fence must not block the caller it belongs to. Run against the REAL round-trip, which
	// is where a lossy timestamp encoding would surface as every finalization silently failing closed.
	[Fact]
	public async Task CompleteUnderALiveTerm()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		var messageId = $"msg-{Guid.NewGuid():N}";
		var handlerType = $"handler-{Guid.NewGuid():N}";
		var ct = CancellationToken.None;

		var term = (await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false))
			.ShouldNotBeNull();

		(await store.CompleteAsync(messageId, handlerType, term, ct).ConfigureAwait(false)).ShouldBeTrue("a live holder must be able to record successful completion");

		(await store.IsProcessedAsync(messageId, handlerType, ct).ConfigureAwait(false)).ShouldBeTrue();
	}

	// LIVENESS — the failure path, and the term being cleared so a redelivery is immediately re-admittable.
	[Fact]
	public async Task FailUnderALiveTermAndLeaveTheEntryReAdmittable()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		var messageId = $"msg-{Guid.NewGuid():N}";
		var handlerType = $"handler-{Guid.NewGuid():N}";
		var ct = CancellationToken.None;

		var term = (await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false))
			.ShouldNotBeNull();

		(await store.FailAsync(messageId, handlerType, term, "handler failed", ct).ConfigureAwait(false)).ShouldBeTrue(
			"the holder of a live term must be able to record its own failure");

		// A failed entry has no holder, so a redelivery must be admitted WITHOUT waiting out the five-minute
		// lease. If FailAsync left the old term in place this would sit behind a live lease instead.
		(await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false))
			.ShouldNotBeNull("a Failed entry carries no holder, so a redelivery must be admitted immediately");
	}

	// LIVENESS — the arm that catches a fence which simply refuses everything.
	[Fact]
	public async Task StillLetTheReclaimingCallerFinalizeAfterTheLapsedOneIsRefused()
	{
		var (store, messageId, handlerType, termA, termB) = await LapsedReclaimAsync().ConfigureAwait(false);
		var ct = CancellationToken.None;

		(await store.FailAsync(messageId, handlerType, termA, "A failed after losing its lease", ct).ConfigureAwait(false)).ShouldBeFalse();

		(await store.CompleteAsync(messageId, handlerType, termB, ct).ConfigureAwait(false)).ShouldBeTrue(
			"the live holder must still finalize after the lapsed caller was fenced out");
		(await store.IsProcessedAsync(messageId, handlerType, ct).ConfigureAwait(false)).ShouldBeTrue();
	}

	[Fact]
	public async Task IssueADistinctTermToTheReclaimingCaller()
	{
		var (_, _, _, termA, termB) = await LapsedReclaimAsync().ConfigureAwait(false);
		termB.ShouldNotBe(termA, "each acquisition must have an independent ownership identity");
	}

	[Fact]
	public async Task RefuseStaleFailureWhenTheSuccessorHasTheSameDeadline()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		var messageId = $"same-deadline-{Guid.NewGuid():N}";
		const string handlerType = "handler";
		var ct = CancellationToken.None;
		var first = (await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false)).ShouldNotBeNull();
		await using var connection = _fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(false);
		await using var read = connection.CreateCommand();
		read.CommandText = $"SELECT lease_expires_at FROM public.{TableName} WHERE message_id = @MessageId";
		var readId = read.CreateParameter();
		readId.ParameterName = "MessageId";
		readId.Value = messageId;
		_ = read.Parameters.Add(readId);
		var originalExpiry = await read.ExecuteScalarAsync().ConfigureAwait(false);

		(await store.FailAsync(messageId, handlerType, first, "first attempt", ct).ConfigureAwait(false)).ShouldBeTrue();
		var successor = (await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false)).ShouldNotBeNull();
		await using var rewrite = connection.CreateCommand();
		rewrite.CommandText = $"UPDATE public.{TableName} SET lease_expires_at = @Expiry WHERE message_id = @MessageId";
		var expiryParameter = rewrite.CreateParameter();
		expiryParameter.ParameterName = "Expiry";
		expiryParameter.Value = originalExpiry;
		_ = rewrite.Parameters.Add(expiryParameter);
		var rewriteId = rewrite.CreateParameter();
		rewriteId.ParameterName = "MessageId";
		rewriteId.Value = messageId;
		_ = rewrite.Parameters.Add(rewriteId);
		(await rewrite.ExecuteNonQueryAsync().ConfigureAwait(false)).ShouldBe(1);

		(await store.FailAsync(messageId, handlerType, first, "stale attempt", ct).ConfigureAwait(false)).ShouldBeFalse();
		(await store.FailAsync(messageId, handlerType, successor, "current attempt", ct).ConfigureAwait(false)).ShouldBeTrue();
		(await store.GetEntryAsync(messageId, handlerType, ct).ConfigureAwait(false)).ShouldNotBeNull().RetryCount.ShouldBe(2);
	}

	[Fact]
	public async Task PreserveALiveLegacyLeaseUntilExpiry()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		var messageId = $"legacy-lease-{Guid.NewGuid():N}";
		const string handlerType = "handler";
		var ct = CancellationToken.None;
		var original = (await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false)).ShouldNotBeNull();
		await using var connection = _fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(false);
		await using var command = connection.CreateCommand();
		command.CommandText = $"UPDATE public.{TableName} SET lease_token = NULL WHERE message_id = @MessageId";
		var id = command.CreateParameter();
		id.ParameterName = "MessageId";
		id.Value = messageId;
		_ = command.Parameters.Add(id);
		(await command.ExecuteNonQueryAsync().ConfigureAwait(false)).ShouldBe(1);

		(await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false)).ShouldBeNull();
		(await store.TryAcquireRetryLeaseAsync(messageId, handlerType, LongLease, 3, DateTimeOffset.UtcNow.AddDays(1), ct).ConfigureAwait(false)).ShouldBeNull();
		(await store.FailRetryAsync(messageId, handlerType, new InboxRetryLease(original, 0), "not the legacy owner", null, ct).ConfigureAwait(false)).ShouldBeFalse();

		command.CommandText = $"UPDATE public.{TableName} SET lease_expires_at = now() - INTERVAL '1 minute' WHERE message_id = @MessageId";
		(await command.ExecuteNonQueryAsync().ConfigureAwait(false)).ShouldBe(1);
		var recovered = (await store.TryAcquireRetryLeaseAsync(messageId, handlerType, LongLease, 3, DateTimeOffset.UtcNow.AddDays(1), ct).ConfigureAwait(false)).ShouldNotBeNull();
		recovered.RetryCount.ShouldBe(0);
		recovered.Token.ShouldNotBe(original);
		(await store.FailRetryAsync(messageId, handlerType, recovered, "recovered owner", null, ct).ConfigureAwait(false)).ShouldBeTrue();
	}

	[Theory]
	[InlineData(2)]
	[InlineData(-7)]
	public async Task AdmitRetryWithANonzeroOffsetCutoff(int offsetHours)
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		var messageId = $"offset-cutoff-{Guid.NewGuid():N}";
		const string handlerType = "handler";
		var ct = CancellationToken.None;
		var original = (await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false)).ShouldNotBeNull();
		(await store.FailAsync(messageId, handlerType, original, "first attempt", ct).ConfigureAwait(false)).ShouldBeTrue();
		var failed = (await store.GetEntryAsync(messageId, handlerType, ct).ConfigureAwait(false)).ShouldNotBeNull();
		failed.RetryCount.ShouldBe(1);
		var cutoff = failed.LastAttemptAt.ShouldNotBeNull().AddMilliseconds(1).ToOffset(TimeSpan.FromHours(offsetHours));

		var receipt = (await store.TryAcquireRetryLeaseAsync(messageId, handlerType, LongLease, 3, cutoff, ct).ConfigureAwait(false)).ShouldNotBeNull();

		receipt.RetryCount.ShouldBe(1);
		receipt.Token.ShouldNotBe(original);
		(await store.FailRetryAsync(messageId, handlerType, receipt, "second attempt", null, ct).ConfigureAwait(false)).ShouldBeTrue();
	}

	private async Task<PostgresInboxStore> CreateStoreAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"Postgres container must be available — the real-infra fencing lock is never skipped.");

		await EnsureTableAsync().ConfigureAwait(false);

		var connectionString = _fixture.ConnectionString;
		var options = new PostgresInboxOptions
		{
			ConnectionString = connectionString,
			SchemaName = "public",
			TableName = TableName,
		};

		return new PostgresInboxStore(
			() => new NpgsqlConnection(connectionString),
			options,
			NullLogger<PostgresInboxStore>.Instance,
			SingleTenantTestContext.Instance,
			Options.Create(new TenantContextOptions()));
	}

	private async Task EnsureTableAsync()
	{
		await using var connection = _fixture.CreateConnection();
		await connection.OpenAsync().ConfigureAwait(false);

		// Mirrors the shipped schema: ownership identity is separate from lease expiry.
		const string sql = $"""
			CREATE TABLE IF NOT EXISTS public.{TableName} (
				message_id VARCHAR(255) NOT NULL,
				handler_type VARCHAR(255) NOT NULL,
				message_type VARCHAR(255) NOT NULL,
				payload BYTEA NOT NULL,
				metadata JSONB,
				received_at TIMESTAMPTZ NOT NULL,
				processed_at TIMESTAMPTZ,
				status INT NOT NULL,
				retry_count INT NOT NULL,
				correlation_id VARCHAR(255),
				source VARCHAR(255),
				last_error TEXT,
				last_attempt_at TIMESTAMPTZ,
				recovery_disposition INTEGER NOT NULL DEFAULT 0,
				lease_token VARCHAR(32) NULL,
				lease_expires_at TIMESTAMPTZ NULL,
				PRIMARY KEY (message_id, handler_type)
			);
			""";

		await using var command = new NpgsqlCommand(sql, connection);
		_ = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
	}
}
