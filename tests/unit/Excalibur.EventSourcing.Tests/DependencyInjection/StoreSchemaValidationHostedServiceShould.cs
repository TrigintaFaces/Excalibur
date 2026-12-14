// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.Tests.DependencyInjection;

/// <summary>
/// The start-up decision over a faked catalog answer. Whether each provider's catalog query is right is
/// established separately, against real engines.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class StoreSchemaValidationHostedServiceShould
{
	private static readonly StoreSchemaRequirement Requirement =
		new("event store", "[dbo].[EventStoreEvents]", ["Position", "TenantId"], "TheProvider.CreateEventStoreScript");

	[Fact]
	public async Task Refuse_to_start_when_a_bound_column_is_missing()
	{
		var (service, log) = Build(new FakeProbe(new StoreSchemaState(true, ["TenantId"])));

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => service.StartAsync(CancellationToken.None));

		refusal.Message.ShouldContain(Requirement.Store);
		refusal.Message.ShouldContain(Requirement.Table);
		refusal.Message.ShouldContain("TenantId");
		refusal.Message.ShouldContain(Requirement.Script);
		log.ShouldBeEmpty();
	}

	[Fact]
	public async Task Name_every_missing_column_and_not_only_the_first()
	{
		var (service, _) = Build(new FakeProbe(new StoreSchemaState(true, ["Position", "TenantId"])));

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => service.StartAsync(CancellationToken.None));

		refusal.Message.ShouldContain("Position");
		refusal.Message.ShouldContain("TenantId");
	}

	[Fact]
	public async Task Start_silently_when_the_table_carries_every_column()
	{
		var (service, log) = Build(new FakeProbe(StoreSchemaState.Ready));

		await service.StartAsync(CancellationToken.None);

		log.ShouldBeEmpty();
	}

	[Fact]
	public async Task Start_and_report_an_error_when_the_table_is_absent()
	{
		var (service, log) = Build(new FakeProbe(StoreSchemaState.Absent));

		await service.StartAsync(CancellationToken.None);

		var (level, message) = log.ShouldHaveSingleItem();
		level.ShouldBe(LogLevel.Error);
		message.ShouldContain(Requirement.Table);
		message.ShouldContain(Requirement.Script);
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
		message.ShouldContain(Requirement.Script);
	}

	[Fact]
	public async Task Check_every_store_and_not_stop_at_the_first_ready_one()
	{
		var (service, _) = Build(
			new FakeProbe(StoreSchemaState.Ready),
			new FakeProbe(new StoreSchemaState(true, ["TenantId"])));

		_ = await Should.ThrowAsync<InvalidOperationException>(() => service.StartAsync(CancellationToken.None));
	}

	[Fact]
	public async Task Keep_checking_the_remaining_stores_after_one_cannot_be_read()
	{
		var (service, _) = Build(
			new FakeProbe(new TimeoutException("the catalog did not answer")),
			new FakeProbe(new StoreSchemaState(true, ["TenantId"])));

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
	public async Task Still_throw_when_the_hosts_own_start_is_cancelled()
	{
		using var cancelled = new CancellationTokenSource();
		await cancelled.CancelAsync();
		var (service, log) = Build(new FakeProbe(new OperationCanceledException(cancelled.Token)));

		_ = await Should.ThrowAsync<OperationCanceledException>(() => service.StartAsync(cancelled.Token));

		log.ShouldBeEmpty();
	}

	private static (StoreSchemaValidationHostedService Service, List<(LogLevel Level, string Message)> Log) Build(
		params IStoreSchemaProbe?[] probes)
	{
		var log = new List<(LogLevel, string)>();
		var provider = new ServiceCollection().BuildServiceProvider();
		var service = new StoreSchemaValidationHostedService(
			provider,
			probes.Select(probe => new StoreSchemaProbeSource(_ => probe)),
			new ListLogger(log));
		return (service, log);
	}

	private sealed class FakeProbe : IStoreSchemaProbe
	{
		private readonly StoreSchemaState? _state;
		private readonly Exception? _failure;

		public FakeProbe(StoreSchemaState state) => _state = state;

		public FakeProbe(Exception failure) => _failure = failure;

		public StoreSchemaRequirement SchemaRequirement => Requirement;

		public ValueTask<StoreSchemaState> ProbeSchemaAsync(CancellationToken cancellationToken) =>
			_failure is null ? ValueTask.FromResult(_state!) : ValueTask.FromException<StoreSchemaState>(_failure);
	}

	private sealed class ListLogger(List<(LogLevel, string)> log) : ILogger<StoreSchemaValidationHostedService>
	{
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
			Func<TState, Exception?, string> formatter) => log.Add((logLevel, formatter(state, exception)));
	}
}
