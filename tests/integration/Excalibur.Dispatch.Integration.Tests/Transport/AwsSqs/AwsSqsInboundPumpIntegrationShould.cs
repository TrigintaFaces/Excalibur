// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Amazon.SQS;
using Amazon.SQS.Model;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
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
/// The first handler stays blocked until a distinct real SQS receipt has been requeued as in flight
/// elsewhere. The first handler then fails, and a later successful handler's own receipt must be acknowledged.
/// The receiver ledger proves this interleaving instead of inferring it from elapsed visibility time.
/// </remarks>
[Collection(ContainerCollections.AwsSqs)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Database", "AwsSqs")]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class AwsSqsInboundPumpIntegrationShould(AwsSqsContainerFixture fixture, ITestOutputHelper output)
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
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<ChargeCard, ChargeCardHandler>();
		_ = services.AddScoped<IActionHandler<ChargeCard>, ChargeCardHandler>();
		_ = services.AddDispatch(d => d.UseInbox());
		_ = services.AddInMemoryInboxStore();
		_ = services.AddSingleton<IPayloadSerializer>(new JsonPayloadSerializer());
		_ = services.AddKeyedSingleton<IAmazonSQS>(queueUrl, fixture.SqsClient);
		_ = services.AddAwsSqsTransport(queueUrl, sqs => sqs.ConfigureQueue(queue => queue
			.VisibilityTimeout(TimeSpan.FromSeconds(2))
			.ReceiveWaitTimeSeconds(1)
			.DeadLetterQueue(dlq => dlq.QueueArn(dlqArn).MaxReceiveCount(10))));
		var receiverDescriptor = services.Single(descriptor => descriptor.IsKeyedService
			&& descriptor.ServiceType == typeof(ITransportReceiver) && Equals(descriptor.ServiceKey, queueUrl));
		var receiverFactory = receiverDescriptor.KeyedImplementationFactory.ShouldNotBeNull();
		_ = services.Remove(receiverDescriptor);
		// Observe the complete real receiver stack. This plain-payload/inbox test exercises settlement;
		// the outer observer deliberately makes no claim about deferred envelope-restoration staging.
		_ = services.AddKeyedSingleton<ITransportReceiver>(queueUrl, (sp, key) =>
			new ObservingReceiver((ITransportReceiver)receiverFactory(sp, key), probe));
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
		var execution = pump.ShouldBeAssignableTo<BackgroundService>().ExecuteTask.ShouldNotBeNull();
		Exception? failure = null;
		var phase = "first handler entry";
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
		try
		{
			var first = await ObserveAsync(probe.FirstHandlerEntered.Task, execution, probe, deadline.Token);
			phase = "completed in-flight redelivery requeue";
			var concurrent = await ObserveAsync(probe.InFlightRequeued.Task, execution, probe, deadline.Token);
			concurrent.MessageId.ShouldBe(first.MessageId);
			string.Equals(concurrent.Receipt, first.Receipt, StringComparison.Ordinal).ShouldBeFalse("redelivery has its own broker receipt");
			concurrent.ReceiveCount.ShouldBeGreaterThan(first.ReceiveCount);
			probe.ReleaseFirst.TrySetResult();
			phase = "first failure settlement attempt";
			_ = await ObserveAsync(probe.FirstFailureSettlement.Task, execution, probe, deadline.Token);
			phase = "later successful handler";
			var successful = await ObserveAsync(probe.SuccessfulHandler.Task, execution, probe, deadline.Token);
			phase = "completed acknowledgement of that successful delivery";
			var acknowledged = await ObserveAsync(probe.SuccessfulAcknowledgement.Task, execution, probe, deadline.Token);
			acknowledged.ShouldBeSameAs(successful);
			probe.Succeeded.ShouldBeTrue("the message survived an observed in-flight requeue and the first handler's failure");
			probe.Attempts.Count.ShouldBeGreaterThanOrEqualTo(2);
			probe.Deliveries.Count.ShouldBeGreaterThanOrEqualTo(3);
		}
		catch (Exception exception)
		{
			failure = exception;
		}
		finally
		{
			probe.ReleaseFirst.TrySetResult();
			using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
			try
			{
				await pump.StopAsync(stop.Token);
				await execution.WaitAsync(stop.Token);
			}
			catch (Exception cleanupFailure)
			{
				failure = failure is null ? cleanupFailure : new AggregateException(failure, cleanupFailure);
			}
		}

		if (probe.Violation.Task.IsCompletedSuccessfully)
		{
			var violation = new InvalidOperationException(await probe.Violation.Task);
			failure = failure is null ? violation : new AggregateException(failure, violation);
		}

		output.WriteLine(probe.Describe());
		if (failure is not null)
		{
			var queues = await DescribeQueuesAsync(queueUrl, dlqUrl);
			var capturedLogs = string.Join(Environment.NewLine, logs.Entries
				.Where(static entry => !entry.CategoryName.StartsWith("Microsoft", StringComparison.Ordinal))
				.Select(static entry => $"{entry.Level} {entry.CategoryName}: {entry.Message} {entry.Exception?.Message}"));
			throw new InvalidOperationException($"SQS stage '{phase}' failed. Execution={execution.Status}; attempts={probe.Attempts.Count}."
				+ Environment.NewLine + probe.Describe() + Environment.NewLine + queues + Environment.NewLine + capturedLogs, failure);
		}
	}

	private static async Task<Delivery> ObserveAsync(Task<Delivery> observation, Task execution, Probe probe, CancellationToken cancellationToken)
	{
		var completed = await Task.WhenAny(observation, execution, probe.Violation.Task).WaitAsync(cancellationToken);
		if (probe.Violation.Task.IsCompleted)
		{
			throw new InvalidOperationException(await probe.Violation.Task);
		}
		if (completed == execution)
		{
			await execution;
			throw new InvalidOperationException("The pump stopped before the expected broker observation.");
		}
		return await observation;
	}

	private async Task<string> DescribeQueuesAsync(string source, string deadLetter)
	{
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)); // deadline-ok: bounds diagnostic queries only after the behavioral arm has already failed.
		try
		{
			var sourceAttributes = await fixture.SqsClient.GetQueueAttributesAsync(new GetQueueAttributesRequest
			{
				QueueUrl = source,
				AttributeNames = ["ApproximateNumberOfMessages", "ApproximateNumberOfMessagesNotVisible", "ApproximateNumberOfMessagesDelayed", "VisibilityTimeout"],
			}, timeout.Token);
			var deadAttributes = await fixture.SqsClient.GetQueueAttributesAsync(new GetQueueAttributesRequest
			{
				QueueUrl = deadLetter,
				AttributeNames = ["ApproximateNumberOfMessages", "ApproximateNumberOfMessagesNotVisible"],
			}, timeout.Token);
			return "Source: " + string.Join(", ", sourceAttributes.Attributes.Select(static pair => $"{pair.Key}={pair.Value}"))
				+ Environment.NewLine + "DLQ: " + string.Join(", ", deadAttributes.Attributes.Select(static pair => $"{pair.Key}={pair.Value}"));
		}
		catch (Exception exception)
		{
			return "Queue diagnostics failed: " + exception;
		}
	}

	[MessageName("tests.pump.charge-card")]
	internal sealed record ChargeCard(string CardId) : IDispatchAction;

	internal sealed class Probe
	{
		private long _sequence;
		private int _attemptCount;
		private int _deliveryCount;
		private readonly ConcurrentQueue<(long Sequence, DateTimeOffset At, string Text)> _events = new();
		internal ConcurrentDictionary<object, Delivery> Deliveries { get; } = new(ReferenceEqualityComparer.Instance);
		internal TaskCompletionSource<Delivery> FirstHandlerEntered { get; } = Signal<Delivery>();
		internal TaskCompletionSource<Delivery> FirstHandlerFailed { get; } = Signal<Delivery>();
		internal TaskCompletionSource<Delivery> InFlightRequeued { get; } = Signal<Delivery>();
		internal TaskCompletionSource<Delivery> FirstFailureSettlement { get; } = Signal<Delivery>();
		internal TaskCompletionSource<Delivery> SuccessfulHandler { get; } = Signal<Delivery>();
		internal TaskCompletionSource<Delivery> SuccessfulAcknowledgement { get; } = Signal<Delivery>();
		internal TaskCompletionSource<string> Violation { get; } = Signal<string>();
		internal TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public ConcurrentQueue<DateTimeOffset> Attempts { get; } = new();
		public volatile bool Succeeded;

		internal void Received(TransportReceivedMessage message)
		{
			var receipt = message.ProviderData["sqs.receipt_handle"].ShouldBeOfType<string>();
			var delivery = new Delivery(Interlocked.Increment(ref _deliveryCount), message.DeliveryId, receipt, message.DeliveryCount ?? 0);
			Deliveries.TryAdd(message.Properties, delivery).ShouldBeTrue("each actual receive has its own properties object");
			Record("received", delivery);
		}

		internal Delivery Find(TransportReceivedMessage message) => Deliveries[message.Properties];
		internal Delivery Find(IMessageContext context) => Deliveries[context.Items["transport.properties"]];
		internal int BeginAttempt(Delivery delivery)
		{
			Attempts.Enqueue(DateTimeOffset.UtcNow);
			Record("handler entered", delivery);
			return Interlocked.Increment(ref _attemptCount);
		}

		internal void Record(string operation, Delivery? delivery = null) => _events.Enqueue((
			Interlocked.Increment(ref _sequence), DateTimeOffset.UtcNow,
			delivery is null ? operation : $"{operation}; receipt={delivery.Ordinal}; message={delivery.MessageId}; receiveCount={delivery.ReceiveCount}"));

		internal string Describe() => string.Join(Environment.NewLine, _events.OrderBy(static entry => entry.Sequence)
			.Select(static entry => $"{entry.Sequence} {entry.At:O} {entry.Text}"));
		private static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
	}

	internal sealed class Delivery(int ordinal, string messageId, string receipt, int receiveCount)
	{
		internal int Ordinal { get; } = ordinal;
		internal string MessageId { get; } = messageId;
		internal string Receipt { get; } = receipt;
		internal int ReceiveCount { get; } = receiveCount;
	}

	internal sealed class ChargeCardHandler(Probe probe) : IActionHandler<ChargeCard>
	{
		public async ValueTask HandleAsync(ChargeCard action, IMessageContext context, CancellationToken cancellationToken)
		{
			var delivery = probe.Find(context);
			if (probe.BeginAttempt(delivery) == 1)
			{
				probe.FirstHandlerEntered.TrySetResult(delivery);
				await probe.ReleaseFirst.Task.WaitAsync(cancellationToken);
				probe.Record("handler failed", delivery);
				probe.FirstHandlerFailed.TrySetResult(delivery);
				throw new TimeoutException("the payment provider timed out");
			}

			if (!probe.FirstHandlerFailed.Task.IsCompleted)
			{
				probe.Violation.TrySetResult("A concurrent delivery entered the handler before the first failed.");
			}
			probe.Succeeded = true;
			probe.Record("handler succeeded", delivery);
			probe.SuccessfulHandler.TrySetResult(delivery);
		}
	}

	private sealed class ObservingReceiver(ITransportReceiver inner, Probe probe) : DelegatingTransportReceiver(inner)
	{
		public override async Task<IReadOnlyList<TransportReceivedMessage>> ReceiveAsync(int maxMessages, CancellationToken cancellationToken)
		{
			probe.Record($"receive started, capacity={maxMessages}");
			try
			{
				var messages = await base.ReceiveAsync(maxMessages, cancellationToken);
				foreach (var message in messages)
				{
					probe.Received(message);
				}
				probe.Record($"receive completed, count={messages.Count}");
				return messages;
			}
			catch (Exception exception)
			{
				probe.Record("receive failed: " + exception.GetType().Name + ": " + exception.Message);
				throw;
			}
		}

		public override async Task AcknowledgeAsync(TransportReceivedMessage message, CancellationToken cancellationToken)
		{
			var delivery = probe.Find(message);
			probe.Record("ack started", delivery);
			if (!probe.FirstHandlerFailed.Task.IsCompleted)
			{
				probe.Violation.TrySetResult("A delivery was acknowledged before the blocked first handler failed.");
			}
			try
			{
				await base.AcknowledgeAsync(message, cancellationToken);
				probe.Record("ack completed", delivery);
				if (probe.SuccessfulHandler.Task.IsCompletedSuccessfully && ReferenceEquals(delivery, probe.SuccessfulHandler.Task.Result))
				{
					probe.SuccessfulAcknowledgement.TrySetResult(delivery);
				}
			}
			catch (Exception exception)
			{
				probe.Record("ack failed: " + exception.GetType().Name + ": " + exception.Message, delivery);
				throw;
			}
		}

		public override async Task RejectAsync(TransportReceivedMessage message, string? reason, bool requeue, CancellationToken cancellationToken)
		{
			var delivery = probe.Find(message);
			probe.Record($"reject started, requeue={requeue}, reason={reason}", delivery);
			if (requeue && reason == "the payment provider timed out" && probe.FirstHandlerFailed.Task.IsCompletedSuccessfully
				&& ReferenceEquals(delivery, probe.FirstHandlerFailed.Task.Result))
			{
				probe.FirstFailureSettlement.TrySetResult(delivery);
			}
			try
			{
				await base.RejectAsync(message, reason, requeue, cancellationToken);
				probe.Record($"reject completed, requeue={requeue}", delivery);
				if (requeue && reason == "the message is in flight elsewhere" && !probe.ReleaseFirst.Task.IsCompleted
					&& probe.FirstHandlerEntered.Task.IsCompletedSuccessfully)
				{
					var first = probe.FirstHandlerEntered.Task.Result;
					if (delivery.MessageId == first.MessageId && !string.Equals(delivery.Receipt, first.Receipt, StringComparison.Ordinal))
					{
						probe.InFlightRequeued.TrySetResult(delivery);
					}
				}
			}
			catch (Exception exception)
			{
				probe.Record("reject failed: " + exception.GetType().Name + ": " + exception.Message, delivery);
				throw;
			}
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
