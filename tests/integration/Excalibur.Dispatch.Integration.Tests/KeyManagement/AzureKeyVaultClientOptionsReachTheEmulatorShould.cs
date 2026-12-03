// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Azure.Security.KeyVault.Keys.Cryptography;

using Excalibur.Compliance;
using Excalibur.Compliance.Azure;

using Excalibur.Dispatch.Integration.Tests.KeyManagement.Fixtures;

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Integration.Tests.KeyManagement;

/// <summary>
/// The cryptography clients <see cref="AzureKeyVaultProvider"/> builds for itself must carry
/// <see cref="AzureKeyVaultOptions.CryptographyClientOptions"/>. The emulator's certificate is trusted only
/// by the transport those options supply, so a cryptography client built without them cannot complete a TLS
/// handshake and each arm here fails.
/// </summary>
[Collection(LowkeyVaultTestCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
public sealed class AzureKeyVaultClientOptionsReachTheEmulatorShould
{
	private readonly LowkeyVaultContainerFixture _fixture;

	public AzureKeyVaultClientOptionsReachTheEmulatorShould(LowkeyVaultContainerFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task RoundTripADataKeyThroughTheProvidersWrapClient()
	{
		using var cache = new MemoryCache(new MemoryCacheOptions());
		var options = CreateOptions();
		using var sut = CreateProvider(options, cache);
		var keyId = $"wrap-{Guid.NewGuid():N}";
		var key = await sut.CreateKeyIfAbsentAsync(keyId, Excalibur.Compliance.EncryptionAlgorithm.Aes256Gcm, "wrap", CancellationToken.None);
		byte[] dataKey = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];

		var wrapped = await sut.WrapDataKeyAsync(keyId, key.Version, dataKey, CancellationToken.None);
		var unwrapped = await sut.UnwrapDataKeyAsync(keyId, key.Version, wrapped, CancellationToken.None);

		unwrapped.ShouldBe(dataKey);
	}

	[Fact]
	public async Task WrapThroughTheCryptographyClientTheProviderHandsOut()
	{
		using var cache = new MemoryCache(new MemoryCacheOptions());
		var options = CreateOptions();
		using var sut = CreateProvider(options, cache);
		var keyId = $"crypto-{Guid.NewGuid():N}";
		_ = await sut.CreateKeyIfAbsentAsync(keyId, Excalibur.Compliance.EncryptionAlgorithm.Aes256Gcm, "wrap", CancellationToken.None);

		var client = await sut.GetCryptographyClientAsync(keyId, CancellationToken.None);
		var result = await client.WrapKeyAsync(KeyWrapAlgorithm.RsaOaep256, [1, 2, 3, 4]);

		result.EncryptedKey.ShouldNotBeEmpty();
	}

	private AzureKeyVaultOptions CreateOptions()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"These arms must run against a real Key Vault API (Lowkey Vault) -- never skipped. "
			+ (_fixture.InitializationError ?? "Lowkey Vault container required."));

		return _fixture.CreateProviderOptions($"opt-{Guid.NewGuid():N}-");
	}

	private static AzureKeyVaultProvider CreateProvider(AzureKeyVaultOptions options, IMemoryCache cache) =>
		new(Microsoft.Extensions.Options.Options.Create(options), cache, NullLogger<AzureKeyVaultProvider>.Instance);
}
