// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Excalibur.Integration.Tests.EventSourcing;

/// <summary>
/// The three start-up outcomes a relational projection store owes, run against a real engine through the
/// provider's own registration and a started host.
/// </summary>
/// <remarks>
/// Every table here is created from the script the provider ships, never by hand, and the stale table is
/// that same table with the position column dropped -- the shape an upgraded deployment is left holding.
/// The three arms share one fixture on purpose: the refusal arm alone cannot tell a correct check from one
/// that refuses everything, and the two start arms alone cannot tell it from one that checks nothing.
/// </remarks>
public abstract class ProjectionSchemaStartupArms
{
	/// <summary>Registers the provider's projection store for <paramref name="tableName"/> through its public extension.</summary>
	protected abstract void Register(IServiceCollection services, string tableName);

	/// <summary>Runs one statement against the database the store is registered against.</summary>
	protected abstract Task ExecuteAsync(string sql);

	/// <summary>The provider's shipped create script for <paramref name="tableName"/>.</summary>
	protected abstract string CreateScript(string tableName);

	/// <summary>The statements that remove the position column from a table the shipped script created.</summary>
	protected abstract IReadOnlyList<string> DropPositionColumn(string tableName);

	/// <summary>The table as the refusal must name it.</summary>
	protected abstract string ExpectedTable(string tableName);

	/// <summary>The column the refusal must name.</summary>
	protected abstract string ExpectedColumn { get; }

	/// <summary>The script the refusal must name.</summary>
	protected abstract string ExpectedScript { get; }

	/// <summary>A table name no other arm or run shares.</summary>
	protected virtual string NewTableName() => "SchemaStartup" + Guid.NewGuid().ToString("N")[..12];

	[Fact]
	public async Task Refuse_to_start_when_the_table_lacks_the_position_column()
	{
		var table = NewTableName();
		await ExecuteAsync(CreateScript(table));
		foreach (var statement in DropPositionColumn(table))
		{
			await ExecuteAsync(statement);
		}

		using var host = BuildHost(services => Register(services, table), out _);

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => host.StartAsync());

		refusal.Message.ShouldContain(ExpectedTable(table));
		refusal.Message.ShouldContain(ExpectedColumn);
		refusal.Message.ShouldContain(ExpectedScript);
	}

	[Fact]
	public async Task Start_when_the_table_carries_the_position_column()
	{
		var table = NewTableName();
		await ExecuteAsync(CreateScript(table));

		using var host = BuildHost(services => Register(services, table), out var log);

		await host.StartAsync();
		await host.StopAsync();

		log.Entries.ShouldNotContain(entry => entry.Level >= LogLevel.Error);
	}

	[Fact]
	public async Task Start_and_report_when_the_table_does_not_exist()
	{
		var table = NewTableName();

		using var host = BuildHost(services => Register(services, table), out var log);

		await host.StartAsync();
		await host.StopAsync();

		// The store never creates its table, so an absent one may be created later in start-up by the
		// consumer's own migration. That is not a refusal -- but it is reported, with the same remedy.
		var report = log.Entries.ShouldHaveSingleItem();
		report.Level.ShouldBe(LogLevel.Error);
		report.Message.ShouldContain(ExpectedTable(table));
		report.Message.ShouldContain(ExpectedScript);
	}

	/// <summary>Builds a host over <paramref name="register"/> whose warnings and errors are captured.</summary>
	protected static IHost BuildHost(Action<IServiceCollection> register, out CapturedLog log)
	{
		var capture = new CapturedLog();
		log = capture;
		return new HostBuilder()
			.ConfigureLogging(logging => logging.ClearProviders().AddProvider(capture)
				.AddFilter("Microsoft", LogLevel.None)
				.SetMinimumLevel(LogLevel.Warning))
			.ConfigureServices(register)
			.Build();
	}

	/// <summary>What the host logged at warning level or above.</summary>
	protected sealed class CapturedLog : ILoggerProvider
	{
		public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

		public ILogger CreateLogger(string categoryName) => new Capture(Entries);

		public void Dispose()
		{
		}

		private sealed class Capture(ConcurrentQueue<(LogLevel Level, string Message)> entries) : ILogger
		{
			public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

			public bool IsEnabled(LogLevel logLevel) => true;

			public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
				Func<TState, Exception?, string> formatter) =>
				entries.Enqueue((logLevel, formatter(state, exception)));
		}
	}
}

/// <summary>The read model the start-up arms register. Carries no generation, so the table keeps its name.</summary>
public sealed class SchemaStartupProjection
{
	public string Id { get; set; } = string.Empty;
}
