// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security;
using System.Security.Cryptography;

using Excalibur.Compliance;
using Excalibur.Compliance.Encryption;
using Excalibur.Data.ElasticSearch.Security;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.ElasticSearch.Tests.ElasticSearch.Security.Encryption;

/// <summary>
/// Binds <see cref="EncryptedFieldResult"/> to the key path a cloud KMS or an HSM can actually serve: one
/// that wraps a locally generated data key and never exports key bytes.
/// </summary>
/// <remarks>
/// <para>
/// THE FIXTURE IS THE WHOLE ARM. The sibling suites drive a key service that exports raw key material, and
/// on such a service a result which drops its wrapped data key round-trips perfectly -- the reader simply
/// asks the service for the bytes again. A material-exporting fixture therefore only ever constructs the
/// state in which the correct and the defective result agree, which is why the defect this file detects
/// shipped under a green suite.
/// </para>
/// <para>
/// <see cref="WrapOnlyKeyService"/> implements <see cref="IKeyWrappingProvider"/> and deliberately does NOT
/// implement the internal key-material interface. That omission is what makes it a faithful stand-in: on
/// such a deployment the data key exists in exactly one place after the write, which is the result the
/// caller persists, so a result that does not carry it is a write the consumer can never read.
/// </para>
/// <para>
/// The failure ordering is why this is worth arms of its own. The write succeeds and says so; the loss is
/// discovered at the read, by which time the plaintext is gone.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Security")]
[Trait("Feature", "Encryption")]
public sealed class AFieldSealedByAWrappingOnlyKeyServiceShould
{
	private const string FieldName = "ssn";
	private const string PlainText = "123-45-6789";

	// The key that never leaves the service. Static on purpose: two encryptor instances pointed at the same
	// key service is the restart case, and reading a stored document after a restart is the whole point.
	private static readonly byte[] ServiceHeldKey = Convert.FromHexString(
		"00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff");

	[Fact]
	public async Task Be_readable_again_by_the_same_encryptor()
	{
		using var keyService = new WrapOnlyKeyService();
		using var sut = Build(keyService);

		var encrypted = await sut.EncryptFieldAsync(
			FieldName, PlainText, ElasticSearchDataClassification.Confidential, CancellationToken.None);
		var decrypted = await sut.DecryptFieldAsync(FieldName, encrypted, CancellationToken.None);

		_ = decrypted.ShouldNotBeNull();
		decrypted.ToString().ShouldBe(PlainText);
	}

	[Fact]
	public async Task Be_readable_again_by_a_fresh_encryptor_over_the_same_key_service()
	{
		// The arm that matters. A data key held only in the writing process's memory satisfies the arm above
		// and loses the field on the next deployment. A FRESH key service as well as a fresh encryptor: the
		// stored result is the only thing that crosses the boundary.
		using var writerKeyService = new WrapOnlyKeyService();
		using var writer = Build(writerKeyService);
		var encrypted = await writer.EncryptFieldAsync(
			FieldName, PlainText, ElasticSearchDataClassification.Confidential, CancellationToken.None);

		using var readerKeyService = new WrapOnlyKeyService();
		using var reader = Build(readerKeyService);
		var decrypted = await reader.DecryptFieldAsync(FieldName, encrypted, CancellationToken.None);

		_ = decrypted.ShouldNotBeNull();
		decrypted.ToString().ShouldBe(PlainText);
	}

	[Fact]
	public async Task Carry_the_wrapping_key_identity_so_the_unwrap_resolves_the_version_that_wrapped()
	{
		// The identity is a separate field from the blob and is separately droppable. The provider contract
		// branches on its presence, so a result that carried the blob and lost the identity would unwrap
		// against whichever key version is current at read time rather than the one that wrapped.
		using var writerKeyService = new WrapOnlyKeyService();
		using var writer = Build(writerKeyService);
		var encrypted = await writer.EncryptFieldAsync(
			FieldName, PlainText, ElasticSearchDataClassification.Confidential, CancellationToken.None);

		using var readerKeyService = new WrapOnlyKeyService();
		using var reader = Build(readerKeyService);
		_ = await reader.DecryptFieldAsync(FieldName, encrypted, CancellationToken.None);

		readerKeyService.LastWrappedKeyIdObservedOnUnwrap.ShouldBe("elasticsearch-encryption-confidential");
		readerKeyService.LastAlgorithmObservedOnUnwrap.ShouldBe("test-aes-gcm");
	}

	[Fact]
	public async Task Still_validate_its_integrity_without_the_plaintext_on_a_wrapping_only_service()
	{
		// ValidateIntegrityAsync rebuilds the same envelope by a second route. Without this arm one route
		// could carry the wrapped key and the other silently not, and the maintenance seam would report a
		// readable field as corrupt.
		using var writerKeyService = new WrapOnlyKeyService();
		using var writer = Build(writerKeyService);
		var encrypted = await writer.EncryptFieldAsync(
			FieldName, PlainText, ElasticSearchDataClassification.Confidential, CancellationToken.None);

		using var readerKeyService = new WrapOnlyKeyService();
		using var reader = Build(readerKeyService);

		(await reader.ValidateIntegrityAsync(FieldName, encrypted, CancellationToken.None)).ShouldBeTrue();
	}

	[Fact]
	public async Task Record_no_wrapped_key_when_the_key_service_exports_material()
	{
		// The liveness twin for the absent case. Without it, an implementation that demanded a wrapped key
		// unconditionally would satisfy every arm above and break every deployment driving a key service
		// that exports raw key material.
		using var sut = FieldEncryptorTestFactory.Create(new EncryptionOptions
		{
			KeyManagement = new KeyManagementOptions { KeyRotationInterval = TimeSpan.Zero },
		});

		var encrypted = await sut.EncryptFieldAsync(
			FieldName, PlainText, ElasticSearchDataClassification.Confidential, CancellationToken.None);

		encrypted.WrappedKey.ShouldBeNull();

		var decrypted = await sut.DecryptFieldAsync(FieldName, encrypted, CancellationToken.None);
		_ = decrypted.ShouldNotBeNull();
		decrypted.ToString().ShouldBe(PlainText);
	}

	private static FieldEncryptor Build(IKeyManagementProvider keyService) =>
		new(
			keyService,
			new SingleProviderEncryptionRegistry(
				new AesGcmEncryptionProvider(keyService, NullLogger<AesGcmEncryptionProvider>.Instance)),
			Microsoft.Extensions.Options.Options.Create(new EncryptionOptions
			{
				KeyManagement = new KeyManagementOptions { KeyRotationInterval = TimeSpan.Zero },
			}),
			NullLogger<FieldEncryptor>.Instance);

	/// <summary>
	/// A key service that wraps and never exports, as a cloud KMS or an HSM does.
	/// </summary>
	private sealed class WrapOnlyKeyService : IKeyManagementProvider, IKeyWrappingProvider, IDisposable
	{
		private const int NonceBytes = 12;
		private const int TagBytes = 16;

		public string? LastWrappedKeyIdObservedOnUnwrap { get; private set; }

		public string? LastAlgorithmObservedOnUnwrap { get; private set; }

		public Task<KeyMetadata?> GetKeyAsync(string keyId, CancellationToken cancellationToken) =>
			Task.FromResult<KeyMetadata?>(Metadata(keyId));

		public Task<KeyMetadata?> GetKeyVersionAsync(string keyId, int version, CancellationToken cancellationToken) =>
			Task.FromResult<KeyMetadata?>(Metadata(keyId));

		public Task<KeyMetadata?> GetActiveKeyAsync(string? purpose, CancellationToken cancellationToken) =>
			Task.FromResult<KeyMetadata?>(Metadata("active"));

		public Task<KeyRotationResult> RotateKeyAsync(
			string keyId,
			EncryptionAlgorithm algorithm,
			string? purpose,
			DateTimeOffset? expiresAt,
			CancellationToken cancellationToken) => throw new NotSupportedException();

		public Task<KeyMetadata> CreateKeyIfAbsentAsync(
			string keyId,
			EncryptionAlgorithm algorithm,
			string? purpose,
			CancellationToken cancellationToken) => Task.FromResult(Metadata(keyId));

		public Task<WrappedDataKey> WrapDataKeyAsync(
			string keyId,
			int version,
			byte[] dataKey,
			CancellationToken cancellationToken)
		{
			var nonce = new byte[NonceBytes];
			RandomNumberGenerator.Fill(nonce);

			var ciphertext = new byte[dataKey.Length];
			var tag = new byte[TagBytes];
			using (var aes = new AesGcm(ServiceHeldKey, TagBytes))
			{
				aes.Encrypt(nonce, dataKey, ciphertext, tag);
			}

			// nonce || tag || ciphertext -- opaque to the caller, which is the contract.
			var blob = new byte[NonceBytes + TagBytes + ciphertext.Length];
			nonce.CopyTo(blob, 0);
			tag.CopyTo(blob, NonceBytes);
			ciphertext.CopyTo(blob, NonceBytes + TagBytes);

			return Task.FromResult(new WrappedDataKey
			{
				CiphertextBlob = blob,
				WrappingKeyId = keyId,
				Algorithm = "test-aes-gcm"
			});
		}

		public Task<byte[]> UnwrapDataKeyAsync(
			string keyId,
			int version,
			WrappedDataKey wrappedKey,
			CancellationToken cancellationToken)
		{
			LastWrappedKeyIdObservedOnUnwrap = wrappedKey.WrappingKeyId;
			LastAlgorithmObservedOnUnwrap = wrappedKey.Algorithm;

			var blob = wrappedKey.CiphertextBlob;
			var nonce = blob.AsSpan(0, NonceBytes);
			var tag = blob.AsSpan(NonceBytes, TagBytes);
			var ciphertext = blob.AsSpan(NonceBytes + TagBytes);

			var dataKey = new byte[ciphertext.Length];
			using (var aes = new AesGcm(ServiceHeldKey, TagBytes))
			{
				aes.Decrypt(nonce, ciphertext, tag, dataKey);
			}

			return Task.FromResult(dataKey);
		}

		public void Dispose()
		{
		}

		private static KeyMetadata Metadata(string keyId) => new()
		{
			KeyId = keyId,
			Version = 1,
			Status = KeyStatus.Active,
			Algorithm = EncryptionAlgorithm.Aes256Gcm,
			CreatedAt = DateTimeOffset.UtcNow,
			IsFipsCompliant = true
		};
	}
}
