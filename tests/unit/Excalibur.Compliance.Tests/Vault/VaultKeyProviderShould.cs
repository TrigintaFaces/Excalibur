// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Vault;
using Excalibur.Compliance;

using FakeItEasy;

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using System.Globalization;
using System.Reflection;

using VaultSharp;
using VaultSharp.Core;
using VaultSharp.V1;
using VaultSharp.V1.AuthMethods.Token;
using VaultSharp.V1.Commons;
using VaultSharp.V1.SecretsEngines;
using VaultSharp.V1.SecretsEngines.Transit;

namespace Excalibur.Compliance.Tests.Vault;

[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class VaultKeyProviderShould
{
	[Fact]
	public void Constructor_ThrowsForNullArguments()
	{
		var options = Microsoft.Extensions.Options.Options.Create(CreateValidOptions());
		var cache = new MemoryCache(new MemoryCacheOptions());
		var logger = NullLogger<VaultKeyProvider>.Instance;

		_ = Should.Throw<ArgumentNullException>(() => new VaultKeyProvider(null!, cache, logger));
		_ = Should.Throw<ArgumentNullException>(() => new VaultKeyProvider(options, null!, logger));
		_ = Should.Throw<ArgumentNullException>(() => new VaultKeyProvider(options, cache, null!));
	}

	[Fact]
	public void Constructor_ThrowsWhenVaultUriMissing()
	{
		var options = CreateValidOptions();
		options.VaultUri = null;

		_ = Should.Throw<ArgumentException>(() => new VaultKeyProvider(
			Microsoft.Extensions.Options.Options.Create(options),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<VaultKeyProvider>.Instance));
	}

	[Fact]
	public void Constructor_ThrowsWhenAuthMethodIsUnsupported()
	{
		var options = CreateValidOptions();
		options.Auth.AuthMethod = (VaultAuthMethod)999;

		_ = Should.Throw<NotSupportedException>(() => new VaultKeyProvider(
			Microsoft.Extensions.Options.Options.Create(options),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<VaultKeyProvider>.Instance));
	}

	[Fact]
	public void Constructor_ThrowsWhenKubernetesJwtIsMissing()
	{
		var options = CreateValidOptions();
		options.Auth.AuthMethod = VaultAuthMethod.Kubernetes;
		options.Auth.KubernetesRole = "dispatch";
		options.Auth.KubernetesJwtPath = Path.Combine(
			Path.GetTempPath(),
			$"missing-jwt-{Guid.NewGuid():N}");

		_ = Should.Throw<InvalidOperationException>(() => new VaultKeyProvider(
			Microsoft.Extensions.Options.Options.Create(options),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<VaultKeyProvider>.Instance));
	}

	[Fact]
	public void Constructor_SupportsAppRoleAuthentication()
	{
		var options = CreateValidOptions();
		options.Auth.AuthMethod = VaultAuthMethod.AppRole;
		options.Auth.AppRoleId = "role-id";
		options.Auth.AppRoleSecretId = "secret-id";

		using var cache = new MemoryCache(new MemoryCacheOptions());
		using var sut = new VaultKeyProvider(
			Microsoft.Extensions.Options.Options.Create(options),
			cache,
			NullLogger<VaultKeyProvider>.Instance);

		sut.ShouldNotBeNull();
	}

	[Fact]
	public void Constructor_SupportsKubernetesAuthentication_WhenJwtFileExists()
	{
		var jwtPath = Path.Combine(Path.GetTempPath(), $"vault-jwt-{Guid.NewGuid():N}.txt");
		File.WriteAllText(jwtPath, "jwt-token");
		try
		{
			var options = CreateValidOptions();
			options.Auth.AuthMethod = VaultAuthMethod.Kubernetes;
			options.Auth.KubernetesRole = "dispatch";
			options.Auth.KubernetesJwtPath = jwtPath;

			using var cache = new MemoryCache(new MemoryCacheOptions());
			using var sut = new VaultKeyProvider(
				Microsoft.Extensions.Options.Options.Create(options),
				cache,
				NullLogger<VaultKeyProvider>.Instance);

			sut.ShouldNotBeNull();
		}
		finally
		{
			if (File.Exists(jwtPath))
			{
				File.Delete(jwtPath);
			}
		}
	}

	[Fact]
	public async Task Methods_ThrowObjectDisposedException_AfterDispose()
	{
		var sut = new VaultKeyProvider(
			Microsoft.Extensions.Options.Options.Create(CreateValidOptions()),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<VaultKeyProvider>.Instance);

		sut.Dispose();

		_ = await Should.ThrowAsync<ObjectDisposedException>(() => sut.GetKeyAsync("key-1", CancellationToken.None));
	}

	[Fact]
	public async Task Methods_ThrowArgumentException_ForInvalidArguments()
	{
		var sut = new VaultKeyProvider(
			Microsoft.Extensions.Options.Options.Create(CreateValidOptions()),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<VaultKeyProvider>.Instance);

		_ = await Should.ThrowAsync<ArgumentException>(() => sut.GetKeyAsync("", CancellationToken.None));
		_ = await Should.ThrowAsync<ArgumentException>(() => sut.GetKeyVersionAsync("", 1, CancellationToken.None));
		_ = await Should.ThrowAsync<ArgumentException>(() => sut.RotateKeyAsync(
			"",
			EncryptionAlgorithm.Aes256Gcm,
			null,
			null,
			CancellationToken.None));
		_ = await Should.ThrowAsync<ArgumentException>(() => sut.DeleteKeyAsync("", 30, CancellationToken.None));
		_ = await Should.ThrowAsync<ArgumentException>(() => sut.SuspendKeyAsync("", "reason", CancellationToken.None));
		_ = await Should.ThrowAsync<ArgumentException>(() => sut.SuspendKeyAsync("key-1", "", CancellationToken.None));
	}

	[Fact]
	public void PrivateHelpers_MapStatusAndNotFoundErrors()
	{
		var determineStatus = typeof(VaultKeyProvider).GetMethod(
			"DetermineKeyStatus",
			System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
		var isKeyNotFound = typeof(VaultKeyProvider).GetMethod(
			"IsKeyNotFoundException",
			System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

		determineStatus.ShouldNotBeNull();
		isKeyNotFound.ShouldNotBeNull();

		var activeInfo = new EncryptionKeyInfo { DeletionAllowed = false };
		((KeyStatus)determineStatus!.Invoke(null, [activeInfo, 1])!).ShouldBe(KeyStatus.Active);

		// deletion_allowed is a PERMISSION, never a destruction schedule, so it must not move the status off
		// Active. This assertion previously demanded PendingDestruction, which is how the defect survived:
		// every status other than Active throws on the encrypt path, so a delete that set the flag and then
		// failed left the subject unable to have personal data written ever again, and an operator who set the
		// flag deliberately broke encryption for every subject at once. Transit has no pending-destruction
		// state for the flag to describe.
		var deletionPermittedInfo = new EncryptionKeyInfo { DeletionAllowed = true };
		((KeyStatus)determineStatus.Invoke(null, [deletionPermittedInfo, 1])!).ShouldBe(KeyStatus.Active);

		// The flag must not suppress the fencing the floor DOES express either -- otherwise "ignore
		// deletion_allowed" could be satisfied by returning Active unconditionally.
		var permittedAndFenced = new EncryptionKeyInfo { DeletionAllowed = true, MinimumEncryptionVersion = 3 };
		((KeyStatus)determineStatus.Invoke(null, [permittedAndFenced, 2])!).ShouldBe(KeyStatus.DecryptOnly);

		// The status depends on the VERSION asked about, not only on the key. A version below the
		// encryption floor that rotation installs may still decrypt and may no longer encrypt, which is
		// exactly DecryptOnly; ignoring the version argument made that status unreachable and reported a
		// rotated-out version as Active.
		var fenced = new EncryptionKeyInfo { DeletionAllowed = false, MinimumEncryptionVersion = 3 };
		((KeyStatus)determineStatus.Invoke(null, [fenced, 2])!).ShouldBe(KeyStatus.DecryptOnly);

		// Liveness twin: the current version is NOT fenced. Without this, a mapper that answered
		// DecryptOnly for every version of a fenced key would pass.
		((KeyStatus)determineStatus.Invoke(null, [fenced, 3])!).ShouldBe(KeyStatus.Active);

		var notFoundByStatus = new VaultApiException(System.Net.HttpStatusCode.NotFound, "missing");
		((bool)isKeyNotFound!.Invoke(null, [notFoundByStatus])!).ShouldBeTrue();

		var notFoundByMessage = new VaultApiException("no existing key named dispatch-key");
		((bool)isKeyNotFound.Invoke(null, [notFoundByMessage])!).ShouldBeTrue();

		var other = new VaultApiException(System.Net.HttpStatusCode.BadRequest, "invalid request");
		((bool)isKeyNotFound.Invoke(null, [other])!).ShouldBeFalse();
	}

	[Fact]
	public void MapToVaultKeyType_DefaultsToAesForUnknownAlgorithm()
	{
		var mapToVaultKeyType = typeof(VaultKeyProvider).GetMethod(
			"MapToVaultKeyType",
			BindingFlags.NonPublic | BindingFlags.Static);
		mapToVaultKeyType.ShouldNotBeNull();

		var mapped = (TransitKeyType)mapToVaultKeyType!.Invoke(
			null,
			[(EncryptionAlgorithm)999])!;

		mapped.ShouldBe(TransitKeyType.aes256_gcm96);
	}

	[Fact]
	public void MapToKeyMetadata_ProjectsExpectedFields()
	{
		var mapToMetadata = typeof(VaultKeyProvider).GetMethod(
			"MapToKeyMetadata",
			System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

		mapToMetadata.ShouldNotBeNull();

		var created = DateTimeOffset.UtcNow.AddDays(-3);
		var keyInfo = new EncryptionKeyInfo
		{
			LatestVersion = 4,
			Type = TransitKeyType.aes256_gcm96,
			DeletionAllowed = false,

			// The instant sits under the version this arm MAPS. It was under version 1 while the arm mapped
			// version 9 and asserted it came back -- which certified the defect: every version of a handle
			// reporting the first version's instant. The assertion below is unchanged and now means what it
			// says.
			Keys = new Dictionary<string, object>
			{
				["9"] = new Dictionary<string, object>
				{
					["creation_time"] = created
				}
			}
		};

		using var sut = new VaultKeyProvider(
			Microsoft.Extensions.Options.Options.Create(CreateValidOptions()),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<VaultKeyProvider>.Instance);

		var metadata = (KeyMetadata)mapToMetadata!.Invoke(sut, ["vault-key", keyInfo, 9])!;

		metadata.KeyId.ShouldBe("vault-key");
		metadata.Version.ShouldBe(9);
		metadata.Status.ShouldBe(KeyStatus.Active);
		metadata.Algorithm.ShouldBe(EncryptionAlgorithm.Aes256Gcm);
		metadata.CreatedAt.ShouldBe(created);
		metadata.IsFipsCompliant.ShouldBeFalse(); // default options declare no FIPS build
	}

	[Fact]
	public void MapToKeyMetadata_ParsesCreationTimeString()
	{
		var mapToMetadata = typeof(VaultKeyProvider).GetMethod(
			"MapToKeyMetadata",
			BindingFlags.NonPublic | BindingFlags.Instance);
		mapToMetadata.ShouldNotBeNull();

		var keyInfo = new EncryptionKeyInfo
		{
			LatestVersion = 2,
			Type = TransitKeyType.aes256_gcm96,
			DeletionAllowed = false,

			// Under version 2, which is the version this arm maps. The subject is still the string form of the
			// instant; only its placement moved onto the version it describes.
			Keys = new Dictionary<string, object>
			{
				["2"] = new Dictionary<string, object>
				{
					["creation_time"] = "2026-01-01T12:00:00Z"
				}
			}
		};

		using var sut = new VaultKeyProvider(
			Microsoft.Extensions.Options.Options.Create(CreateValidOptions()),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<VaultKeyProvider>.Instance);

		var metadata = (KeyMetadata)mapToMetadata!.Invoke(sut, ["vault-key", keyInfo, null])!;

		metadata.CreatedAt.ShouldBe(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
	}

	[Fact]
	public void MapToKeyMetadata_DefaultsAlgorithm_ForUnknownTransitKeyType()
	{
		var mapToMetadata = typeof(VaultKeyProvider).GetMethod(
			"MapToKeyMetadata",
			BindingFlags.NonPublic | BindingFlags.Instance);
		mapToMetadata.ShouldNotBeNull();

		var keyInfo = new EncryptionKeyInfo
		{
			LatestVersion = 1,
			Type = (TransitKeyType)999,
			DeletionAllowed = false,

			// This arm is about the algorithm fallback, not the creation time -- but a Transit response for a
			// key it holds always dates that key's versions, so the fixture supplies one rather than relying
			// on the mapping to invent it.
			Keys = new Dictionary<string, object>
			{
				["1"] = new Dictionary<string, object>
				{
					["creation_time"] = DateTimeOffset.UtcNow.AddDays(-1)
				}
			},
		};

		using var sut = new VaultKeyProvider(
			Microsoft.Extensions.Options.Options.Create(CreateValidOptions()),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<VaultKeyProvider>.Instance);

		var metadata = (KeyMetadata)mapToMetadata!.Invoke(sut, ["vault-key", keyInfo, null])!;

		metadata.Algorithm.ShouldBe(EncryptionAlgorithm.Aes256Gcm);
	}

	[Fact]
	public void Dispose_IsIdempotent()
	{
		var sut = new VaultKeyProvider(
			Microsoft.Extensions.Options.Options.Create(CreateValidOptions()),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<VaultKeyProvider>.Instance);

		sut.Dispose();
		sut.Dispose();
	}

	[Fact]
	public async Task GetKeyAsync_ReturnsMetadata_AndUsesCache()
	{
		var setup = CreateProviderWithTransit();
		var keyInfo = CreateKeyInfo(latestVersion: 3, includeVersionKeys: true);

		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = keyInfo }));

		var first = await setup.Provider.GetKeyAsync("orders", CancellationToken.None);
		var second = await setup.Provider.GetKeyAsync("orders", CancellationToken.None);

		first.ShouldNotBeNull();
		first!.KeyId.ShouldBe("orders");
		first.Version.ShouldBe(3);
		second.ShouldNotBeNull();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task GetKeyVersionAsync_ReturnsMetadata_WhenRequestedVersionExists()
	{
		var setup = CreateProviderWithTransit();
		var keyInfo = CreateKeyInfo(latestVersion: 5, includeVersionKeys: true);

		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = keyInfo }));

		var result = await setup.Provider.GetKeyVersionAsync("orders", 2, CancellationToken.None);

		result.ShouldNotBeNull();
		result!.Version.ShouldBe(2);
	}

	[Fact]
	public async Task GetKeyVersionAsync_ReturnsNull_WhenRequestedVersionMissing()
	{
		var setup = CreateProviderWithTransit();
		var keyInfo = CreateKeyInfo(latestVersion: 1, includeVersionKeys: true);

		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = keyInfo }));

		var result = await setup.Provider.GetKeyVersionAsync("orders", 99, CancellationToken.None);

		result.ShouldBeNull();
	}

	[Fact]
	public async Task GetKeyVersionAsync_ReturnsNull_WhenVersionMapIsMissing()
	{
		var setup = CreateProviderWithTransit();
		var keyInfo = CreateKeyInfo(latestVersion: 1, includeVersionKeys: false);

		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = keyInfo }));

		var result = await setup.Provider.GetKeyVersionAsync("orders", 1, CancellationToken.None);

		result.ShouldBeNull();
	}

	[Fact]
	public async Task GetKeyAsync_ReturnsNull_WhenTransitSecretHasNoData()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = default! }));

		var result = await setup.Provider.GetKeyAsync("orders", CancellationToken.None);

		result.ShouldBeNull();
	}

	[Fact]
	public async Task GetKeyAsync_ReturnsNull_WhenTransitThrowsNotFound()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Throws(new VaultApiException(System.Net.HttpStatusCode.NotFound, "missing"));

		var result = await setup.Provider.GetKeyAsync("orders", CancellationToken.None);

		result.ShouldBeNull();
	}

	[Fact]
	public async Task GetKeyVersionAsync_ReturnsNull_WhenTransitSecretHasNoData()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = default! }));

		var result = await setup.Provider.GetKeyVersionAsync("orders", 1, CancellationToken.None);

		result.ShouldBeNull();
	}

	[Fact]
	public async Task GetKeyVersionAsync_ReturnsNull_WhenTransitThrowsNotFound()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Throws(new VaultApiException(System.Net.HttpStatusCode.NotFound, "missing"));

		var result = await setup.Provider.GetKeyVersionAsync("orders", 1, CancellationToken.None);

		result.ShouldBeNull();
	}

	[Fact]
	public async Task GetKeyVersionAsync_UsesCache_OnRepeatedReads()
	{
		var setup = CreateProviderWithTransit();
		var keyInfo = CreateKeyInfo(latestVersion: 4, includeVersionKeys: true);

		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = keyInfo }));

		var first = await setup.Provider.GetKeyVersionAsync("orders", 1, CancellationToken.None);
		var second = await setup.Provider.GetKeyVersionAsync("orders", 1, CancellationToken.None);

		first.ShouldNotBeNull();
		second.ShouldNotBeNull();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task ListKeysAsync_ReturnsPrefixedKeys()
	{
		var setup = CreateProviderWithTransit();
		var listInfo = new ListInfo { Keys = ["dispatch-orders", "external-key", "dispatch-billing"] };

		A.CallTo(() => setup.Transit.ReadAllEncryptionKeysAsync("transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<ListInfo> { Data = listInfo }));
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = CreateKeyInfo(latestVersion: 2, includeVersionKeys: true) }));
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-billing", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = CreateKeyInfo(latestVersion: 7, includeVersionKeys: true) }));

		var results = await setup.Provider.ListKeysAsync(KeyStatus.Active, null, CancellationToken.None);

		results.Count.ShouldBe(2);
		results.Select(r => r.KeyId).ShouldContain("orders");
		results.Select(r => r.KeyId).ShouldContain("billing");
	}

	[Fact]
	public async Task ListKeysAsync_ReturnsEmpty_WhenListHasNoData()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadAllEncryptionKeysAsync("transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<ListInfo> { Data = default! }));

		var results = await setup.Provider.ListKeysAsync(null, null, CancellationToken.None);

		results.ShouldBeEmpty();
	}

	[Fact]
	public async Task ListKeysAsync_SkipsMissingKeyDetails_WhenReadThrowsNotFound()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadAllEncryptionKeysAsync("transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<ListInfo> { Data = new ListInfo { Keys = ["dispatch-orders"] } }));
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Throws(new VaultApiException(System.Net.HttpStatusCode.NotFound, "missing"));

		var results = await setup.Provider.ListKeysAsync(null, null, CancellationToken.None);

		results.ShouldBeEmpty();
	}

	[Fact]
	public async Task ListKeysAsync_SkipsKeys_WhenTransitReturnsNullData()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadAllEncryptionKeysAsync("transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<ListInfo> { Data = new ListInfo { Keys = ["dispatch-orders"] } }));
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = default! }));

		var results = await setup.Provider.ListKeysAsync(null, null, CancellationToken.None);

		results.ShouldBeEmpty();
	}

	[Fact]
	public async Task ListKeysAsync_AppliesStatusFilter()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadAllEncryptionKeysAsync("transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<ListInfo>
			{
				Data = new ListInfo { Keys = ["dispatch-active", "dispatch-pending"] }
			}));
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-active", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo>
			{
				Data = CreateKeyInfo(2, includeVersionKeys: true)
			}));
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-pending", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo>
			{
				Data = new EncryptionKeyInfo
				{
					LatestVersion = 3,
					Type = TransitKeyType.aes256_gcm96,
					DeletionAllowed = true,

					// Dated, because Transit dates every version of a key it holds. The subject of this arm is
					// the status filter; the instant is only here so the listing can describe the key at all.
					Keys = new Dictionary<string, object>
					{
						["3"] = new Dictionary<string, object>
						{
							["creation_time"] = DateTimeOffset.UtcNow.AddDays(-2)
						}
					},
				}
			}));

		// Both keys are Active, and the second one is Active DESPITE deletion_allowed being set. That flag is a
		// permission to delete, not a destruction schedule, so it must not move a key's status -- which is why
		// it can no longer serve as this test's way of producing a non-matching key. Transit has no status the
		// listing can report as non-Active for a key whose latest version is live, so the filter is exercised
		// by asking for one that nothing matches instead.
		var active = await setup.Provider.ListKeysAsync(KeyStatus.Active, null, CancellationToken.None);

		active.Count.ShouldBe(2, "both keys are live; permitting deletion on one does not change its status.");
		active.Select(static k => k.KeyId).OrderBy(static k => k, StringComparer.Ordinal)
			.ShouldBe(["active", "pending"]);

		// SAFETY twin: the filter must actually exclude. Without this, a listing that ignored the filter
		// entirely would satisfy the assertion above.
		var decryptOnly = await setup.Provider.ListKeysAsync(KeyStatus.DecryptOnly, null, CancellationToken.None);

		decryptOnly.ShouldBeEmpty("no listed key is DecryptOnly, so a status filter that is applied returns none.");
	}

	[Fact]
	public async Task ListKeysAsync_AppliesPurposeFilter()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadAllEncryptionKeysAsync("transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<ListInfo>
			{
				Data = new ListInfo { Keys = ["dispatch-orders"] }
			}));
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo>
			{
				Data = CreateKeyInfo(1, includeVersionKeys: true)
			}));

		var results = await setup.Provider.ListKeysAsync(null, "orders", CancellationToken.None);

		results.ShouldBeEmpty();
	}

	[Fact]
	public async Task GetActiveKeyAsync_ReturnsMostRecentKey()
	{
		var setup = CreateProviderWithTransit();
		var oldCreated = DateTimeOffset.UtcNow.AddDays(-10);
		var newCreated = DateTimeOffset.UtcNow.AddDays(-1);

		A.CallTo(() => setup.Transit.ReadAllEncryptionKeysAsync("transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<ListInfo>
			{
				Data = new ListInfo { Keys = ["dispatch-old", "dispatch-new"] }
			}));
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-old", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo>
			{
				Data = CreateKeyInfo(2, includeVersionKeys: true, createdOn: oldCreated)
			}));
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-new", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo>
			{
				Data = CreateKeyInfo(3, includeVersionKeys: true, createdOn: newCreated)
			}));

		var active = await setup.Provider.GetActiveKeyAsync(null, CancellationToken.None);

		active.ShouldNotBeNull();
		active!.KeyId.ShouldBe("new");
	}

	[Fact]
	public async Task GetActiveKeyAsync_UsesCache_ForSamePurpose()
	{
		var setup = CreateProviderWithTransit();
		var created = DateTimeOffset.UtcNow.AddMinutes(-5);

		A.CallTo(() => setup.Transit.ReadAllEncryptionKeysAsync("transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<ListInfo>
			{
				Data = new ListInfo { Keys = ["dispatch-orders"] }
			}));
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo>
			{
				Data = CreateKeyInfo(1, includeVersionKeys: true, createdOn: created)
			}));

		var first = await setup.Provider.GetActiveKeyAsync(null, CancellationToken.None);
		var second = await setup.Provider.GetActiveKeyAsync(null, CancellationToken.None);

		first.ShouldNotBeNull();
		second.ShouldNotBeNull();
		A.CallTo(() => setup.Transit.ReadAllEncryptionKeysAsync("transit", A<string?>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task GetActiveKeyAsync_ReturnsNull_WhenNoMatchingActiveKeys()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadAllEncryptionKeysAsync("transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<ListInfo>
			{
				Data = new ListInfo { Keys = ["dispatch-orders"] }
			}));
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo>
			{
				Data = CreateKeyInfo(1, includeVersionKeys: true)
			}));

		var active = await setup.Provider.GetActiveKeyAsync("orders", CancellationToken.None);

		active.ShouldBeNull();
	}

	[Fact]
	public async Task RotateKeyAsync_ReturnsFailure_WhenVaultThrows()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Throws(new VaultApiException(System.Net.HttpStatusCode.BadRequest, "invalid"));

		var result = await setup.Provider.RotateKeyAsync(
			"orders",
			EncryptionAlgorithm.Aes256Gcm,
			null,
			null,
			CancellationToken.None);

		result.Success.ShouldBeFalse();
		result.ErrorMessage!.ShouldContain("Vault error");
	}

	[Fact]
	public async Task RotateKeyAsync_RotatesExistingKey_WhenKeyExists()
	{
		var setup = CreateProviderWithTransit();
		var existing = CreateKeyInfo(latestVersion: 2, includeVersionKeys: true);
		var rotated = CreateKeyInfo(latestVersion: 3, includeVersionKeys: true);

		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.ReturnsNextFromSequence(
				Task.FromResult(new Secret<EncryptionKeyInfo> { Data = existing }),
				Task.FromResult(new Secret<EncryptionKeyInfo> { Data = rotated }));
		A.CallTo(() => setup.Transit.RotateEncryptionKeyAsync("dispatch-orders", "transit"))
			.Returns(Task.CompletedTask);

		var result = await setup.Provider.RotateKeyAsync(
			"orders",
			EncryptionAlgorithm.Aes256Gcm,
			"orders",
			null,
			CancellationToken.None);

		result.Success.ShouldBeTrue();
		result.NewKey.ShouldNotBeNull();
		result.PreviousKey.ShouldNotBeNull();
		result.NewKey!.Version.ShouldBe(3);
		result.PreviousKey!.Version.ShouldBe(2);
	}

	[Fact]
	public async Task RotateKeyAsync_CreatesKey_WhenKeyDoesNotExist()
	{
		var setup = CreateProviderWithTransit();
		var created = CreateKeyInfo(latestVersion: 1, includeVersionKeys: true);
		CreateKeyRequestOptions? capturedCreateOptions = null;

		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.ReturnsNextFromSequence(
				Task.FromException<Secret<EncryptionKeyInfo>>(new VaultApiException(System.Net.HttpStatusCode.NotFound, "missing")),
				Task.FromResult(new Secret<EncryptionKeyInfo> { Data = created }));
		A.CallTo(() => setup.Transit.CreateEncryptionKeyAsync("dispatch-orders", A<CreateKeyRequestOptions>._, "transit"))
			.Invokes((string _, CreateKeyRequestOptions options, string _) => capturedCreateOptions = options)
			.Returns(Task.CompletedTask);

		var result = await setup.Provider.RotateKeyAsync(
			"orders",
			EncryptionAlgorithm.Aes256Gcm,
			"orders",
			null,
			CancellationToken.None);

		result.Success.ShouldBeTrue();
		result.NewKey.ShouldNotBeNull();
		result.PreviousKey.ShouldBeNull();
		capturedCreateOptions.ShouldNotBeNull();
		capturedCreateOptions!.Type.ShouldBe(TransitKeyType.aes256_gcm96);
	}

	[Fact]
	public async Task RotateKeyAsync_ReturnsFailure_WhenUnexpectedExceptionOccurs()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Throws(new InvalidOperationException("unexpected"));

		var result = await setup.Provider.RotateKeyAsync(
			"orders",
			EncryptionAlgorithm.Aes256Gcm,
			null,
			null,
			CancellationToken.None);

		result.Success.ShouldBeFalse();
		result.ErrorMessage!.ShouldContain("unexpected");
	}

	[Fact]
	public async Task DeleteKeyAsync_ReturnsTrue_WhenDeleteSucceeds()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.UpdateEncryptionKeyConfigAsync("dispatch-orders", A<UpdateKeyRequestOptions>._, "transit"))
			.Returns(Task.CompletedTask);
		A.CallTo(() => setup.Transit.DeleteEncryptionKeyAsync("dispatch-orders", "transit"))
			.Returns(Task.CompletedTask);

		var deleted = await setup.Provider.DeleteKeyAsync("orders", 30, CancellationToken.None);

		// Vault destroys transit key material immediately (irrecoverable on return) regardless of the
		// retention window — the tri-state outcome is Completed / irreversible now.
		deleted.State.ShouldBe(KeyDestructionState.Completed);
		deleted.IsIrreversibleNow.ShouldBeTrue();
	}

	[Fact]
	public async Task DeleteKeyAsync_ReturnsFalse_WhenKeyNotFound()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.UpdateEncryptionKeyConfigAsync("dispatch-orders", A<UpdateKeyRequestOptions>._, "transit"))
			.Throws(new VaultApiException(System.Net.HttpStatusCode.NotFound, "missing"));

		var deleted = await setup.Provider.DeleteKeyAsync("orders", 30, CancellationToken.None);

		deleted.State.ShouldBe(KeyDestructionState.NotFound);
	}

	[Fact]
	public async Task SuspendKeyAsync_ReturnsTrue_WhenUpdateSucceeds()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = CreateKeyInfo(4, includeVersionKeys: true) }));
		A.CallTo(() => setup.Transit.UpdateEncryptionKeyConfigAsync("dispatch-orders", A<UpdateKeyRequestOptions>._, "transit"))
			.Returns(Task.CompletedTask);

		var suspended = await setup.Provider.SuspendKeyAsync("orders", "maintenance", CancellationToken.None);

		suspended.ShouldBeTrue();
	}

	[Fact]
	public async Task SuspendKeyAsync_ReturnsFalse_WhenKeyNotFound()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Throws(new VaultApiException(System.Net.HttpStatusCode.NotFound, "missing"));

		var suspended = await setup.Provider.SuspendKeyAsync("orders", "maintenance", CancellationToken.None);

		suspended.ShouldBeFalse();
	}

	[Fact]
	public async Task SuspendKeyAsync_ReturnsFalse_WhenTransitReturnsNoData()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = default! }));

		var suspended = await setup.Provider.SuspendKeyAsync("orders", "maintenance", CancellationToken.None);

		suspended.ShouldBeFalse();
	}

	[Fact]
	public async Task SuspendKeyAsync_DoesNotUseTheRejectedMinEncryptionVersionMechanism()
	{
		// vihqw6 (MS-A7 · SECURITY) — author≠impl regression lock. REPLACES the prior
		// _RaisesMinimumEncryptionVersionAboveLatest assertion, whose premise was infeasible: HashiCorp Vault
		// Transit CAPS min_encryption_version at the latest key version (setting it above → 400), so the prior
		// "fix" threw a VaultApiException on its own happy path and never suspended (SENTINEL review 16498).
		//
		// SA pin (16528/16541): suspension is a DURABLE Vault KV marker — written by SuspendKeyAsync and read
		// back at the GetKey* gate as KeyStatus.Suspended — NOT a Transit key-config mutation. This lock guards
		// that the rejected mechanism does not return: SuspendKeyAsync MUST NOT call
		// UpdateEncryptionKeyConfigAsync (the min_encryption_version path). RED on the pre-fix impl (which DID
		// call it with the rejected options). The durable cross-process persistence + block-both behavior is
		// proven end-to-end against REAL Vault in VaultKeyProviderIntegrationShould (a mock cannot enforce
		// Vault's server-side validation — the very gap that let the original bug ship green).
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = CreateKeyInfo(4, includeVersionKeys: true) }));

		var suspended = await setup.Provider.SuspendKeyAsync("orders", "compromised", CancellationToken.None);

		suspended.ShouldBeTrue();
		A.CallTo(() => setup.Transit.UpdateEncryptionKeyConfigAsync(
				A<string>._, A<UpdateKeyRequestOptions>._, A<string>._))
			.MustNotHaveHappened();
	}

	// Transit has no recovery window: a key it no longer holds cannot be brought back. That is what lets this
	// provider answer IKeyDestructionStatusProvider at all, and these arms hold it to the same bar as a
	// soft-deleting store -- it must answer from the live backend, and it must never answer "destroyed" for a
	// key it merely failed to read.
	[Fact]
	public async Task IsKeyDestroyedAsync_ReportsNotDestroyed_WhileTransitStillHoldsTheKey()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = CreateKeyInfo(2, includeVersionKeys: true) }));

		(await setup.Provider.IsKeyDestroyedAsync("orders", CancellationToken.None)).ShouldBeFalse();
	}

	[Fact]
	public async Task IsKeyDestroyedAsync_ReportsDestroyed_WhenTransitHasNoSuchKey()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Throws(new VaultApiException("no existing key named dispatch-orders"));

		(await setup.Provider.IsKeyDestroyedAsync("orders", CancellationToken.None)).ShouldBeTrue();
	}

	[Fact]
	public async Task IsKeyDestroyedAsync_ReportsDestroyed_WhenTransitAnswersWithoutKeyData()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = default! }));

		(await setup.Provider.IsKeyDestroyedAsync("orders", CancellationToken.None)).ShouldBeTrue();
	}

	// "Could not ask" is not "destroyed". A vault that refuses the read -- sealed, permission denied, a bad
	// request -- must surface as a failure, because confirming an erasure on it would certify destruction the
	// provider never established.
	[Fact]
	public async Task IsKeyDestroyedAsync_Throws_WhenTheVaultCannotBeAsked()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Throws(new VaultApiException(System.Net.HttpStatusCode.BadRequest, "invalid request"));

		_ = await Should.ThrowAsync<VaultApiException>(
			() => setup.Provider.IsKeyDestroyedAsync("orders", CancellationToken.None));
	}

	// The metadata cache describes a key as it was read, which is exactly the key that has since been deleted.
	// Answering destruction from it would report a destroyed key as live forever, so the read goes to Transit.
	[Fact]
	public async Task IsKeyDestroyedAsync_AsksTransit_AndNotTheMetadataCache()
	{
		var setup = CreateProviderWithTransit();
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = CreateKeyInfo(2, includeVersionKeys: true) }));
		_ = await setup.Provider.GetKeyAsync("orders", CancellationToken.None);

		// The key is deleted after the cache was populated.
		A.CallTo(() => setup.Transit.ReadEncryptionKeyAsync("dispatch-orders", "transit", A<string?>._))
			.Throws(new VaultApiException("no existing key named dispatch-orders"));

		(await setup.Provider.IsKeyDestroyedAsync("orders", CancellationToken.None)).ShouldBeTrue();
	}

	[Fact]
	public async Task IsKeyDestroyedAsync_RejectsAnEmptyKeyId()
	{
		var setup = CreateProviderWithTransit();

		_ = await Should.ThrowAsync<ArgumentException>(
			() => setup.Provider.IsKeyDestroyedAsync(string.Empty, CancellationToken.None));
	}

	private static VaultOptions CreateValidOptions() =>
		new()
		{
			VaultUri = new Uri("http://127.0.0.1:8200"),
			Keys = new() { KeyNamePrefix = "dispatch-" },
			Auth =
			{
				AuthMethod = VaultAuthMethod.Token,
				Token = "unit-token"
			}
		};

	private static (VaultKeyProvider Provider, ITransitSecretsEngine Transit) CreateProviderWithTransit()
	{
		var provider = new VaultKeyProvider(
			Microsoft.Extensions.Options.Options.Create(CreateValidOptions()),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<VaultKeyProvider>.Instance);

		var transit = A.Fake<ITransitSecretsEngine>();
		var secrets = A.Fake<ISecretsEngine>();
		var v1 = A.Fake<IVaultClientV1>();
		var client = new VaultClient(new VaultClientSettings("http://127.0.0.1:8200", new TokenAuthMethodInfo("unit-token")));
		A.CallTo(() => v1.Secrets).Returns(secrets);
		A.CallTo(() => secrets.Transit).Returns(transit);

		SetPrivateField(client, "<V1>k__BackingField", v1);
		SetPrivateField(provider, "_vaultClient", client);

		return (provider, transit);
	}

	private static EncryptionKeyInfo CreateKeyInfo(int latestVersion, bool includeVersionKeys, DateTimeOffset? createdOn = null)
	{
		var keys = new Dictionary<string, object>(StringComparer.Ordinal);
		if (includeVersionKeys)
		{
			// Transit reports a creation time for EVERY version it holds, and the mapping reads the one
			// belonging to the version being described. This previously populated versions 1 and 2 whatever
			// latestVersion said, which was only ever valid because the mapping read version 1 regardless --
			// so a fixture claiming version 4 supplied no instant for it.
			//
			// The LATEST version carries the caller's instant, because that is the version the mapping
			// describes by default and what every ordering assertion here means; earlier versions are stamped
			// progressively earlier, as a real rotation history is.
			var latestCreated = createdOn ?? DateTimeOffset.UtcNow;
			for (var version = 1; version <= latestVersion; version++)
			{
				keys[version.ToString(CultureInfo.InvariantCulture)] =
					new Dictionary<string, object>(StringComparer.Ordinal)
					{
						["creation_time"] = latestCreated.AddDays(version - latestVersion)
					};
			}
		}

		return new EncryptionKeyInfo
		{
			LatestVersion = latestVersion,
			Type = TransitKeyType.aes256_gcm96,
			DeletionAllowed = false,
			Keys = keys
		};
	}

	private static void SetPrivateField<T>(object instance, string fieldName, T value)
	{
		var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
		field.ShouldNotBeNull();
		field!.SetValue(instance, value);
	}
}
