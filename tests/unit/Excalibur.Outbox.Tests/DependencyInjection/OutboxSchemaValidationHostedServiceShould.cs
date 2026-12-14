// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Outbox.DependencyInjection;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Excalibur.Outbox.Tests.DependencyInjection;

/// <summary>
/// The start-up decision over a faked catalog answer. Whether each provider's catalog query is right is
/// established separately, against real engines.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class OutboxSchemaValidationHostedServiceShould
{
	private static readonly OutboxSchemaRequirement Requirement =
		new("[dbo].[Outbox]", ["MessageId", "DispatcherId"], "TheProvider.CreateOutboxScript");

	[Fact]
	public async Task Refuse_to_start_when_a_bound_column_is_missing()
	{
		var (service, log) = Build(new FakeProbe(new OutboxSchemaState(true, ["DispatcherId"])));

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => service.StartAsync(CancellationToken.None));

		refusal.Message.ShouldContain(Requirement.Table);
		refusal.Message.ShouldContain("DispatcherId");
		refusal.Message.ShouldContain(Requirement.Script);
		log.ShouldBeEmpty();
	}

	[Fact]
	public async Task Name_every_missing_column_and_not_only_the_first()
	{
		var (service, _) = Build(new FakeProbe(new OutboxSchemaState(true, ["MessageId", "DispatcherId"])));

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => service.StartAsync(CancellationToken.None));

		refusal.Message.ShouldContain("MessageId");
		refusal.Message.ShouldContain("DispatcherId");
	}

	[Fact]
	public async Task Start_silently_when_the_table_carries_every_column()
	{
		var (service, log) = Build(new FakeProbe(OutboxSchemaState.Ready));

		await service.StartAsync(CancellationToken.None);

		log.ShouldBeEmpty();
	}

	[Fact]
	public async Task Start_and_report_an_error_when_the_table_is_absent()
	{
		var (service, log) = Build(new FakeProbe(OutboxSchemaState.Absent));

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
	public async Task Skip_a_store_that_offers_no_probe()
	{
		var (service, log) = Build(null);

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

	private static (OutboxSchemaValidationHostedService Service, List<(LogLevel Level, string Message)> Log) Build(
		IOutboxSchemaProbe? probe)
	{
		var log = new List<(LogLevel, string)>();
		var provider = new ServiceCollection().BuildServiceProvider();
		var service = new OutboxSchemaValidationHostedService(
			provider,
			new OutboxSchemaProbeSource(_ => probe),
			new ListLogger(log));
		return (service, log);
	}

	private sealed class FakeProbe : IOutboxSchemaProbe
	{
		private readonly OutboxSchemaState? _state;
		private readonly Exception? _failure;

		public FakeProbe(OutboxSchemaState state) => _state = state;

		public FakeProbe(Exception failure) => _failure = failure;

		public OutboxSchemaRequirement SchemaRequirement => Requirement;

		public ValueTask<OutboxSchemaState> ProbeSchemaAsync(CancellationToken cancellationToken) =>
			_failure is null ? ValueTask.FromResult(_state!) : ValueTask.FromException<OutboxSchemaState>(_failure);
	}

	private sealed class ListLogger(List<(LogLevel, string)> log) : ILogger<OutboxSchemaValidationHostedService>
	{
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
			Func<TState, Exception?, string> formatter) => log.Add((logLevel, formatter(state, exception)));
	}
}
