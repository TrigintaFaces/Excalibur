// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;

using Excalibur.Dispatch.Outbox;
using Excalibur.Outbox.Outbox;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Tests.Messaging.Outbox;

/// <summary>
/// A message staged in this process is dispatched without waiting out the polling interval: the stage wakes
/// the drain. Polling stays the recovery path, so without a wake the drain still waits the interval.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class OutboxBackgroundServiceWakeShould
{
	private static readonly TimeSpan LongPoll = TimeSpan.FromMinutes(10);

	[Fact]
	public async Task RunTheDrainAtOnce_WhenAStageSignalsIt()
	{
		var (service, signal, calls) = Create();
		await service.StartAsync(CancellationToken.None);
		try
		{
			await WaitForAsync(() => Volatile.Read(ref calls.Value) >= 1, TimeSpan.FromSeconds(10));

			signal.Notify();

			await WaitForAsync(() => Volatile.Read(ref calls.Value) >= 2, TimeSpan.FromSeconds(5));
		}
		finally
		{
			await service.StopAsync(CancellationToken.None);
			signal.Dispose();
		}
	}

	[Fact]
	public async Task StillWaitThePollingInterval_WhenNothingSignals()
	{
		var (service, signal, calls) = Create();
		await service.StartAsync(CancellationToken.None);
		try
		{
			await WaitForAsync(() => Volatile.Read(ref calls.Value) >= 1, TimeSpan.FromSeconds(10));
			await Task.Delay(TimeSpan.FromMilliseconds(500));
			Volatile.Read(ref calls.Value).ShouldBe(1, "without a wake the drain waits its polling interval");
		}
		finally
		{
			await service.StopAsync(CancellationToken.None);
			signal.Dispose();
		}
	}

	private static (OutboxBackgroundService Service, OutboxDispatchSignal Signal, StrongBox<int> Calls) Create()
	{
		var calls = new StrongBox<int>();
		var publisher = A.Fake<IOutboxPublisher>();
		_ = A.CallTo(() => publisher.PublishPendingMessagesAsync(A<CancellationToken>._))
			.Invokes(() => Interlocked.Increment(ref calls.Value))
			.Returns(PublishingResult.Success(0));
		_ = A.CallTo(() => publisher.PublishScheduledMessagesAsync(A<CancellationToken>._)).Returns(PublishingResult.Success(0));
		_ = A.CallTo(() => publisher.RetryFailedMessagesAsync(A<int>._, A<CancellationToken>._)).Returns(PublishingResult.Success(0));

		var signal = new OutboxDispatchSignal();
		var services = new ServiceCollection().AddSingleton(signal).BuildServiceProvider();
		var options = Microsoft.Extensions.Options.Options.Create(new OutboxProcessingOptions { PollingInterval = LongPoll });
		var service = new OutboxBackgroundService(publisher, options, services, NullLogger<OutboxBackgroundService>.Instance);
		return (service, signal, calls);
	}

	private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout)
	{
		var deadline = DateTime.UtcNow + timeout;
		while (!condition())
		{
			if (DateTime.UtcNow > deadline)
			{
				throw new TimeoutException("The drain did not run within the bound.");
			}

			await Task.Delay(20);
		}
	}
}
