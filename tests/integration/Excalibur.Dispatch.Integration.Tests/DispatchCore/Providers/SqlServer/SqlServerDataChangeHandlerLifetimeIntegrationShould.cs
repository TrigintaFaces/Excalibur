// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Text;

using Excalibur.Cdc;
using Excalibur.Cdc.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Shouldly;

using Tests.Shared;
using Tests.Shared.Categories;
using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Integration.Tests.DispatchCore.Providers.SqlServer;

/// <summary>
/// Real-SQL-Server lock: <see cref="IDataChangeEventProcessor.ProcessCdcChangesAsync"/> resolves its data change
/// handlers per batch from a scope it creates and disposes, so a Scoped handler is a fresh instance on every
/// batch and is disposed when its batch ends, while a Singleton handler stays one instance.
/// </summary>
/// <remarks>
/// The processor is resolved through the real <c>AddCdcProcessor(cdc =&gt; cdc.UseSqlServer(...))</c> path, which
/// hands it the root provider. Resolving handlers from that root once, on the first batch, makes a Scoped handler
/// captive for the processor's lifetime: one instance, never disposed, holding whatever connection or unit of work
/// it was built with. Never skipped.
/// </remarks>
[IntegrationTest]
[Collection(ContainerCollections.SqlServerCdc)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.CDC)]
[Trait("Database", "SqlServer")]
[Trait("SubComponent", "HandlerLifetime")]
public sealed class SqlServerDataChangeHandlerLifetimeIntegrationShould : IntegrationTestBase
{
	private static readonly TimeSpan CaptureWindow = TimeSpan.FromSeconds(45);

	private readonly SqlServerCdcContainerFixture _fixture;

	public SqlServerDataChangeHandlerLifetimeIntegrationShould(SqlServerCdcContainerFixture fixture)
	{
		_fixture = fixture;
	}

	[Fact]
	public async Task ResolveAScopedHandlerFreshPerBatch_AndDisposeItWhenTheBatchEnds()
	{
		var log = new HandlerLog();
		var (connectionString, provider) = await ArrangeAsync(
			"Scoped", services => services.AddScoped<IDataChangeHandler>(_ => new RecordingHandler(log)));
		await using var ownedProvider = provider;
		var processor = provider.GetRequiredService<IDataChangeEventProcessor>();

		await InsertAndAwaitCaptureAsync(connectionString, 1, "first", 1);
		_ = await processor.ProcessCdcChangesAsync(TestCancellationToken);
		await InsertAndAwaitCaptureAsync(connectionString, 2, "second", 2);
		_ = await processor.ProcessCdcChangesAsync(TestCancellationToken);

		var handled = log.Handled.ToArray();
		handled.Select(h => h.Reference).ShouldBe(["first", "second"], "control: each batch must deliver its change");
		handled[0].Instance.ShouldNotBe(
			handled[1].Instance,
			"a Scoped handler was reused across batches: it was resolved once from the root provider and is captive");
		log.Disposed.ShouldContain(handled[0].Instance, "the first batch's scope must dispose its handler");
		log.Disposed.ShouldContain(handled[1].Instance, "the second batch's scope must dispose its handler");
	}

	[Fact]
	public async Task KeepASingletonHandlerAcrossBatches()
	{
		var log = new HandlerLog();
		var singleton = new RecordingHandler(log);
		var (connectionString, provider) = await ArrangeAsync(
			"Singleton", services => services.AddSingleton<IDataChangeHandler>(singleton));
		await using var ownedProvider = provider;
		var processor = provider.GetRequiredService<IDataChangeEventProcessor>();

		await InsertAndAwaitCaptureAsync(connectionString, 1, "first", 1);
		_ = await processor.ProcessCdcChangesAsync(TestCancellationToken);
		await InsertAndAwaitCaptureAsync(connectionString, 2, "second", 2);
		_ = await processor.ProcessCdcChangesAsync(TestCancellationToken);

		var handled = log.Handled.ToArray();
		handled.Select(h => h.Reference).ShouldBe(["first", "second"], "liveness: both batches deliver");
		handled.ShouldAllBe(h => h.Instance == singleton.Id, "a Singleton handler stays one instance");
		log.Disposed.ShouldBeEmpty("a batch scope must not dispose a Singleton it does not own");
	}

	private async Task<(string ConnectionString, ServiceProvider Provider)> ArrangeAsync(
		string label, Action<IServiceCollection> registerHandler)
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"the SQL Server CDC arms require a real Agent-enabled container and are NEVER skipped.");

		var database = $"Cdc{label}{Guid.NewGuid():N}"[..24];
		var connectionString = await _fixture.CreateCdcEnabledDatabaseAsync(database, TestCancellationToken);

		await ApplyShippedStateSchemaAsync(connectionString);
		await ExecuteAsync(connectionString, "CREATE TABLE dbo.Orders (Id INT PRIMARY KEY, Reference NVARCHAR(64) NOT NULL);");
		await SqlServerCdcContainerFixture.EnableTableCaptureAsync(connectionString, "dbo", "Orders", TestCancellationToken);

		var services = new ServiceCollection();
		_ = services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
		_ = services.AddSingleton<IHostApplicationLifetime, TestHostLifetime>();
		registerHandler(services);
		_ = services.AddCdcProcessor(cdc =>
			cdc.UseSqlServer(sql => sql
				.ConnectionString(connectionString)
				.DatabaseName(database)
				.BatchSize(100))
				.TrackTable("dbo.Orders", static _ => { }));

		return (connectionString, services.BuildServiceProvider());
	}

	private async Task InsertAndAwaitCaptureAsync(string connectionString, int id, string reference, int expectedCapturedRows)
	{
		await ExecuteAsync(
			connectionString,
			"INSERT INTO dbo.Orders VALUES (@Id, @Reference);",
			("@Id", id),
			("@Reference", reference));

		(await SqlServerCdcContainerFixture.WaitForCapturedRowsAsync(
			connectionString, "dbo_Orders", expectedCapturedRows, CaptureWindow, TestCancellationToken))
			.ShouldBeTrue($"the capture job did not surface insert {id}, so nothing below tests the processor");
	}

	private static async Task ApplyShippedStateSchemaAsync(string connectionString)
	{
		const string Relative = "src/Excalibur/Excalibur.Cdc.SqlServer/Scripts/001_CreateCdcStateSchema.sql";
		string? path = null;
		for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null && path is null; dir = dir.Parent)
		{
			if (File.Exists(Path.Combine(dir.FullName, "Excalibur.sln")))
			{
				path = Path.Combine(dir.FullName, Relative);
			}
		}

		var script = await File.ReadAllTextAsync(path ?? throw new FileNotFoundException("the shipped CDC state schema", Relative));
		var batch = new StringBuilder();
		foreach (var line in script.Split('\n').Append("GO"))
		{
			if (string.Equals(line.Trim(), "GO", StringComparison.OrdinalIgnoreCase))
			{
				if (batch.ToString().Trim().Length > 0)
				{
					await ExecuteAsync(connectionString, batch.ToString());
				}

				_ = batch.Clear();
				continue;
			}

			_ = batch.AppendLine(line);
		}
	}

	private static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
	{
		await using var connection = new SqlConnection(connectionString);
		await connection.OpenAsync();
#pragma warning disable CA2100 // Private helper; every call site passes a literal or a batch of the shipped script.
		await using var command = new SqlCommand(sql, connection);
#pragma warning restore CA2100
		foreach (var (name, value) in parameters)
		{
			_ = command.Parameters.AddWithValue(name, value);
		}

		_ = await command.ExecuteNonQueryAsync();
	}

	private sealed class HandlerLog
	{
		public ConcurrentQueue<(Guid Instance, string? Reference)> Handled { get; } = new();

		public ConcurrentBag<Guid> Disposed { get; } = [];
	}

	private sealed class RecordingHandler(HandlerLog log) : IDataChangeHandler, IDisposable
	{
		public Guid Id { get; } = Guid.NewGuid();

		public string[] TableNames => ["dbo.Orders"];

		public Task HandleAsync(DataChangeEvent changeEvent, CancellationToken cancellationToken)
		{
			var reference = changeEvent.Changes.FirstOrDefault(c => c.ColumnName == "Reference")?.NewValue?.ToString();
			log.Handled.Enqueue((Id, reference));
			return Task.CompletedTask;
		}

		public void Dispose() => log.Disposed.Add(Id);
	}

	private sealed class TestHostLifetime : IHostApplicationLifetime
	{
		public CancellationToken ApplicationStarted { get; } = new CancellationTokenSource().Token;

		public CancellationToken ApplicationStopping { get; } = new CancellationTokenSource().Token;

		public CancellationToken ApplicationStopped { get; } = new CancellationTokenSource().Token;

		public void StopApplication()
		{
		}
	}
}
