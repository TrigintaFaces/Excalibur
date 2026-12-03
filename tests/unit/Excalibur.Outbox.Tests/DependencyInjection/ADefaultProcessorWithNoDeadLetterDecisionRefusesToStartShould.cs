// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.ErrorHandling;
using Excalibur.Outbox.Outbox;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.Outbox.Tests.DependencyInjection;

/// <summary>
/// The framework's default outbox processor cannot be constructed without a dead-letter queue. A host whose
/// worker would drive that processor, with no queue registered, used to start and then fail to construct the
/// processor on every poll. These arms pin the refusal to host start, and pin that it speaks only when the
/// default processor is the one the worker would drive.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class ADefaultProcessorWithNoDeadLetterDecisionRefusesToStartShould
{
	private const string Refusal = "requires an explicitly registered IDeadLetterQueue";
	private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

	[Fact]
	public async Task RefuseToStartThroughTheBuilderWithNoDeadLetterQueue()
	{
		using var host = Host(services =>
			_ = services.AddExcalibur(x => x.AddOutbox(o => o.UseInMemory().EnableBackgroundProcessing())));

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => host.StartAsync().WaitAsync(Bound));

		refusal.Message.ShouldContain(Refusal);
	}

	[Fact]
	public async Task RefuseToStartWhenTheWorkerIsAddedSeparatelyOverTheBuildersProcessor()
	{
		using var host = Host(services =>
		{
			_ = services.AddExcalibur(x => x.AddOutbox(o => o.UseInMemory()));
			_ = services.AddOutboxHostedService();
		});

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => host.StartAsync().WaitAsync(Bound));

		refusal.Message.ShouldContain(Refusal);
	}

	// Liveness: every configuration in which the default processor is constructible, or is not the one driven.
	[Fact]
	public async Task StartThroughTheBuilderWhenDiscardIsChosenExplicitly()
	{
		using var host = Host(services =>
		{
			_ = services.AddSingleton<IDeadLetterQueue>(NullDeadLetterQueue.Instance);
			_ = services.AddExcalibur(x => x.AddOutbox(o => o.UseInMemory().EnableBackgroundProcessing()));
		});

		await host.StartAsync().WaitAsync(Bound);

		await using (var scope = host.Services.CreateAsyncScope())
		{
			_ = scope.ServiceProvider.GetRequiredService<IOutboxProcessor>();
		}

		await host.StopAsync().WaitAsync(Bound);
	}

	// End to end through the builder's own worker and processor: a staged message is dispatched to its handler
	// and the store stops reporting it as unsent.
	[Fact]
	public async Task PublishAStagedMessageThroughTheBuildersWorker()
	{
		Excalibur.Dispatch.Delivery.Registry.MessageTypeRegistry.RegisterType<StagedOrder>();
		var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var host = new HostBuilder()
			.ConfigureServices(services =>
			{
				_ = services.Configure<OutboxProcessingOptions>(static options => options.PollingInterval = TimeSpan.FromSeconds(1));
				_ = services.AddSingleton(handled);
				_ = services.AddSingleton<IDeadLetterQueue>(NullDeadLetterQueue.Instance);
				_ = services.AddExcalibur(x => x.AddOutbox(o => o.UseInMemory().EnableBackgroundProcessing()));
				_ = services.AddActionHandler<StagedOrder, StagedOrderHandler>(ServiceLifetime.Singleton);
			})
			.Build();
		await host.StartAsync().WaitAsync(Bound);

		var staged = await host.Services.GetRequiredService<IOutboxDispatcher>().SaveMessagesAsync(
			[
				new OutboxMessage
				{
					MessageId = Guid.NewGuid().ToString("N"),
					MessageType = typeof(StagedOrder).FullName!,
					MessageMetadata = "{}",
					MessageBody = "{}"u8.ToArray(),
					CreatedAt = DateTimeOffset.UtcNow,
				},
			],
			CancellationToken.None);
		staged.ShouldBe(1);

		await handled.Task.WaitAsync(Bound);

		var store = host.Services.GetRequiredKeyedService<IOutboxStore>("default");
		var deadline = DateTime.UtcNow + Bound;
		while ((await store.GetUnsentMessagesAsync(10, CancellationToken.None)).Any() && DateTime.UtcNow < deadline)
		{
			await Task.Delay(50);
		}

		(await store.GetUnsentMessagesAsync(10, CancellationToken.None)).ShouldBeEmpty();
		await host.StopAsync().WaitAsync(Bound);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task StartWhenAConsumersOwnProcessorReplacesTheDefault(bool registeredBeforeTheBuilder)
	{
		// A consumer's processor may not need a dead-letter queue at all, and the container hands out the last
		// registration, so the default one is never constructed here.
		var processor = new CountingProcessor();
		using var host = Host(services =>
		{
			if (registeredBeforeTheBuilder)
			{
				_ = services.AddScoped<IOutboxProcessor>(_ => processor);
			}

			_ = services.AddExcalibur(x => x.AddOutbox(o => o.UseInMemory().EnableBackgroundProcessing()));
			if (!registeredBeforeTheBuilder)
			{
				_ = services.AddScoped<IOutboxProcessor>(_ => processor);
			}
		});

		await host.StartAsync().WaitAsync(Bound);
		await processor.Driven.Task.WaitAsync(Bound);
		await host.StopAsync().WaitAsync(Bound);
	}

	[Fact]
	public async Task StartWhenAPublisherIsDrivenInsteadOfTheDefaultProcessor()
	{
		var publisher = new CountingPublisher();
		using var host = Host(services =>
		{
			_ = services.AddSingleton<IOutboxPublisher>(publisher);
			_ = services.AddExcalibur(x => x.AddOutbox(o => o.UseInMemory().EnableBackgroundProcessing()));
		});

		await host.StartAsync().WaitAsync(Bound);
		await publisher.Driven.Task.WaitAsync(Bound);
		await host.StopAsync().WaitAsync(Bound);
	}

	[Fact]
	public async Task StartWithNoWorkerEvenThoughTheDefaultProcessorCouldNotBeBuilt()
	{
		// A staging-only host never constructs the processor, so it owes no dead-letter decision.
		using var host = Host(services =>
			_ = services.AddExcalibur(x => x.AddOutbox(o => o.UseInMemory())));

		await host.StartAsync().WaitAsync(Bound);
		await host.StopAsync().WaitAsync(Bound);
	}

	// The inbox worker reaches its processor through a constructor, so it already refuses at start.
	[Fact]
	public async Task RefuseToStartTheInboxWorkerWithNoDeadLetterQueue()
	{
		using var host = Host(services =>
		{
			_ = services.AddInMemoryInboxStore();
			_ = services.AddInboxHostedService();
		});

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => host.StartAsync().WaitAsync(Bound));

		refusal.Message.ShouldContain(Refusal);
	}

	private static IHost Host(Action<IServiceCollection> configure) =>
		new HostBuilder()
			.ConfigureServices(services =>
			{
				_ = services.Configure<OutboxProcessingOptions>(static options => options.PollingInterval = TimeSpan.FromSeconds(10));
				configure(services);
			})
			.Build();

	private sealed class StagedOrder : IDispatchAction;

	private sealed class StagedOrderHandler(TaskCompletionSource handled) : IActionHandler<StagedOrder>
	{
		public ValueTask HandleAsync(StagedOrder action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = handled.TrySetResult();
			return ValueTask.CompletedTask;
		}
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
