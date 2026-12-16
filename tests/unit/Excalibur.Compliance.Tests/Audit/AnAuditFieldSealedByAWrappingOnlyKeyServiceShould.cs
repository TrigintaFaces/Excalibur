// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Cryptography;

using Excalibur.Compliance;
using Excalibur.Compliance.Audit;
using Excalibur.Compliance.Encryption;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.Tests.Audit;

/// <summary>
/// Binds the audit envelope to the key path a cloud KMS or an HSM can actually serve: one that wraps a
/// locally generated data key and never exports key bytes.
/// </summary>
/// <remarks>
/// <para>
/// THE FIXTURE IS THE WHOLE ARM. The sibling suite drives a key provider that exports raw key material,
/// and on that provider an envelope which drops its wrapped data key round-trips perfectly — the reader
/// simply asks the service for the bytes again. So a material-exporting fixture only ever constructs the
/// state in which the correct and the defective envelope agree, which is why the defect this file detects
/// shipped under a green suite.
/// </para>
/// <para>
/// <see cref="WrapOnlyKeyService"/> therefore implements <see cref="IKeyWrappingProvider"/> and
/// deliberately does NOT implement the internal key-material interface. That omission is what makes it a
/// faithful stand-in: on such a deployment the data key exists in exactly one place after the write, which
/// is the envelope, so an envelope that does not carry it is a write the consumer can never read.
/// </para>
/// <para>
/// The failure ordering is why this is worth an arm of its own rather than a line in a round-trip test.
/// The write succeeds and says so; the loss is discovered at the read, by which time the plaintext is
/// gone. A defect that is silent at the moment the consumer could still have acted and loud only once
/// nothing can be done is worse than one that is loud at the write, not better.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AnAuditFieldSealedByAWrappingOnlyKeyServiceShould
{
	private const string KeyId = "audit-wrapping-key";

	// The key that never leaves the service. Static on purpose: two provider instances pointed at the same
	// key service is the restart case, and recovery after a restart is the property an audit trail exists for.
	private static readonly byte[] ServiceHeldKey = Convert.FromHexString(
		"00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff");

	private readonly AuditLogEncryptionOptions _options = new()
	{
		EncryptFields = ["ActorId", "IpAddress"],
		KeyIdentifier = KeyId
	};

	[Fact]
	public async Task Be_readable_again_by_the_same_service()
	{
		using var keyService = new WrapOnlyKeyService();
		var sut = Build(keyService);

		var encrypted = await sut.EncryptAsync(Entry(), CancellationToken.None).ConfigureAwait(false);
		var decrypted = await sut.DecryptAsync(encrypted, CancellationToken.None).ConfigureAwait(false);

		decrypted.ActorId.ShouldBe("actor-7");
		decrypted.IpAddress.ShouldBe("198.51.100.4");
	}

	[Fact]
	public async Task Be_readable_again_by_a_fresh_service_over_the_same_key_service()
	{
		// The arm that matters. A data key held only in the writing process's memory satisfies the arm
		// above and loses the field on the next deployment.
		using var writerKeyService = new WrapOnlyKeyService();
		var encrypted = await Build(writerKeyService)
			.EncryptAsync(Entry(), CancellationToken.None).ConfigureAwait(false);

		using var readerKeyService = new WrapOnlyKeyService();
		var decrypted = await Build(readerKeyService)
			.DecryptAsync(encrypted, CancellationToken.None).ConfigureAwait(false);

		decrypted.ActorId.ShouldBe("actor-7");
	}

	[Fact]
	public async Task Carry_the_wrapping_key_identity_so_the_unwrap_resolves_the_version_that_wrapped()
	{
		// The identity is a separate field from the blob and is separately droppable. The provider contract
		// branches on its presence, so an envelope that carried the blob and lost the identity would unwrap
		// against whichever key version is current at read time rather than the one that wrapped.
		using var keyService = new WrapOnlyKeyService();
		_ = await Build(keyService).EncryptAsync(Entry(), CancellationToken.None).ConfigureAwait(false);

		keyService.LastWrappedKeyIdObservedOnUnwrap.ShouldBeNull();

		using var readerKeyService = new WrapOnlyKeyService();
		var written = await Build(keyService).EncryptAsync(Entry(), CancellationToken.None).ConfigureAwait(false);
		_ = await Build(readerKeyService).DecryptAsync(written, CancellationToken.None).ConfigureAwait(false);

		readerKeyService.LastWrappedKeyIdObservedOnUnwrap.ShouldBe(KeyId);
		readerKeyService.LastAlgorithmObservedOnUnwrap.ShouldBe("test-aes-gcm");
	}

	[Fact]
	public async Task Still_record_no_wrapped_key_when_the_key_service_exports_material()
	{
		// The liveness twin for the region's absent case. Without it, an implementation that demanded a
		// wrapped key unconditionally would satisfy every arm above and break every deployment driving a
		// provider that exports raw key material.
		using var materialKeyService = new InMemoryKeyManagementProvider(
			NullLogger<InMemoryKeyManagementProvider>.Instance,
			new InMemoryKeyManagementOptions { AutoGenerateDefaultKey = true, DefaultKeyId = KeyId });
		var sut = Build(materialKeyService);

		var encrypted = await sut.EncryptAsync(Entry(), CancellationToken.None).ConfigureAwait(false);
		var decrypted = await sut.DecryptAsync(encrypted, CancellationToken.None).ConfigureAwait(false);

		decrypted.ActorId.ShouldBe("actor-7");
	}

	[Fact]
	public async Task Refuse_an_envelope_written_in_an_earlier_format_by_name_rather_than_as_tampering()
	{
		// An earlier format lacks a field the current one binds into the authentication tag, so reading one
		// as the current layout surfaces as a tag mismatch -- which on an audit trail reads as tampering and
		// calls for the opposite response. The refusal must say which format, not "integrity check failed".
		using var keyService = new WrapOnlyKeyService();
		var sut = Build(keyService);
		var encrypted = await sut.EncryptAsync(Entry(), CancellationToken.None).ConfigureAwait(false);

		var stale = encrypted.EncryptedFields["ActorId"].ToArray();
		stale[0] = 2;

		var ex = await Should.ThrowAsync<EncryptionException>(() => sut.DecryptAsync(
			new EncryptedAuditEntry
			{
				EventId = encrypted.EventId,
				EncryptedFields = new Dictionary<string, byte[]> { ["ActorId"] = stale },
				ClearFields = encrypted.ClearFields,
				KeyIdentifier = encrypted.KeyIdentifier,
				Algorithm = encrypted.Algorithm
			},
			CancellationToken.None)).ConfigureAwait(false);

		ex.Message.ShouldContain("format version 2");
		ex.Message.ShouldContain("wrapped data key");
	}

	private AuditLogEncryptionService Build(IKeyManagementProvider keyService) =>
		new(
			new AesGcmEncryptionProvider(keyService, NullLogger<AesGcmEncryptionProvider>.Instance),
			keyService,
			Options.Create(_options),
			NullLogger<AuditLogEncryptionService>.Instance);

	private static AuditEvent Entry() => new()
	{
		EventId = "evt-" + Guid.NewGuid().ToString("N")[..8],
		EventType = AuditEventType.Authentication,
		Action = "Login",
		Outcome = AuditOutcome.Success,
		Timestamp = DateTimeOffset.UtcNow,
		ActorId = "actor-7",
		IpAddress = "198.51.100.4"
	};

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
			Task.FromResult<KeyMetadata?>(Metadata(KeyId));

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
