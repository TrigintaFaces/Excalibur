// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Routing;
using Excalibur.Security;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Tests.Security;

/// <summary>
/// Locks the in-flight guarantee for messages that must be encrypted: they never leave the process, and
/// are never accepted from outside it, as plaintext.
/// </summary>
/// <remarks>
/// The dispatch pipeline hands a transport the message object, and the transport serializes that object
/// for the wire. A middleware cannot change those bytes, so the only honest behaviours are to refuse the
/// send or to let it through in clear. Before the fix it let it through and stored ciphertext in a context
/// item no transport reads, so the consumer believed the message was encrypted.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Security")]
public sealed class SensitiveMessageInFlightShould
{
	private int _reachedNext;

	[Fact]
	public async Task SendASensitiveMessageToATransportMarkedForBodyEncryption()
	{
		var context = RoutedToATransport(new ProtectorProvider(new NoopProtector()));

		var result = await Create().InvokeAsync(new SensitiveProbe(), context, Next, CancellationToken.None);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		_reachedNext.ShouldBe(1);
		context.Items["transport.protect-payload"].ShouldBe(true, "the transport encrypts the body it serializes");
	}

	/// <summary>
	/// Encryption is required and the services yield nothing that is a protector — none registered, a substituted
	/// registration of another type, or no services at all: the body would leave in plaintext, so the send is refused.
	/// </summary>
	[Theory]
	[InlineData("none")]
	[InlineData("wrong-type")]
	[InlineData("no-services")]
	public async Task RefuseToSendASensitiveMessageWhenNoProtectorCanEncryptIt(string services)
	{
		var context = RoutedToATransport(services switch
		{
			"none" => new ProtectorProvider(null),
			"wrong-type" => new ProtectorProvider(new object()),
			_ => null,
		});

		var result = await Create().InvokeAsync(new SensitiveProbe(), context, Next, CancellationToken.None);

		result.Succeeded.ShouldBeFalse();
		_reachedNext.ShouldBe(0, "a sensitive message must not reach the transport when nothing will encrypt it");
	}

	[Fact]
	public async Task AcceptASensitiveMessageWhoseBodyWasDecryptedOnReceipt()
	{
		var context = new MessageContext();
		context.SetMessageDirection(MessageDirection.Inbound);
		context.Items["transport.payload-protected"] = "1";

		var result = await Create().InvokeAsync(new SensitiveProbe(), context, Next, CancellationToken.None);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		_reachedNext.ShouldBe(1);
	}

	[Fact]
	public async Task RefuseASensitiveMessageReceivedInPlaintext()
	{
		var context = new MessageContext();
		context.SetMessageDirection(MessageDirection.Inbound);

		var result = await Create().InvokeAsync(new SensitiveProbe(), context, Next, CancellationToken.None);

		_reachedNext.ShouldBe(0, "a sensitive message that arrived in plaintext must not reach its handler");
		result.Succeeded.ShouldBeFalse();
	}

	private static MessageContext RoutedToATransport(IServiceProvider? services)
	{
		var context = new MessageContext();
		if (services is not null)
		{
			context.RequestServices = services;
		}

		context.GetOrCreateRoutingFeature().RoutingDecision = RoutingDecision.Success("rabbitmq", ["rabbitmq"]);
		return context;
	}

	// Answers the protector service with whatever it was given, including an object of the wrong type.
	private sealed class ProtectorProvider(object? protector) : IServiceProvider
	{
		public object? GetService(Type serviceType) =>
			serviceType == typeof(Excalibur.Dispatch.Transport.ITransportPayloadProtector) ? protector : null;
	}

	private sealed class NoopProtector : Excalibur.Dispatch.Transport.ITransportPayloadProtector
	{
		public ValueTask<Excalibur.Dispatch.Transport.ProtectedTransportPayload> ProtectAsync(
			ReadOnlyMemory<byte> payload, IMessageContext context, CancellationToken cancellationToken) =>
			ValueTask.FromResult(new Excalibur.Dispatch.Transport.ProtectedTransportPayload(payload, Marker: null));

		public ValueTask<Excalibur.Dispatch.Transport.ProtectedTransportPayload> ProtectSendAsync(
			ReadOnlyMemory<byte> payload, string? messageType, CancellationToken cancellationToken) =>
			ValueTask.FromResult(new Excalibur.Dispatch.Transport.ProtectedTransportPayload(payload, Marker: null));

		public ValueTask<ReadOnlyMemory<byte>> UnprotectAsync(
			ReadOnlyMemory<byte> payload, string marker, string? tenantId, CancellationToken cancellationToken) =>
			ValueTask.FromResult(payload);
	}

	[Fact]
	public async Task AcceptAPlaintextSensitiveMessageWhenTheHostAllowsIt()
	{
		var context = new MessageContext();
		context.SetMessageDirection(MessageDirection.Inbound);

		var result = await Create(static o => o.AllowPlaintextSensitiveInbound = true)
			.InvokeAsync(new SensitiveProbe(), context, Next, CancellationToken.None);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		_reachedNext.ShouldBe(1);
	}

	[Fact]
	public async Task HandleASensitiveMessageDispatchedLocally()
	{
		var result = await Create().InvokeAsync(new SensitiveProbe(), new MessageContext(), Next, CancellationToken.None);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		_reachedNext.ShouldBe(1, "nothing leaves the process on a local dispatch, so there is nothing to refuse");
	}

	[Fact]
	public async Task SendAnOrdinaryMessageWhenOnlySensitiveMessagesMustBeEncrypted()
	{
		var context = new MessageContext();
		context.GetOrCreateRoutingFeature().RoutingDecision = RoutingDecision.Success("rabbitmq", ["rabbitmq"]);

		var result = await Create(static o => o.EncryptByDefault = false)
			.InvokeAsync(new OrdinaryProbe(), context, Next, CancellationToken.None);

		result.Succeeded.ShouldBeTrue(result.ErrorMessage);
		_reachedNext.ShouldBe(1);
	}

	private MessageEncryptionMiddleware Create(Action<EncryptionOptions>? configure = null)
	{
		var options = new EncryptionOptions();
		configure?.Invoke(options);
		return new MessageEncryptionMiddleware(
			A.Fake<IMessageEncryptionService>(),
			Options.Create(options),
			NullLogger<MessageEncryptionMiddleware>.Instance);
	}

	private ValueTask<IMessageResult> Next(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
	{
		_reachedNext++;
		return new ValueTask<IMessageResult>(MessageResult.Success());
	}

	internal sealed class SensitiveProbe : IDispatchAction, ISensitiveMessage
	{
		public string? Secret { get; set; } = "4111-1111-1111-1111";
	}

	internal sealed class OrdinaryProbe : IDispatchAction
	{
		public string? Value { get; set; } = "x";
	}
}
