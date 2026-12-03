// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Serialization;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Outcome = Excalibur.Dispatch.Transport.TransportMessageProcessor.Outcome;
using OutcomeKind = Excalibur.Dispatch.Transport.TransportMessageProcessor.OutcomeKind;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Runs messages a serverless trigger already received through the pump's per-message steps and returns the
/// settlement for each; the trigger, not this type, acknowledges, requeues or dead-letters them.
/// </summary>
internal sealed class TransportInboundDispatcher : ITransportInboundDispatcher
{
	private readonly TransportConsumerOptions _options;
	private readonly TransportMessageProcessor _processor;

	public TransportInboundDispatcher(
		string name,
		IServiceProvider services,
		TransportConsumerOptions options,
		TimeProvider? timeProvider,
		ILogger logger)
	{
		ArgumentNullException.ThrowIfNull(services);
		_options = options ?? throw new ArgumentNullException(nameof(options));
		var serializer = services.GetService<IPayloadSerializer>()
			?? throw new InvalidOperationException(
				$"The inbound dispatcher '{name}' cannot start: no IPayloadSerializer is registered, so no received message could be read. Register serialization (AddPluggableSerialization).");

		// The trigger reports each message's delivery count, so the broker's count is the attempt count.
		_processor = new TransportMessageProcessor(
			name, services, _options, serializer, timeProvider ?? TimeProvider.System, brokerCountsDeliveries: true, logger);
	}

	/// <inheritdoc />
	public async ValueTask<IReadOnlyList<MessageAction>> DispatchBatchAsync(
		IReadOnlyList<TransportReceivedMessage> messages,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(messages);
		var actions = new MessageAction[messages.Count];
		if (messages.Count == 0)
		{
			return actions;
		}

		// One run per ordering key, in batch order; a message with no key is a run of its own.
		var runs = new List<List<int>>();
		var byKey = new Dictionary<string, List<int>>(StringComparer.Ordinal);
		for (var i = 0; i < messages.Count; i++)
		{
			var key = messages[i].MessageGroupId ?? messages[i].PartitionKey;
			if (key is null)
			{
				runs.Add([i]);
			}
			else if (byKey.TryGetValue(key, out var run))
			{
				run.Add(i);
			}
			else
			{
				run = [i];
				byKey[key] = run;
				runs.Add(run);
			}
		}

		using var permits = new SemaphoreSlim(_options.MaxConcurrentMessages, _options.MaxConcurrentMessages);
		var tasks = new Task[runs.Count];
		for (var r = 0; r < runs.Count; r++)
		{
			tasks[r] = RunAsync(runs[r], messages, actions, permits, cancellationToken);
		}

		await Task.WhenAll(tasks).ConfigureAwait(false);
		return actions;
	}

	private async Task RunAsync(
		List<int> run,
		IReadOnlyList<TransportReceivedMessage> messages,
		MessageAction[] actions,
		SemaphoreSlim permits,
		CancellationToken cancellationToken)
	{
		await Task.Yield();
		var blocked = false;
		foreach (var index in run)
		{
			// After one message of a group is not acknowledged, the later ones go back untouched, so the group
			// is never handled out of order (SQS FIFO requires every later item of the group to be reported).
			if (blocked)
			{
				actions[index] = MessageAction.Requeue;
				continue;
			}

			await permits.WaitAsync(CancellationToken.None).ConfigureAwait(false);
			try
			{
				actions[index] = await DecideAsync(messages[index], cancellationToken).ConfigureAwait(false);
			}
			finally
			{
				_ = permits.Release();
			}

			blocked = actions[index] != MessageAction.Acknowledge;
		}
	}

	private async Task<MessageAction> DecideAsync(TransportReceivedMessage message, CancellationToken cancellationToken)
	{
		using var handlerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		handlerCts.CancelAfter(_options.ProcessingTimeout);

		Outcome outcome;
		try
		{
			outcome = await _processor.DispatchAsync(message, handlerCts.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (handlerCts.IsCancellationRequested)
		{
			// Unfinished: the trigger redelivers it.
			return MessageAction.Requeue;
		}
		catch (Exception ex)
		{
			outcome = Outcome.Retry(ex.Message);
		}

		return outcome.Kind switch
		{
			OutcomeKind.Acknowledge => MessageAction.Acknowledge,
			OutcomeKind.DeadLetter => MessageAction.Reject,
			OutcomeKind.Retry when (message.DeliveryCount ?? outcome.DurableAttempts ?? 1) >= _options.MaxDeliveryAttempts
				=> MessageAction.Reject,
			_ => MessageAction.Requeue,
		};
	}
}
