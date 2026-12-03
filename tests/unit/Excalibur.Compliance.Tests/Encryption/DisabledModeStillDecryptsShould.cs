// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Compliance.Configuration;
using Excalibur.Compliance.Encryption;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Compliance.Tests.Encryption;

/// <summary>
/// Disabled stops encrypting writes. It does not make data written encrypted earlier unreadable: the bulk
/// decryption service still decrypts every envelope it recognises, so an export run after the switch hands
/// out plaintext rather than envelope bytes.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class DisabledModeStillDecryptsShould
{
	private static readonly byte[] Plaintext = "plaintext"u8.ToArray();

	[Fact]
	public async Task DecryptAnEncryptedEntity_WhenTheModeIsDisabled()
	{
		var sut = CreateService();

		var entity = await sut.DecryptEntityAsync(new EncryptedEntity { Secret = Envelope() }, new DecryptionOptions(), CancellationToken.None);

		entity.Secret.ShouldBe(Plaintext);
	}

	[Fact]
	public async Task DecryptEveryEncryptedItemInAStream_WhenTheModeIsDisabled()
	{
		var sut = CreateService();

		var results = new List<EncryptedEntity>();
		await foreach (var item in sut.DecryptAllAsync(Stream(new EncryptedEntity { Secret = Envelope() }), new DecryptionOptions(), CancellationToken.None))
		{
			results.Add(item);
		}

		results.ShouldHaveSingleItem().Secret.ShouldBe(Plaintext);
	}

	[Fact]
	public async Task LeavePlaintextUntouched_WhenTheModeIsDisabled()
	{
		var sut = CreateService();
		var plain = new byte[] { 7, 8, 9 };

		var entity = await sut.DecryptEntityAsync(new EncryptedEntity { Secret = plain }, new DecryptionOptions(), CancellationToken.None);

		entity.Secret.ShouldBe(plain);
	}

	private static EncryptionDecryptionService CreateService()
	{
		var provider = A.Fake<IEncryptionProvider>();
		_ = A.CallTo(() => provider.DecryptAsync(A<EncryptedData>._, A<EncryptionContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult(Plaintext.ToArray()));
		var registry = A.Fake<IEncryptionProviderRegistry>();
		_ = A.CallTo(() => registry.FindDecryptionProvider(A<EncryptedData>._)).Returns(provider);

		return new EncryptionDecryptionService(
			registry,
			Microsoft.Extensions.Options.Options.Create(new EncryptionOptions { Mode = EncryptionMode.Disabled }),
			global::Excalibur.Dispatch.UntenantedContext.Instance,
			NullLogger<EncryptionDecryptionService>.Instance);
	}

	private static async IAsyncEnumerable<EncryptedEntity> Stream(params EncryptedEntity[] items)
	{
		foreach (var item in items)
		{
			await Task.Yield();
			yield return item;
		}
	}

	private static byte[] Envelope()
	{
		var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new EncryptedData
		{
			Ciphertext = [1],
			Algorithm = EncryptionAlgorithm.Aes256Gcm,
			KeyId = "k",
			KeyVersion = 1,
			Iv = new byte[12],
		});
		var result = new byte[EncryptedData.MagicBytes.Length + json.Length];
		EncryptedData.MagicBytes.CopyTo(result.AsSpan());
		json.CopyTo(result, EncryptedData.MagicBytes.Length);
		return result;
	}

#pragma warning disable CA1034 // Nested types should not be visible — required for reflective property binding

	/// <summary>An entity with one encrypted field.</summary>
	public sealed class EncryptedEntity
	{
		[EncryptedField]
		public byte[]? Secret { get; set; }
	}

#pragma warning restore CA1034
}
