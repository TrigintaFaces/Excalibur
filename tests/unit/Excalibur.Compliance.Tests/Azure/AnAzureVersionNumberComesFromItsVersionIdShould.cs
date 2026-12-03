// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Compliance;

namespace Excalibur.Compliance.Tests.Azure;

/// <summary>
/// The number a key version reports is a pure function of the version identifier the vault assigned: nothing
/// is read from or written to the vault to number a version, so the number is the same from every process and
/// cannot be raced. Two versions may map to one number; a lookup by that number then refuses rather than
/// answer about either, and the provider does not report a version it minted into such a collision.
/// </summary>
/// <remarks>
/// The collisions here are REAL: pairs of distinct version ids found by search that map to the same number.
/// The expected numbers come from <see cref="StubVault.NumberOf"/>, which computes them independently of the
/// provider.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AnAzureVersionNumberComesFromItsVersionIdShould
{
	[Fact]
	public async Task ReportTheNumberDerivedFromTheVersionId()
	{
		using var vault = new StubVault();
		var version = vault.AddVersion(id: "0123456789abcdef0123456789abcdef");
		using var sut = vault.CreateProvider();

		var key = await sut.GetKeyAsync(StubVault.KeyId, CancellationToken.None);

		// Pinned as a literal as well as against the independent computation, so that the two cannot drift
		// together: SHA-256("0123456789abcdef0123456789abcdef") ends ...50 61 b7 f9, and 0x5061b7f9 is this.
		key.ShouldNotBeNull().Version.ShouldBe(version.Number);
		version.Number.ShouldBe(PinnedNumber);
	}

	[Fact]
	public async Task IgnoreAnOrdinalRecordedOnTheVersionByAnEarlierRelease()
	{
		using var vault = new StubVault();
		var version = vault.AddVersion();
		version.Tags["excalibur:version"] = "100001";
		using var sut = vault.CreateProvider();

		var key = await sut.GetKeyAsync(StubVault.KeyId, CancellationToken.None);

		key.ShouldNotBeNull().Version.ShouldBe(version.Number);
		(await sut.GetKeyVersionAsync(StubVault.KeyId, 100001, CancellationToken.None)).ShouldBeNull();
	}

	[Fact]
	public async Task RecordNoNumberOnTheVersionsItMints()
	{
		using var vault = new StubVault();
		using var sut = vault.CreateProvider();

		_ = await sut.CreateKeyIfAbsentAsync(StubVault.KeyId, EncryptionAlgorithm.Aes256Gcm, null, CancellationToken.None);
		_ = await sut.RotateKeyAsync(StubVault.KeyId, EncryptionAlgorithm.Aes256Gcm, null, null, CancellationToken.None);

		vault.Versions.Count.ShouldBe(2);
		vault.Versions.ShouldAllBe(v => !v.Tags.ContainsKey("excalibur:version"));
	}

	[Fact]
	public async Task RefuseALookupByANumberTwoVersionsShare_AndStillResolveOneThatIsUnique()
	{
		var (first, second) = StubVault.CollidingIdPairs(1)[0];
		first.ShouldNotBe(second);

		using var vault = new StubVault();
		var a = vault.AddVersion(id: first);
		_ = vault.AddVersion(id: second);
		var unique = vault.AddVersion();
		using var sut = vault.CreateProvider();

		var ex = await Should.ThrowAsync<EncryptionException>(
			() => sut.GetKeyVersionAsync(StubVault.KeyId, a.Number, CancellationToken.None));
		ex.Message.ShouldContain(first);
		ex.Message.ShouldContain(second);

		(await sut.GetKeyVersionAsync(StubVault.KeyId, unique.Number, CancellationToken.None))
			.ShouldNotBeNull().Version.ShouldBe(unique.Number);
	}

	[Fact]
	public async Task NotReportAVersionMintedIntoACollision_AndCreateAgain()
	{
		var (existing, colliding) = StubVault.CollidingIdPairs(1)[0];

		using var vault = new StubVault();
		_ = vault.AddVersion(id: existing);
		vault.MintIds.Enqueue(colliding);
		vault.MintIds.Enqueue("ffffffffffffffffffffffffffffffff");
		using var sut = vault.CreateProvider();

		var result = await sut.RotateKeyAsync(StubVault.KeyId, EncryptionAlgorithm.Aes256Gcm, null, null, CancellationToken.None);

		result.Success.ShouldBeTrue(result.ErrorMessage);
		result.NewKey.ShouldNotBeNull().Version.ShouldBe(StubVault.NumberOf("ffffffffffffffffffffffffffffffff"));
		vault.Requests.Count(static r => r.Method == "POST").ShouldBe(2, "the first version collided, so exactly one more was created");
	}

	[Fact]
	public async Task GiveUpLoudlyWhenEveryAttemptCollides()
	{
		var pairs = StubVault.CollidingIdPairs(3);

		using var vault = new StubVault();
		foreach (var (existing, colliding) in pairs)
		{
			_ = vault.AddVersion(id: existing);
			vault.MintIds.Enqueue(colliding);
		}

		using var sut = vault.CreateProvider();

		var result = await sut.RotateKeyAsync(StubVault.KeyId, EncryptionAlgorithm.Aes256Gcm, null, null, CancellationToken.None);

		result.Success.ShouldBeFalse("a version whose number another version shares must never be reported");
		vault.Requests.Count(static r => r.Method == "POST").ShouldBe(3, "the attempts are bounded");
	}

	[Fact]
	public async Task RotateInOneMutatingRequestThatCarriesEverythingTheNewVersionNeeds()
	{
		using var vault = new StubVault();
		var current = vault.AddVersion();
		current.Tags["excalibur:generation"] = Excalibur.Compliance.KeyGeneration.Mint().ToString();
		current.Tags["excalibur:purpose"] = "orders";
		using var sut = vault.CreateProvider();
		var expiry = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000);

		var result = await sut.RotateKeyAsync(StubVault.KeyId, EncryptionAlgorithm.Aes256Gcm, null, expiry, CancellationToken.None);

		result.Success.ShouldBeTrue(result.ErrorMessage);

		var mutating = vault.Requests.Where(static r => r.Method != "GET").ShouldHaveSingleItem();
		mutating.Method.ShouldBe("POST");
		mutating.Path.ShouldEndWith("/create");

		using var body = JsonDocument.Parse(mutating.Body);
		var root = body.RootElement;
		root.GetProperty("kty").GetString().ShouldBe("RSA", "the key type is carried from the current version, not taken from options");
		root.GetProperty("key_size").GetInt32().ShouldBe(2048, "the key size is carried from the current version");
		root.GetProperty("key_ops").GetArrayLength().ShouldBe(4);
		root.GetProperty("attributes").GetProperty("exp").GetInt64().ShouldBe(1_900_000_000);
		root.GetProperty("tags").GetProperty("excalibur:generation").GetString().ShouldBe(current.Tags["excalibur:generation"]);
		root.GetProperty("tags").GetProperty("excalibur:purpose").GetString().ShouldBe("orders");
		root.GetProperty("tags").TryGetProperty("excalibur:suspended", out _).ShouldBeFalse();
	}

	[Fact]
	public async Task TellTheCurrentVersionFromTheOneItReplacedWhenTheVaultStampsBothWithTheSameSecond()
	{
		using var vault = new StubVault();
		var first = vault.AddVersion();
		using var sut = vault.CreateProvider();

		// The stub stamps a created version with the same second as the one before it.
		var rotated = await sut.RotateKeyAsync(StubVault.KeyId, EncryptionAlgorithm.Aes256Gcm, null, null, CancellationToken.None);
		vault.Versions[1].Created.ShouldBe(first.Created);

		// Listed in either order, the replaced version is the decrypt-only one.
		(await sut.GetKeyVersionAsync(StubVault.KeyId, first.Number, CancellationToken.None))
			.ShouldNotBeNull().Status.ShouldBe(KeyStatus.DecryptOnly);

		vault.Versions.Reverse();
		using var second = vault.CreateProvider();
		(await second.GetKeyVersionAsync(StubVault.KeyId, first.Number, CancellationToken.None))
			.ShouldNotBeNull().Status.ShouldBe(KeyStatus.DecryptOnly);
		(await second.GetKeyVersionAsync(StubVault.KeyId, rotated.NewKey!.Version, CancellationToken.None))
			.ShouldNotBeNull().Status.ShouldBe(KeyStatus.Active);
	}

	private const int PinnedNumber = 1348581369;
}
