// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Dapper;

using Excalibur.Cdc;
using Excalibur.Cdc.Postgres;

using Microsoft.Extensions.Logging.Abstractions;

using Npgsql;

using Shouldly;

using Tests.Shared;
using Tests.Shared.Categories;
using Tests.Shared.Fixtures;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Integration.Tests.DispatchCore.Providers.Postgres;

/// <summary>
/// Locks that a replication slot lost after the processor has checkpointed is refused loudly instead of being
/// silently re-created at the current WAL position, which would skip every change committed while it was missing.
/// </summary>
/// <remarks>
/// Each safety arm delivers a change (so a checkpoint row exists), drops the slot, commits a change while the
/// slot is gone, and restarts with <c>AutoCreateSlot = true</c>. The liveness arm proves the guard still admits
/// a first start, and that clearing the processor's state is the explicit way to accept the loss and restart.
/// Requires a real wal_level=logical Postgres and is never skipped.
/// </remarks>
[Collection(ContainerCollections.Postgres)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Component", "Data.Postgres")]
public sealed class PostgresCdcLostSlotIntegrationShould : IntegrationTestBase
{
	private static readonly TimeSpan StreamWindow = TimeSpan.FromSeconds(5);

	private readonly PostgresFixture _pgFixture;

	public PostgresCdcLostSlotIntegrationShould(PostgresFixture pgFixture)
	{
		_pgFixture = pgFixture;
	}

	[Fact]
	public Task RefuseALostSlot_OnTheContinuousLoop() =>
		RunLostSlotAsync(static (processor, token) => processor.StartAsync(static (_, _) => Task.CompletedTask, token));

	[Fact]
	public Task RefuseALostSlot_OnTheBatchLoop() =>
		RunLostSlotAsync(static (processor, token) => processor.ProcessBatchAsync(static (_, _) => Task.CompletedTask, token));

	[Fact]
	public async Task StartAgain_AfterTheStateIsClearedToAcceptTheLoss()
	{
		var env = await CdcEnvironment.CreateAsync(_pgFixture, TestCancellationToken);
		try
		{
			await CheckpointThenDropSlotAsync(env);

			// The explicit, operator-chosen recovery: clear the checkpoint, accepting the gap.
			await env.StateStore.ClearStateAsync(env.ProcessorId, TestCancellationToken);

			var seen = new ConcurrentQueue<string>();
			await using (var restarted = env.NewProcessor())
			{
				using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
				cts.CancelAfter(StreamWindow);
				var run = DriveAsync(restarted, CollectInto(seen), cts.Token);

				// Wait for the slot so the next change is retained by it.
				var deadline = DateTime.UtcNow.AddSeconds(4);
				while (!await env.SlotExistsAsync(TestCancellationToken) && DateTime.UtcNow < deadline)
				{
					await Task.Delay(50, TestCancellationToken);
				}

				await env.InsertAsync(3, "after-recovery", TestCancellationToken);
				await run;
			}

			seen.ShouldContain("after-recovery", "a cleared state is a first start: the slot is created and changes flow");
		}
		finally
		{
			await env.CleanupAsync();
		}
	}

	private async Task RunLostSlotAsync(Func<PostgresCdcProcessor, CancellationToken, Task> restart)
	{
		var env = await CdcEnvironment.CreateAsync(_pgFixture, TestCancellationToken);
		try
		{
			await CheckpointThenDropSlotAsync(env);
			await env.InsertAsync(2, "committed-while-slot-missing", TestCancellationToken);

			await using (var restarted = env.NewProcessor())
			{
				using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
				cts.CancelAfter(StreamWindow);
				var refusal = await Should.ThrowAsync<CdcStalePositionException>(() => restart(restarted, cts.Token));
				refusal.ReasonCode.ShouldBe(PostgresStalePositionReasonCodes.ReplicationSlotInvalid);
			}

			(await env.SlotExistsAsync(TestCancellationToken)).ShouldBeFalse(
				"a lost slot must not be re-created at the current WAL position while a checkpoint exists");
		}
		finally
		{
			await env.CleanupAsync();
		}
	}

	// First start (no checkpoint, slot created), one delivered change (checkpoint written), then the slot is lost
	// the way a DBA drop, a failover without slot sync, or a restore loses it.
	private async Task CheckpointThenDropSlotAsync(CdcEnvironment env)
	{
		await using (var first = env.NewProcessor())
		{
			await DriveForWindowAsync(first, static (_, _) => Task.CompletedTask);
		}

		(await env.SlotExistsAsync(TestCancellationToken)).ShouldBeTrue("liveness: a first start creates the slot");

		await env.InsertAsync(1, "delivered", TestCancellationToken);
		var seen = new ConcurrentQueue<string>();
		await using (var second = env.NewProcessor())
		{
			await DriveForWindowAsync(second, CollectInto(seen));
		}

		seen.ShouldContain("delivered", "control: the change must be delivered so a checkpoint row exists");
		(await env.StateStore.GetLastPositionAsync(env.ProcessorId, env.SlotName, TestCancellationToken)).IsValid
			.ShouldBeTrue("control: a delivered transaction must leave a checkpoint");

		await env.DropSlotAsync(TestCancellationToken);
	}

	private static Func<PostgresDataChangeEvent, CancellationToken, Task> CollectInto(ConcurrentQueue<string> seen) =>
		(change, _) =>
		{
			if (change.ChangeType == PostgresDataChangeType.Insert
				&& change.Changes.FirstOrDefault(c => c.ColumnName == "order_id")?.NewValue?.ToString() is { } id)
			{
				seen.Enqueue(id);
			}

			return Task.CompletedTask;
		};

	private async Task DriveForWindowAsync(
		PostgresCdcProcessor processor,
		Func<PostgresDataChangeEvent, CancellationToken, Task> handler)
	{
		using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
		cts.CancelAfter(StreamWindow);
		await DriveAsync(processor, handler, cts.Token);
	}

	private static async Task DriveAsync(
		PostgresCdcProcessor processor,
		Func<PostgresDataChangeEvent, CancellationToken, Task> handler,
		CancellationToken token)
	{
		try
		{
			await processor.StartAsync(handler, token).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			// The continuous loop runs until the window elapses.
		}
	}

	private sealed class CdcEnvironment
	{
		private readonly string _connectionString;
		private readonly string _tableName;
		private readonly string _publicationName;
		private readonly string _schemaName;

		private CdcEnvironment(string connectionString, string suffix)
		{
			_connectionString = connectionString;
			_tableName = $"cdc_lostslot_{suffix}";
			_publicationName = $"cdc_pub_{suffix}";
			SlotName = $"cdc_slot_{suffix}";
			_schemaName = $"cdc_{suffix}";
			StateStore = new PostgresCdcStateStore(
				connectionString,
				MsOptions.Create(new PostgresCdcStateStoreOptions { SchemaName = _schemaName, TableName = "state" }));
		}

		public string ProcessorId => "pg-lost-slot";

		public string SlotName { get; }

		public PostgresCdcStateStore StateStore { get; }

		public static async Task<CdcEnvironment> CreateAsync(PostgresFixture fixture, CancellationToken token)
		{
			fixture.DockerAvailable.ShouldBeTrue(
				"the lost-slot lock requires a real wal_level=logical container and is never skipped.");
			var env = new CdcEnvironment(fixture.ConnectionString, Guid.NewGuid().ToString("N")[..8]);
			await using var conn = new NpgsqlConnection(env._connectionString);
			await conn.OpenAsync(token);
			await conn.ExecuteAsync($"CREATE TABLE {env._tableName} (id int PRIMARY KEY, order_id text NOT NULL);");
			await conn.ExecuteAsync($"ALTER TABLE {env._tableName} REPLICA IDENTITY FULL;");
			await conn.ExecuteAsync($"CREATE PUBLICATION {env._publicationName} FOR TABLE {env._tableName};");
			return env;
		}

		public PostgresCdcProcessor NewProcessor() => new(
			MsOptions.Create(new PostgresCdcOptions
			{
				ConnectionString = _connectionString,
				PublicationName = _publicationName,
				ReplicationSlotName = SlotName,
				ProcessorId = ProcessorId,
				TableNames = [_tableName],
				BatchSize = 10,
				Replication = new PostgresCdcReplicationOptions { AutoCreateSlot = true },
			}),
			StateStore,
			NullLogger<PostgresCdcProcessor>.Instance);

		public async Task InsertAsync(int id, string orderId, CancellationToken token)
		{
			await using var conn = new NpgsqlConnection(_connectionString);
			await conn.OpenAsync(token);
			await conn.ExecuteAsync($"INSERT INTO {_tableName} (id, order_id) VALUES (@id, @orderId);", new { id, orderId });
		}

		public async Task DropSlotAsync(CancellationToken token)
		{
			await using var conn = new NpgsqlConnection(_connectionString);
			await conn.OpenAsync(token);

			// The previous processor's connection may still be releasing the slot; drop it once it is inactive.
			for (var i = 0; i < 100; i++)
			{
				_ = await conn.ExecuteAsync(
					"SELECT pg_drop_replication_slot(slot_name) FROM pg_replication_slots WHERE slot_name = @s AND NOT active;",
					new { s = SlotName });
				if (!await SlotExistsAsync(token))
				{
					return;
				}

				await Task.Delay(50, token);
			}

			throw new InvalidOperationException("the replication slot stayed active and could not be dropped");
		}

		public async Task<bool> SlotExistsAsync(CancellationToken token)
		{
			await using var conn = new NpgsqlConnection(_connectionString);
			await conn.OpenAsync(token);
			return await conn.ExecuteScalarAsync<bool>(
				"SELECT EXISTS (SELECT 1 FROM pg_replication_slots WHERE slot_name = @s);", new { s = SlotName });
		}

		public async Task CleanupAsync()
		{
			try
			{
				await using var conn = new NpgsqlConnection(_connectionString);
				await conn.OpenAsync();
				await conn.ExecuteAsync($"DROP PUBLICATION IF EXISTS {_publicationName};");
				await conn.ExecuteAsync(
					"SELECT pg_drop_replication_slot(slot_name) FROM pg_replication_slots WHERE slot_name = @s;",
					new { s = SlotName });
				await conn.ExecuteAsync($"DROP TABLE IF EXISTS {_tableName};");
				await conn.ExecuteAsync($"DROP SCHEMA IF EXISTS \"{_schemaName}\" CASCADE;");
			}
			catch
			{
				// Best-effort cleanup; never mask the test's own outcome.
			}
			finally
			{
				await StateStore.DisposeAsync();
			}
		}
	}
}
