// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Tests.Shared.Infrastructure;
using System.Diagnostics.CodeAnalysis;
using Tests.Shared.Fixtures;

using Excalibur.Dispatch;

using Excalibur.Outbox.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Testcontainers.MsSql;

namespace Excalibur.Integration.Tests.EventSourcing.SqlServer;

/// <summary>
/// Sprint 849 / Lane R3 (<c>gejhft</c>+<c>ffxglb</c>) — author≠impl behavioral lock for outbox backoff-apply.
/// </summary>
/// <remarks>
/// <para>
/// Pre-fix the outbox processor computed an exponential backoff delay, logged it, then marked the message
/// <c>Failed</c> with no way to carry the delay to the store — the claim re-delivered it on the very next poll
/// (decorative backoff → retry storm). The fix adds the segregated capability
/// <see cref="IBackoffSchedulableOutboxStore"/>: the processor passes an absolute <c>nextAttemptAt</c>, the store
/// persists it, and the claim gates on <c>WHERE NextAttemptAt IS NULL OR NextAttemptAt &lt;= @now</c>.
/// </para>
/// <para>
/// AC-R3.1 lock. The visibility assertions are deterministic because the test supplies <c>nextAttemptAt</c>
/// directly (no jitter/calculator), and the messages are never claimed before being scheduled (so the lease is
/// not a factor — <c>LeasedAt</c> stays null). The non-vacuity contrast is a sibling message marked
/// <c>Failed</c> WITHOUT backoff: both are status <c>Failed</c>, so the ONLY reason the scheduled one is excluded
/// is its <c>NextAttemptAt</c>.
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Database", "SqlServer")]
[Trait("Component", "OutboxStore")]
[SuppressMessage("Design", "CA1506", Justification = "Integration test requires multiple dependencies for proper setup")]
public sealed class OutboxBackoffScheduleIntegrationShould : IAsyncLifetime
{
	private MsSqlContainer? _container;
	private string? _connectionString;
	private readonly RequiredContainer _requiredContainer = new("SQL Server (Docker)");

	public async ValueTask InitializeAsync()
	{
		try
		{
			_container = new MsSqlBuilder()
				.WithBoundedMemory()
				.WithImage(TestContainerImages.SqlServer2022)
				.Build();

			await _container.StartAsync().ConfigureAwait(false);
			_connectionString = _container.GetConnectionString();
			_requiredContainer.MarkStarted();

			await InitializeDatabaseAsync().ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			throw _requiredContainer.Failed(ex);
		}
	}

	public async ValueTask DisposeAsync()
	{
		if (_container != null)
		{
			try
			{
				using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
				await _container.DisposeAsync().AsTask().WaitAsync(cts.Token).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				Console.WriteLine($"Container cleanup failed: {ex.Message}");
			}
		}
	}

	/// <summary>
	/// AC-R3.1 — a message marked failed-with-backoff is NOT re-claimed until <c>nextAttemptAt</c> elapses, then
	/// becomes claimable again. RED pre-fix: the <c>MarkFailedWithBackoffAsync</c> capability / <c>NextAttemptAt</c>
	/// gate did not exist, so the failed message was claimed immediately on the next poll.
	/// </summary>
	[Fact]
	public async Task NotReclaimAFailedMessageUntilItsNextAttemptElapses()
	{
		_requiredContainer.Require();

		await ClearAllMessagesAsync();
		var store = CreateOutboxStore();

		var message = CreateTestMessage();
		await store.StageMessageAsync(message, CancellationToken.None);

		// Schedule the next attempt a short, fixed window in the future.
		var nextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(3);
		await store.MarkFailedWithBackoffAsync(message.Id, "transient failure", 1, nextAttemptAt, CancellationToken.None);

		// Within the backoff window: the message MUST NOT be re-claimed.
		var withinWindow = (await store.GetUnsentMessagesAsync(50, CancellationToken.None))
			.Select(m => m.Id)
			.ToHashSet(StringComparer.Ordinal);
		withinWindow.ShouldNotContain(
			message.Id,
			"a failed-with-backoff message must not be re-claimed until its NextAttemptAt has elapsed");

		// After the window elapses: the message becomes claimable again (the gate is a delay, not a black hole).
		var becameClaimable = await PollUntilAsync(
			async () => (await store.GetUnsentMessagesAsync(50, CancellationToken.None))
				.Any(m => m.Id == message.Id),
			timeout: TimeSpan.FromSeconds(20),
			pollInterval: TimeSpan.FromMilliseconds(250));

		becameClaimable.ShouldBeTrue("the message must become claimable once NextAttemptAt has elapsed");
	}

	/// <summary>
	/// Non-vacuity contrast for AC-R3.1 — a sibling whose next attempt has ALREADY ELAPSED is re-claimable, while
	/// the far-future scheduled one is held. Both are status <c>Failed</c>, isolating <c>NextAttemptAt</c> as the
	/// load-bearing discriminator (a vacuous gate that excluded all failed messages would fail this).
	/// <para>
	/// The elapsed sibling is scheduled explicitly rather than left unscheduled. The plain <c>MarkFailedAsync</c>
	/// path no longer leaves <c>NextAttemptAt</c> null: it stamps the R1 failure-backoff FLOOR
	/// (<c>Processing.FailureBackoffFloorSeconds</c>, default 30s) so a plainly-failed message cannot hot-loop the
	/// drain. Asserting immediate re-claim after a plain mark would therefore assert the PRE-R1 contract.
	/// </para>
	/// </summary>
	[Fact]
	public async Task StillReclaimAFailedMessageWhoseNextAttemptHasElapsed()
	{
		_requiredContainer.Require();

		await ClearAllMessagesAsync();
		var store = CreateOutboxStore();

		var scheduled = CreateTestMessage();
		await store.StageMessageAsync(scheduled, CancellationToken.None);
		await store.MarkFailedWithBackoffAsync(
			scheduled.Id, "scheduled failure", 1, DateTimeOffset.UtcNow.AddMinutes(10), CancellationToken.None);

		var immediate = CreateTestMessage();
		await store.StageMessageAsync(immediate, CancellationToken.None);
		await store.MarkFailedWithBackoffAsync(
			immediate.Id, "elapsed failure", 1, DateTimeOffset.UtcNow.AddSeconds(-1), CancellationToken.None);

		var claimable = (await store.GetUnsentMessagesAsync(50, CancellationToken.None))
			.Select(m => m.Id)
			.ToHashSet(StringComparer.Ordinal);

		claimable.ShouldContain(
			immediate.Id, "a Failed message whose NextAttemptAt has already elapsed remains claimable");
		claimable.ShouldNotContain(
			scheduled.Id, "the only reason the scheduled message is excluded is its NextAttemptAt — not its status");
	}

	private static async Task<bool> PollUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, TimeSpan pollInterval)
	{
		var deadline = DateTimeOffset.UtcNow + timeout;
		while (DateTimeOffset.UtcNow < deadline)
		{
			if (await condition().ConfigureAwait(false))
			{
				return true;
			}

			await Task.Delay(pollInterval).ConfigureAwait(false);
		}

		return await condition().ConfigureAwait(false);
	}

	private static OutboundMessage CreateTestMessage()
	{
		return new OutboundMessage(
			$"TestMessage_{Guid.NewGuid():N}",
			System.Text.Encoding.UTF8.GetBytes("{\"test\": true}"),
			"test-destination",
			new Dictionary<string, object>(StringComparer.Ordinal));
	}

	private SqlServerOutboxStore CreateOutboxStore()
	{
		var options = new SqlServerOutboxOptions
		{
			ConnectionString = _connectionString!,
			Tables =
			{
				SchemaName = "dbo",
				OutboxTableName = "OutboxMessages",
				TransportsTableName = "OutboxTransports",
			},
			Processing =
			{
				CommandTimeoutSeconds = 30,
				// These arms exercise the NextAttemptAt gate, so the floor is set to zero rather than
				// left at its default, which would otherwise hold the message for 30s and mask what
				// they assert. Note what zero does and does not do: it does NOT take a no-floor code
				// path. The store always supplies this value, so the composed branch is always the one
				// taken, and the column receives the later of the caller's delay and F. At F = 0 that
				// resolves to "the later of the caller's delay and now", so an already-elapsed schedule
				// yields exactly now on the server clock -- due immediately, which is what these arms
				// need. Zero is also outside the option's documented range, and is used here only
				// because a direct store construction bypasses options validation.
				// The floor itself is covered by SqlServerOutboxBackoffFloorClampShould.
				FailureBackoffFloorSeconds = 0,
			},
		};

		return new SqlServerOutboxStore(Options.Create(options), NullLogger<SqlServerOutboxStore>.Instance);
	}

	private async Task ClearAllMessagesAsync()
	{
		await using var connection = new SqlConnection(_connectionString);
		await connection.OpenAsync().ConfigureAwait(false);

		await using var deleteTransports = new SqlCommand("DELETE FROM dbo.OutboxTransports", connection);
		_ = await deleteTransports.ExecuteNonQueryAsync().ConfigureAwait(false);

		await using var deleteMessages = new SqlCommand("DELETE FROM dbo.OutboxMessages", connection);
		_ = await deleteMessages.ExecuteNonQueryAsync().ConfigureAwait(false);
	}

	private async Task InitializeDatabaseAsync()
	{
		const string createOutboxTableSql = """
			IF NOT EXISTS (SELECT * FROM sysobjects WHERE name='OutboxMessages' AND xtype='U')
			CREATE TABLE dbo.OutboxMessages (
				Id NVARCHAR(255) NOT NULL PRIMARY KEY,
				MessageType NVARCHAR(500) NOT NULL,
				Payload VARBINARY(MAX) NOT NULL,
				Headers NVARCHAR(MAX) NULL,
				Destination NVARCHAR(255) NOT NULL,
				CreatedAt DATETIMEOFFSET NOT NULL DEFAULT SYSDATETIMEOFFSET(),
				ScheduledAt DATETIMEOFFSET NULL,
				SentAt DATETIMEOFFSET NULL,
				Status INT NOT NULL DEFAULT 0,
				RetryCount INT NOT NULL DEFAULT 0,
				DeliveryCount INT NOT NULL DEFAULT 0,
				LastError NVARCHAR(MAX) NULL,
				LastAttemptAt DATETIMEOFFSET NULL,
				CorrelationId NVARCHAR(255) NULL,
				CausationId NVARCHAR(255) NULL,
				TenantId NVARCHAR(255) NULL,
				Priority INT NOT NULL DEFAULT 0,
				TargetTransports NVARCHAR(MAX) NULL,
				IsMultiTransport BIT NOT NULL DEFAULT 0,
				LeasedAt DATETIMEOFFSET NULL,
				LeasedBy NVARCHAR(255) NULL,
				PartitionKey NVARCHAR(256) NULL,
				GroupKey NVARCHAR(256) NULL,
				SequenceNumber BIGINT NOT NULL DEFAULT 0,
				NextAttemptAt DATETIMEOFFSET NULL,
				-- Read and written by every claim/mark path in SqlServerOutboxStore. Absent here, the
				-- suite failed with: Invalid column name 'FencingToken'.
				FencingToken BIGINT NULL,
				INDEX IX_OutboxMessages_Status_CreatedAt (Status, CreatedAt),
				INDEX IX_OutboxMessages_Claim (Status, NextAttemptAt, PartitionKey, SequenceNumber)
			)
			""";

		const string createTransportsTableSql = """
			IF NOT EXISTS (SELECT * FROM sysobjects WHERE name='OutboxTransports' AND xtype='U')
			CREATE TABLE dbo.OutboxTransports (
				Id NVARCHAR(255) NOT NULL PRIMARY KEY,
				MessageId NVARCHAR(255) NOT NULL,
				TransportName NVARCHAR(255) NOT NULL,
				Destination NVARCHAR(255) NULL,
				Status INT NOT NULL DEFAULT 0,
				CreatedAt DATETIMEOFFSET NOT NULL DEFAULT SYSDATETIMEOFFSET(),
				AttemptedAt DATETIMEOFFSET NULL,
				SentAt DATETIMEOFFSET NULL,
				RetryCount INT NOT NULL DEFAULT 0,
				LastError NVARCHAR(MAX) NULL,
				TransportMetadata NVARCHAR(MAX) NULL,
				FOREIGN KEY (MessageId) REFERENCES dbo.OutboxMessages(Id)
			)
			""";

		await using var connection = new SqlConnection(_connectionString);
		await connection.OpenAsync().ConfigureAwait(false);

		await using var createOutbox = new SqlCommand(createOutboxTableSql, connection);
		_ = await createOutbox.ExecuteNonQueryAsync().ConfigureAwait(false);

		await using var createTransports = new SqlCommand(createTransportsTableSql, connection);
		_ = await createTransports.ExecuteNonQueryAsync().ConfigureAwait(false);

		// SqlServerOutboxStore joins dbo.OutboxFence on every claim to enforce the fencing high-water
		// mark. Absent here, the suite failed with: Invalid object name 'dbo.OutboxFence'. Shape matches
		// the shipped 001_CreateOutboxSchema.sql and SqlServerOutboxStoreContainerFixture.
		const string createFenceTableSql = """
			IF NOT EXISTS (SELECT * FROM sysobjects WHERE name='OutboxFence' AND xtype='U')
			CREATE TABLE [dbo].[OutboxFence] (
				OutboxTable NVARCHAR(512) NOT NULL PRIMARY KEY,
				HighWaterToken BIGINT NOT NULL
			)
			""";

		await using var createFence = new SqlCommand(createFenceTableSql, connection);
		_ = await createFence.ExecuteNonQueryAsync().ConfigureAwait(false);
	}
}
