// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.Options;

namespace Excalibur.Security;

/// <summary>
/// Encrypts the serialized body of a message the encryption middleware marked, through the registered
/// <see cref="IMessageEncryptionService" />, and decrypts a body that arrives with the marker.
/// </summary>
/// <remarks>
/// The default service is ASP.NET Core Data Protection: authenticated encryption over the host's key ring, whose
/// payload names the key that protected it, so a receiver sharing the key ring decrypts across a key rotation.
/// </remarks>
internal sealed class MessageEncryptionPayloadProtector(
	IMessageEncryptionService encryptionService, IOptions<EncryptionOptions> options) : ITransportPayloadProtector
{
	/// <summary>The marker of a body this protector encrypted.</summary>
	internal const string Marker = "1";

	/// <summary>The context item the encryption middleware sets on a message that must leave encrypted.</summary>
	internal const string ProtectItem = "transport.protect-payload";

	/// <summary>The context item the inbound pump sets when it restored a protected body.</summary>
	internal const string RestoredItem = "transport.payload-protected";

	// One purpose for every transport body: a receiver cannot know a sender's tenant or route before it decrypts.
	private static readonly EncryptionContext TransportContext = new() { Purpose = "Excalibur.Dispatch.Transport.Payload" };

	private readonly IMessageEncryptionService _encryptionService =
		encryptionService ?? throw new ArgumentNullException(nameof(encryptionService));

	private readonly EncryptionOptions _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;

	// A body handed to a transport sender directly has no pipeline to mark it, so the same rule the middleware
	// applies is applied here, by the message type the sender was given: a sensitive type, or every type not
	// excluded when EncryptByDefault is set.
	public async ValueTask<ProtectedTransportPayload> ProtectSendAsync(
		ReadOnlyMemory<byte> payload, string? messageType, CancellationToken cancellationToken)
	{
		if (!MustBeEncrypted(messageType))
		{
			return new ProtectedTransportPayload(payload, Marker: null);
		}

		var encrypted = await _encryptionService.EncryptMessageAsync(payload.ToArray(), TransportContext, cancellationToken)
			.ConfigureAwait(false);
		return new ProtectedTransportPayload(encrypted, Marker);
	}

	private bool MustBeEncrypted(string? messageType)
	{
		if (!_options.Enabled)
		{
			return false;
		}

		var type = messageType is not null && MessageTypeRegistry.TryGetType(messageType, out var registered) ? registered : null;
		return MessageEncryptionPolicy.MustEncrypt(type, messageType, _options, optedOutForThisMessage: false);
	}

	public async ValueTask<ProtectedTransportPayload> ProtectAsync(
		ReadOnlyMemory<byte> payload, IMessageContext context, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(context);
		if (!context.Items.TryGetValue(ProtectItem, out var requested) || requested is not true)
		{
			return new ProtectedTransportPayload(payload, Marker: null);
		}

		var encrypted = await _encryptionService.EncryptMessageAsync(payload.ToArray(), TransportContext, cancellationToken)
			.ConfigureAwait(false);
		return new ProtectedTransportPayload(encrypted, Marker);
	}

	public async ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(
		ReadOnlyMemory<byte> payload, string marker, string? tenantId, CancellationToken cancellationToken)
	{
		if (!string.Equals(marker, Marker, StringComparison.Ordinal))
		{
			throw new InvalidOperationException($"The body was protected with an unknown scheme '{marker}'.");
		}

		return await _encryptionService.DecryptMessageAsync(payload.ToArray(), TransportContext, cancellationToken)
			.ConfigureAwait(false);
	}
}
