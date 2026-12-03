// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Text;

using Excalibur.Dispatch;
using Excalibur.Dispatch.CloudEvents;
using Excalibur.Dispatch.Extensions;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

using RabbitMqBasicProperties = RabbitMQ.Client.BasicProperties;

namespace Excalibur.Dispatch.Transport.RabbitMQ;

/// <remarks>
/// <para>
/// This message bus uses <see cref="IPayloadSerializer"/> for message body serialization,
/// which prepends a magic byte to identify the serializer format. This enables:
/// </para>
/// <list type="bullet">
///   <item>Automatic format detection during deserialization</item>
///   <item>Seamless migration between serializers</item>
///   <item>Multi-format support within the same exchange</item>
/// </list>
/// <para>
/// Headers remain as JSON strings for maximum interoperability with other systems.
/// </para>
/// <para>
/// See the pluggable serialization architecture documentation.
/// </para>
/// </remarks>
internal sealed partial class RabbitMqMessageBus(
	IChannel channel,
	IPayloadSerializer serializer,
	IOptions<RabbitMqOptions> options,
	ILogger<RabbitMqMessageBus> logger,
	IEnvelopeCloudEventBridge? cloudEventBridge = null,
	ICloudEventEncoder<(IBasicProperties properties, ReadOnlyMemory<byte> body)>? cloudEventEncoder = null,
	RabbitMqCloudEventOptions? cloudEventOptions = null,
	RabbitMqTopologyInitializer? topologyInitializer = null, RabbitMqPublishRoutes? publishRoutes = null) : IMessageBus, IDisposable
{
	[SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "The injected channel is borrowed. NamedRabbitMqChannel or the consumer owns it; this bus detaches only its own confirmation handlers.")]
	private readonly IChannel _channel = channel ?? throw new ArgumentNullException(nameof(channel));
	private readonly string _exchange = options.Value.Exchange;
	private readonly string _routingKey = options.Value.RoutingKey;
	private readonly RabbitMqCloudEventOptions? _cloudEventOptions = cloudEventOptions;
	private readonly RabbitMqTopologyInitializer? _topologyInitializer = topologyInitializer;
	private int _disposed;

	private readonly PublishConfirmationTracker? _confirmationTracker =
		PublishConfirmationTracker.Create(channel, logger, cloudEventOptions);

	/// <inheritdoc />
	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) == 0)
		{
			_confirmationTracker?.Dispose();
		}
	}

	/// <summary>
	/// ///
	/// </summary>
	/// <returns> A success result once the transport has accepted the message. </returns>
	public async ValueTask<IMessageResult> PublishAsync(IDispatchAction action, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);
		ArgumentNullException.ThrowIfNull(context);
		var destination = publishRoutes?.Resolve(action.GetType(), _exchange, _routingKey) ?? (_exchange, _routingKey);

		using var publishActivity = MessagingProducerInstrumentation.StartPublishActivity(
			TransportTelemetryConstants.MessagingConventions.Systems.RabbitMq, destination.Item2, context.MessageId);

		await EnsureTopologyAsync(cancellationToken).ConfigureAwait(false);

		if (cloudEventBridge is not null && cloudEventEncoder is not null)
		{
			await PublishWithCloudEventsAsync(action, context, LogSentAction, destination, cancellationToken).ConfigureAwait(false);
			return MessageResult.Success();
		}

		// Use SerializeObject with runtime type to ensure proper concrete type serialization
		var payload = serializer.SerializeObject(action, action.GetType());
		payload = await TransportPayloadProtection.ProtectAsync(payload, context, cancellationToken).ConfigureAwait(false);

		var props = CreateBasicProperties(action, context, destination);

		ApplyPersistence(props);
		await PublishBasicAsync(props, payload, destination, cancellationToken).ConfigureAwait(false);

		if (logger.IsEnabled(LogLevel.Information))
		{
			LogSentAction(action.GetType().Name);
		}

		return MessageResult.Success();
	}

	/// <summary>
	/// ///
	/// </summary>
	/// <returns> A success result once the transport has accepted the message. </returns>
	public async ValueTask<IMessageResult> PublishAsync(IDispatchEvent evt, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(evt);
		ArgumentNullException.ThrowIfNull(context);
		var destination = publishRoutes?.Resolve(evt.GetType(), _exchange, _routingKey) ?? (_exchange, _routingKey);

		using var publishActivity = MessagingProducerInstrumentation.StartPublishActivity(
			TransportTelemetryConstants.MessagingConventions.Systems.RabbitMq, destination.Item2, context.MessageId);

		await EnsureTopologyAsync(cancellationToken).ConfigureAwait(false);

		if (cloudEventBridge is not null && cloudEventEncoder is not null)
		{
			await PublishWithCloudEventsAsync(evt, context, LogPublishedEvent, destination, cancellationToken).ConfigureAwait(false);
			return MessageResult.Success();
		}

		// Use SerializeObject with runtime type to ensure proper concrete type serialization
		var payload = serializer.SerializeObject(evt, evt.GetType());
		payload = await TransportPayloadProtection.ProtectAsync(payload, context, cancellationToken).ConfigureAwait(false);

		var props = CreateBasicProperties(evt, context, destination);

		ApplyPersistence(props);
		await PublishBasicAsync(props, payload, destination, cancellationToken).ConfigureAwait(false);

		if (logger.IsEnabled(LogLevel.Information))
		{
			LogPublishedEvent(evt.GetType().Name);
		}

		return MessageResult.Success();
	}

	/// <summary>
	/// ///
	/// </summary>
	/// <returns> A success result once the transport has accepted the message. </returns>
	public async ValueTask<IMessageResult> PublishAsync(IDispatchDocument doc, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(doc);
		ArgumentNullException.ThrowIfNull(context);
		var destination = publishRoutes?.Resolve(doc.GetType(), _exchange, _routingKey) ?? (_exchange, _routingKey);

		using var publishActivity = MessagingProducerInstrumentation.StartPublishActivity(
			TransportTelemetryConstants.MessagingConventions.Systems.RabbitMq, destination.Item2, context.MessageId);

		await EnsureTopologyAsync(cancellationToken).ConfigureAwait(false);

		if (cloudEventBridge is not null && cloudEventEncoder is not null)
		{
			await PublishWithCloudEventsAsync(doc, context, LogSentDocument, destination, cancellationToken).ConfigureAwait(false);
			return MessageResult.Success();
		}

		// Use SerializeObject with runtime type to ensure proper concrete type serialization
		var payload = serializer.SerializeObject(doc, doc.GetType());
		payload = await TransportPayloadProtection.ProtectAsync(payload, context, cancellationToken).ConfigureAwait(false);

		var props = CreateBasicProperties(doc, context, destination);

		ApplyPersistence(props);
		await PublishBasicAsync(props, payload, destination, cancellationToken).ConfigureAwait(false);

		if (logger.IsEnabled(LogLevel.Information))
		{
			LogSentDocument(doc.GetType().Name);
		}

		return MessageResult.Success();
	}

	// The default (non-CloudEvents) path carries what the receiving side reads: the message type and id the
	// inbound pump resolves the handler and the inbox key from, and every propagated item as a header, as the
	// CloudEvents path carries each one as an extension attribute. A signature travels as propagated items, so
	// a path that dropped them sent every signed message unsigned.
	private RabbitMqBasicProperties CreateBasicProperties(IDispatchMessage message, IMessageContext context, (string Exchange, string RoutingKey) destination)
	{
		var headers = new Dictionary<string, object?>(StringComparer.Ordinal);
		foreach (var item in context.GetPropagatedItems())
		{
			headers[item.Key] = Encoding.UTF8.GetBytes(item.Value);
		}

		var traceParent = context.GetTraceParent();
		if (!string.IsNullOrEmpty(traceParent))
		{
			headers["traceparent"] = Encoding.UTF8.GetBytes(traceParent);
		}

		var messageType = OutboundTransportHeaders.MessageTypeOf(message, context);
		var messageId = OutboundTransportHeaders.MessageIdOf(context);
		if (options.Value.PublishCloudEventAttributes)
		{
			// By default the message is also a binary-mode CloudEvent (ce- headers) whose id is the message id.
			var source = destination.Exchange.Length > 0 ? destination.Exchange : destination.RoutingKey;
			OutboundCloudEventAttributes.Write(
				CloudEventBinding.HouseConvention, context, messageId, messageType, source, hasNativeContentType: true,
				headers, static (h, name, value) => h[name] = Encoding.UTF8.GetBytes(value));
		}

		return new RabbitMqBasicProperties
		{
			Type = messageType,
			MessageId = messageId,
			CorrelationId = context.CorrelationId,
			ContentType = OutboundCloudEventAttributes.DataContentTypeOf(context),
			Headers = headers.Count == 0 ? null : headers,
		};
	}

	private static MessageEnvelope CreateEnvelope(IDispatchMessage message, IMessageContext context)
	{
		// The declared name, not the CLR FullName. This value becomes the CloudEvent type attribute on a
		// message leaving the process -- often to another organisation's broker -- and a FullName carries
		// the namespace and assembly, so a consumer refactoring their own code changes the string the
		// far side matches on. Require a declared name before allocating or publishing the envelope.
		//
		// The context still wins where it has a value: on a receive-then-re-emit round trip it holds the
		// ORIGINATING publisher's type string, and restating that as our own name would rewrite another
		// organisation's event identity. CloudEventEnvelopeConverter makes the same call for the same
		// reason.
		var messageClrType = message.GetType();
		var messageName = context.GetMessageType() ?? MessageNameHelper.GetName(messageClrType);

		var envelope = new MessageEnvelope(message)
		{
			MessageId = context.MessageId ?? Uuid7Extensions.GenerateString(),
			ExternalId = context.GetExternalId(),
			UserId = context.GetUserId(),
			CorrelationId = context.CorrelationId,
			CausationId = context.CausationId,
			TraceParent = context.GetTraceParent(),
			TenantId = context.GetTenantId(),
			MessageType = messageName,
			ContentType = context.GetContentType() ?? "application/json",
			DeliveryCount = context.GetDeliveryCount(),
			ReceivedTimestampUtc = context.GetReceivedTimestampUtc() ?? DateTimeOffset.UtcNow,
			SentTimestampUtc = context.GetSentTimestampUtc(),
		};

		// Only the values the application marked for propagation. Items is request-local: this envelope
		// becomes a CloudEvent on a broker, often read by a system we did not write.
		foreach (var item in context.GetPropagatedItems())
		{
			envelope.SetItem(item.Key, item.Value);
		}

		return envelope;
	}

	private async Task PublishWithCloudEventsAsync(
		IDispatchMessage message,
		IMessageContext context,
		Action<string> logAction,
		(string Exchange, string RoutingKey) destination,
		CancellationToken cancellationToken)
	{
		var envelope = CreateEnvelope(message, context);
		try
		{
			var transportMessage = await CloudEventPayloadProtection.ToTransportAsync<(IBasicProperties properties, ReadOnlyMemory<byte> body)>(
					cloudEventBridge!, cloudEventEncoder!, envelope, context, cancellationToken)
				.ConfigureAwait(false);

			await PublishTransportMessage(transportMessage, destination, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			envelope.Dispose();
		}

		if (logger.IsEnabled(LogLevel.Information))
		{
			logAction(message.GetType().Name);
		}
	}

	private async Task PublishTransportMessage((IBasicProperties properties, ReadOnlyMemory<byte> body) transportMessage,
		(string Exchange, string RoutingKey) destination,
		CancellationToken cancellationToken)
	{
		await EnsureTopologyAsync(cancellationToken).ConfigureAwait(false);

		var (properties, body) = transportMessage;
		// RabbitMQ.Client 7.x requires concrete BasicProperties type for BasicPublishAsync
		if (properties is not RabbitMqBasicProperties rabbitProps)
		{
			throw new InvalidOperationException($"Expected {nameof(RabbitMqBasicProperties)} but got {properties.GetType().Name}");
		}

		await PublishWithConfirmationAsync(rabbitProps, body, destination, cancellationToken).ConfigureAwait(false);
	}

	private void ApplyPersistence(RabbitMqBasicProperties props)
	{
		if (_cloudEventOptions?.Exchange.Persistence == RabbitMqPersistence.Persistent)
		{
			props.DeliveryMode = DeliveryModes.Persistent;
		}
	}

	private async Task PublishBasicAsync(
		RabbitMqBasicProperties props,
		byte[] payload,
		(string Exchange, string RoutingKey) destination,
		CancellationToken cancellationToken)
	{
		await PublishWithConfirmationAsync(props, payload, destination, cancellationToken).ConfigureAwait(false);
	}

	private async Task PublishWithConfirmationAsync(
		RabbitMqBasicProperties props,
		ReadOnlyMemory<byte> body,
		(string Exchange, string RoutingKey) destination,
		CancellationToken cancellationToken)
	{
		if (_confirmationTracker is null)
		{
			try
			{
				await _channel.BasicPublishAsync(
						destination.Exchange,
						destination.RoutingKey,
						mandatory: _cloudEventOptions?.Exchange.MandatoryPublishing ?? false,
						basicProperties: props,
						body: body,
						cancellationToken)
					.ConfigureAwait(false);
			}
			catch (PublishException ex)
			{
				LogPublishFailed(ex);
				throw;
			}

			return;
		}

		try
		{
			await _confirmationTracker
				.PublishAsync(
					props,
					() => _channel.BasicPublishAsync(
						destination.Exchange,
						destination.RoutingKey,
						mandatory: _cloudEventOptions?.Exchange.MandatoryPublishing ?? false,
						basicProperties: props,
						body: body,
						cancellationToken),
					cancellationToken)
				.ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			LogPublishFailed(ex);
			throw;
		}
	}

	private Task EnsureTopologyAsync(CancellationToken cancellationToken) =>
		_topologyInitializer is null
			? Task.CompletedTask
			: _topologyInitializer.EnsureInitializedAsync(_channel, cancellationToken);

	// Source-generated logging methods
	[LoggerMessage(RabbitMqEventId.ActionSent, LogLevel.Information,
		"Sent action to RabbitMQ: {Action}")]
	private partial void LogSentAction(string action);

	[LoggerMessage(RabbitMqEventId.EventPublished, LogLevel.Information,
		"Published event to RabbitMQ: {Event}")]
	private partial void LogPublishedEvent(string @event);

	[LoggerMessage(RabbitMqEventId.DocumentSent, LogLevel.Information,
		"Sent document to RabbitMQ: {Doc}")]
	private partial void LogSentDocument(string doc);

	[LoggerMessage(RabbitMqEventId.PublishFailed, LogLevel.Error,
		"RabbitMQ publish failed.")]
	private partial void LogPublishFailed(Exception ex);

	private sealed class PublishConfirmationTracker : IDisposable
	{
		private const string PublishIdHeader = "dispatch-publish-id";
		private readonly IChannel _channel;
		private readonly ConcurrentDictionary<ulong, PublishRegistration> _pendingPublishes = new();

		private readonly ConcurrentDictionary<string, ulong> _pendingByPublishId =
			new(StringComparer.Ordinal);

		private readonly TimeSpan _confirmationTimeout;
		private readonly bool _trackReturns;

		public void Dispose()
		{
			List<Exception>? errors = null;
			Detach(() => _channel.BasicAcksAsync -= OnBasicAcksAsync);
			Detach(() => _channel.BasicNacksAsync -= OnBasicNacksAsync);
			if (_trackReturns)
			{
				Detach(() => _channel.BasicReturnAsync -= OnBasicReturnAsync);
			}
			if (errors is { Count: 1 })
			{
				ExceptionDispatchInfo.Capture(errors[0]).Throw();
			}
			if (errors is { Count: > 1 })
			{
				throw new AggregateException("RabbitMQ confirmation subscription cleanup failed.", errors);
			}
			void Detach(Action detach)
			{
				try
				{
					detach();
				}
				catch (Exception error)
				{
					(errors ??= []).Add(error);
				}
			}
		}

		private PublishConfirmationTracker(IChannel channel, RabbitMqCloudEventOptions options)
		{
			_channel = channel ?? throw new ArgumentNullException(nameof(channel));
			ArgumentNullException.ThrowIfNull(options);

			_trackReturns = options.Exchange.MandatoryPublishing || options.Publisher.MandatoryPublishing;

			// Use explicit ConfirmTimeout from Publisher options if set, otherwise fall back to channel timeout or default
			_confirmationTimeout = options.Publisher.ConfirmTimeout > TimeSpan.Zero
				? options.Publisher.ConfirmTimeout
				: channel.ContinuationTimeout > TimeSpan.Zero
					? channel.ContinuationTimeout
					: TimeSpan.FromSeconds(5);

			try
			{
				_channel.BasicAcksAsync += OnBasicAcksAsync;
				_channel.BasicNacksAsync += OnBasicNacksAsync;
				if (_trackReturns)
				{
					_channel.BasicReturnAsync += OnBasicReturnAsync;
				}
			}
			catch (Exception creation)
			{
				try
				{
					Dispose();
				}
				catch (Exception cleanup)
				{
					throw new AggregateException("RabbitMQ confirmation subscription and cleanup failed.", creation, cleanup);
				}
				throw;
			}
		}

		public static PublishConfirmationTracker? Create(
			IChannel channel,
			ILogger<RabbitMqMessageBus> logger,
			RabbitMqCloudEventOptions? options)
		{
			// Check both legacy property and new Publisher options for confirms
			var enableConfirms = options is not null &&
				(options.Exchange.EnablePublisherConfirms || options.Publisher.EnableConfirms);

			if (!enableConfirms)
			{
				var mandatoryEnabled = options?.Exchange.MandatoryPublishing == true || options?.Publisher.MandatoryPublishing == true;
				if (mandatoryEnabled)
				{
					logger.LogWarning(
						"RabbitMQ mandatory publishing is enabled but publisher confirms are disabled; publish failures may not surface.");
				}

				return null;
			}

			return new PublishConfirmationTracker(channel, options!);
		}

		public async Task PublishAsync(
			RabbitMqBasicProperties properties,
			Func<ValueTask> publishOperation,
			CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(properties);
			ArgumentNullException.ThrowIfNull(publishOperation);

			var registration = await RegisterAsync(properties).ConfigureAwait(false);

			try
			{
				await publishOperation().ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				FailRegistration(registration, ex);
				throw;
			}

			await AwaitConfirmationAsync(registration, cancellationToken).ConfigureAwait(false);
		}

		private static string? TryGetPublishId(IReadOnlyBasicProperties? properties)
		{
			if (properties?.Headers is null ||
				!properties.Headers.TryGetValue(PublishIdHeader, out var value) ||
				value is null)
			{
				return null;
			}

			return value switch
			{
				byte[] bytes => Encoding.UTF8.GetString(bytes),
				ReadOnlyMemory<byte> memory => Encoding.UTF8.GetString(memory.Span),
				string text => text,
				_ => value.ToString(),
			};
		}

		private async ValueTask<PublishRegistration> RegisterAsync(RabbitMqBasicProperties properties)
		{
			var sequenceNumber = await _channel
				.GetNextPublishSequenceNumberAsync()
				.ConfigureAwait(false);
			var publishId = EnsurePublishId(properties);

			var registration = new PublishRegistration(
				sequenceNumber,
				publishId,
				new TaskCompletionSource<PublishOutcome>(TaskCreationOptions.RunContinuationsAsynchronously));

			_pendingPublishes[sequenceNumber] = registration;
			if (!string.IsNullOrWhiteSpace(publishId))
			{
				_pendingByPublishId[publishId] = sequenceNumber;
			}

			return registration;
		}

		private async Task AwaitConfirmationAsync(
			PublishRegistration registration,
			CancellationToken cancellationToken)
		{
			using var cancellationRegistration =
				cancellationToken.Register(() => registration.Completion.TrySetCanceled(cancellationToken));

			PublishOutcome outcome;
			try
			{
				outcome = await registration.Completion.Task
					.TimeoutAfterAsync(_confirmationTimeout)
					.ConfigureAwait(false);
			}
			catch (TimeoutException)
			{
				RemovePending(registration);
				throw new TimeoutException(
					$"RabbitMQ publish confirmation timed out after {_confirmationTimeout.TotalSeconds} seconds.");
			}
			finally
			{
				RemovePending(registration);
			}

			if (!outcome.Success)
			{
				throw new InvalidOperationException(outcome.Reason ?? "RabbitMQ publish failed.");
			}
		}

		private void FailRegistration(PublishRegistration registration, Exception exception)
		{
			RemovePending(registration);
			_ = registration.Completion.TrySetException(exception);
		}

		private Task OnBasicAcksAsync(object sender, BasicAckEventArgs args)
		{
			if (args.Multiple)
			{
				foreach (var sequence in _pendingPublishes.Keys)
				{
					if (sequence <= args.DeliveryTag)
					{
						CompletePublish(sequence, PublishOutcome.Succeeded());
					}
				}
			}
			else
			{
				CompletePublish(args.DeliveryTag, PublishOutcome.Succeeded());
			}

			return Task.CompletedTask;
		}

		private Task OnBasicNacksAsync(object sender, BasicNackEventArgs args)
		{
			var outcome = PublishOutcome.Failure("RabbitMQ publish was nacked by broker.");

			if (args.Multiple)
			{
				foreach (var sequence in _pendingPublishes.Keys)
				{
					if (sequence <= args.DeliveryTag)
					{
						CompletePublish(sequence, outcome);
					}
				}
			}
			else
			{
				CompletePublish(args.DeliveryTag, outcome);
			}

			return Task.CompletedTask;
		}

		private Task OnBasicReturnAsync(object sender, BasicReturnEventArgs args)
		{
			var publishId = TryGetPublishId(args.BasicProperties);
			if (string.IsNullOrWhiteSpace(publishId))
			{
				return Task.CompletedTask;
			}

			if (_pendingByPublishId.TryRemove(publishId, out var sequenceNumber))
			{
				CompletePublish(
					sequenceNumber,
					PublishOutcome.Failure(
						$"RabbitMQ mandatory publish returned. ReplyCode={args.ReplyCode} ReplyText={args.ReplyText} Exchange={args.Exchange} RoutingKey={args.RoutingKey}."));
			}

			return Task.CompletedTask;
		}

		private void CompletePublish(ulong sequenceNumber, PublishOutcome outcome)
		{
			if (_pendingPublishes.TryRemove(sequenceNumber, out var registration))
			{
				RemovePublishId(registration.PublishId);
				_ = registration.Completion.TrySetResult(outcome);
			}
		}

		private string? EnsurePublishId(RabbitMqBasicProperties properties)
		{
			if (!_trackReturns)
			{
				return null;
			}

			properties.Headers ??= new Dictionary<string, object?>(StringComparer.Ordinal);

			if (properties.Headers.TryGetValue(PublishIdHeader, out var existing))
			{
				var existingId = existing switch
				{
					string text => text,
					byte[] bytes => Encoding.UTF8.GetString(bytes),
					ReadOnlyMemory<byte> memory => Encoding.UTF8.GetString(memory.Span),
					_ => null,
				};

				if (!string.IsNullOrWhiteSpace(existingId))
				{
					return existingId;
				}
			}

			var publishId = Guid.NewGuid().ToString("N");
			properties.Headers[PublishIdHeader] = publishId;
			return publishId;
		}

		private void RemovePending(PublishRegistration registration)
		{
			_ = _pendingPublishes.TryRemove(registration.SequenceNumber, out _);
			RemovePublishId(registration.PublishId);
		}

		private void RemovePublishId(string? publishId)
		{
			if (!string.IsNullOrWhiteSpace(publishId))
			{
				_ = _pendingByPublishId.TryRemove(publishId, out _);
			}
		}

		private sealed record PublishRegistration(
			ulong SequenceNumber,
			string? PublishId,
			TaskCompletionSource<PublishOutcome> Completion);

		private sealed record PublishOutcome(bool Success, string? Reason)
		{
			public static PublishOutcome Succeeded() => new(true, null);
			public static PublishOutcome Failure(string reason) => new(false, reason);
		}
	}
}
