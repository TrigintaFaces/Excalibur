// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Transport;
using Excalibur.Security.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MessageProblemDetails = Excalibur.Dispatch.MessageProblemDetails;
using MessageResult = Excalibur.Dispatch.MessageResult;

namespace Excalibur.Security;

/// <summary>
/// Middleware that keeps messages which must be encrypted from crossing the process boundary in plaintext.
/// </summary>
/// <remarks>
/// <para>
/// A message must be encrypted when it implements <see cref="ISensitiveMessage"/>, or when
/// <see cref="EncryptionOptions.EncryptByDefault"/> is set and its type is not in
/// <see cref="EncryptionOptions.ExcludedMessageTypes"/>.
/// </para>
/// <para>
/// <strong>In-flight guarantee:</strong> such a message never leaves the process with its body in plaintext,
/// and a sensitive message received in plaintext is never handled. Routed to a transport, the message is
/// marked, and the transport encrypts the body it serializes through the registered
/// <see cref="Excalibur.Dispatch.Transport.ITransportPayloadProtector"/> (on a CloudEvents transport, the
/// event's data, with the <c>dispatchencryption</c> extension attribute recording it). A transport whose body
/// cannot carry that marker refuses the send. The inbound pump decrypts the body before it is read.
/// </para>
/// <para>
/// A sensitive message received from outside the process is refused unless
/// <see cref="EncryptionOptions.AllowPlaintextSensitiveInbound"/> is set. A local dispatch never leaves the
/// process and is handled normally.
/// </para>
/// </remarks>
public sealed partial class MessageEncryptionMiddleware : IDispatchMiddleware
{
	private readonly EncryptionOptions _options;
	private readonly ILogger<MessageEncryptionMiddleware> _logger;

	/// <summary>
	/// Initializes a new instance of the <see cref="MessageEncryptionMiddleware" /> class.
	/// </summary>
	/// <param name="encryptionService"> The encryption service registered for message encryption. </param>
	/// <param name="options"> The encryption options. </param>
	/// <param name="logger"> The logger used for diagnostics. </param>
	public MessageEncryptionMiddleware(
		IMessageEncryptionService encryptionService,
		IOptions<EncryptionOptions> options,
		ILogger<MessageEncryptionMiddleware> logger)
	{
		ArgumentNullException.ThrowIfNull(encryptionService);
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);

		_options = options.Value;
		_logger = logger;
	}

	/// <inheritdoc />
	public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

	/// <inheritdoc />
	public MessageKinds ApplicableMessageKinds => MessageKinds.All;

	/// <inheritdoc />
	public ValueTask<IMessageResult> InvokeAsync(
	IDispatchMessage message,
	IMessageContext context,
	DispatchRequestDelegate nextDelegate,
	CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(nextDelegate);

		if (!_options.Enabled)
		{
			return nextDelegate(message, context, cancellationToken);
		}

		if (MessageBoundary.IsInbound(context))
		{
			// A body the inbound pump decrypted was protected in flight; anything else arrived in plaintext.
			if (message is ISensitiveMessage && !_options.AllowPlaintextSensitiveInbound
				&& !context.Items.ContainsKey(MessageEncryptionPayloadProtector.RestoredItem))
			{
				LogPlaintextSensitiveRefused(message.GetType().Name);
				return new ValueTask<IMessageResult>(MessageResult.Failed(MessageProblemDetails.AuthorizationError(
					"A sensitive message was received in plaintext and was not handled")));
			}

			return nextDelegate(message, context, cancellationToken);
		}

		// The transport encrypts the serialized body it sends, through the ITransportPayloadProtector it resolves
		// from these same services. Without one that is really a protector, the body would leave in plaintext, so
		// the send is refused here. A transport whose body cannot carry the marker refuses the send itself.
		if (MessageBoundary.LeavesTheProcess(context) && MustBeEncrypted(message, context))
		{
			if (context.RequestServices?.GetService(typeof(ITransportPayloadProtector)) is not ITransportPayloadProtector)
			{
				LogUnencryptedSendRefused(message.GetType().Name);
				return new ValueTask<IMessageResult>(MessageResult.Failed(MessageProblemDetails.InternalError(
					"The message must be encrypted in flight and no transport payload protector is registered; it was not sent")));
			}

			context.Items[MessageEncryptionPayloadProtector.ProtectItem] = true;
		}

		return nextDelegate(message, context, cancellationToken);
	}

	// The per-message item opts ONE message out of default encryption. Like the exclusion list it cannot opt out
	// a message that implements ISensitiveMessage: the shared policy tests the marker first.
	private bool MustBeEncrypted(IDispatchMessage message, IMessageContext context) =>
		MessageEncryptionPolicy.MustEncrypt(message.GetType(), name: null, _options,
			optedOutForThisMessage: context.TryGetValue<bool>("DisableEncryption", out var disable) && disable);

	// Source-generated logging methods
	[LoggerMessage(SecurityEventId.EncryptionMiddlewareUnencryptedSendRefused, LogLevel.Error,
		"Message {MessageType} must be encrypted in flight and no transport payload protector is registered; it was not sent")]
	private partial void LogUnencryptedSendRefused(string messageType);

	[LoggerMessage(SecurityEventId.EncryptionMiddlewarePlaintextSensitiveRefused, LogLevel.Warning,
		"Sensitive message {MessageType} was received in plaintext and was not handled")]
	private partial void LogPlaintextSensitiveRefused(string messageType);
}
