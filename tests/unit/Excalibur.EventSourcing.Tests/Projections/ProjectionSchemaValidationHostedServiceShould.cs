// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.EventSourcing.Projections;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.Tests.Projections;

/// <summary>
/// The start-up decision over a faked catalog answer. Whether each provider's catalog query is right is
/// established separately, against real engines.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class ProjectionSchemaValidationHostedServiceShould
{
	private static readonly ProjectionSchemaRequirement Requirement =
		new("[dbo].[Orders]", "LastAppliedPosition", "BIGINT NOT NULL DEFAULT (-2)", "TheSchema.CreateTableScript");

	[Fact]
	public async Task Refuse_to_start_when_the_position_column_is_missing()
	{
		var (service, log) = Build(new FakeProbe(ProjectionTableState.PositionColumnMissing));

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => service.StartAsync(CancellationToken.None));

		refusal.Message.ShouldContain(Requirement.Table);
		refusal.Message.ShouldContain(Requirement.Column);
		refusal.Message.ShouldContain(Requirement.Declaration);
		refusal.Message.ShouldContain(Requirement.Script);
		log.ShouldBeEmpty();
	}

	[Fact]
	public async Task Start_silently_when_the_table_is_ready()
	{
		var (service, log) = Build(new FakeProbe(ProjectionTableState.Ready));

		await service.StartAsync(CancellationToken.None);

		log.ShouldBeEmpty();
	}

	[Fact]
	public async Task Start_and_report_an_error_when_the_table_is_absent()
	{
		var (service, log) = Build(new FakeProbe(ProjectionTableState.TableAbsent));

		await service.StartAsync(CancellationToken.None);

		var (level, message) = log.ShouldHaveSingleItem();
		level.ShouldBe(LogLevel.Error);
		message.ShouldContain(Requirement.Table);
		message.ShouldContain(Requirement.Script);
	}

	[Fact]
	public async Task Check_every_table_and_not_stop_at_the_first_ready_one()
	{
		var (service, _) = Build(
			new FakeProbe(ProjectionTableState.Ready),
			new FakeProbe(ProjectionTableState.PositionColumnMissing));

		_ = await Should.ThrowAsync<InvalidOperationException>(() => service.StartAsync(CancellationToken.None));
	}

	[Fact]
	public async Task Skip_a_store_that_offers_no_probe()
	{
		var (service, log) = Build([null]);

		await service.StartAsync(CancellationToken.None);

		log.ShouldBeEmpty();
	}

	[Fact]
	public async Task Start_and_report_an_error_when_the_catalog_cannot_be_read()
	{
		var (service, log) = Build(new FakeProbe(new TimeoutException("the catalog did not answer")));

		await service.StartAsync(CancellationToken.None);

		var (level, message) = log.ShouldHaveSingleItem();
		level.ShouldBe(LogLevel.Error);
		message.ShouldContain(Requirement.Table);
		message.ShouldContain(nameof(TimeoutException));
		message.ShouldContain("the catalog did not answer");
		message.ShouldContain(Requirement.Column);
		message.ShouldContain(Requirement.Script);
	}

	[Fact]
	public async Task Keep_checking_the_remaining_tables_after_one_cannot_be_read()
	{
		var (service, _) = Build(
			new FakeProbe(new TimeoutException("the catalog did not answer")),
			new FakeProbe(ProjectionTableState.PositionColumnMissing));

		_ = await Should.ThrowAsync<InvalidOperationException>(() => service.StartAsync(CancellationToken.None));
	}

	[Fact]
	public async Task Still_throw_when_the_hosts_own_start_is_cancelled()
	{
		using var cancelled = new CancellationTokenSource();
		await cancelled.CancelAsync();
		var (service, log) = Build(new FakeProbe(new OperationCanceledException(cancelled.Token)));

		_ = await Should.ThrowAsync<OperationCanceledException>(() => service.StartAsync(cancelled.Token));

		log.ShouldBeEmpty();
	}

	private static (ProjectionSchemaValidationHostedService Service, List<(LogLevel Level, string Message)> Log) Build(
		params IProjectionSchemaProbe?[] probes)
	{
		var log = new List<(LogLevel, string)>();
		var provider = new ServiceCollection().BuildServiceProvider();
		var service = new ProjectionSchemaValidationHostedService(
			provider.GetRequiredService<IServiceScopeFactory>(),
			probes.Select(probe => new ProjectionSchemaProbeSource(_ => probe)),
			new ListLogger(log));
		return (service, log);
	}

	private sealed class FakeProbe : IProjectionSchemaProbe
	{
		private readonly ProjectionTableState _state;
		private readonly Exception? _failure;

		public FakeProbe(ProjectionTableState state) => _state = state;

		public FakeProbe(Exception failure) => _failure = failure;

		public ProjectionSchemaRequirement SchemaRequirement => Requirement;

		public ValueTask<ProjectionTableState> ProbeSchemaAsync(CancellationToken cancellationToken) =>
			_failure is null ? ValueTask.FromResult(_state) : ValueTask.FromException<ProjectionTableState>(_failure);
	}

	private sealed class ListLogger(List<(LogLevel, string)> log) : ILogger<ProjectionSchemaValidationHostedService>
	{
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
			Func<TState, Exception?, string> formatter) => log.Add((logLevel, formatter(state, exception)));
	}
}
