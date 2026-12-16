// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;

using Excalibur.Compliance;
using Excalibur.Compliance.Configuration;
using Excalibur.Compliance.CryptoShredding;
using Excalibur.Compliance.Encryption;
using Excalibur.Compliance.Encryption.Decorators;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.Tests.Encryption;

[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
[Trait("Pattern", "Decorator")]
public sealed class EncryptedEnvelopePublicRoutesShould
{
	private const string Body = "{\"Ciphertext\":\"cGF5bG9hZA==\",\"KeyId\":\"frame-key\",\"KeyVersion\":7,\"Algorithm\":0,\"Iv\":\"AAAAAAAAAAAAAAAA\",\"FormatVersion\":2}";
	private static readonly byte[] Plaintext = "payload"u8.ToArray();

	[Theory]
	[InlineData("Inbox")]
	[InlineData("Outbox")]
	[InlineData("Decryption")]
	[InlineData("ReEncryption")]
	[InlineData("Subject")]
	public async Task RefuseMalformedAndUnknownFramesBeforeProviderAccess(string route)
	{
		byte[][] refused =
		[
			"EXCR"u8.ToArray(),
			[69, 88, 67, 82, 0],
			[69, 88, 67, 82, 0, 1],
			[69, 88, 67, 82, 0, 2, .. Encoding.UTF8.GetBytes(Body)],
			[69, 88, 67, 82, 0, 255, 123],
		];
		foreach (var frame in refused)
		{
			var harness = new Harness();
			await Should.ThrowAsync<EncryptionException>(() => harness.ReadAsync(route, frame));
			harness.DecryptCalls.ShouldBe(0);
			harness.EncryptCalls.ShouldBe(0);
			harness.ResolutionCalls.ShouldBe(0);
			harness.Fields.DecryptCalls.ShouldBe(0);
		}
	}

	[Theory]
	[InlineData("Inbox")]
	[InlineData("Outbox")]
	[InlineData("Decryption")]
	[InlineData("ReEncryption")]
	[InlineData("Subject")]
	public async Task ReadLiteralLegacyAndCurrentFrames(string route)
	{
		// These fixtures are independent of the writer under test. Legacy whitespace is valid JSON.
		byte[][] frames =
		[
			[.. "EXCR \t\r\n"u8, .. Encoding.UTF8.GetBytes(Body)],
			[69, 88, 67, 82, 0, 1, .. Encoding.UTF8.GetBytes(Body)],
		];
		foreach (var frame in frames)
		{
			var harness = new Harness();
			(await harness.ReadAsync(route, frame)).ShouldBe(Plaintext);
			(harness.DecryptCalls + harness.Fields.DecryptCalls).ShouldBe(1);
		}
	}

	[Theory]
	[InlineData("Inbox")]
	[InlineData("Outbox")]
	[InlineData("ReEncryption")]
	[InlineData("Subject")]
	public async Task PersistTheVersionedFrameFromEachWriter(string route)
	{
		var harness = new Harness();
		var framed = await harness.WriteAsync(route);
		framed.Take(6).ShouldBe(new byte[] { 69, 88, 67, 82, 0, 1 });
		using var body = JsonDocument.Parse(framed.AsMemory(6));
		body.RootElement.GetProperty("Ciphertext").GetBytesFromBase64().ShouldBe(Plaintext);
		body.RootElement.GetProperty("KeyId").GetString().ShouldBe("frame-key");
		body.RootElement.GetProperty("KeyVersion").GetInt32().ShouldBe(8);
		body.RootElement.GetProperty("FormatVersion").GetInt32().ShouldBe(2);
		(harness.EncryptCalls + harness.Fields.EncryptCalls).ShouldBe(1);
	}

	[Fact]
	public async Task PreserveContinueOnErrorWithoutTreatingAnUnknownFrameAsPlaintext()
	{
		var harness = new Harness();
		var frame = new byte[] { 69, 88, 67, 82, 0, 9, 123 };
		var record = new EncryptedRecord { Payload = frame };
		var result = await harness.DecryptionService().DecryptEntityAsync(
			record, new DecryptionOptions { ContinueOnError = true }, CancellationToken.None);
		result.ShouldBeSameAs(record);
		result.Payload.ShouldBeSameAs(frame);
		harness.ResolutionCalls.ShouldBe(0);
		harness.DecryptCalls.ShouldBe(0);
		EncryptedData.IsFieldEncrypted(result.Payload).ShouldBeTrue();
	}

	private static EncryptedData Envelope(byte[] plaintext) => new()
	{
		Ciphertext = plaintext.ToArray(), KeyId = "frame-key", KeyVersion = 8,
		Algorithm = EncryptionAlgorithm.Aes256Gcm, Iv = new byte[12],
	};

	private static IOptions<EncryptionOptions> EncryptionOptions() => Options.Create(
		new EncryptionOptions { Mode = EncryptionMode.EncryptAndDecrypt, DefaultPurpose = "frame-test" });

	private sealed class Harness
	{
		private readonly IEncryptionProviderRegistry _registry = A.Fake<IEncryptionProviderRegistry>();
		private readonly IEncryptionProvider _provider = A.Fake<IEncryptionProvider>();

		public Harness()
		{
			A.CallTo(() => _registry.GetPrimary()).ReturnsLazily(() =>
			{
				ResolutionCalls++;
				return _provider;
			});
			A.CallTo(() => _registry.FindDecryptionProvider(A<EncryptedData>._)).ReturnsLazily(() =>
			{
				ResolutionCalls++;
				return _provider;
			});
			A.CallTo(() => _provider.DecryptAsync(A<EncryptedData>._, A<EncryptionContext>._, A<CancellationToken>._))
				.ReturnsLazily((EncryptedData envelope, EncryptionContext _, CancellationToken _) =>
				{
					DecryptCalls++;
					return Task.FromResult(envelope.Ciphertext.ToArray());
				});
			A.CallTo(() => _provider.EncryptAsync(A<byte[]>._, A<EncryptionContext>._, A<CancellationToken>._))
				.ReturnsLazily((byte[] plaintext, EncryptionContext _, CancellationToken _) =>
				{
					EncryptCalls++;
					return Task.FromResult(Envelope(plaintext));
				});
		}

		public int ResolutionCalls { get; private set; }
		public int EncryptCalls { get; private set; }
		public int DecryptCalls { get; private set; }
		public FieldEncryptor Fields { get; } = new();

		public EncryptionDecryptionService DecryptionService() => new(
			_registry, EncryptionOptions(), UntenantedContext.Instance,
			NullLogger<EncryptionDecryptionService>.Instance);

		public async Task<byte[]> ReadAsync(string route, byte[] frame)
		{
			switch (route)
			{
				case "Inbox":
					var inbox = A.Fake<IInboxStore>(options => options.Implements<IInboxStoreAdmin>());
					A.CallTo(() => inbox.GetEntryAsync("id", "handler", CancellationToken.None))
						.ReturnsLazily(() => new ValueTask<InboxEntry?>(new InboxEntry
						{
							MessageId = "id", HandlerType = "handler", MessageType = "message", Payload = frame,
						}));
					var entry = await new EncryptingInboxStoreDecorator(inbox, _registry, EncryptionOptions(), UntenantedContext.Instance)
						.GetEntryAsync("id", "handler", CancellationToken.None);
					return entry.ShouldNotBeNull().Payload;
				case "Outbox":
					var outbox = A.Fake<IOutboxStore>();
					A.CallTo(() => outbox.GetUnsentMessagesAsync(1, CancellationToken.None))
						.ReturnsLazily(() => new ValueTask<IEnumerable<OutboundMessage>>([Message(frame)]));
					var messages = await new EncryptingOutboxStoreDecorator(outbox, _registry, EncryptionOptions())
						.GetUnsentMessagesAsync(1, CancellationToken.None);
					return messages.Single().Payload;
				case "Decryption":
					return (await DecryptionService().DecryptEntityAsync(new EncryptedRecord { Payload = frame },
						new DecryptionOptions { ContinueOnError = false }, CancellationToken.None)).Payload;
				case "ReEncryption":
					var rewritten = await ReEncryptAsync(frame);
					EncryptedData.TryParse(rewritten, out var parsed).ShouldBeTrue();
					return parsed.ShouldNotBeNull().Ciphertext;
				case "Subject":
					var subject = new SubjectRecord { Email = EncryptedFieldBinding.StringEnvelopePrefix + Convert.ToBase64String(frame) };
					await new SubjectFieldCryptor(Fields).DecryptFieldsAsync(subject, TenantDefaults.DefaultTenantId, CancellationToken.None);
					return Encoding.UTF8.GetBytes(subject.Email);
				default:
					throw new ArgumentOutOfRangeException(nameof(route));
			}
		}

		public async Task<byte[]> WriteAsync(string route)
		{
			switch (route)
			{
				case "Inbox":
					byte[]? inboxFrame = null;
					var inbox = A.Fake<IInboxStore>(options => options.Implements<IInboxStoreAdmin>());
					A.CallTo(() => inbox.CreateEntryAsync("id", "handler", "message", A<byte[]>._,
						A<IDictionary<string, object>>._, CancellationToken.None))
						.ReturnsLazily((string id, string handler, string type, byte[] bytes, IDictionary<string, object> _, CancellationToken _) =>
						{
							inboxFrame = bytes.ToArray();
							return new ValueTask<InboxEntry>(new InboxEntry
							{
								MessageId = id, HandlerType = handler, MessageType = type, Payload = bytes,
							});
						});
					_ = await new EncryptingInboxStoreDecorator(inbox, _registry, EncryptionOptions(), UntenantedContext.Instance)
						.CreateEntryAsync("id", "handler", "message", Plaintext, new Dictionary<string, object>(), CancellationToken.None);
					return inboxFrame.ShouldNotBeNull();
				case "Outbox":
					byte[]? outboxFrame = null;
					var outbox = A.Fake<IOutboxStore>();
					A.CallTo(() => outbox.StageMessageAsync(A<OutboundMessage>._, CancellationToken.None))
						.Invokes((OutboundMessage message, CancellationToken _) => outboxFrame = message.Payload.ToArray());
					await new EncryptingOutboxStoreDecorator(outbox, _registry, EncryptionOptions())
						.StageMessageAsync(Message(Plaintext), CancellationToken.None);
					return outboxFrame.ShouldNotBeNull();
				case "ReEncryption":
					return await ReEncryptAsync([.. "EXCR"u8, .. Encoding.UTF8.GetBytes(Body)]);
				case "Subject":
					var subject = new SubjectRecord { Email = Encoding.UTF8.GetString(Plaintext) };
					await new SubjectFieldCryptor(Fields).EncryptFieldsAsync(subject, aggregateType: null, CancellationToken.None);
					subject.Email.ShouldStartWith(EncryptedFieldBinding.StringEnvelopePrefix);
					return Convert.FromBase64String(subject.Email[EncryptedFieldBinding.StringEnvelopePrefix.Length..]);
				default:
					throw new ArgumentOutOfRangeException(nameof(route));
			}
		}

		private async Task<byte[]> ReEncryptAsync(byte[] frame)
		{
			var record = new EncryptedRecord { Payload = frame };
			var result = await new ReEncryptionService(_registry, NullLogger<ReEncryptionService>.Instance)
				.ReEncryptAsync(record, new ReEncryptionContext
				{
					EncryptionContext = new EncryptionContext { TenantId = TenantDefaults.DefaultTenantId, Purpose = "frame-test" },
				}, CancellationToken.None);
			if (!result.Success)
			{
				// This API reports its failure rather than throwing; expose that exact exception to the common assertion.
				throw result.Exception.ShouldNotBeNull();
			}

			result.FieldsReEncrypted.ShouldBe(1);
			return record.Payload;
		}

		private static OutboundMessage Message(byte[] payload) => new()
		{
			Id = "id", MessageType = "message", Payload = payload,
		};
	}

	private sealed class FieldEncryptor : IFieldEncryptor
	{
		public int EncryptCalls { get; private set; }
		public int DecryptCalls { get; private set; }

		public ValueTask<EncryptedData> EncryptAsync(string subjectId, RetentionScope retentionScope,
			ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken)
		{
			EncryptCalls++;
			return ValueTask.FromResult(Envelope(plaintext.ToArray()));
		}

		public ValueTask<byte[]?> DecryptAsync(EncryptedData envelope, string expectedTenantId, CancellationToken cancellationToken)
		{
			DecryptCalls++;
			return ValueTask.FromResult<byte[]?>(envelope.Ciphertext.ToArray());
		}
	}

	private sealed class EncryptedRecord
	{
		[EncryptedField]
		public byte[] Payload { get; set; } = [];
	}

	private sealed class SubjectRecord
	{
		[DataSubjectId]
		public string SubjectId { get; set; } = "frame-subject";

		[PersonalData]
		public string Email { get; set; } = string.Empty;
	}
}
