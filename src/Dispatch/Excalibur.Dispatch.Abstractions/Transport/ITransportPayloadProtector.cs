// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Protects (for example, encrypts) a message's serialized body as it leaves the process, and restores it as it
/// arrives.
/// </summary>
/// <remarks>
/// <para>
/// A message bus calls <see cref="ProtectAsync" /> after serializing a message and before sending it, on the
/// default path and on the CloudEvents path, where the protected bytes become the event's data. When a marker is
/// returned it travels with the message (a header, a message attribute, or a CloudEvents extension attribute),
/// and the inbound pump calls <see cref="UnprotectAsync" /> with it before deserializing the body.
/// </para>
/// <para>
/// A transport sender or receiver used directly applies the same protector: a sender protects the body it is
/// given (<see cref="ProtectSendAsync" />) and a receiver restores a body that arrives with the marker.
/// </para>
/// <para>
/// Register one implementation; when none is registered, bodies travel as serialized.
/// </para>
/// </remarks>
public interface ITransportPayloadProtector
{
	/// <summary>
	/// Protects the serialized body of the message <paramref name="context" /> describes, or leaves it unchanged.
	/// </summary>
	/// <param name="payload">The serialized body.</param>
	/// <param name="context">The context of the message being sent.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>
	/// The body to send, and the marker that must travel with it; a <see langword="null" /> marker means the body was
	/// left unchanged.
	/// </returns>
	ValueTask<ProtectedTransportPayload> ProtectAsync(
		ReadOnlyMemory<byte> payload, IMessageContext context, CancellationToken cancellationToken);

	/// <summary>
	/// Protects a body handed to a transport sender directly, outside a message bus and the dispatch pipeline, or
	/// leaves it unchanged.
	/// </summary>
	/// <param name="payload">The body as given to the sender.</param>
	/// <param name="messageType">The message type the sender was given, when there is one.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>The body to send and its marker; a <see langword="null" /> marker means the body was left unchanged.</returns>
	/// <exception cref="InvalidOperationException">
	/// The body must be protected and cannot be, so it must not be sent.
	/// </exception>
	ValueTask<ProtectedTransportPayload> ProtectSendAsync(
		ReadOnlyMemory<byte> payload, string? messageType, CancellationToken cancellationToken);

	/// <summary>
	/// Restores a body that was protected with <paramref name="marker" />.
	/// </summary>
	/// <param name="payload">The body as received.</param>
	/// <param name="marker">The marker the body arrived with.</param>
	/// <param name="tenantId">The tenant the message was received for, when there is one.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns>The serialized body.</returns>
	/// <exception cref="InvalidOperationException">The body cannot be restored, for example because it was altered.</exception>
	ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(
		ReadOnlyMemory<byte> payload, string marker, string? tenantId, CancellationToken cancellationToken);
}

/// <summary>
/// A serialized body as it is sent, and the marker that must travel with it.
/// </summary>
/// <param name="Payload">The body to send.</param>
/// <param name="Marker">The marker recording how the body was protected, or <see langword="null" /> when it was not.</param>
public readonly record struct ProtectedTransportPayload(ReadOnlyMemory<byte> Payload, string? Marker);
