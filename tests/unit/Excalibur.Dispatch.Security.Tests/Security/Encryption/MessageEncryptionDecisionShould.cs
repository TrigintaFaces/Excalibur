// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Routing;
using Excalibur.Security;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Security.Tests.Security.Encryption;

/// <summary>
/// Which messages must be encrypted, decided the same way on both paths (the pipeline middleware and a direct
/// send): implementing <see cref="ISensitiveMessage"/> is sufficient on its own, and every opt-out is an opt-out
/// of the DEFAULT only.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Security")]
public sealed class MessageEncryptionDecisionShould
{
	public enum Excluded { No, BySimpleName, ByFullName }

	/// <summary>
	/// SAFETY rows (a sensitive message is marked whatever else is configured) and LIVENESS rows (an ordinary
	/// message can still be opted out). RED input for the sensitive rows: consulting the exclusion list or the
	/// per-message flag before the marker, which sends a message its author marked sensitive in plaintext.
	/// </summary>
	[Theory]
	[InlineData(true, Excluded.No, false, true, true)]
	[InlineData(true, Excluded.BySimpleName, false, true, true)]
	[InlineData(true, Excluded.ByFullName, false, true, true)]
	[InlineData(true, Excluded.No, true, true, true)]
	[InlineData(true, Excluded.BySimpleName, true, false, true)]
	[InlineData(false, Excluded.No, false, true, true)]
	[InlineData(false, Excluded.BySimpleName, false, true, false)]
	[InlineData(false, Excluded.ByFullName, false, true, false)]
	[InlineData(false, Excluded.No, true, true, false)]
	[InlineData(false, Excluded.No, false, false, false)]
	public async Task MarkForEncryptionInThePipeline(bool sensitive, Excluded excluded, bool disabledForThisMessage, bool encryptByDefault, bool expected)
	{
		IDispatchMessage message = sensitive ? new SensitiveOrder() : new OrdinaryOrder();
		var middleware = new MessageEncryptionMiddleware(A.Fake<IMessageEncryptionService>(),
			Microsoft.Extensions.Options.Options.Create(Options(message.GetType(), excluded, encryptByDefault)),
			NullLogger<MessageEncryptionMiddleware>.Instance);
		var context = RoutedToATransport();
		if (disabledForThisMessage)
		{
			context.Items["DisableEncryption"] = true;
		}

		var result = await middleware.InvokeAsync(message, context,
			static (_, _, _) => new ValueTask<IMessageResult>(MessageResult.Success()), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		context.Items.ContainsKey("transport.protect-payload").ShouldBe(expected);
	}

	/// <summary>The direct-send path gives the same answers, including an exclusion written as a full name.</summary>
	[Theory]
	[InlineData(true, Excluded.BySimpleName, true)]
	[InlineData(true, Excluded.ByFullName, true)]
	[InlineData(false, Excluded.No, true)]
	[InlineData(false, Excluded.BySimpleName, false)]
	[InlineData(false, Excluded.ByFullName, false)]
	public async Task EncryptADirectSendByTheSameRule(bool sensitive, Excluded excluded, bool expected)
	{
		MessageTypeRegistry.RegisterType<SensitiveOrder>();
		MessageTypeRegistry.RegisterType<OrdinaryOrder>();
		var service = A.Fake<IMessageEncryptionService>();
		_ = A.CallTo(() => service.EncryptMessageAsync(A<byte[]>._, A<EncryptionContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new byte[] { 9 }));
		var type = sensitive ? typeof(SensitiveOrder) : typeof(OrdinaryOrder);
		var protector = new MessageEncryptionPayloadProtector(service,
			Microsoft.Extensions.Options.Options.Create(Options(type, excluded, encryptByDefault: true)));

		var result = await protector.ProtectSendAsync(new byte[] { 1 },
			sensitive ? "tests.decision.sensitive" : "tests.decision.ordinary", CancellationToken.None);

		(result.Marker is not null).ShouldBe(expected);
	}

	private static EncryptionOptions Options(Type type, Excluded excluded, bool encryptByDefault) => new()
	{
		Enabled = true,
		EncryptByDefault = encryptByDefault,
		CurrentKeyId = "key-1",
		ExcludedMessageTypes = excluded switch
		{
			Excluded.BySimpleName => new HashSet<string>(StringComparer.Ordinal) { type.Name },
			Excluded.ByFullName => new HashSet<string>(StringComparer.Ordinal) { type.FullName! },
			_ => null,
		},
	};

	private static MessageContext RoutedToATransport()
	{
		var context = new MessageContext
		{
			RequestServices = new ServiceCollection()
				.AddSingleton(A.Fake<global::Excalibur.Dispatch.Transport.ITransportPayloadProtector>())
				.BuildServiceProvider(),
		};
		context.GetOrCreateRoutingFeature().RoutingDecision = RoutingDecision.Success("rabbitmq", ["rabbitmq"]);
		return context;
	}

	[MessageName("tests.decision.sensitive")]
	private sealed record SensitiveOrder : IDispatchAction, ISensitiveMessage;

	[MessageName("tests.decision.ordinary")]
	private sealed record OrdinaryOrder : IDispatchAction;
}
