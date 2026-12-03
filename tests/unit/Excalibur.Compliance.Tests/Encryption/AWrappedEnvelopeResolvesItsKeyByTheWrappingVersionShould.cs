// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Cryptography;

using Excalibur.Compliance;
using Excalibur.Compliance.Encryption;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Compliance.Tests.Encryption;

/// <summary>
/// A wrapped envelope records the exact version that wrapped its data key, and the decrypt resolves the key
/// through that record rather than through the envelope's integer version number.
/// </summary>
/// <remarks>
/// A provider whose service names versions with opaque identifiers derives the integer, and the derived number
/// is not guaranteed unique among a key's versions. Two versions sharing a number make a number lookup refuse
/// (correctly: it cannot say which one was meant), so a value whose envelope already names its version exactly
/// was refused for want of information it was carrying. These arms pin that the recorded version is used,
/// that its status still gates the decrypt, and that an envelope without one still goes through the number.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AWrappedEnvelopeResolvesItsKeyByTheWrappingVersionShould
{
	private const string KeyId = "orders";

	[Fact]
	public async Task Decrypt_through_the_recorded_wrapping_version_when_its_number_is_ambiguous()
	{
		using var provider = new OpaqueVersionKeyProvider();
		using var sut = new AesGcmEncryptionProvider(provider, NullLogger<AesGcmEncryptionProvider>.Instance);
		var context = new EncryptionContext { KeyId = KeyId };

		var envelope = await sut.EncryptAsync("payload"u8.ToArray(), context, CancellationToken.None).ConfigureAwait(true);
		provider.NumberIsAmbiguous = true;

		var plaintext = await sut.DecryptAsync(envelope, context, CancellationToken.None).ConfigureAwait(true);

		plaintext.ShouldBe("payload"u8.ToArray());
	}

	[Fact]
	public async Task Decrypt_through_the_recorded_wrapping_version_behind_the_multi_region_provider()
	{
		using var primary = new OpaqueVersionKeyProvider();
		using var secondary = new OpaqueVersionKeyProvider();
		using var regions = new MultiRegionKeyProvider(primary, secondary, new MultiRegionOptions
		{
			Primary = new RegionConfiguration { RegionId = "us-east-1", Endpoint = new Uri("https://primary.example.com") },
			Secondary = new RegionConfiguration { RegionId = "us-west-2", Endpoint = new Uri("https://secondary.example.com") },
			Failover = { HealthCheckInterval = TimeSpan.FromHours(1), EnableAutomaticFailover = false },
		}, NullLogger<MultiRegionKeyProvider>.Instance);
		using var sut = new AesGcmEncryptionProvider(regions, NullLogger<AesGcmEncryptionProvider>.Instance);
		var context = new EncryptionContext { KeyId = KeyId };

		var envelope = await sut.EncryptAsync("payload"u8.ToArray(), context, CancellationToken.None).ConfigureAwait(true);
		primary.NumberIsAmbiguous = true;

		(await sut.DecryptAsync(envelope, context, CancellationToken.None).ConfigureAwait(true))
			.ShouldBe("payload"u8.ToArray(), "the decorator must forward the lookup, not answer with the interface default");
	}

	[Fact]
	public async Task Still_refuse_through_the_number_when_the_envelope_records_no_wrapping_version()
	{
		using var provider = new OpaqueVersionKeyProvider();
		using var sut = new AesGcmEncryptionProvider(provider, NullLogger<AesGcmEncryptionProvider>.Instance);
		var context = new EncryptionContext { KeyId = KeyId };

		var envelope = await sut.EncryptAsync("payload"u8.ToArray(), context, CancellationToken.None).ConfigureAwait(true);
		provider.NumberIsAmbiguous = true;
		var legacy = envelope with { WrappedKey = envelope.WrappedKey! with { WrappingKeyId = null } };

		var ex = await Should.ThrowAsync<EncryptionException>(
			() => sut.DecryptAsync(legacy, context, CancellationToken.None)).ConfigureAwait(true);
		ex.Message.ShouldContain("ambiguous", Case.Insensitive, "the number path still refuses and names the collision");
	}

	[Fact]
	public async Task Gate_the_decrypt_on_the_status_of_the_recorded_wrapping_version()
	{
		using var provider = new OpaqueVersionKeyProvider();
		using var sut = new AesGcmEncryptionProvider(provider, NullLogger<AesGcmEncryptionProvider>.Instance);
		var context = new EncryptionContext { KeyId = KeyId };

		var envelope = await sut.EncryptAsync("payload"u8.ToArray(), context, CancellationToken.None).ConfigureAwait(true);
		provider.WrappingVersionStatus = KeyStatus.Suspended;

		var ex = await Should.ThrowAsync<EncryptionException>(
			() => sut.DecryptAsync(envelope, context, CancellationToken.None)).ConfigureAwait(true);
		ex.ErrorCode.ShouldBe(EncryptionErrorCode.KeySuspended);
	}

	/// <summary>
	/// Names its versions with opaque identifiers and can be told its derived number is ambiguous.
	/// </summary>
	private sealed class OpaqueVersionKeyProvider : IKeyManagementProvider, IKeyWrappingProvider, IDisposable
	{
		private const string WrappingVersion = "https://vault.example/keys/orders/9f2c";
		private static readonly byte[] ServiceHeldKey = RandomNumberGenerator.GetBytes(32);

		public bool NumberIsAmbiguous { get; set; }

		public KeyStatus WrappingVersionStatus { get; set; } = KeyStatus.Active;

		public Task<KeyMetadata?> GetKeyAsync(string keyId, CancellationToken cancellationToken) =>
			Task.FromResult<KeyMetadata?>(Metadata(keyId, KeyStatus.Active));

		public Task<KeyMetadata?> GetKeyVersionAsync(string keyId, int version, CancellationToken cancellationToken) =>
			NumberIsAmbiguous
				? throw new EncryptionException($"Key '{keyId}' has 2 versions that map to version number {version}; ambiguous.")
				: Task.FromResult<KeyMetadata?>(Metadata(keyId, KeyStatus.Active));

		public Task<KeyMetadata?> GetActiveKeyAsync(string? purpose, CancellationToken cancellationToken) =>
			Task.FromResult<KeyMetadata?>(Metadata(KeyId, KeyStatus.Active));

		public Task<KeyRotationResult> RotateKeyAsync(
			string keyId, EncryptionAlgorithm algorithm, string? purpose, DateTimeOffset? expiresAt, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<KeyMetadata> CreateKeyIfAbsentAsync(
			string keyId, EncryptionAlgorithm algorithm, string? purpose, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<WrappedDataKey> WrapDataKeyAsync(string keyId, int version, byte[] dataKey, CancellationToken cancellationToken)
		{
			var nonce = RandomNumberGenerator.GetBytes(12);
			var ciphertext = new byte[dataKey.Length];
			var tag = new byte[16];
			using (var aes = new AesGcm(ServiceHeldKey, 16))
			{
				aes.Encrypt(nonce, dataKey, ciphertext, tag);
			}

			return Task.FromResult(new WrappedDataKey
			{
				CiphertextBlob = [.. nonce, .. tag, .. ciphertext],
				WrappingKeyId = WrappingVersion,
			});
		}

		public Task<byte[]> UnwrapDataKeyAsync(string keyId, int version, WrappedDataKey wrappedKey, CancellationToken cancellationToken)
		{
			var blob = wrappedKey.CiphertextBlob;
			var dataKey = new byte[blob.Length - 28];
			using (var aes = new AesGcm(ServiceHeldKey, 16))
			{
				aes.Decrypt(blob.AsSpan(0, 12), blob.AsSpan(28), blob.AsSpan(12, 16), dataKey);
			}

			return Task.FromResult(dataKey);
		}

		public Task<KeyMetadata?> GetWrappingKeyVersionAsync(string keyId, WrappedDataKey wrappedKey, CancellationToken cancellationToken) =>
			Task.FromResult<KeyMetadata?>(
				wrappedKey.WrappingKeyId == WrappingVersion ? Metadata(keyId, WrappingVersionStatus) : null);

		public void Dispose()
		{
		}

		private static KeyMetadata Metadata(string keyId, KeyStatus status) => new()
		{
			KeyId = keyId,
			Version = 7,
			Status = status,
			Algorithm = EncryptionAlgorithm.Aes256Gcm,
			CreatedAt = DateTimeOffset.UtcNow,
			IsFipsCompliant = true,
		};
	}
}
