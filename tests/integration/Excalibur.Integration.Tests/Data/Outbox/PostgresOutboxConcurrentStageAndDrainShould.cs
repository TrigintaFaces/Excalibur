// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using Shouldly;

using Xunit;

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// Real-Postgres, real-DI: a store registered with <c>UsePostgres(pg =&gt; pg.ConnectionString(...))</c> is used
/// concurrently by request threads staging and by the drain claiming and settling. Every operation must succeed
/// and every staged message must be claimed exactly once.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "Postgres")]
[Collection(PostgresOutboxStoreTestCollection.CollectionName)]
public sealed class PostgresOutboxConcurrentStageAndDrainShould
{
	private const int Stagers = 8;
	private const int MessagesPerStager = 25;
	private const int Drainers = 4;

	private readonly PostgresOutboxStoreContainerFixture _fixture;

	public PostgresOutboxConcurrentStageAndDrainShould(PostgresOutboxStoreContainerFixture fixture) => _fixture = fixture;

	[Theory]
	[InlineData("connection-string")]
	[InlineData("data-source")]
	public async Task ClaimEveryMessageExactlyOnce_WhileStagingAndDrainingConcurrently(string mode)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		_fixture.DockerAvailable.ShouldBeTrue("concurrent use of the store's connections is a real-server behaviour - never skipped");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);

		var services = new ServiceCollection();
		_ = services.AddLogging();
		var connectionString = _fixture.ConnectionString;
		await using var dataSource = NpgsqlDataSource.Create(connectionString);
		_ = services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox => outbox.UsePostgres(pg =>
		{
			_ = mode switch
			{
				"connection-string" => pg.ConnectionString(connectionString),
				_ => pg.DataSource(dataSource),
			};
		})));
		await using var provider = services.BuildServiceProvider();
		var store = provider.GetRequiredService<IOutboxStore>();
		var claimScoped = (IClaimScopedOutboxStore)store.GetService(typeof(IClaimScopedOutboxStore))!;

		var staged = new ConcurrentBag<string>();
		var claims = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
		var stagingDone = 0;

		var stagers = Enumerable.Range(0, Stagers).Select(_ => Task.Run(async () =>
		{
			for (var i = 0; i < MessagesPerStager; i++)
			{
				var message = new OutboundMessage("test.concurrent", [(byte)i], "dest");
				await store.StageMessageAsync(message, cancellationToken).ConfigureAwait(false);
				staged.Add(message.Id);
			}
		}, cancellationToken)).ToArray();

		var drainers = Enumerable.Range(0, Drainers).Select(_ => Task.Run(async () =>
		{
			while (true)
			{
				var batch = (await store.GetUnsentMessagesAsync(10, cancellationToken).ConfigureAwait(false)).ToList();
				foreach (var message in batch)
				{
					_ = claims.AddOrUpdate(message.Id, 1, static (_, n) => n + 1);
					(await claimScoped.MarkSentAsync(message.Id, message.DispatcherId!, cancellationToken).ConfigureAwait(false))
						.ShouldBe(OutboxCompletionOutcome.Applied);
				}

				if (batch.Count == 0 && Volatile.Read(ref stagingDone) == 1 || cancellationToken.IsCancellationRequested)
				{
					return;
				}
			}
		}, cancellationToken)).ToArray();

		try
		{
			// Bounded: on a shared connection an overlapped command can also hang rather than throw.
			await Task.WhenAll(stagers).WaitAsync(TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			// A failed stager must not leave the drainers polling forever.
			Volatile.Write(ref stagingDone, 1);
		}

		await Task.WhenAll(drainers).WaitAsync(TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);

		staged.Count.ShouldBe(Stagers * MessagesPerStager);
		claims.Keys.Order(StringComparer.Ordinal).ShouldBe(staged.Order(StringComparer.Ordinal), "every staged message must be claimed");
		claims.Values.ShouldAllBe(n => n == 1, "no message may be claimed twice");
	}
}
