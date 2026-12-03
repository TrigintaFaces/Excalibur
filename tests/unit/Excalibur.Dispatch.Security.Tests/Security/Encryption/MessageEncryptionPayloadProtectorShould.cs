// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Security;

namespace Excalibur.Dispatch.Security.Tests.Security.Encryption;

/// <summary>
/// A body handed to a transport sender directly is encrypted by the same rule the middleware applies: a sensitive
/// message type always, an ordinary one only when EncryptByDefault is set and the type is not excluded.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Security")]
public sealed class MessageEncryptionPayloadProtectorShould
{
	private readonly IMessageEncryptionService _service = A.Fake<IMessageEncryptionService>();

	public MessageEncryptionPayloadProtectorShould()
	{
		MessageTypeRegistry.RegisterType<SensitiveProbe>();
		MessageTypeRegistry.RegisterType<OrdinaryProbe>();
		_ = A.CallTo(() => _service.EncryptMessageAsync(A<byte[]>._, A<EncryptionContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new byte[] { 9, 9, 9 }));
	}

	[Theory]
	[InlineData(false, "tests.protector.sensitive", true)]
	[InlineData(false, "tests.protector.ordinary", false)]
	[InlineData(true, "tests.protector.ordinary", true)]
	[InlineData(true, "OrdinaryProbe", false)]
	public async Task Encrypt_a_direct_send_by_the_middlewares_rule(bool encryptByDefault, string messageType, bool encrypted)
	{
		var options = new EncryptionOptions
		{
			EncryptByDefault = encryptByDefault,
			ExcludedMessageTypes = messageType == "OrdinaryProbe" ? new HashSet<string>(StringComparer.Ordinal) { "OrdinaryProbe" } : null,
		};
		var protector = new MessageEncryptionPayloadProtector(_service, Microsoft.Extensions.Options.Options.Create(options));

		var result = await protector.ProtectSendAsync(new byte[] { 1, 2, 3 }, messageType == "OrdinaryProbe" ? "tests.protector.ordinary" : messageType, CancellationToken.None);

		(result.Marker is not null).ShouldBe(encrypted);
		result.Payload.ToArray().ShouldBe(encrypted ? [9, 9, 9] : [1, 2, 3]);
	}

	[MessageName("tests.protector.sensitive")]
	private sealed record SensitiveProbe : IDispatchAction, ISensitiveMessage;

	[MessageName("tests.protector.ordinary")]
	private sealed record OrdinaryProbe : IDispatchAction;
}
