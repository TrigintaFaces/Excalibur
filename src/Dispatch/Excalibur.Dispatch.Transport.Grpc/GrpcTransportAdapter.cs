// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Serialization;

using Grpc.Net.Client;

using Microsoft.Extensions.Logging;

namespace Excalibur.Dispatch.Transport.Grpc;

/// <summary>
/// Transport adapter that bridges gRPC communication to the dispatch pipeline.
/// </summary>
/// <remarks>
/// <para>
/// Implements <see cref="ITransportAdapter"/> to route messages through gRPC channels
/// and <see cref="ITransportHealthChecker"/> for connectivity monitoring.
/// </para>
/// <para>
/// The adapter delegates to the existing <see cref="GrpcTransportSender"/> and
/// <see cref="GrpcTransportReceiver"/> for the actual gRPC communication,
/// adding lifecycle management and health reporting.
/// </para>
/// </remarks>
internal sealed partial class GrpcTransportAdapter : ITransportAdapter, ITransportAdapterLifecycle, ITransportHealthChecker, ITransportHealthMetrics, IAsyncDisposable
{
	private const string AdapterName = "grpc";
	private const string TransportTypeName = "grpc";

	private readonly GrpcChannel _channel;
	private readonly ITransportSender _sender;
	private readonly DispatchJsonSerializer _serializer;
	private readonly ILogger<GrpcTransportAdapter> _logger;
	private volatile bool _disposed;

	private long _totalMessages;
	private long _successfulMessages;
	private long _failedMessages;
	private DateTimeOffset _lastHealthCheck = DateTimeOffset.UtcNow;

	/// <summary>
	/// Initializes a new instance of the <see cref="GrpcTransportAdapter"/> class.
	/// </summary>
	/// <param name="channel">The gRPC channel.</param>
	/// <param name="sender">The transport sender for outbound messages.</param>
	/// <param name="serializer">
	/// The message serializer that writes the body. It is the one an ahead-of-time compiled application gives its
	/// generated JSON metadata, so the send path needs no reflection.
	/// </param>
	/// <param name="logger">The logger instance.</param>
	public GrpcTransportAdapter(
		GrpcChannel channel,
		ITransportSender sender,
		DispatchJsonSerializer serializer,
		ILogger<GrpcTransportAdapter> logger)
	{
		_channel = channel ?? throw new ArgumentNullException(nameof(channel));
		_sender = sender ?? throw new ArgumentNullException(nameof(sender));
		_serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
	}

	/// <inheritdoc />
	public string Name => AdapterName;

	/// <inheritdoc />
	string ITransportAdapter.TransportType => TransportTypeName;

	/// <inheritdoc />
	string ITransportHealthChecker.TransportType => TransportTypeName;

	/// <inheritdoc />
	public bool IsRunning { get; private set; }

	/// <inheritdoc />
	public TransportHealthCheckCategory Categories =>
		TransportHealthCheckCategory.Connectivity | TransportHealthCheckCategory.Performance;

	/// <inheritdoc />
	public async Task<IMessageResult> ReceiveAsync(
		object transportMessage,
		IDispatcher dispatcher,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(transportMessage);
		ArgumentNullException.ThrowIfNull(dispatcher);

		Interlocked.Increment(ref _totalMessages);

		try
		{
			if (transportMessage is not IDispatchMessage dispatchMessage)
			{
				Interlocked.Increment(ref _failedMessages);
				throw new InvalidOperationException(
					$"Expected IDispatchMessage but received {transportMessage.GetType().Name}.");
			}

			// Built through the SHARED factory every other transport family uses, rather than by hand, and
			// through it UNCONDITIONALLY. Hand-rolling set only MessageDirection and left the other six
			// terms the factory supplies absent -- MessageId, CorrelationId, the IDomainEvent.Metadata
			// tenant term, the ambient tenant fallback, MessageType and ReceivedTimestampUtc -- so a
			// command arriving over gRPC ran untenanted where the same command over the nine
			// factory-using adapters carried a tenant.
			//
			// A dispatcher with no service provider is REFUSED rather than served a bare MessageContext.
			// That fallback carried the direction and none of the other six terms, so it reproduced the
			// very context this call site exists to stop producing -- through a branch no comment
			// described. Refusing names the misconfiguration instead of handing the pipeline a context
			// that silently differs from every other transport's.
			if (dispatcher.ServiceProvider is not { } services)
			{
				Interlocked.Increment(ref _failedMessages);
				throw new InvalidOperationException(
					"The dispatcher exposes no service provider, so the received message's context cannot be "
					+ "built: the tenant, the message type and the received timestamp all resolve through it. "
					+ "Dispatch received messages through a dispatcher resolved from the application's "
					+ "service provider.");
			}

			var messageId = Guid.NewGuid().ToString();
			var context = TransportContextFactory.CreateForReceive(dispatchMessage, services, messageId);

			var result = await dispatcher.DispatchAsync(dispatchMessage, context, cancellationToken).ConfigureAwait(false);
			Interlocked.Increment(ref _successfulMessages);
			return result;
		}
		catch (Exception) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception)
		{
			Interlocked.Increment(ref _failedMessages);
			throw;
		}
	}

	/// <inheritdoc />
	public async Task SendAsync(
		IDispatchMessage message,
		string destination,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(destination);
		ArgumentNullException.ThrowIfNull(context);

		// Durable sends require an explicit transport identity or the runtime message's declared name.
		var messageClrType = message.GetType();
		var messageName = context.GetMessageType() ?? MessageNameHelper.GetName(messageClrType);

		var transportMessage = new TransportMessage
		{
			// SERIALIZE THE RUNTIME TYPE, NOT THE STATIC ONE. `message` is declared as IDispatchMessage,
			// which is an empty marker interface, and the inferred-generic overload serializes the
			// DECLARED type -- so every body went out as {} while MessageType above still named the
			// concrete type. A receiver therefore deserialized a default-valued instance, or rejected it
			// for missing required members, with nothing on either side reporting a fault.
			//
			// messageClrType is the same type already resolved for MessageType: this line knew the
			// concrete type and used it for the LABEL while the PAYLOAD was written from the interface.
			//
			// The registered message serializer writes it, so a Native AOT application's generated metadata
			// serves the runtime type and nothing here reflects.
			Body = _serializer.SerializeToUtf8Bytes(message, messageClrType),
			ContentType = "application/json",
			MessageType = messageName,
			Subject = destination,

			// The SENDER reads the outbound request's destination from this property and from nowhere
			// else -- the configured sender destination is not a fallback in that mapping. Setting only
			// Subject therefore dropped the caller's explicit routing value: both halves compiled, both
			// were self-consistent, and the destination simply did not reach the wire. Subject is kept
			// as well because it is what the far-side subscriber matches on.
			Properties = new Dictionary<string, object>(StringComparer.Ordinal)
			{
				[GrpcTransportPropertyKeys.Destination] = destination,
			},
		};

		var result = await _sender.SendAsync(transportMessage, cancellationToken).ConfigureAwait(false);

		// A REJECTED SEND MUST NOT COMPLETE NORMALLY, and throwing is the only way to say so here.
		// GrpcTransportSender never throws for a rejection: it returns SendResult.Failure both for a
		// negative remote response and for an RpcException. This adapter's contract is Task-returning
		// (ITransportAdapter.SendAsync), so it has no result channel to pass that through -- and the
		// caller reads normal completion as delivery. MessageBusOutboxPublisher awaits this method and
		// then calls MarkTransportSentAsync unconditionally, inspecting nothing; its only failure path
		// is catch (Exception). So discarding the SendResult recorded an undelivered message as Sent
		// and removed it from retry selection, which is the one outcome an outbox may never produce.
		if (!result.IsSuccess)
		{
			var error = result.Error;

			// The original RpcException travels as the inner exception rather than being rethrown:
			// rethrowing here would attribute the fault to this line, and the outbox records ex.Message,
			// so the remote's own code and text have to be in the message an operator reads.
			throw new InvalidOperationException(
				$"The gRPC transport rejected the message and did not accept it for delivery. "
				+ $"Code: {error?.Code ?? "Unknown"}. Detail: {error?.Message ?? "none reported"}.",
				error?.Exception);
		}
	}

	/// <inheritdoc />
	public Task StartAsync(CancellationToken cancellationToken)
	{
		IsRunning = true;
		LogAdapterStarted(_logger, _channel.Target);
		return Task.CompletedTask;
	}

	/// <inheritdoc />
	public Task StopAsync(CancellationToken cancellationToken)
	{
		IsRunning = false;
		LogAdapterStopped(_logger, _channel.Target);
		return Task.CompletedTask;
	}

	/// <inheritdoc />
	public Task<TransportHealthCheckResult> CheckHealthAsync(
		TransportHealthCheckContext context,
		CancellationToken cancellationToken)
	{
		_lastHealthCheck = DateTimeOffset.UtcNow;

		var result = IsRunning
			? TransportHealthCheckResult.Healthy(
				$"gRPC adapter running, connected to {_channel.Target}",
				TransportHealthCheckCategory.Connectivity,
				TimeSpan.Zero)
			: TransportHealthCheckResult.Degraded(
				"gRPC adapter is not running",
				TransportHealthCheckCategory.Connectivity,
				TimeSpan.Zero);

		return Task.FromResult(result);
	}

	/// <inheritdoc />
	public Task<TransportHealthCheckResult> CheckQuickHealthAsync(CancellationToken cancellationToken)
	{
		var result = IsRunning
			? TransportHealthCheckResult.Healthy("Running", TransportHealthCheckCategory.Connectivity, TimeSpan.Zero)
			: TransportHealthCheckResult.Unhealthy("Stopped", TransportHealthCheckCategory.Connectivity, TimeSpan.Zero);

		return Task.FromResult(result);
	}

	/// <inheritdoc />
	public Task<TransportHealthMetrics> GetHealthMetricsAsync(CancellationToken cancellationToken)
	{
		var total = Interlocked.Read(ref _totalMessages);
		var successful = Interlocked.Read(ref _successfulMessages);

		var metrics = new TransportHealthMetrics(
			lastCheckTimestamp: _lastHealthCheck,
			lastStatus: IsRunning ? TransportHealthStatus.Healthy : TransportHealthStatus.Degraded,
			consecutiveFailures: 0,
			totalChecks: total,
			successRate: total > 0 ? (double)successful / total : 1.0,
			averageCheckDuration: TimeSpan.Zero);

		return Task.FromResult(metrics);
	}

	/// <inheritdoc />
	public async ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		IsRunning = false;

		if (_sender is IAsyncDisposable asyncDisposable)
		{
			await asyncDisposable.DisposeAsync().ConfigureAwait(false);
		}
	}

	[LoggerMessage(923, LogLevel.Information, "gRPC transport adapter started for {Target}.")]
	private static partial void LogAdapterStarted(ILogger logger, string target);

	[LoggerMessage(924, LogLevel.Information, "gRPC transport adapter stopped for {Target}.")]
	private static partial void LogAdapterStopped(ILogger logger, string target);
}
