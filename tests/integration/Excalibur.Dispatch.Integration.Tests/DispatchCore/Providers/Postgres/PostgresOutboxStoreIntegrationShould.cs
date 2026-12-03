// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Dapper;

using Excalibur.Dispatch;

using Excalibur.Data;

using OutboxMessage = Excalibur.Outbox.OutboxMessage;
using Excalibur.Outbox.Postgres;

using FakeItEasy;

using Microsoft.Extensions.Logging.Abstractions;

using Npgsql;

using Shouldly;

using Tests.Shared;
using Tests.Shared.Categories;
using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Integration.Tests.DispatchCore.Providers.Postgres;

/// <summary>
/// Integration tests for <see cref="PostgresOutboxStore"/> using TestContainers.
/// Tests real Postgres database operations for outbox message persistence.
/// </summary>
/// <remarks>
/// <para>
/// Sprint 177 - Provider Testing Epic Phase 3.
/// bd-pdikd: Postgres OutboxStore Tests (5 tests).
/// </para>
/// <para>
/// These tests verify the PostgresOutboxStore implementation against a real Postgres
/// database using TestContainers. Tests cover save, reserve, delete, and ordering behavior.
/// </para>
/// </remarks>
[IntegrationTest]
[Collection(ContainerCollections.Postgres)]
[Trait(TraitNames.Component, TestComponents.Outbox)]
[Trait("Database", "Postgres")]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class PostgresOutboxStoreIntegrationShould : IntegrationTestBase
{
	private readonly PostgresFixture _pgFixture;

	/// <summary>
	/// Initializes a new instance of the <see cref="PostgresOutboxStoreIntegrationShould"/> class.
	/// </summary>
	/// <param name="pgFixture">The Postgres container fixture.</param>
	public PostgresOutboxStoreIntegrationShould(PostgresFixture pgFixture)
	{
		_pgFixture = pgFixture;
	}

	/// <summary>
	/// Tests that a message can be staged in the outbox.
	/// </summary>
	[Fact]
	public async Task StageMessage()
	{
		// Arrange
		await InitializeOutboxTableAsync();
		var (store, _) = CreateOutboxStore();
		var message = CreateTestOutboxMessage();

		// Act
		var count = await store.SaveMessagesAsync(new[] { message }, TestCancellationToken);

		// Assert
		count.ShouldBe(1);

		// Verify in database
		await using var connection = new NpgsqlConnection(_pgFixture.ConnectionString);
		await connection.OpenAsync(TestCancellationToken);
		var dbCount = await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outbox WHERE message_id = @id", new { id = message.MessageId });
		dbCount.ShouldBe(1);
	}

	/// <summary>
	/// Tests that staging a duplicate message ID throws.
	/// </summary>
	[Fact]
	public async Task StageMessageDuplicateIdThrows()
	{
		// Arrange
		await InitializeOutboxTableAsync();
		var (store, _) = CreateOutboxStore();
		var message = CreateTestOutboundMessage();
		var duplicate = CreateTestOutboundMessage(message.Id);

		await store.StageMessageAsync(message, TestCancellationToken);

		// Act & Assert - a duplicate id is one contract across providers: InvalidOperationException.
		// The Postgres store catches the unique violation (bare, and re-wrapped by the resolve layer as
		// OperationFailedException) and rethrows this uniform type, so a caller does not have to know
		// which provider it is talking to. This arm previously asserted the provider-internal
		// OperationFailedException, which was the behaviour before that unification.
		_ = await Should.ThrowAsync<InvalidOperationException>(async () =>
			await store.StageMessageAsync(duplicate, TestCancellationToken));
	}

	/// <summary>
	/// Tests that unsent messages can be retrieved.
	/// </summary>
	[Fact]
	public async Task RetrieveUnsentMessages()
	{
		// Arrange
		await InitializeOutboxTableAsync();
		var (store, _) = CreateOutboxStore();
		var messages = new[]
		{
			CreateTestOutboxMessage(),
			CreateTestOutboxMessage(),
			CreateTestOutboxMessage()
		};

		_ = await store.SaveMessagesAsync(messages, TestCancellationToken);

		// Act
		var dispatcherId = $"test-dispatcher-{Guid.NewGuid()}";
		var reserved = await store.ReserveOutboxMessagesAsync(dispatcherId, 10, TestCancellationToken);

		// Assert
		reserved.Count().ShouldBe(3);
	}

	/// <summary>
	/// Tests that a sent message can be marked and deleted.
	/// </summary>
	[Fact]
	public async Task MarkMessageAsSent()
	{
		// Arrange
		await InitializeOutboxTableAsync();
		var (store, _) = CreateOutboxStore();
		var message = CreateTestOutboxMessage();

		_ = await store.SaveMessagesAsync(new[] { message }, TestCancellationToken);

		// Act
		var deleted = await store.DeleteOutboxRecord(message.MessageId, TestCancellationToken);

		// Assert
		deleted.ShouldBe(1);

		// Verify deleted from database
		await using var connection = new NpgsqlConnection(_pgFixture.ConnectionString);
		await connection.OpenAsync(TestCancellationToken);
		var dbCount = await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outbox WHERE message_id = @id", new { id = message.MessageId });
		dbCount.ShouldBe(0);
	}

	/// <summary>
	/// Tests that MarkSentAsync throws for a non-existent message.
	/// </summary>
	[Fact]
	public async Task MarkSentNonExistentThrows()
	{
		// Arrange
		await InitializeOutboxTableAsync();
		var (store, _) = CreateOutboxStore();
		var nonExistentId = Guid.NewGuid().ToString();

		// Act & Assert
		_ = await Should.ThrowAsync<InvalidOperationException>(async () =>
			await store.MarkSentAsync(nonExistentId, TestCancellationToken));
	}

	/// <summary>
	/// Tests that a failed message can be moved to dead letter.
	/// </summary>
	[Fact]
	public async Task MarkMessageAsFailed()
	{
		// Arrange
		await InitializeOutboxTableAsync();
		var (store, _) = CreateOutboxStore();
		var message = CreateTestOutboxMessage("tenant-dead-letter");

		_ = await store.SaveMessagesAsync(new[] { message }, TestCancellationToken);

		// Increase attempts first
		_ = await store.IncreaseAttempts(message.MessageId, TestCancellationToken);


		await using var sourceConnection = new NpgsqlConnection(_pgFixture.ConnectionString);
		await sourceConnection.OpenAsync(TestCancellationToken);
		var originalCreatedAt = await sourceConnection.ExecuteScalarAsync<DateTime>(
			"SELECT occurred_on FROM outbox WHERE message_id = @id", new { id = message.MessageId });

		// Act - Move to dead letter
		var moved = await store.MoveToDeadLetter(message.MessageId, TestCancellationToken);

		// Count messages transferred, not SQL commands executed.
		moved.ShouldBe(1);

		// Verify moved to dead letter table
		await using var connection = new NpgsqlConnection(_pgFixture.ConnectionString);
		await connection.OpenAsync(TestCancellationToken);

		var outboxCount = await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outbox WHERE message_id = @id", new { id = message.MessageId });
		var deadLetterCount = await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outbox_dead_letters WHERE message_id = @id", new { id = message.MessageId });

		outboxCount.ShouldBe(0);
		deadLetterCount.ShouldBe(1);

		var retained = await connection.QuerySingleAsync<(string MessageId, string MessageType, string? Metadata, byte[] Payload, string TenantId, DateTime CreatedAt, int Attempts)>(
			"SELECT message_id, message_type, message_metadata, message_body, tenant_id, occurred_on, attempts FROM outbox_dead_letters WHERE message_id = @id",
			new { id = message.MessageId });
		retained.MessageId.ShouldBe(message.MessageId);
		retained.MessageType.ShouldBe(message.MessageType);
		retained.Metadata.ShouldBe(message.MessageMetadata);
		retained.Payload.ShouldBe(message.MessageBody.ToArray());
		retained.TenantId.ShouldBe(message.TenantId);
		retained.CreatedAt.ShouldBe(originalCreatedAt);
		retained.Attempts.ShouldBe(1);

		(await store.MoveToDeadLetter(message.MessageId, TestCancellationToken)).ShouldBe(0);
		(await connection.ExecuteScalarAsync<int>(
			"SELECT COUNT(*) FROM outbox_dead_letters WHERE message_id = @id", new { id = message.MessageId })).ShouldBe(1);
	}

	/// <summary>
	/// Tests that message order is preserved (FIFO).
	/// </summary>
	[Fact]
	public async Task PreserveMessageOrder()
	{
		// Arrange
		await InitializeOutboxTableAsync();
		var (store, _) = CreateOutboxStore();

		// Create messages with sequence numbers in metadata
		var messages = new List<IOutboxMessage>();
		for (var i = 1; i <= 5; i++)
		{
			var msg = new OutboxMessage(
				Guid.NewGuid().ToString(),
				"TestMessage",
				$"{{\"sequence\": {i}}}",
				System.Text.Encoding.UTF8.GetBytes($"{{\"data\": \"message-{i}\"}}"),
				DateTimeOffset.UtcNow);
			messages.Add(msg);
			_ = await store.SaveMessagesAsync(new[] { msg }, TestCancellationToken);
			await Task.Delay(10, TestCancellationToken); // Ensure distinct timestamps
		}

		// Act
		var dispatcherId = $"test-dispatcher-{Guid.NewGuid()}";
		var reserved = (await store.ReserveOutboxMessagesAsync(dispatcherId, 10, TestCancellationToken)).ToList();

		// Assert - Messages should be in FIFO order (sequence 1, 2, 3, 4, 5)
		reserved.Count.ShouldBe(5);
		for (var i = 0; i < reserved.Count; i++)
		{
			reserved[i].MessageMetadata.ShouldContain($"\"sequence\": {i + 1}");
		}
	}

	/// <summary>
	/// bd-cd8h8t — the Postgres outbox MUST persist and reload <c>TenantId</c>. A missing <c>tenant_id</c>
	/// column write silently drops tenant scope (a multi-tenant isolation defect). Real-infra round-trip
	/// against a live Postgres container: RED on the pre-fix impl whose INSERT/Reserve SQL omits tenant_id.
	/// </summary>
	[Fact]
	public async Task PersistAndReloadTenantId_AcrossStageAndReserve()
	{
		// Arrange
		_pgFixture.DockerAvailable.ShouldBeTrue("cd8h8t TenantId persistence is a real-Postgres invariant — never skipped.");
		await InitializeOutboxTableAsync();
		var (store, _) = CreateOutboxStore();
		const string ExpectedTenantId = "tenant-abc-123";
		var message = CreateTestOutboundMessage();
		message.TenantId = ExpectedTenantId;

		// Act — stage through the real store.
		await store.StageMessageAsync(message, TestCancellationToken);

		// Assert 1 (INSERT path) — the tenant_id column actually persisted in the database.
		await using (var connection = new NpgsqlConnection(_pgFixture.ConnectionString))
		{
			await connection.OpenAsync(TestCancellationToken);
			var persisted = await connection.ExecuteScalarAsync<string?>(
				"SELECT tenant_id FROM outbox WHERE message_id = @id",
				new { id = message.Id });
			persisted.ShouldBe(ExpectedTenantId);
		}

		// Assert 2 (Reserve read-path) — the reloaded message carries the persisted TenantId.
		var reserved = (await store.ReserveOutboxMessagesAsync("dispatcher-tenant", 10, TestCancellationToken)).ToList();
		var reloaded = reserved.ShouldHaveSingleItem();
		reloaded.TenantId.ShouldBe(ExpectedTenantId);
	}

	/// <summary>
	/// bd-cd8h8t (scheduled path) — the SCHEDULED outbox path (`ScheduleMessageAsync` → `GetAllTenantsScheduledMessagesAsync`)
	/// must persist and reload <c>TenantId</c>. This was the path Backend fixed (`ScheduleOutboxMessage` didn't
	/// accept a tenant; `GetScheduledOutboxMessages` didn't read it). Real-infra round-trip: RED on the pre-fix
	/// scheduled SQL that omits tenant_id, GREEN once the scheduled INSERT/SELECT carry it.
	/// </summary>
	[Fact]
	public async Task PersistAndReloadTenantId_AcrossScheduleAndGetScheduled()
	{
		// Arrange
		_pgFixture.DockerAvailable.ShouldBeTrue("cd8h8t scheduled-path TenantId persistence is a real-Postgres invariant — never skipped.");
		await InitializeOutboxTableAsync();
		var (store, _) = CreateOutboxStore();
		const string ExpectedTenantId = "tenant-sched-456";
		var message = new OutboxMessage(
			Guid.NewGuid().ToString(),
			"TestMessage",
			"{\"correlationId\": \"sched-123\"}",
			System.Text.Encoding.UTF8.GetBytes("{\"data\": \"scheduled payload\"}"),
			DateTimeOffset.UtcNow)
		{
			TenantId = ExpectedTenantId
		};
		var scheduledAt = DateTimeOffset.UtcNow.AddMinutes(-1); // already due, so GetScheduled returns it

		// Act — schedule through the real store.
		await store.ScheduleMessageAsync(message, scheduledAt, TestCancellationToken);

		// Assert 1 (scheduled INSERT) — the tenant_id column persisted in the database.
		await using (var connection = new NpgsqlConnection(_pgFixture.ConnectionString))
		{
			await connection.OpenAsync(TestCancellationToken);
			var persisted = await connection.ExecuteScalarAsync<string?>(
				"SELECT tenant_id FROM outbox WHERE message_id = @id",
				new { id = message.MessageId });
			persisted.ShouldBe(ExpectedTenantId);
		}

		// Assert 2 (scheduled read-path) — the reloaded scheduled message carries the persisted TenantId.
		var scheduled = (await store.GetAllTenantsScheduledMessagesAsync(DateTimeOffset.UtcNow.AddMinutes(1), 10, TestCancellationToken)).ToList();
		var reloaded = scheduled.ShouldHaveSingleItem();
		reloaded.TenantId.ShouldBe(ExpectedTenantId);
	}

	/// <summary>
	/// bbazps (j604qc-b / cys98n) — <see cref="PostgresOutboxStore.EnqueueAsync(IDispatchMessage, IMessageContext, CancellationToken)"/>
	/// must derive the routing <c>destination</c> from the message context's metadata (S867 bi35j9 parity),
	/// persisting it to the <c>destination</c> column so a consumer's configured destination is honored on
	/// dispatch — and, when the context carries no destination, fall back to the message TYPE name (the
	/// convention the other providers use), NOT a hardcoded default. Real-infra round-trip against a live
	/// Postgres container. RED on an impl that hardcodes the destination or ignores the context.
	/// </summary>
	[Fact]
	public async Task EnqueueAsync_DerivesDestinationFromContext_ElseFallsBackToTypeName()
	{
		// Arrange
		_pgFixture.DockerAvailable.ShouldBeTrue("cys98n destination derivation is a real-Postgres persistence invariant — never skipped.");
		await InitializeOutboxTableAsync();
		var (store, _) = CreateOutboxStore();

		const string ConfiguredDestination = "orders.commands.v1";
		var derivedId = Guid.NewGuid().ToString();
		var fallbackId = Guid.NewGuid().ToString();

		// Case A: context carries a destination (metadata property, copied from Items on ExtractMetadata).
		await store.EnqueueAsync(new DestinationDerivationTestMessage(), CreateContext(derivedId, ConfiguredDestination), TestCancellationToken);
		// Case B: context carries NO destination → the store must fall back to the message type name.
		await store.EnqueueAsync(new DestinationDerivationTestMessage(), CreateContext(fallbackId, destination: null), TestCancellationToken);

		// Assert — read the persisted destination column for each.
		await using var connection = new NpgsqlConnection(_pgFixture.ConnectionString);
		await connection.OpenAsync(TestCancellationToken);

		var derivedDestination = await connection.ExecuteScalarAsync<string?>(
			"SELECT destination FROM outbox WHERE message_id = @id", new { id = derivedId });
		derivedDestination.ShouldBe(ConfiguredDestination,
			"cys98n: EnqueueAsync must persist the destination derived from the context metadata.");

		var fallbackDestination = await connection.ExecuteScalarAsync<string?>(
			"SELECT destination FROM outbox WHERE message_id = @id", new { id = fallbackId });
		fallbackDestination.ShouldBe(
			typeof(DestinationDerivationTestMessage).FullName,
			"cys98n: with no context destination, EnqueueAsync must fall back to the message TYPE name rather "
			+ "than a hardcoded default. The destination is a ROUTING KEY and must be collision-free, so the "
			+ "fallback is the NAMESPACE-QUALIFIED type name — two message types sharing a short name in "
			+ "different namespaces must not collapse onto one destination. The short name is for telemetry "
			+ "tags only; do not 'align' this to it.");
	}

	private static IMessageContext CreateContext(string messageId, string? destination)
	{
		var items = new Dictionary<string, object>(StringComparer.Ordinal);
		if (destination is not null)
		{
			// The store derives via context.ExtractMetadata().GetDestination(), which surfaces the
			// MetadataPropertyKeys.Destination item copied from the context's Items on extraction.
			items[MetadataPropertyKeys.Destination] = destination;
		}

		// A bare fake returns "" for unconfigured string properties, which trips ExtractMetadata's
		// non-empty guards (WithCorrelationId). Configure the direct-read properties explicitly:
		// CorrelationId non-empty, CausationId null; all other metadata is read from Items.
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.MessageId).Returns(messageId);
		_ = A.CallTo(() => context.CorrelationId).Returns(messageId);
		_ = A.CallTo(() => context.CausationId).Returns((string?)null);
		_ = A.CallTo(() => context.Items).Returns(items);
		return context;
	}

	private sealed record DestinationDerivationTestMessage : IDispatchMessage;

	private static OutboundMessage CreateTestOutboundMessage(string? messageId = null)
	{
		var message = new OutboundMessage(
			"TestMessage",
			System.Text.Encoding.UTF8.GetBytes("{\"data\": \"test\"}"),
			"test-destination",
			new Dictionary<string, object>(StringComparer.Ordinal));

		if (!string.IsNullOrWhiteSpace(messageId))
		{
			message.Id = messageId;
		}

		return message;
	}

	private static OutboxMessage CreateTestOutboxMessage(string? tenantId = null)
	{
		return new OutboxMessage(
			Guid.NewGuid().ToString(),
			"TestMessage",
			"{\"correlationId\": \"test-123\"}",
			System.Text.Encoding.UTF8.GetBytes("{\"data\": \"test payload\"}"),
			DateTimeOffset.UtcNow) { TenantId = tenantId };
	}

	private (PostgresOutboxStore store, IDb db) CreateOutboxStore()
	{
		var db = A.Fake<IDb>();
		_ = A.CallTo(() => db.Connection).Returns(new NpgsqlConnection(_pgFixture.ConnectionString));

		var options = Microsoft.Extensions.Options.Options.Create(new PostgresOutboxStoreOptions
		{
			OutboxTableName = "outbox",
			DeadLetterTableName = "outbox_dead_letters",
			ReservationTimeout = 300,
			MaxAttempts = 3
		});
		var logger = NullLogger<PostgresOutboxStore>.Instance;
		var store = new PostgresOutboxStore(db, options, logger);
		return (store, db);
	}

	private async Task InitializeOutboxTableAsync()
	{
		const string createTablesSql = """
			CREATE TABLE IF NOT EXISTS outbox (
			    id SERIAL PRIMARY KEY,
			    message_id VARCHAR(100) NOT NULL UNIQUE,
			    message_type VARCHAR(500) NOT NULL,
			    message_metadata TEXT,
			    message_body BYTEA NOT NULL,
			    -- Total, matching the shipped DDL: 'no tenant' is the reserved value rather than the
			    -- absence of one. Load-bearing for the dead-letter move, which copies this column into a
			    -- NOT NULL column -- a nullable source here would make the fixture accept a NULL the
			    -- shipped schema cannot produce, and the move would fail only in the test.
			    tenant_id VARCHAR(255) NOT NULL DEFAULT '__untenanted__',
			    destination VARCHAR(500),
			    correlation_id VARCHAR(255),
			    causation_id VARCHAR(255),
			    priority INT NOT NULL DEFAULT 0,
			    partition_key VARCHAR(255),
			    group_key VARCHAR(255),
			    sequence_number BIGINT NOT NULL DEFAULT 0,
			    target_transports VARCHAR(500),
			    is_multi_transport BOOLEAN NOT NULL DEFAULT FALSE,
			    occurred_on TIMESTAMPTZ NOT NULL DEFAULT NOW(),
			    attempts INT NOT NULL DEFAULT 0,
			    delivery_count INT NOT NULL DEFAULT 0,
			    error_message TEXT,
			    dispatcher_id VARCHAR(100),
			    dispatcher_timeout TIMESTAMPTZ,
			    next_attempt_at TIMESTAMPTZ,
			    scheduled_at TIMESTAMPTZ
			);

			CREATE TABLE IF NOT EXISTS outbox_dead_letters (
			    id SERIAL PRIMARY KEY,
			    message_id VARCHAR(100) NOT NULL UNIQUE,
			    -- Originating tenant, carried as provenance: the move DELETEs the outbox row, so a term
			    -- it does not copy across is destroyed rather than merely unqueryable. NOT NULL with no
			    -- default, matching the shipped DDL, so a move path that stops copying it fails loudly
			    -- here instead of silently recording the message as untenanted.
			    tenant_id VARCHAR(255) NOT NULL,
			    message_type VARCHAR(500) NOT NULL,
			    message_metadata TEXT,
			    message_body BYTEA NOT NULL,
			    occurred_on TIMESTAMPTZ NOT NULL DEFAULT NOW(),
			    attempts INT NOT NULL DEFAULT 0,
			    error_message TEXT,
			    moved_on TIMESTAMPTZ NOT NULL DEFAULT NOW()
			);

			CREATE INDEX IF NOT EXISTS idx_outbox_unreserved ON outbox (occurred_on) WHERE dispatcher_id IS NULL;
			CREATE INDEX IF NOT EXISTS idx_outbox_dispatcher ON outbox (dispatcher_id) WHERE dispatcher_id IS NOT NULL;
			""";

		await using var connection = new NpgsqlConnection(_pgFixture.ConnectionString);
		await connection.OpenAsync(TestCancellationToken);
		_ = await connection.ExecuteAsync(createTablesSql);

		// Clean up any existing data for test isolation
		_ = await connection.ExecuteAsync("TRUNCATE TABLE outbox CASCADE; TRUNCATE TABLE outbox_dead_letters CASCADE;");
	}
}
