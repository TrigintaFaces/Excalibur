// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Compliance.Encryption;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Compliance.Tests.Encryption;

/// <summary>
/// A same-provider key rotation keeps the key id and advances the version. The rotation sweep must rewrite a
/// field still under the old version, and must count only the fields it actually rewrote.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ReEncryptionReportsOnlyWhatItRewroteShould
{
	private const string KeyId = "orders-key";

	private readonly IEncryptionProviderRegistry _registry = A.Fake<IEncryptionProviderRegistry>();
	private readonly IEncryptionProvider _provider = A.Fake<IEncryptionProvider>();

	public ReEncryptionReportsOnlyWhatItRewroteShould()
	{
		A.CallTo(() => _registry.GetPrimary()).Returns(_provider);
		A.CallTo(() => _registry.FindDecryptionProvider(A<EncryptedData>._)).Returns(_provider);
		A.CallTo(() => _provider.DecryptAsync(A<EncryptedData>._, A<EncryptionContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new byte[] { 42 }));
	}

	/// <summary>
	/// SAFETY. A field under version 1 of a key whose active version is 2 is rewritten under version 2 —
	/// not left as version-1 ciphertext and reported re-encrypted.
	/// </summary>
	[Fact]
	public async Task Rewrite_a_field_still_under_the_previous_key_version()
	{
		ActiveVersionIs(2);
		var entity = new EntityWithByteArrayEncryptedField { SecretData = Frame(Envelope(version: 1)) };

		var result = await Sut().ReEncryptAsync(entity, Context(), CancellationToken.None);

		result.Success.ShouldBeTrue();
		result.FieldsReEncrypted.ShouldBe(1);
		Read(entity.SecretData!).KeyVersion.ShouldBe(
			2, "the stored field must be the version-2 ciphertext, or destroying version 1 strands it");
	}

	/// <summary>
	/// LIVENESS of the count. A field already under the active version is left byte-for-byte as it was and
	/// is not counted.
	/// </summary>
	[Fact]
	public async Task Leave_a_current_field_untouched_and_uncounted()
	{
		ActiveVersionIs(1);
		var original = Frame(Envelope(version: 1));
		var entity = new EntityWithByteArrayEncryptedField { SecretData = original };

		var result = await Sut().ReEncryptAsync(entity, Context(), CancellationToken.None);

		result.Success.ShouldBeTrue();
		result.FieldsReEncrypted.ShouldBe(0, "nothing was rewritten, so nothing may be reported re-encrypted");
		entity.SecretData.ShouldBe(original);
	}

	private void ActiveVersionIs(int version) =>
		A.CallTo(() => _provider.EncryptAsync(A<byte[]>._, A<EncryptionContext>._, A<CancellationToken>._))
			.ReturnsLazily(() => Task.FromResult(Envelope(version)));

	private ReEncryptionService Sut() => new(_registry, NullLogger<ReEncryptionService>.Instance);

	private static ReEncryptionContext Context() => new()
	{
		EncryptionContext = new EncryptionContext { TenantId = "tenant-a" },
	};

	private static EncryptedData Envelope(int version) => new()
	{
		Ciphertext = [(byte)version, 1, 2, 3],
		KeyId = KeyId,
		KeyVersion = version,
		KeyGeneration = "generation-1",
		Algorithm = EncryptionAlgorithm.Aes256Gcm,
		Iv = [11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22],
		AuthTag = [(byte)version, 9, 9, 9],
		TenantId = "tenant-a",
	};

	private static byte[] Frame(EncryptedData data)
	{
		var json = JsonSerializer.SerializeToUtf8Bytes(data, EncryptionJsonContext.Default.EncryptedData);
		var framed = new byte[EncryptedData.MagicBytes.Length + json.Length];
		EncryptedData.MagicBytes.CopyTo(framed);
		json.CopyTo(framed.AsSpan(EncryptedData.MagicBytes.Length));
		return framed;
	}

	private static EncryptedData Read(byte[] framed) =>
		JsonSerializer.Deserialize(EncryptedData.UnwrapEnvelope(framed), EncryptionJsonContext.Default.EncryptedData)!;
}
