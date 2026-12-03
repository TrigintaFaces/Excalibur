// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport.Decorators;

/// <summary>
/// Decorates an <see cref="ITransportSubscriber"/> so that inbound CloudEvents are decoded before the
/// handler runs, giving the push path the same observable outcome as the pull path.
/// </summary>
/// <remarks>
/// The outcome is recorded exactly as <see cref="CloudEventDecodingTransportReceiver"/> records it: the
/// message is delivered in every case, carrying the decoded event, the decode failure, or neither. The
/// handler's settlement decision is returned to the inner subscriber untouched.
/// </remarks>
internal sealed class CloudEventDecodingTransportSubscriber : DelegatingTransportSubscriber
{
	private readonly ICloudEventDecoder<TransportReceivedMessage> _decoder;

	/// <summary>
	/// Initializes a new instance of the <see cref="CloudEventDecodingTransportSubscriber"/> class.
	/// </summary>
	/// <param name="innerSubscriber">The subscriber to decorate.</param>
	/// <param name="decoder">The decoder applied to each delivered message.</param>
	public CloudEventDecodingTransportSubscriber(
		ITransportSubscriber innerSubscriber,
		ICloudEventDecoder<TransportReceivedMessage> decoder)
		: base(innerSubscriber) =>
		_decoder = decoder ?? throw new ArgumentNullException(nameof(decoder));

	/// <inheritdoc />
	public override Task SubscribeAsync(
		Func<TransportReceivedMessage, CancellationToken, Task<MessageAction>> handler,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(handler);

		return base.SubscribeAsync(
			async (message, handlerCancellationToken) =>
			{
				await CloudEventDecodingTransportReceiver
					.AnnotateAsync(_decoder, message, handlerCancellationToken).ConfigureAwait(false);
				return await handler(message, handlerCancellationToken).ConfigureAwait(false);
			},
			cancellationToken);
	}
}
