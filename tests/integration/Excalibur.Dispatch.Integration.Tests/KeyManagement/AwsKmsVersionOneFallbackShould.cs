// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;

using Excalibur.Compliance;
using Excalibur.Compliance.Aws;

using Excalibur.Dispatch.Integration.Tests.Compliance.Fixtures;

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Integration.Tests.KeyManagement;

/// <summary>
/// A request for version 1 of an AWS KMS key is never answered with another version's metadata.
/// </summary>
/// <remarks>
/// A key provisioned before per-version aliases existed has only its unversioned alias, so a lookup of
/// version 1 falls back to the current key. That is right while the key has never been rotated and wrong
/// afterwards: the current key is then version 2 or later, and the caller received well-formed metadata for
/// a version it did not ask about. Real KMS API (LocalStack), never skipped. The pre-alias key is produced
/// by deleting the version-1 alias the provider creates.
/// </remarks>
[Collection(LocalStackTestCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
public sealed class AwsKmsVersionOneFallbackShould : IDisposable
{
	private readonly LocalStackContainerFixture _fixture;
	private readonly List<IMemoryCache> _caches = [];
	private readonly AwsKmsOptions _options = new()
	{
		KeyAliasPrefix = $"v1-fallback-{Guid.NewGuid():N}",
		KeyPolicy = new AwsKmsKeyPolicyOptions { EnableAutoRotation = false },
	};

	public AwsKmsVersionOneFallbackShould(LocalStackContainerFixture fixture) => _fixture = fixture;

	// SAFETY. Rotated once, version-1 alias gone: version 1 is not the current key, so the answer is null.
	// RED input: fall back to the current key whatever its version.
	[Fact]
	public async Task NotAnswerVersionOneWithARotatedKeysCurrentVersion()
	{
		var kms = Client();
		const string KeyId = "rotated";
		using (var provider = Provider(kms))
		{
			_ = await provider.RotateKeyAsync(KeyId, EncryptionAlgorithm.Aes256Gcm, purpose: null, expiresAt: null, CancellationToken.None);
			var rotated = await provider.RotateKeyAsync(KeyId, EncryptionAlgorithm.Aes256Gcm, purpose: null, expiresAt: null, CancellationToken.None);
			rotated.NewKey.ShouldNotBeNull().Version.ShouldBe(2, "the premise: the key has been rotated once");
		}

		_ = await kms.DeleteAliasAsync(new DeleteAliasRequest { AliasName = _options.BuildVersionAlias(KeyId, 1) }, CancellationToken.None);

		using var fresh = Provider(kms);
		var answer = await fresh.GetKeyVersionAsync(KeyId, 1, CancellationToken.None);

		answer.ShouldBeNull("version 1 has no alias and the current key is version 2; answering with it describes the wrong version");
		(await fresh.GetKeyAsync(KeyId, CancellationToken.None)).ShouldNotBeNull().Version.ShouldBe(2);
	}

	// LIVENESS. Never rotated, version-1 alias gone: the current key IS version 1 and must still be found,
	// which is what the fallback exists for.
	[Fact]
	public async Task StillFindVersionOneOfAKeyThatWasNeverRotated()
	{
		var kms = Client();
		const string KeyId = "unrotated";
		using (var provider = Provider(kms))
		{
			var created = await provider.RotateKeyAsync(KeyId, EncryptionAlgorithm.Aes256Gcm, purpose: null, expiresAt: null, CancellationToken.None);
			created.NewKey.ShouldNotBeNull().Version.ShouldBe(1);
		}

		_ = await kms.DeleteAliasAsync(new DeleteAliasRequest { AliasName = _options.BuildVersionAlias(KeyId, 1) }, CancellationToken.None);

		using var fresh = Provider(kms);
		var answer = await fresh.GetKeyVersionAsync(KeyId, 1, CancellationToken.None);

		answer.ShouldNotBeNull("a key provisioned before per-version aliases existed is version 1 by definition").Version.ShouldBe(1);
	}

	public void Dispose()
	{
		foreach (var cache in _caches)
		{
			cache.Dispose();
		}
	}

	private IAmazonKeyManagementService Client()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"this lock is about what a real KMS API answers and is never skipped. "
			+ (_fixture.InitializationError ?? "LocalStack container required."));
		return _fixture.CreateKmsClient();
	}

	private AwsKmsProvider Provider(IAmazonKeyManagementService kms)
	{
		var cache = new MemoryCache(new MemoryCacheOptions());
		_caches.Add(cache);
		return new AwsKmsProvider(kms, Microsoft.Extensions.Options.Options.Create(_options), NullLogger<AwsKmsProvider>.Instance, cache);
	}
}
