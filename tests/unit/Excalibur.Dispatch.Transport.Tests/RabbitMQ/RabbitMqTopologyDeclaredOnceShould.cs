// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport.RabbitMQ;

using FakeItEasy;

using Microsoft.Extensions.DependencyInjection;

using RabbitMQ.Client;

using Tests.Shared.Categories;

namespace Excalibur.Dispatch.Transport.Tests.RabbitMQ;

/// <summary>
/// One <c>AddRabbitMQTransport</c> configured with an exchange and a queue declares each of them once, with the
/// settings the builder gave it. A second declaration of the same name with different settings is refused by the
/// broker (PRECONDITION_FAILED), so that configuration could not start. The initializer is resolved from the
/// container the registration builds, because the registration is what copies the builder's first exchange and
/// queue into the transport's own options, which is where the second declaration came from.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class RabbitMqTopologyDeclaredOnceShould : UnitTestBase
{
	[Fact]
	public async Task Declare_each_configured_exchange_and_queue_once_with_the_builder_settings()
	{
		var declared = await DeclareAsync(deadLetter: false);

		declared.Exchanges.Where(e => e.Name == "orders").ShouldHaveSingleItem().Type.ShouldBe(ExchangeType.Fanout);
		var queue = declared.Queues.Where(q => q.Name == "orders-handler").ShouldHaveSingleItem();
		queue.Arguments.ShouldNotBeNull()["x-message-ttl"].ShouldBe(300000L);
	}

	[Fact]
	public async Task Keep_the_dead_letter_arguments_on_the_consumed_queue_when_the_builder_declares_it()
	{
		// The receiver reports a dead-letter destination when ConfigureDeadLetter is used; the queue it consumes must
		// therefore carry the dead-letter exchange, or a rejected message is dropped by the broker.
		var declared = await DeclareAsync(deadLetter: true);

		var queue = declared.Queues.Where(q => q.Name == "orders-handler").ShouldHaveSingleItem();
		var arguments = queue.Arguments.ShouldNotBeNull();
		arguments["x-dead-letter-exchange"].ShouldBe("orders.dlx");
		arguments["x-dead-letter-routing-key"].ShouldBe("failed");
		arguments["x-message-ttl"].ShouldBe(300000L);
	}

	private static async Task<(List<(string Name, string Type)> Exchanges, List<(string Name, IDictionary<string, object?>? Arguments)> Queues)> DeclareAsync(bool deadLetter)
	{
		var exchanges = new List<(string Name, string Type)>();
		var queues = new List<(string Name, IDictionary<string, object?>? Arguments)>();
		var channel = A.Fake<IChannel>();
		_ = A.CallTo(() => channel.ExchangeDeclareAsync(
				A<string>._, A<string>._, A<bool>._, A<bool>._, A<IDictionary<string, object?>>._, A<bool>._, A<bool>._, A<CancellationToken>._))
			.Invokes((string exchange, string type, bool _, bool _, IDictionary<string, object?> _, bool _, bool _, CancellationToken _) =>
				exchanges.Add((exchange, type)))
			.Returns(Task.CompletedTask);
		_ = A.CallTo(() => channel.QueueDeclareAsync(
				A<string>._, A<bool>._, A<bool>._, A<bool>._, A<IDictionary<string, object?>>._, A<bool>._, A<bool>._, A<CancellationToken>._))
			.Invokes((string queue, bool _, bool _, bool _, IDictionary<string, object?> arguments, bool _, bool _, CancellationToken _) =>
				queues.Add((queue, arguments)))
			.Returns(Task.FromResult(new QueueDeclareOk("q", 0, 0)));

		var services = new ServiceCollection().AddLogging();
		_ = services.AddRabbitMQTransport("rabbit", rabbit =>
		{
			_ = rabbit
				.ConnectionString($"amqp://app:{Guid.NewGuid():N}@localhost:5672/")
				.ConfigureExchange(e => e.Name("orders").Type(RabbitMQExchangeType.Fanout))
				.ConfigureQueue(q => q.Name("orders-handler").MessageTtl(TimeSpan.FromMinutes(5)))
				.ConfigureBinding(b => b.Exchange("orders").Queue("orders-handler").RoutingKey("orders.created"));
			if (deadLetter)
			{
				_ = rabbit.ConfigureDeadLetter(d => d.Exchange("orders.dlx").Queue("orders.dlq").RoutingKey("failed"));
			}
		});
		await using var provider = services.BuildServiceProvider();

		await provider.GetRequiredService<RabbitMqTopologyInitializer>().EnsureInitializedAsync(channel, CancellationToken.None);

		// The named-exchange rule: a name declared twice is the defect, whatever the settings.
		exchanges.GroupBy(e => e.Name).Where(g => g.Count() > 1).Select(g => g.Key).ShouldBeEmpty("an exchange is declared once");
		queues.GroupBy(q => q.Name).Where(g => g.Count() > 1).Select(g => g.Key).ShouldBeEmpty("a queue is declared once");
		return (exchanges, queues);
	}
}
