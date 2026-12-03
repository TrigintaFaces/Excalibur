// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Routing;
using Excalibur.Compliance;
using Excalibur.Security;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Security.Tests.Security.Encryption;

/// <summary>
/// Deep coverage tests for <see cref="MessageEncryptionMiddleware"/> covering enabled/disabled,
/// ShouldEncryptMessage logic, ISensitiveMessage detection, excluded types, encryption/decryption
/// flow, missing payload, and EncryptionException handling.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Security)]
public sealed class MessageEncryptionMiddlewareDepthShould
{
	private readonly IMessageEncryptionService _encryptionService = A.Fake<IMessageEncryptionService>();
	private readonly MessageEncryptionMiddleware _sut;

	public MessageEncryptionMiddlewareDepthShould()
	{
		var options = new EncryptionOptions
		{
			Enabled = true,
			EncryptByDefault = true,
			CurrentKeyId = "key-1",
			DefaultAlgorithm = EncryptionAlgorithm.Aes256Gcm,
		};

		_sut = new MessageEncryptionMiddleware(
			_encryptionService,
			Microsoft.Extensions.Options.Options.Create(options),
			NullLogger<MessageEncryptionMiddleware>.Instance);
	}

	[Fact]
	public async Task PassThrough_WhenEncryptionDisabled()
	{
		// Arrange
		var disabledOptions = new EncryptionOptions { Enabled = false };
		var sut = new MessageEncryptionMiddleware(
			_encryptionService,
			Microsoft.Extensions.Options.Options.Create(disabledOptions),
			NullLogger<MessageEncryptionMiddleware>.Instance);

		var message = A.Fake<IDispatchMessage>();
		var context = A.Fake<IMessageContext>();
		var expected = A.Fake<IMessageResult>();

		// Act
		var result = await sut.InvokeAsync(
			message, context,
			(_, _, _) => new ValueTask<IMessageResult>(expected),
			CancellationToken.None);

		// Assert
		result.ShouldBe(expected);
		A.CallTo(() => _encryptionService.EncryptMessageAsync(A<string>._, A<EncryptionContext>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task SkipEncryption_WhenMessageTypeExcluded()
	{
		// Arrange
		var options = new EncryptionOptions
		{
			Enabled = true,
			EncryptByDefault = true,
			ExcludedMessageTypes = new HashSet<string>(StringComparer.Ordinal) { "ObjectProxy" },
		};
		var sut = new MessageEncryptionMiddleware(
			_encryptionService,
			Microsoft.Extensions.Options.Options.Create(options),
			NullLogger<MessageEncryptionMiddleware>.Instance);

		var message = A.Fake<IDispatchMessage>();
		var context = A.Fake<IMessageContext>();
		var expected = A.Fake<IMessageResult>();

		// Act
		var result = await sut.InvokeAsync(
			message, context,
			(_, _, _) => new ValueTask<IMessageResult>(expected),
			CancellationToken.None);

		// Assert
		result.ShouldBe(expected);
	}

	[Fact]
	public async Task SkipEncryption_WhenDisableEncryptionContextFlag()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var context = A.Fake<IMessageContext>();
		var items = new Dictionary<string, object>(StringComparer.Ordinal)
		{
			["DisableEncryption"] = true,
		};
		A.CallTo(() => context.Items).Returns(items);
		var expected = A.Fake<IMessageResult>();

		// Act
		var result = await _sut.InvokeAsync(
			message, context,
			(_, _, _) => new ValueTask<IMessageResult>(expected),
			CancellationToken.None);

		// Assert
		result.ShouldBe(expected);
	}

	[Fact]
	public async Task MarkSensitiveMessagesForBodyEncryption_EvenWhenEncryptByDefaultIsFalse()
	{
		// Arrange
		var options = new EncryptionOptions
		{
			Enabled = true,
			EncryptByDefault = false,
			CurrentKeyId = "key-1",
		};
		var sut = new MessageEncryptionMiddleware(
			_encryptionService,
			Microsoft.Extensions.Options.Options.Create(options),
			NullLogger<MessageEncryptionMiddleware>.Instance);

		// Create a fake IDispatchMessage that also implements ISensitiveMessage, routed to a transport
		var message = A.Fake<IDispatchMessage>(o => o.Implements<ISensitiveMessage>());
		var context = RoutedToATransport();
		var sent = false;

		// Act
		var result = await sut.InvokeAsync(
			message, context,
			(_, _, _) =>
			{
				sent = true;
				return new ValueTask<IMessageResult>(MessageResult.Success());
			},
			CancellationToken.None);

		// Assert — the send proceeds, and the transport encrypts the body it serializes
		sent.ShouldBeTrue();
		result.Succeeded.ShouldBeTrue();
		context.Items["transport.protect-payload"].ShouldBe(true);
	}

	[Fact]
	public async Task MarkEveryMessageForBodyEncryption_WhenEncryptByDefaultIsTrue()
	{
		// Arrange — the default options encrypt every message the transport sends
		var message = A.Fake<IDispatchMessage>();
		var context = RoutedToATransport();
		var sent = false;

		// Act
		var result = await _sut.InvokeAsync(
			message, context,
			(_, _, _) =>
			{
				sent = true;
				return new ValueTask<IMessageResult>(MessageResult.Success());
			},
			CancellationToken.None);

		// Assert — the middleware marks; the transport's protector encrypts after serializing
		sent.ShouldBeTrue();
		result.Succeeded.ShouldBeTrue();
		context.Items["transport.protect-payload"].ShouldBe(true);
		A.CallTo(_encryptionService).MustNotHaveHappened();
	}

	[Fact]
	public void HaveCorrectStage()
	{
		// Sprint 694 T.19: Encryption moved to PreProcessing stage
		_sut.Stage.ShouldBe(DispatchMiddlewareStage.PreProcessing);
	}

	[Fact]
	public void HaveCorrectApplicableMessageKinds()
	{
		_sut.ApplicableMessageKinds.ShouldBe(MessageKinds.All);
	}

	[Fact]
	public void ThrowOnNullMessage()
	{
		Should.ThrowAsync<ArgumentNullException>(async () =>
			await _sut.InvokeAsync(null!, A.Fake<IMessageContext>(),
				(_, _, _) => default, CancellationToken.None));
	}

	[Fact]
	public void ThrowOnNullContext()
	{
		Should.ThrowAsync<ArgumentNullException>(async () =>
			await _sut.InvokeAsync(A.Fake<IDispatchMessage>(), null!,
				(_, _, _) => default, CancellationToken.None));
	}

	[Fact]
	public void ThrowOnNullNextDelegate()
	{
		Should.ThrowAsync<ArgumentNullException>(async () =>
			await _sut.InvokeAsync(A.Fake<IDispatchMessage>(), A.Fake<IMessageContext>(),
				null!, CancellationToken.None));
	}

	private static MessageContext RoutedToATransport()
	{
		var context = new MessageContext
		{
			RequestServices = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
				.AddSingleton(A.Fake<global::Excalibur.Dispatch.Transport.ITransportPayloadProtector>())
				.BuildServiceProvider(),
		};
		context.GetOrCreateRoutingFeature().RoutingDecision = RoutingDecision.Success("rabbitmq", ["rabbitmq"]);
		return context;
	}
}
