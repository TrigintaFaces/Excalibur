// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Outbox.Outbox;
using Excalibur.Outbox.Partitioning;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.Outbox.Tests.DependencyInjection;

/// <summary>
/// <c>AddOutboxHostedService()</c> registers the polling worker and nothing for it to drive. With only a store
/// registered the host used to start, fail to resolve <see cref="IOutboxProcessor"/> on every poll, and publish
/// nothing for as long as the process lived. These arms pin the refusal to host start, and pin that every
/// configuration the worker can actually run in still starts.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class AnOutboxDrainWithNothingToDriveRefusesToStartShould
{
	private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

	[Fact]
	public async Task RefuseToStartWithAStoreAndNoPublisherOrProcessor()
	{
		using var host = Host(services =>
		{
			_ = services.AddInMemoryOutboxStore();
			_ = services.AddOutboxHostedService();
		});

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => host.StartAsync().WaitAsync(Bound));

		refusal.Message.ShouldContain("AddOutboxHostedService");
		refusal.Message.ShouldContain(nameof(IOutboxProcessor));
		refusal.Message.ShouldContain("EnableBackgroundProcessing()");
	}

	[Fact]
	public async Task RefuseToStartPartitionedWithAPublisherAndNoProcessor()
	{
		// The partitioned loops resolve the processor and never use the publisher.
		var publisher = new CountingPublisher();
		using var host = Host(services =>
		{
			_ = services.AddSingleton<IOutboxPublisher>(publisher);
			_ = services.AddSingleton<IOutboxPartitioner>(new TwoPartitions());
			_ = services.AddOutboxHostedService();
		});

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => host.StartAsync().WaitAsync(Bound));

		refusal.Message.ShouldContain(nameof(IOutboxProcessor));
	}

	// Liveness, one arm per configuration the worker runs in. Each asserts the drain was DRIVEN, not only that
	// the host started: a check that let the host start and then stopped the worker would pass a start-only arm.
	[Fact]
	public async Task StartAndDriveAConsumerSuppliedProcessor()
	{
		var processor = new CountingProcessor();
		using var host = Host(services =>
		{
			_ = services.AddScoped<IOutboxProcessor>(_ => processor);
			_ = services.AddOutboxHostedService();
		});

		await host.StartAsync().WaitAsync(Bound);
		await processor.Driven.Task.WaitAsync(Bound);
		await host.StopAsync().WaitAsync(Bound);
	}

	[Fact]
	public async Task StartAndDriveAConsumerSuppliedPublisher()
	{
		var publisher = new CountingPublisher();
		using var host = Host(services =>
		{
			_ = services.AddSingleton<IOutboxPublisher>(publisher);
			_ = services.AddOutboxHostedService();
		});

		await host.StartAsync().WaitAsync(Bound);
		await publisher.Driven.Task.WaitAsync(Bound);
		await host.StopAsync().WaitAsync(Bound);
	}

	[Fact]
	public async Task StartPartitionedAndDriveAConsumerSuppliedProcessor()
	{
		var processor = new CountingProcessor();
		using var host = Host(services =>
		{
			_ = services.AddTransient<IOutboxProcessor>(_ => processor);
			_ = services.AddSingleton<IOutboxPartitioner>(new TwoPartitions());
			_ = services.AddOutboxHostedService();
		});

		await host.StartAsync().WaitAsync(Bound);
		await processor.Driven.Task.WaitAsync(Bound);
		await host.StopAsync().WaitAsync(Bound);
	}

	[Fact]
	public async Task StartThroughTheBuilderWithBackgroundProcessingEnabled()
	{
		using var host = Host(services =>
		{
			// The builder's processor needs a dead-letter queue to be constructed; discard is the explicit choice.
			_ = services.AddSingleton<IDeadLetterQueue>(NullDeadLetterQueue.Instance);
			_ = services.AddExcalibur(x => x.AddOutbox(o => o.UseInMemory().EnableBackgroundProcessing()));
		});

		await host.StartAsync().WaitAsync(Bound);

		// The builder registers the processor the worker falls back to; resolving it proves the path the worker
		// takes is the one the check found.
		await using (var scope = host.Services.CreateAsyncScope())
		{
			_ = scope.ServiceProvider.GetRequiredService<IOutboxProcessor>();
		}

		await host.StopAsync().WaitAsync(Bound);
	}

	[Fact]
	public async Task StartWhenTheWorkerIsDisabledAndNothingIsRegisteredToDrive()
	{
		// A disabled worker polls nothing, so it needs nothing to drive.
		using var host = Host(services =>
		{
			_ = services.Configure<OutboxProcessingOptions>(static options => options.Enabled = false);
			_ = services.AddOutboxHostedService();
		});

		await host.StartAsync().WaitAsync(Bound);
		await host.StopAsync().WaitAsync(Bound);
	}

	private static IHost Host(Action<IServiceCollection> configure) =>
		new HostBuilder()
			.ConfigureServices(services =>
			{
				_ = services.Configure<OutboxProcessingOptions>(static options => options.PollingInterval = TimeSpan.FromSeconds(10));
				configure(services);
			})
			.Build();

	private sealed class TwoPartitions : IOutboxPartitioner
	{
		public int PartitionCount => 2;

		public int GetPartition(string tenantId) => 0;
	}

	private sealed class CountingProcessor : IOutboxProcessor
	{
		public TaskCompletionSource Driven { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public void Init(string dispatcherId)
		{
		}

		public Task<int> DispatchPendingMessagesAsync(CancellationToken cancellationToken)
		{
			_ = Driven.TrySetResult();
			return Task.FromResult(0);
		}

		public ValueTask DisposeAsync() => default;
	}

	private sealed class CountingPublisher : IOutboxPublisher
	{
		public TaskCompletionSource Driven { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public Task<OutboundMessage> PublishAsync(
			object message, string destination, DateTimeOffset? scheduledAt, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<PublishingResult> PublishPendingMessagesAsync(CancellationToken cancellationToken)
		{
			_ = Driven.TrySetResult();
			return Task.FromResult(PublishingResult.Success(0));
		}

		public Task<PublishingResult> PublishScheduledMessagesAsync(CancellationToken cancellationToken) =>
			Task.FromResult(PublishingResult.Success(0));

		public Task<PublishingResult> RetryFailedMessagesAsync(int maxRetries, CancellationToken cancellationToken) =>
			Task.FromResult(PublishingResult.Success(0));

		public PublisherStatistics GetStatistics() => new();
	}
}
