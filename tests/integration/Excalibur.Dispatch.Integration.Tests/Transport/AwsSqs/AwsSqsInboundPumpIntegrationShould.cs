// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Amazon.SQS;
using Amazon.SQS.Model;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Microsoft.Extensions.Logging;

using Tests.Shared.Fixtures;
using Tests.Shared.Helpers;

namespace Excalibur.Dispatch.Integration.Tests.Transport.AwsSqs;

/// <summary>
/// The inbound pump over a real SQS queue (LocalStack): a handler that fails after its message was
/// redelivered concurrently leaves the message redeliverable, and it is handled on a later delivery.
/// </summary>
/// <remarks>
/// The visibility timeout (2 s) is shorter than the first handler (4 s), so SQS hands the same message to
/// the pump a second time while the first handler still runs. The inbox reports that delivery in flight
/// elsewhere; the pump requeues it and never acknowledges it. The first handler then fails, and the message
/// must still exist for the next attempt. Acknowledging the in-flight delivery would delete the message and
/// the later success would never happen.
/// </remarks>
[Collection(ContainerCollections.AwsSqs)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "AwsSqs")]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class AwsSqsInboundPumpIntegrationShould(AwsSqsContainerFixture fixture)
{
	[Fact]
	public async Task Leave_a_message_redeliverable_when_its_handler_fails_after_a_concurrent_redelivery()
	{
		fixture.DockerAvailable.ShouldBeTrue("this arm needs LocalStack and is never skipped");
		var dlqUrl = (await fixture.SqsClient.CreateQueueAsync($"pump-dlq-{Guid.NewGuid():N}")).QueueUrl;
		var dlqArn = (await fixture.SqsClient.GetQueueAttributesAsync(dlqUrl, ["QueueArn"])).QueueARN;
		var queueUrl = (await fixture.SqsClient.CreateQueueAsync(new CreateQueueRequest
		{
			QueueName = $"pump-src-{Guid.NewGuid():N}",
			Attributes = new Dictionary<string, string>
			{
				["VisibilityTimeout"] = "2",
				["RedrivePolicy"] = $"{{\"maxReceiveCount\":\"10\",\"deadLetterTargetArn\":\"{dlqArn}\"}}",
			},
		})).QueueUrl;

		var probe = new Probe();
		MessageTypeRegistry.RegisterType<ChargeCard>();
		using var logs = new CapturingLoggerProvider();
		var services = new ServiceCollection().AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));
		_ = services.AddSingleton(probe);
		_ = services.AddScoped<IActionHandler<ChargeCard>, ChargeCardHandler>();
		_ = services.AddDispatch(d => d.UseInbox());
		_ = services.AddInMemoryInboxStore();
		_ = services.AddSingleton<IPayloadSerializer>(new JsonPayloadSerializer());
		_ = services.AddKeyedSingleton<IAmazonSQS>(queueUrl, fixture.SqsClient);
		_ = services.AddAwsSqsTransport(queueUrl, sqs => sqs.ConfigureQueue(queue => queue
			.VisibilityTimeout(TimeSpan.FromSeconds(2))
			.ReceiveWaitTimeSeconds(1)
			.DeadLetterQueue(dlq => dlq.QueueArn(dlqArn).MaxReceiveCount(10))));
		_ = services.AddTransportInboundPump(queueUrl, o => o.MaxConcurrentMessages = 2);
		await using var provider = services.BuildServiceProvider();

		var sender = provider.GetRequiredKeyedService<ITransportSender>(queueUrl);
		_ = await sender.SendAsync(new TransportMessage
		{
			Body = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new ChargeCard("c-1")),
			MessageType = MessageNameHelper.GetDeclaredName(typeof(ChargeCard)),
		}, CancellationToken.None);

		var pump = provider.GetServices<IHostedService>().Single(s => s.GetType().Name == "TransportInboundPump");
		await pump.StartAsync(CancellationToken.None);
		try
		{
			var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
			while (!probe.Succeeded && DateTime.UtcNow < deadline)
			{
				await Task.Delay(100);
			}

			probe.Succeeded.ShouldBeTrue(
				"the message must survive the in-flight redelivery and the first handler's failure; attempts="
				+ probe.Attempts.Count + Environment.NewLine
				+ string.Join(Environment.NewLine, logs.Entries
					.Where(static e => e.Level >= LogLevel.Information && !e.CategoryName.StartsWith("Microsoft", StringComparison.Ordinal))
					.Select(static e => $"{e.Level} {e.CategoryName}: {e.Message} {e.Exception?.Message}")));
			probe.Attempts.Count.ShouldBeGreaterThanOrEqualTo(2);
		}
		finally
		{
			using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
			await pump.StopAsync(stop.Token);
		}
	}

	[MessageName("tests.pump.charge-card")]
	internal sealed record ChargeCard(string CardId) : IDispatchAction;

	internal sealed class Probe
	{
		public ConcurrentQueue<DateTimeOffset> Attempts { get; } = new();

		public volatile bool Succeeded;
	}

	internal sealed class ChargeCardHandler(Probe probe) : IActionHandler<ChargeCard>
	{
		public async ValueTask HandleAsync(ChargeCard action, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Attempts.Enqueue(DateTimeOffset.UtcNow);
			if (probe.Attempts.Count == 1)
			{
				// Outlive the 2 s visibility timeout, so SQS redelivers while this runs, then fail.
				await Task.Delay(TimeSpan.FromSeconds(4), cancellationToken);
				throw new TimeoutException("the payment provider timed out");
			}

			probe.Succeeded = true;
		}
	}

	private sealed class JsonPayloadSerializer : IPayloadSerializer
	{
		public byte[] Serialize<T>(T value) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value);

		public T Deserialize<T>(byte[] data) => System.Text.Json.JsonSerializer.Deserialize<T>(data)!;

		public byte GetCurrentSerializerId() => 1;

		public string GetCurrentSerializerName() => "json";

		public byte[] SerializeObject(object value, Type type) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value, type);

		public object DeserializeObject(byte[] data, Type type) => System.Text.Json.JsonSerializer.Deserialize(data, type)!;
	}
}
