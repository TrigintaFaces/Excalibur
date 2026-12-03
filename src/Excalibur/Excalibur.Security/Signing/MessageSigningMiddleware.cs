// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Serialization;
using Excalibur.Security.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MessageProblemDetails = Excalibur.Dispatch.MessageProblemDetails;
using MessageResult = Excalibur.Dispatch.MessageResult;

namespace Excalibur.Security;

/// <summary>
/// Middleware that signs messages leaving the process and verifies messages received from outside it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Which path runs is decided by the pipeline, never by the message.</strong> A message is verified
/// when the receive path that built its context recorded it as
/// <see cref="MessageDirection.Inbound"/>. A message is signed when the dispatcher routed it to a
/// transport endpoint, before the transport sends it. A local dispatch is neither signed nor verified,
/// because nothing crosses a process boundary.
/// </para>
/// <para>
/// <strong>What a signature covers:</strong> the message's name, the tenant it was signed for, a nonce the
/// signer generates, the serialized message, and the signing time to the second. The algorithm and the key
/// are the receiver's own configuration and are never read from the message.
/// </para>
/// <para>
/// <strong>Replay window:</strong> a received signature older or newer than
/// <see cref="SigningOptions.MaxSignatureAgeMinutes"/> is refused. Within the window, a signature this
/// process has already handled successfully completes without running its handler again; a copy that arrives
/// while another copy is still being handled is answered as in flight (non-success, so the transport
/// redelivers it), and that claim lapses after <see cref="SigningOptions.ReplayClaimLease"/> if its holder
/// never finishes. If the handler of an accepted message fails, the claim is released so a redelivery can be
/// processed.
/// Replays are detected within one process only: a restarted or different instance does not know what
/// this one accepted, so handlers must still be idempotent.
/// </para>
/// </remarks>
public sealed partial class MessageSigningMiddleware : IDispatchMiddleware
{
	/// <summary>The name the signature travels under.</summary>
	internal const string SignatureKey = "MessageSignature";

	/// <summary>The name the signing time (Unix seconds) travels under.</summary>
	internal const string SignedAtKey = "SignedAt";

	/// <summary>The name the signer's nonce travels under.</summary>
	internal const string NonceKey = "SignatureNonce";

	/// <summary>The name the signed tenant travels under.</summary>
	internal const string SignedTenantKey = "SignedTenantId";

	// Used only when no replay store is supplied (construction outside a container): one per options
	// instance, so middleware instances built over the same options still share it.
	private static readonly ConditionalWeakTable<IOptions<SigningOptions>, ISignatureReplayStore> FallbackStores = [];

	// Used only when the middleware is constructed outside a container; a container supplies the
	// application's own serializer, which is what carries its source-generated message metadata.
	private static readonly Lazy<DispatchJsonSerializer> FallbackSerializer = new(static () => new DispatchJsonSerializer());

	private readonly IMessageSigningService _signingService;
	private readonly SigningOptions _options;
	private readonly ILogger<MessageSigningMiddleware> _logger;
	private readonly TimeProvider _timeProvider;
	private readonly ISignatureReplayStore _replayStore;
	private readonly DispatchJsonSerializer _serializer;

	/// <summary>
	/// Initializes a new instance of the <see cref="MessageSigningMiddleware" /> class.
	/// </summary>
	/// <param name="signingService">The signing service used to create and verify signatures.</param>
	/// <param name="options">The signing options.</param>
	/// <param name="logger">The logger used for diagnostics.</param>
	/// <param name="timeProvider">The clock the replay window is measured against; the system clock when omitted.</param>
	/// <param name="serializer">
	/// The message serializer whose JSON the signature covers. Register one built over your
	/// <see cref="System.Text.Json.Serialization.JsonSerializerContext"/> for trimmed and Native AOT applications;
	/// <c>AddDispatch</c> registers the default.
	/// </param>
	/// <param name="replayStore">
	/// Where accepted signatures are recorded. <c>AddMessageSigning</c> registers a per-process store; register a
	/// shared one to refuse replays across instances.
	/// </param>
	public MessageSigningMiddleware(
		IMessageSigningService signingService,
		IOptions<SigningOptions> options,
		ILogger<MessageSigningMiddleware> logger,
		TimeProvider? timeProvider = null,
		DispatchJsonSerializer? serializer = null,
		ISignatureReplayStore? replayStore = null)
	{
		ArgumentNullException.ThrowIfNull(signingService);
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);

		_signingService = signingService;
		_options = options.Value;
		_logger = logger;
		_timeProvider = timeProvider ?? TimeProvider.System;
		var clock = _timeProvider;
		_replayStore = replayStore ?? FallbackStores.GetValue(options, _ => new InMemorySignatureReplayStore(clock));
		_serializer = serializer ?? FallbackSerializer.Value;
	}

	/// <inheritdoc />
	/// <remarks>
	/// Signing wraps encryption (encrypt-then-sign). On send: encryption runs first (inner),
	/// then signing covers the ciphertext (outer). On receive: verify signature first (cheap,
	/// outer stage) before decrypting (expensive, inner stage).
	/// </remarks>
	public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.Validation;

	/// <inheritdoc />
	public MessageKinds ApplicableMessageKinds => MessageKinds.All;

	/// <inheritdoc />
	public async ValueTask<IMessageResult> InvokeAsync(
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
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		var inbound = MessageBoundary.IsInbound(context);
		if (!inbound && !MessageBoundary.LeavesTheProcess(context))
		{
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		using var activity = Activity.Current?.Source.StartActivity("Signing.ProcessMessage");

		try
		{
			if (inbound)
			{
				return await ProcessIncomingMessageAsync(message, context, nextDelegate, activity, cancellationToken).ConfigureAwait(false);
			}

			// Sign BEFORE the transport sends: the terminal pipeline step is what publishes, so a signature
			// written after it returns never reaches the wire.
			await SignMessageAsync(message, context, cancellationToken).ConfigureAwait(false);
			_ = (activity?.SetTag("signature.created", value: true));

			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}
		catch (VerificationException ex)
		{
			// VerificationException is a SIBLING of SigningException (not a subclass), so it would
			// otherwise escape the catch below. A failed/failing inbound verification is an authorization
			// outcome, not an internal error — return Failed(AuthorizationError), never an unhandled throw.
			LogSigningOperationFailed(ex, message.GetType().Name);
			_ = (activity?.SetTag("signature.error", ex.Message));

			return MessageResult.Failed(MessageProblemDetails.AuthorizationError("Message signature verification failed"));
		}
		catch (SigningException ex)
		{
			LogSigningOperationFailed(ex, message.GetType().Name);
			_ = (activity?.SetTag("signature.error", ex.Message));

			return MessageResult.Failed(MessageProblemDetails.InternalError("Message signing/verification failed"));
		}
	}

	/// <summary>
	/// Builds the exact text a signature covers. Every field is one the receiver reconstructs or verifies, so
	/// relabelling the type, the tenant or the nonce invalidates the signature.
	/// </summary>
	internal static string BuildSignedContent(DispatchJsonSerializer serializer, IDispatchMessage message, string? tenantId, string nonce) =>
		string.Concat(
			MessageNameHelper.GetDeclaredName(message.GetType()) ?? message.GetType().FullName, "\n",
			tenantId ?? string.Empty, "\n",
			nonce, "\n",
			serializer.Serialize(message, message.GetType()));

	private static string? ReadTransmitted(IMessageContext context, string key) =>
		context.GetPropagatedItem(key)
		?? (context.Items.TryGetValue(key, out var value) ? value as string : null)
		?? FromCloudEvent(context, key)
		?? FromTransportHeaders(context, key);

	// A CloudEvents transport writes each propagated item as an extension attribute, whose name CloudEvents
	// requires to be lower-case alphanumeric; the inbound pump hands the pipeline the decoded event.
	private static string? FromCloudEvent(IMessageContext context, string key) =>
		context.Items.TryGetValue("cloudevent", out var value) && value is CloudNative.CloudEvents.CloudEvent cloudEvent
			? cloudEvent[new string(key.Select(char.ToLowerInvariant).ToArray())]?.ToString()
			: null;

	// Every other transport writes each propagated item as a header of the same name; the inbound pump hands
	// the pipeline the headers the message arrived with.
	private static string? FromTransportHeaders(IMessageContext context, string key) =>
		context.Items.TryGetValue("transport.properties", out var value)
			&& value is IReadOnlyDictionary<string, object> headers
			&& headers.TryGetValue(key, out var header)
				? header as string
				: null;

	private async Task<IMessageResult> ProcessIncomingMessageAsync(
		IDispatchMessage message,
		IMessageContext context,
		DispatchRequestDelegate nextDelegate,
		Activity? activity,
		CancellationToken cancellationToken)
	{
		var signature = ReadTransmitted(context, SignatureKey);
		if (signature is null)
		{
			if (_options.RequireValidSignature)
			{
				LogNoSignatureFound(message.GetType().Name);
				return Refuse(message, context, activity);
			}

			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		var replayKey = await VerifyMessageSignatureAsync(message, context, signature, cancellationToken).ConfigureAwait(false);
		if (replayKey is null)
		{
			if (_options.RequireValidSignature)
			{
				return Refuse(message, context, activity);
			}

			_ = (activity?.SetTag("signature.valid", value: false));
			return await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}

		var (key, signedAt) = replayKey.Value;

		// The consumed mark must outlive every instant at which ANY receiver could still accept this signature:
		// the window on the slowest receiver's clock, so the clock-skew bound is added. The claim lasts only the
		// lease, so a holder that never finishes cannot pin the message.
		var retainFor = signedAt + TimeSpan.FromMinutes(_options.MaxSignatureAgeMinutes) + _options.ReplayClockSkew
			- _timeProvider.GetUtcNow();
		var lease = _options.ReplayClaimLease < retainFor ? _options.ReplayClaimLease : retainFor;
		var (outcome, claimToken) = await _replayStore.TryClaimAsync(key, lease, cancellationToken).ConfigureAwait(false);
		if (outcome == SignatureReplayOutcome.Consumed)
		{
			// Already handled successfully by this process: a replay, or a redelivery whose acknowledgement
			// was lost. Completing without the handler lets the transport acknowledge it.
			LogReplayRejected(message.GetType().Name);
			_ = (activity?.SetTag("signature.replay", value: true));
			return MessageResult.Success();
		}

		if (outcome == SignatureReplayOutcome.InFlight)
		{
			// Another copy holds the claim and has not finished. It may still fail, so this is not a
			// completed duplicate: answer non-success and let the transport redeliver later.
			LogClaimInFlight(message.GetType().Name);
			_ = (activity?.SetTag("signature.in_flight", value: true));
			return MessageResult.Failed(new MessageProblemDetails
			{
				Type = "urn:excalibur:security:signature-in-flight",
				Title = "Message in flight",
				Status = 409,
				Detail = "Another copy of this signed message is still being handled; it was not handled again.",
			});
		}

		context.SetProperty("SignatureVerified", value: true);
		_ = (activity?.SetTag("signature.valid", value: true));

		IMessageResult result;
		try
		{
			result = await nextDelegate(message, context, cancellationToken).ConfigureAwait(false);
		}
		catch
		{
			_ = await _replayStore.ReleaseAsync(key, claimToken!, CancellationToken.None).ConfigureAwait(false);
			throw;
		}

		if (result.Succeeded)
		{
			if (await _replayStore.CompleteAsync(key, claimToken!, retainFor, CancellationToken.None).ConfigureAwait(false))
			{
				// This copy's lease lapsed and another copy took the claim while it ran: the message was
				// handled at least twice. The success is still recorded, so a replay is refused.
				LogClaimOverrunByHandler(message.GetType().Name);
			}
		}
		else
		{
			// Release so a legitimate redelivery of a message whose handling failed can be processed.
			_ = await _replayStore.ReleaseAsync(key, claimToken!, CancellationToken.None).ConfigureAwait(false);
		}

		return result;
	}

	private IMessageResult Refuse(IDispatchMessage message, IMessageContext context, Activity? activity)
	{
		LogInvalidSignature(message.GetType().Name, context.GetTenantId() ?? "unknown");
		_ = (activity?.SetTag("signature.valid", value: false));

		return MessageResult.Failed(MessageProblemDetails.AuthorizationError("Message signature verification failed"));
	}

	private async Task SignMessageAsync(
		IDispatchMessage message,
		IMessageContext context,
		CancellationToken cancellationToken)
	{
		var tenantId = context.GetTenantId();
		var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

		// Whole seconds: the signature authenticates the time to the second, so the transmitted value is
		// exactly what was authenticated and nothing finer can be varied by a relay.
		var signedAt = DateTimeOffset.FromUnixTimeSeconds(_timeProvider.GetUtcNow().ToUnixTimeSeconds());
		var signingContext = BuildSigningContext(tenantId, signedAt);

		var signature = await _signingService.SignMessageAsync(
			BuildSignedContent(_serializer, message, tenantId, nonce),
			signingContext,
			cancellationToken).ConfigureAwait(false);

		Transmit(context, SignatureKey, signature);
		Transmit(context, SignedAtKey, signedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
		Transmit(context, NonceKey, nonce);
		if (!string.IsNullOrEmpty(tenantId))
		{
			Transmit(context, SignedTenantKey, tenantId);
		}

		LogMessageSigned(message.GetType().Name, signingContext.Algorithm);
	}

	private static void Transmit(IMessageContext context, string key, string value)
	{
		// Propagated items are what transports write as headers; Items keeps the value readable in-process.
		context.SetPropagatedItem(key, value);
		context.SetItem(key, value);
	}

	/// <summary>
	/// Verifies a received signature. Returns the replay key and the authenticated signing time when the
	/// signature is valid and fresh; otherwise <see langword="null"/>.
	/// </summary>
	private async Task<(string Key, DateTimeOffset SignedAt)?> VerifyMessageSignatureAsync(
		IDispatchMessage message,
		IMessageContext context,
		string signature,
		CancellationToken cancellationToken)
	{
		var nonce = ReadTransmitted(context, NonceKey);
		if (nonce is null ||
			!long.TryParse(ReadTransmitted(context, SignedAtKey), NumberStyles.None, CultureInfo.InvariantCulture, out var signedAtSeconds) ||
			signedAtSeconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
		{
			LogSignatureVerificationFailed(message.GetType().Name);
			return null;
		}

		var signedAt = DateTimeOffset.FromUnixTimeSeconds(signedAtSeconds);
		var skew = _timeProvider.GetUtcNow() - signedAt;
		if (skew.Duration() > TimeSpan.FromMinutes(_options.MaxSignatureAgeMinutes))
		{
			LogSignatureOutsideWindow(message.GetType().Name, skew.TotalSeconds);
			return null;
		}

		// The tenant is part of the signed content. When the receiving context carries a tenant of its own,
		// it must be the one the sender signed for.
		var signedTenant = ReadTransmitted(context, SignedTenantKey);
		var contextTenant = context.GetTenantId();
		if (!string.IsNullOrEmpty(contextTenant) && !string.IsNullOrEmpty(signedTenant) &&
			!string.Equals(contextTenant, signedTenant, StringComparison.Ordinal))
		{
			LogSignatureVerificationFailed(message.GetType().Name);
			return null;
		}

		var content = BuildSignedContent(_serializer, message, signedTenant, nonce);
		var isValid = await _signingService.VerifySignatureAsync(
			content,
			signature,
			BuildSigningContext(signedTenant, signedAt),
			cancellationToken).ConfigureAwait(false);

		if (!isValid)
		{
			LogSignatureVerificationFailed(message.GetType().Name);
			return null;
		}

		LogSignatureVerified(message.GetType().Name);

		// Keyed by what the signature AUTHENTICATES, never by how the signature was spelled: an encoding
		// variant of the same signature, or a second valid signature over the same content, is the same key.
		var bytes = Encoding.UTF8.GetBytes(string.Concat(signedAtSeconds.ToString(CultureInfo.InvariantCulture), "\n", content));
		return (Convert.ToHexString(SHA256.HashData(bytes)), signedAt);
	}

	/// <summary>
	/// The algorithm and key come from the receiver's configuration only, never from the message.
	/// </summary>
	private SigningContext BuildSigningContext(string? tenantId, DateTimeOffset signedAt)
	{
		var algorithm = tenantId is not null && _options.TenantAlgorithms.TryGetValue(tenantId, out var tenantAlgorithm)
			? tenantAlgorithm
			: _options.DefaultAlgorithm;

		return new SigningContext
		{
			Algorithm = algorithm,
			IncludeTimestamp = true,
			SignedAt = signedAt,
			Format = SignatureFormat.Base64,
			TenantId = string.IsNullOrEmpty(tenantId) ? null : tenantId,
			KeyId = _options.DefaultKeyId,
		};
	}

	// Source-generated logging methods
	[LoggerMessage(SecurityEventId.SigningMiddlewareInvalidSignature, LogLevel.Warning, "Invalid signature for message {MessageType} from tenant {TenantId}")]
	private partial void LogInvalidSignature(string messageType, string tenantId);

	[LoggerMessage(SecurityEventId.SigningMiddlewareOperationFailed, LogLevel.Error, "Signing operation failed for message {MessageType}")]
	private partial void LogSigningOperationFailed(Exception ex, string messageType);

	[LoggerMessage(SecurityEventId.SigningMiddlewareMessageSigned, LogLevel.Debug, "Signed message {MessageType} with algorithm {Algorithm}")]
	private partial void LogMessageSigned(string messageType, SigningAlgorithm algorithm);

	[LoggerMessage(SecurityEventId.SigningMiddlewareNoSignatureFound, LogLevel.Warning, "No signature found for message {MessageType}")]
	private partial void LogNoSignatureFound(string messageType);

	[LoggerMessage(SecurityEventId.SigningMiddlewareSignatureVerified, LogLevel.Debug, "Successfully verified signature for message {MessageType}")]
	private partial void LogSignatureVerified(string messageType);

	[LoggerMessage(SecurityEventId.SigningMiddlewareSignatureVerificationFailed, LogLevel.Warning, "Signature verification failed for message {MessageType}")]
	private partial void LogSignatureVerificationFailed(string messageType);

	[LoggerMessage(SecurityEventId.SigningMiddlewareReplayRejected, LogLevel.Warning, "Signature for message {MessageType} was already accepted by this process; the duplicate was not handled")]
	private partial void LogReplayRejected(string messageType);

	[LoggerMessage(SecurityEventId.SigningMiddlewareClaimOverrun, LogLevel.Warning, "Message {MessageType} was handled successfully after its replay-claim lease lapsed and another copy had taken the claim; it was handled more than once. Raise ReplayClaimLease above the handler's duration")]
	private partial void LogClaimOverrunByHandler(string messageType);

	[LoggerMessage(SecurityEventId.SigningMiddlewareClaimInFlight, LogLevel.Information, "Signature for message {MessageType} is claimed by a copy still being handled; this copy was answered as in flight")]
	private partial void LogClaimInFlight(string messageType);

	[LoggerMessage(SecurityEventId.SigningMiddlewareSignatureOutsideWindow, LogLevel.Warning, "Signature for message {MessageType} is {SkewSeconds} seconds from now, outside the accepted window")]
	private partial void LogSignatureOutsideWindow(string messageType, double skewSeconds);
}
