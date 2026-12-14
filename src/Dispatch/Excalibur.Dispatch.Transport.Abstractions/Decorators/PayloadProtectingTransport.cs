// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using CloudNative.CloudEvents;

using Excalibur.Dispatch.Transport.Abstractions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Protects the body of every message sent through a transport sender used directly, with the registered
/// <see cref="ITransportPayloadProtector" />, and records the marker in the message's properties.
/// </summary>
/// <remarks>
/// The protector is resolved on each send, so the registration order of the protector and the transport does not
/// matter. A protector of the wrong type throws; it is never skipped.
/// </remarks>
internal sealed class PayloadProtectingTransportSender(ITransportSender innerSender, IServiceProvider services)
	: DelegatingTransportSender(innerSender)
{
	public override async Task<SendResult> SendAsync(TransportMessage message, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		await ProtectAsync(message, cancellationToken).ConfigureAwait(false);
		return await base.SendAsync(message, cancellationToken).ConfigureAwait(false);
	}

	public override async Task<BatchSendResult> SendBatchAsync(IReadOnlyList<TransportMessage> messages, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(messages);
		foreach (var message in messages)
		{
			await ProtectAsync(message, cancellationToken).ConfigureAwait(false);
		}

		return await base.SendBatchAsync(messages, cancellationToken).ConfigureAwait(false);
	}

	private async ValueTask ProtectAsync(TransportMessage message, CancellationToken cancellationToken)
	{
		// A body that already carries a marker was protected upstream; protecting it again would make it unreadable.
		if (services.GetService<ITransportPayloadProtector>() is not { } protector
			|| message.Properties.ContainsKey(TransportPayloadProtection.MarkerItem))
		{
			return;
		}

		var result = await protector.ProtectSendAsync(message.Body, message.MessageType, cancellationToken).ConfigureAwait(false);
		if (result.Marker is { } marker)
		{
			message.Body = result.Payload;
			message.Properties[TransportPayloadProtection.MarkerItem] = marker;
		}
	}
}

/// <summary>
/// Restores the body of every message received through a transport receiver used directly, with the registered
/// <see cref="ITransportPayloadProtector" />, when it arrives with the marker.
/// </summary>
/// <remarks>
/// A restored message is recorded in its provider data, so the inbound pump does not restore it again. A message
/// that carries the marker and cannot be restored -- no protector is registered, or the body does not decrypt --
/// is never handed on as an ordinary body: it is marked failed in its provider data with the reason, the reason is
/// logged, and the inbound pump dead-letters it. A message with no marker passes through unchanged.
/// </remarks>
internal sealed partial class PayloadRestoringTransportReceiver(ITransportReceiver innerReceiver, IServiceProvider services)
	: DelegatingTransportReceiver(innerReceiver)
{
	private readonly SemaphoreSlim _deferredRestoreGate = new(1, 1);
	private readonly ILogger _logger =
		services.GetService<ILogger<PayloadRestoringTransportReceiver>>() ?? (ILogger)NullLogger.Instance;

	public override async Task<IReadOnlyList<TransportReceivedMessage>> ReceiveAsync(int maxMessages, CancellationToken cancellationToken)
	{
		var messages = await base.ReceiveAsync(maxMessages, cancellationToken).ConfigureAwait(false);
		foreach (var message in messages)
		{
			await RestoreAsync(message, cancellationToken).ConfigureAwait(false);
		}

		return messages;
	}

	/// <summary>The pump defers this wrapper's restoration until envelope admission has continued.</summary>
	internal Task<IReadOnlyList<TransportReceivedMessage>> ReceiveUnrestoredAsync(int maxMessages, CancellationToken cancellationToken) =>
		base.ReceiveAsync(maxMessages, cancellationToken);

	/// <summary>
	/// Retains this receiver's restoration and mutation semantics, including serial protector use.
	/// The per-message processing token covers both waiting and restoration; handlers run outside the gate.
	/// </summary>
	internal async ValueTask RestoreDeferredAsync(TransportReceivedMessage message, CancellationToken cancellationToken)
	{
		await _deferredRestoreGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await RestoreAsync(message, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_ = _deferredRestoreGate.Release();
		}
	}

	/// <inheritdoc />
	public override async ValueTask DisposeAsync()
	{
		try
		{
			await base.DisposeAsync().ConfigureAwait(false);
		}
		finally
		{
			_deferredRestoreGate.Dispose();
		}
	}

	private async ValueTask RestoreAsync(TransportReceivedMessage message, CancellationToken cancellationToken)
	{
		_ = message.ProviderData.TryGetValue("cloudevent", out var decoded);
		var cloudEvent = decoded as CloudEvent;
		var marker = (message.Properties.TryGetValue(TransportPayloadProtection.MarkerItem, out var value) ? value as string : null)
			?? cloudEvent?[CloudEventPayloadProtection.MarkerAttribute] as string;
		if (marker is null || message.ProviderData.ContainsKey(TransportPayloadProtection.RestoredProviderData))
		{
			return;
		}

		if (services.GetService<ITransportPayloadProtector>() is not { } protector)
		{
			Fail(message, "the body is protected and no ITransportPayloadProtector is registered to restore it");
			return;
		}

		var tenant = message.Properties.TryGetValue("tenant-id", out var t) ? t as string : null;
		var source = CloudEventPayloadProtection.DataBytes(cloudEvent?.Data) ?? message.Body.ToArray();
		ReadOnlyMemory<byte> restored;
		try
		{
			restored = await protector.UnprotectAsync(source, marker, tenant, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			Fail(message, $"the protected body could not be restored: {ex.Message}");
			return;
		}

		message.Body = restored;
		if (cloudEvent is not null)
		{
			cloudEvent.Data = restored.ToArray();
		}

		message.ProviderData[TransportPayloadProtection.RestoredProviderData] = marker;
	}

	private void Fail(TransportReceivedMessage message, string reason)
	{
		message.ProviderData[TransportPayloadProtection.RestoreFailedProviderData] = reason;
		LogRestoreFailed(Source, message.DeliveryId, reason);
	}

	[LoggerMessage(TransportAbstractionsEventId.PayloadRestoreFailed, LogLevel.Error,
		"Transport {Source}: message {MessageId} carries a protected body that could not be restored ({Reason}); it must be rejected, not read")]
	private partial void LogRestoreFailed(string source, string messageId, string reason);
}

/// <summary>
/// Registers a transport's keyed sender and receiver with payload protection applied, so a direct send protects
/// and a direct receive restores with the registered <see cref="ITransportPayloadProtector" />.
/// </summary>
internal static class PayloadProtectionRegistration
{
	internal static void TryAddKeyedProtectedSender(
		this IServiceCollection services, string name, Func<IServiceProvider, object?, ITransportSender> factory) =>
		services.TryAddKeyedSingleton<ITransportSender>(name, (sp, key) => new PayloadProtectingTransportSender(factory(sp, key), sp));

	internal static IServiceCollection AddKeyedProtectedSender(
		this IServiceCollection services, string name, Func<IServiceProvider, object?, ITransportSender> factory) =>
		services.AddKeyedSingleton<ITransportSender>(name, (sp, key) => new PayloadProtectingTransportSender(factory(sp, key), sp));

	internal static void TryAddKeyedProtectedReceiver(
		this IServiceCollection services, string name, Func<IServiceProvider, object?, ITransportReceiver> factory) =>
		services.TryAddKeyedSingleton<ITransportReceiver>(name, (sp, key) => new PayloadRestoringTransportReceiver(factory(sp, key), sp));

	internal static IServiceCollection AddKeyedProtectedReceiver(
		this IServiceCollection services, string name, Func<IServiceProvider, object?, ITransportReceiver> factory) =>
		services.AddKeyedSingleton<ITransportReceiver>(name, (sp, key) => new PayloadRestoringTransportReceiver(factory(sp, key), sp));
}
