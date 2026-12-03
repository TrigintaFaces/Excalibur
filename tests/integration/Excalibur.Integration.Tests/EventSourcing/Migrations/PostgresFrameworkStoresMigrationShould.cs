// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

using Dapper;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Postgres.DependencyInjection;
using Excalibur.Inbox;
using Excalibur.Inbox.Postgres;
using Excalibur.Outbox.Postgres;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Npgsql;

using Testcontainers.PostgreSql;

using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.EventSourcing.Migrations;

/// <summary>
/// Proves that <c>AutoMigrateOnStartup</c>, configured with nothing but a connection string, provisions the
/// Postgres outbox, inbox, saga and saga-timeout tables of the stores the host registered, so a fresh database
/// is usable with no script copied out of any package.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Database", "Postgres")]
[Trait("Component", "Migrations")]
public sealed class PostgresFrameworkStoresMigrationShould : IAsyncLifetime
{
	private readonly RequiredContainer _requiredContainer = new("Postgres (Docker)");
	private PostgreSqlContainer? _container;

	public async ValueTask InitializeAsync()
	{
		try
		{
			_container = new PostgreSqlBuilder()
				.WithImage("postgres:16-alpine")
				.WithName($"postgres-framework-stores-{Guid.NewGuid():N}")
				.WithDatabase("schema_admin")
				.WithUsername("postgres")
				.WithPassword("postgres_password")
				.WithCleanUp(true)
				.Build();

			await _container.StartAsync().ConfigureAwait(false);
			_requiredContainer.MarkStarted();
		}
		catch (Exception ex)
		{
			throw _requiredContainer.Failed(ex);
		}
	}

	public async ValueTask DisposeAsync()
	{
		if (_container is not null)
		{
			await _container.DisposeAsync().ConfigureAwait(false);
		}
	}

	[Fact]
	public async Task MakeAnEmptyDatabaseUsableForOutboxInboxAndSagaWithNoCopiedScripts()
	{
		_requiredContainer.Require();
		var ct = TestContext.Current.CancellationToken;
		var connectionString = await CreateDatabaseAsync().ConfigureAwait(false);

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddPostgresMigrator(options =>
		{
			options.ConnectionString = connectionString;
			options.AutoMigrateOnStartup = true;
		});
		_ = services.AddExcalibur(x => x
			.AddOutbox(outbox => outbox.UsePostgres(pg => pg.ConnectionString(connectionString)))
			.AddSagas((ISagaBuilder saga) =>
			{
				_ = saga.UsePostgres(pg => pg.ConnectionString(connectionString));
				_ = saga.WithTimeouts();
			}));
		_ = services.AddExcaliburInbox(inbox => inbox.UsePostgres(pg => pg.ConnectionString(connectionString)));

		await using var provider = services.BuildServiceProvider();
		var migration = provider.GetServices<IHostedService>()
			.Single(h => h.GetType().Name == "PostgresMigrationHostedService");
		await migration.StartAsync(ct).ConfigureAwait(false);

		// Liveness partner: a second pass on the migrated database has nothing left to apply.
		(await provider.GetRequiredService<IMigrator>().GetPendingMigrationsAsync(ct).ConfigureAwait(false))
			.ShouldBeEmpty();

		// Outbox: stage, then claim it back.
		var outbox = provider.GetRequiredService<IOutboxStore>();
		var message = new OutboundMessage("Migrated.Message", "payload"u8.ToArray(), "destination");
		await outbox.StageMessageAsync(message, ct).ConfigureAwait(false);
		(await outbox.GetUnsentMessagesAsync(10, ct).ConfigureAwait(false)).ShouldContain(m => m.Id == message.Id);

		// Inbox: admit an entry and mark it processed.
		var inbox = provider.GetRequiredService<IInboxStore>();
		_ = await inbox.CreateEntryAsync(
			"msg-1", "Handler", "Message", "p"u8.ToArray(), new Dictionary<string, object>(), ct).ConfigureAwait(false);
		await inbox.MarkProcessedAsync("msg-1", "Handler", ct).ConfigureAwait(false);
		(await inbox.IsProcessedAsync("msg-1", "Handler", ct).ConfigureAwait(false)).ShouldBeTrue();

		// Saga: save and load.
		var sagas = provider.GetRequiredService<ISagaStore>();
		var state = new MigratedSagaState { SagaId = Guid.NewGuid(), OrderId = "order-1" };
		await sagas.SaveAsync(state, ct).ConfigureAwait(false);
		(await sagas.LoadAsync<MigratedSagaState>(state.SagaId, ct).ConfigureAwait(false))!.OrderId.ShouldBe("order-1");

		// Saga timeouts: schedule one already due, then claim it.
		var timeouts = provider.GetRequiredService<ISagaTimeoutStore>();
		var now = DateTimeOffset.UtcNow;
		await timeouts.ScheduleTimeoutAsync(
			new SagaTimeout("t-1", state.SagaId.ToString(), "saga", "timeout", null, now.AddSeconds(-1), now), ct)
			.ConfigureAwait(false);
		(await timeouts.ClaimDueTimeoutsAsync(now.AddMinutes(1), 10, ct).ConfigureAwait(false))
			.ShouldContain(c => c.Timeout.TimeoutId == "t-1");
	}

	private async Task<string> CreateDatabaseAsync()
	{
		var databaseName = "schema_" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
		var adminConnectionString = _container!.GetConnectionString();

		await using (var admin = new NpgsqlConnection(adminConnectionString))
		{
			await admin.OpenAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
			await admin.ExecuteAsync(new CommandDefinition(
				$"CREATE DATABASE \"{databaseName}\"",
				cancellationToken: TestContext.Current.CancellationToken)).ConfigureAwait(false);
		}

		return new NpgsqlConnectionStringBuilder(adminConnectionString) { Database = databaseName }.ConnectionString;
	}

	private sealed class MigratedSagaState : SagaState
	{
		public string OrderId { get; set; } = string.Empty;
	}
}
