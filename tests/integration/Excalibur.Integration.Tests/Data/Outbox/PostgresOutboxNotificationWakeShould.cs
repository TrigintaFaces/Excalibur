// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;
using Excalibur.Outbox.Postgres;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Shouldly;

using Tests.Shared.Helpers;

using Xunit;

namespace Excalibur.Integration.Tests.Data.Outbox;

/// <summary>
/// Real-Postgres, real-DI timing arms for the notification wake: a message staged by another instance (which
/// this host's in-process wake cannot see) is dispatched promptly when the store's notification channel is
/// configured, and only on the next poll when it is not.
/// </summary>
/// <remarks>
/// The polling interval is long (8 s) so the two arms cannot be confused: the wake arm must deliver well
/// inside one interval, and the control arm proves the measurement discriminates by waiting out the poll.
/// Each arm writes its measured stage-to-dispatch latency to the test output.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "Postgres")]
[Collection(PostgresOutboxStoreTestCollection.CollectionName)]
public sealed class PostgresOutboxNotificationWakeShould
{
	private static readonly TimeSpan PollingInterval = TimeSpan.FromSeconds(8);

	private readonly PostgresOutboxStoreContainerFixture _fixture;
	private readonly ITestOutputHelper _output;

	public PostgresOutboxNotificationWakeShould(PostgresOutboxStoreContainerFixture fixture, ITestOutputHelper output)
	{
		_fixture = fixture;
		_output = output;
	}

	[Fact]
	public async Task DispatchAMessageStagedElsewhere_WithinAFractionOfThePollingInterval_WhenTheChannelIsConfigured()
	{
		var latency = await MeasureStageToDispatchAsync(notificationChannel: "excalibur_outbox_wake").ConfigureAwait(false);
		_output.WriteLine($"stage-to-dispatch with LISTEN/NOTIFY: {latency.TotalMilliseconds:F0} ms (polling interval {PollingInterval.TotalSeconds:F0} s)");

		latency.ShouldBeLessThan(
			TimeSpan.FromSeconds(1),
			"a committed stage must wake the drain through the notification instead of waiting out the polling interval");
	}

	[Fact]
	public async Task WaitForThePoll_WhenNoChannelIsConfigured()
	{
		var latency = await MeasureStageToDispatchAsync(notificationChannel: null).ConfigureAwait(false);
		_output.WriteLine($"stage-to-dispatch polling only: {latency.TotalMilliseconds:F0} ms (polling interval {PollingInterval.TotalSeconds:F0} s)");

		// The control: without a channel nothing wakes the drain, so the arm above is measuring the wake.
		latency.ShouldBeGreaterThan(TimeSpan.FromSeconds(4));
	}

	private static async Task<TimeSpan> StageAndAwaitDeliveryAsync(
		IServiceProvider stagerServices,
		ConcurrentDictionary<string, long> delivered,
		CancellationToken cancellationToken)
	{
		var stager = stagerServices.GetRequiredService<IOutboxStore>();
		var id = Guid.NewGuid().ToString();
		var payload = stagerServices.GetRequiredService<IPayloadSerializer>()
			.SerializeObject(new WakeProbeEvent(id), typeof(WakeProbeEvent));
		var started = Stopwatch.GetTimestamp();
		await stager.StageMessageAsync(new OutboundMessage(typeof(WakeProbeEvent).FullName!, payload, "orders") { Id = id }, cancellationToken)
			.ConfigureAwait(false);

		var deadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 20);
		while (!delivered.ContainsKey(id) && Stopwatch.GetTimestamp() < deadline)
		{
			await Task.Delay(5, cancellationToken).ConfigureAwait(false);
		}

		delivered.TryGetValue(id, out var at).ShouldBeTrue("the staged message was never dispatched");
		return Stopwatch.GetElapsedTime(started, at);
	}

	private async Task<TimeSpan> MeasureStageToDispatchAsync(string? notificationChannel)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		_fixture.DockerAvailable.ShouldBeTrue("the notification wake is a Postgres server behaviour - this arm must never be skipped");
		await _fixture.EnsureInitializedAsync().ConfigureAwait(false);
		await _fixture.CleanupTableAsync().ConfigureAwait(false);
		MessageTypeRegistry.RegisterType<WakeProbeEvent>();

		var delivered = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
		using var logs = new CapturingLoggerProvider();
		await using var drainingHost = BuildConsumerComposition(delivered, notificationChannel, logs);

		// A second composition over the same database stands in for another instance: its stages are invisible to
		// the draining host's in-process wake, so only the notification (or the poll) can bring them to the drain.
		// Its hosted services are never started; it only stages.
		await using var otherInstance = BuildConsumerComposition(new ConcurrentDictionary<string, long>(StringComparer.Ordinal), notificationChannel, logs);

		var hosted = drainingHost.GetServices<IHostedService>().ToList();
		foreach (var service in hosted)
		{
			await service.StartAsync(cancellationToken).ConfigureAwait(false);
		}

		try
		{
			// The first delivery pays the drain's one-time warm-up; it is not the latency being measured.
			_ = await StageAndAwaitDeliveryAsync(otherInstance, delivered, cancellationToken).ConfigureAwait(false);

			// Let the drain finish the pass that delivered it and go back to waiting on its interval.
			await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
			return await StageAndAwaitDeliveryAsync(otherInstance, delivered, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			foreach (var service in hosted)
			{
				await service.StopAsync(CancellationToken.None).ConfigureAwait(false);
			}

			foreach (var entry in logs.Entries.Where(e => e.Level >= LogLevel.Warning))
			{
				_output.WriteLine($"{entry.Level} {entry.CategoryName}: {entry.Message} {entry.Exception}");
			}
		}
	}

	private static ServiceProvider BuildConsumerComposition(
		ConcurrentDictionary<string, long> delivered,
		string? notificationChannel,
		CapturingLoggerProvider logs,
		string connectionString)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging(b => b.AddProvider(logs));

		_ = services.AddExcalibur(excalibur =>
			excalibur.AddOutbox(outbox => outbox
				.UsePostgres(pg =>
				{
					_ = pg.ConnectionString(connectionString);
					if (notificationChannel is not null)
					{
						_ = pg.NotificationChannel(notificationChannel);
					}
				})
				.WithProcessing(p => p.PollingInterval(PollingInterval))
				.EnableBackgroundProcessing()));

		_ = services.AddPluggableSerializer(SerializerIds.SystemTextJson, new SystemTextJsonSerializer(), setAsCurrent: true);

		var bus = A.Fake<IMessageBusAdapter>();
		_ = A.CallTo(() => bus.PublishAsync(A<IDispatchMessage>._, A<IMessageContext>._, A<CancellationToken>._))
			.ReturnsLazily((IDispatchMessage _, IMessageContext context, CancellationToken _) =>
			{
				_ = delivered.TryAdd(context.MessageId, Stopwatch.GetTimestamp());
				return Task.FromResult<IMessageResult>(MessageResult.Success());
			});
		_ = services.AddSingleton(bus);
		_ = services.AddSingleton<IOutboxPublisher>(static sp =>
			new Excalibur.Dispatch.Outbox.MessageBusOutboxPublisher(
				sp.GetRequiredService<IOutboxStore>(),
				sp.GetRequiredService<IPayloadSerializer>(),
				sp.GetRequiredService<IMessageBusAdapter>(),
				sp,
				sp.GetRequiredService<ILogger<Excalibur.Dispatch.Outbox.MessageBusOutboxPublisher>>()));

		return services.BuildServiceProvider();
	}

	private ServiceProvider BuildConsumerComposition(
		ConcurrentDictionary<string, long> delivered,
		string? notificationChannel,
		CapturingLoggerProvider logs) =>
		BuildConsumerComposition(delivered, notificationChannel, logs, _fixture.ConnectionString);

	private sealed record WakeProbeEvent(string PersistedId) : IDispatchEvent;
}
