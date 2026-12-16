// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using global::Oracle.ManagedDataAccess.Client;
using global::Oracle.ManagedDataAccess.Types;

using Shouldly;

using Xunit;

#pragma warning disable CA2100 // Fixture table identifiers are configured test infrastructure.

namespace Excalibur.Inbox.Oracle.Tests;

/// <summary>
/// Real-Oracle lock for the <b>fenced</b> half of the lease protocol: a caller whose lease has lapsed must
/// not be able to finalize the record of the caller that replaced it.
/// </summary>
/// <remarks>
/// Exercises real provider predicates and returned GUID identities. Expiry controls admission;
/// ownership identity controls failure. Direct deadline and legacy-token mutations make the
/// regression schedules deterministic, while the existing reclaim arms also exercise server time.
/// </remarks>
[Collection(OracleInboxTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "Oracle")]
[Trait("Component", "Inbox")]
[Trait("Pattern", "Inbox")]
public sealed class OracleInboxStoreLeaseFencingShould
{
	private static readonly TimeSpan ShortLease = TimeSpan.FromMilliseconds(750);
	private static readonly TimeSpan LongLease = TimeSpan.FromMinutes(5);
	private static readonly TimeSpan ReclaimDeadline = TimeSpan.FromSeconds(60);

	private readonly OracleInboxStoreContainerFixture _fixture;

	public OracleInboxStoreLeaseFencingShould(OracleInboxStoreContainerFixture fixture) => _fixture = fixture;

	/// <summary>
	/// Drives the two-caller lapse against the real store: A acquires under a short lease, the lease runs
	/// out on the SERVER clock, B reclaims. Returns both terms.
	/// </summary>
	private async Task<(OracleInboxStore Store, string MessageId, string HandlerType, LeaseToken TermA, LeaseToken TermB)>
		LapsedReclaimAsync()
	{
		var store = await CreateStoreAsync().ConfigureAwait(false);
		var messageId = $"msg-{Guid.NewGuid():N}";
		var handlerType = $"handler-{Guid.NewGuid():N}";
		var ct = CancellationToken.None;

		var termA = (await store.TryAcquireLeaseAsync(messageId, handlerType, ShortLease, ct).ConfigureAwait(false))
			.ShouldNotBeNull("the first caller must be admitted on a key the store has never seen");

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

	// LIVENESS — the arm this suite exists for: the component-wise OracleTimeStampTZ conversion, exercised
	// rather than argued. A term off by one tick fences the holder out of its own message.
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
		read.CommandText = $"SELECT LeaseExpiresAtUtc FROM {_fixture.TableName} WHERE MessageId = :MessageId";
		var readId = read.CreateParameter();
		readId.ParameterName = "MessageId";
		readId.Value = messageId;
		_ = read.Parameters.Add(readId);
		object originalExpiry;
		await using (var reader = await read.ExecuteReaderAsync().ConfigureAwait(false))
		{
			(await reader.ReadAsync().ConfigureAwait(false)).ShouldBeTrue();
			originalExpiry = ((global::Oracle.ManagedDataAccess.Client.OracleDataReader)reader).GetOracleTimeStampTZ(0);
		}

		(await store.FailAsync(messageId, handlerType, first, "first attempt", ct).ConfigureAwait(false)).ShouldBeTrue();
		var successor = (await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false)).ShouldNotBeNull();
		await using var rewrite = connection.CreateCommand();
		rewrite.CommandText = $"UPDATE {_fixture.TableName} SET LeaseExpiresAtUtc = :Expiry WHERE MessageId = :MessageId";
		var expiryParameter = rewrite.CreateParameter();
		expiryParameter.ParameterName = "Expiry";
		expiryParameter.OracleDbType = global::Oracle.ManagedDataAccess.Client.OracleDbType.TimeStampTZ;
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
		command.CommandText = $"UPDATE {_fixture.TableName} SET LeaseToken = NULL WHERE MessageId = :MessageId";
		var id = command.CreateParameter();
		id.ParameterName = "MessageId";
		id.Value = messageId;
		_ = command.Parameters.Add(id);
		(await command.ExecuteNonQueryAsync().ConfigureAwait(false)).ShouldBe(1);

		(await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false)).ShouldBeNull();
		(await store.TryAcquireRetryLeaseAsync(messageId, handlerType, LongLease, 3, DateTimeOffset.UtcNow.AddDays(1), ct).ConfigureAwait(false)).ShouldBeNull();
		(await store.FailRetryAsync(messageId, handlerType, new InboxRetryLease(original, 0), "not the legacy owner", null, ct).ConfigureAwait(false)).ShouldBeFalse();

		command.CommandText = $"UPDATE {_fixture.TableName} SET LeaseExpiresAtUtc = (SYSTIMESTAMP AT TIME ZONE 'UTC') - INTERVAL '1' MINUTE WHERE MessageId = :MessageId";
		(await command.ExecuteNonQueryAsync().ConfigureAwait(false)).ShouldBe(1);
		var recovered = (await store.TryAcquireRetryLeaseAsync(messageId, handlerType, LongLease, 3, DateTimeOffset.UtcNow.AddDays(1), ct).ConfigureAwait(false)).ShouldNotBeNull();
		recovered.RetryCount.ShouldBe(0);
		recovered.Token.ShouldNotBe(original);
		(await store.FailRetryAsync(messageId, handlerType, recovered, "recovered owner", null, ct).ConfigureAwait(false)).ShouldBeTrue();
	}

	[Theory]
	[InlineData("-07:00")]
	[InlineData("+02:00")]
	public async Task PreserveLeaseAndScheduleInstantsAcrossSessionTimeZones(string sessionTimeZone)
	{
		var store = await CreateStoreAsync(sessionTimeZone).ConfigureAwait(false);
		const string handlerType = "handler";
		var ct = CancellationToken.None;
		foreach (var scheduleHours in new[] { -1, 1 })
		{
			var messageId = $"session-schedule-{Guid.NewGuid():N}";
			var original = (await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false)).ShouldNotBeNull();
			var acquired = await ReadTimestampInstantsAsync(messageId, sessionTimeZone).ConfigureAwait(false);
			acquired.ReceivedAt.ShouldNotBeNull().Offset.ShouldBe(TimeSpan.Zero);
			acquired.LeaseExpiresAt.ShouldNotBeNull().Offset.ShouldBe(TimeSpan.Zero);
			(await store.GetAllTenantsFailedEntriesAsync(4, null, 10000, ct).ConfigureAwait(false))
				.ShouldNotContain(entry => entry.MessageId == messageId, "a live lease must not be inventoried as expired under another session offset");

			(await store.FailAsync(messageId, handlerType, original, "first attempt", ct).ConfigureAwait(false)).ShouldBeTrue();
			var receipt = (await store.TryAcquireRetryLeaseAsync(messageId, handlerType, LongLease, 4,
				DateTimeOffset.UtcNow.AddDays(1), ct).ConfigureAwait(false)).ShouldNotBeNull();
			var retried = await ReadTimestampInstantsAsync(messageId, sessionTimeZone).ConfigureAwait(false);
			retried.LastAttemptAt.ShouldNotBeNull().Offset.ShouldBe(TimeSpan.Zero);
			retried.LeaseExpiresAt.ShouldNotBeNull().Offset.ShouldBe(TimeSpan.Zero);

			var schedule = DateTimeOffset.UtcNow.AddHours(scheduleHours).AddTicks(1234);
			(await store.FailRetryAsync(messageId, handlerType, receipt, "scheduled attempt", schedule, ct).ConfigureAwait(false)).ShouldBeTrue();
			var failed = await ReadTimestampInstantsAsync(messageId, sessionTimeZone).ConfigureAwait(false);
			failed.LeaseExpiresAt.ShouldBeNull();
			var persistedSchedule = failed.NextAttemptAt.ShouldNotBeNull();
			persistedSchedule.Offset.ShouldBe(TimeSpan.Zero);
			(persistedSchedule - schedule).Duration().ShouldBeLessThanOrEqualTo(TimeSpan.FromTicks(1),
				"TIMESTAMP(7) WITH TIME ZONE must preserve the bound schedule instant at 100 ns precision");

			var next = await store.TryAcquireRetryLeaseAsync(messageId, handlerType, LongLease, 4,
				failed.LastAttemptAt.ShouldNotBeNull().AddMilliseconds(1), ct).ConfigureAwait(false);
			if (scheduleHours > 0)
			{
				next.ShouldBeNull("a future schedule must stay closed regardless of SESSIONTIMEZONE");
			}
			else
			{
				next.ShouldNotBeNull("a due schedule must remain eligible regardless of SESSIONTIMEZONE").RetryCount.ShouldBe(2);
			}
		}
	}

	private async Task<(DateTimeOffset? ReceivedAt, DateTimeOffset? LastAttemptAt, DateTimeOffset? LeaseExpiresAt, DateTimeOffset? NextAttemptAt)>
		ReadTimestampInstantsAsync(string messageId, string sessionTimeZone)
	{
		await using var connection = CreateSessionConnection(sessionTimeZone);
		await connection.OpenAsync().ConfigureAwait(false);
		await using var command = connection.CreateCommand();
		command.CommandText = $"SELECT ReceivedAt, LastAttemptAt, LeaseExpiresAtUtc, NextAttemptAt, SESSIONTIMEZONE FROM {_fixture.TableName} WHERE MessageId = :MessageId";
		_ = command.Parameters.Add(new OracleParameter("MessageId", messageId));
		await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
		(await reader.ReadAsync().ConfigureAwait(false)).ShouldBeTrue();
		reader.GetString(4).ShouldBe(sessionTimeZone);

		// Read Oracle's offset and fractional digits directly; the fixture's Dapper DateTime mapping
		// assumes UTC and would conceal a wrongly attached session offset on a server-written value.
		return (ReadInstant(0), ReadInstant(1), ReadInstant(2), ReadInstant(3));

		DateTimeOffset? ReadInstant(int ordinal)
		{
			if (reader.IsDBNull(ordinal))
			{
				return null;
			}

			OracleTimeStampTZ value = ((OracleDataReader)reader).GetOracleTimeStampTZ(ordinal);
			return new DateTimeOffset(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, value.GetTimeZoneOffset())
				.AddTicks(value.Nanosecond / 100);
		}
	}

	private OracleConnection CreateSessionConnection(string? sessionTimeZone)
	{
		var connection = _fixture.CreateConnection();
		if (sessionTimeZone is null)
		{
			return connection;
		}

		// A forced session setting belongs to this test, not to a pooled connection used by other arms.
		connection.ConnectionString = new OracleConnectionStringBuilder(connection.ConnectionString) { Pooling = false }.ConnectionString;
		var sessionSql = sessionTimeZone switch
		{
			"-07:00" => "ALTER SESSION SET TIME_ZONE = '-07:00'",
			"+02:00" => "ALTER SESSION SET TIME_ZONE = '+02:00'",
			_ => throw new ArgumentOutOfRangeException(nameof(sessionTimeZone))
		};
		connection.StateChange += (_, change) =>
		{
			if (change.CurrentState == System.Data.ConnectionState.Open)
			{
				using var command = connection.CreateCommand();
				command.CommandText = sessionSql;
				_ = command.ExecuteNonQuery();
			}
		};
		return connection;
	}

	private async Task<OracleInboxStore> CreateStoreAsync(string? sessionTimeZone = null)
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"Oracle container must be available — the real-infra fencing lock is never skipped.");

		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);

		var options = Options.Create(new OracleInboxOptions
		{
			ConnectionString = _fixture.ConnectionString,
			SchemaName = _fixture.SchemaName,
			TableName = _fixture.TableName,
		});

		return new OracleInboxStore(
			() => CreateSessionConnection(sessionTimeZone),
			options.Value,
			NullLogger<OracleInboxStore>.Instance,
			tenantContext: new TestTenantContext(),
			tenantContextOptions: Options.Create(new TenantContextOptions()));
	}
}
