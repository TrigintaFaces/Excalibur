// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Confluent.Kafka;

using Excalibur.Dispatch.Transport;
using Excalibur.Dispatch.Transport.Kafka;

using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Integration.Tests.Transport.Kafka;

/// <summary>
/// The subscriber that <c>AddKafkaTransport</c> registers runs each handler against a budget below
/// <c>max.poll.interval.ms</c>, on a real broker: a handler that outlives it is cancelled, and because nothing was
/// committed for its record the record comes back to the handler.
/// </summary>
[Collection(ContainerCollections.Kafka)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "Kafka")]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class KafkaSubscriberBudgetIntegrationShould(KafkaContainerFixture fixture)
{
	[Fact]
	public async Task Cancel_a_handler_past_the_registered_budget_and_redeliver_its_record()
	{
		fixture.DockerAvailable.ShouldBeTrue(fixture.InitializationError ?? "this arm needs Kafka and is never skipped");

		// The fixture explicitly configures its subscription topic.
		var topic = $"budget-{Guid.NewGuid():N}";
		var name = $"kafka-budget-{Guid.NewGuid():N}";
		var services = new ServiceCollection().AddLogging();
		_ = services.AddKafkaTransport(name, kafka => kafka
			.BootstrapServers(fixture.BootstrapServers)
			.RequireTls(false)
			.ConfigureConsumer(consumer => consumer
				.GroupId(topic)
				.AutoOffsetReset(KafkaOffsetReset.Earliest)
				.EnableAutoCommit(false)
				.SessionTimeout(TimeSpan.FromSeconds(6))
				.MaxPollInterval(TimeSpan.FromSeconds(8))));
		_ = services.Configure<KafkaOptions>(name, options => options.Topic = topic);
		await using var provider = services.BuildServiceProvider();
		var subscriber = provider.GetRequiredKeyedService<ITransportSubscriber>(name);

		using (var producer = new ProducerBuilder<string, byte[]>(new ProducerConfig { BootstrapServers = fixture.BootstrapServers }).Build())
		{
			_ = await producer.ProduceAsync(topic, new Message<string, byte[]> { Key = "k", Value = Encoding.UTF8.GetBytes("{}") });
		}

		var calls = 0;
		var firstCancelled = false;
		var redelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));

		var run = subscriber.SubscribeAsync(
			async (_, token) =>
			{
				if (Interlocked.Increment(ref calls) > 1)
				{
					redelivered.TrySetResult();
					return MessageAction.Acknowledge;
				}

				try
				{
					// Well past the 7.2 s budget (90% of 8 s), and short of the test's own bound.
					await Task.Delay(TimeSpan.FromSeconds(30), token);
				}
				catch (OperationCanceledException) when (token.IsCancellationRequested)
				{
					Volatile.Write(ref firstCancelled, true);
					throw;
				}

				return MessageAction.Acknowledge;
			},
			stop.Token);

		try
		{
			await redelivered.Task.WaitAsync(TimeSpan.FromSeconds(45));
			Volatile.Read(ref firstCancelled).ShouldBeTrue("the first handler is cancelled at the budget, not left to finish");
		}
		finally
		{
			await stop.CancelAsync();
			await run;
		}
	}
}
