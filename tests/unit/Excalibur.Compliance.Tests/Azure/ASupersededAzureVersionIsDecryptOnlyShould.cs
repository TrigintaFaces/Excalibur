// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;

namespace Excalibur.Compliance.Tests.Azure;

/// <summary>
/// After a rotation, only the current version of a key is reported usable for encryption. Every earlier
/// version is reported decrypt-only, and establishing that costs no request the read was not already making.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ASupersededAzureVersionIsDecryptOnlyShould
{
	[Fact]
	public async Task ReportAnEarlierVersionAsDecryptOnlyAndTheCurrentOneAsActive()
	{
		using var vault = new StubVault();
		_ = vault.AddVersion();
		_ = vault.AddVersion();
		using var sut = vault.CreateProvider();

		var earlier = await sut.GetKeyVersionAsync(StubVault.KeyId, vault.Versions[0].Number, CancellationToken.None);
		var current = await sut.GetKeyVersionAsync(StubVault.KeyId, vault.Versions[1].Number, CancellationToken.None);

		earlier.ShouldNotBeNull().Status.ShouldBe(KeyStatus.DecryptOnly);
		current.ShouldNotBeNull().Status.ShouldBe(KeyStatus.Active);
		(await sut.GetKeyAsync(StubVault.KeyId, CancellationToken.None)).ShouldNotBeNull().Status.ShouldBe(KeyStatus.Active);
	}

	[Fact]
	public async Task ReportTheOnlyVersionOfAKeyAsActive()
	{
		using var vault = new StubVault();
		_ = vault.AddVersion();
		using var sut = vault.CreateProvider();

		var only = await sut.GetKeyVersionAsync(StubVault.KeyId, vault.Versions[0].Number, CancellationToken.None);

		only.ShouldNotBeNull().Status.ShouldBe(KeyStatus.Active);
	}

	[Fact]
	public async Task ReportTheVersionARotationReplacedAsDecryptOnly()
	{
		using var vault = new StubVault();
		_ = vault.AddVersion();
		using var sut = vault.CreateProvider();

		var result = await sut.RotateKeyAsync(StubVault.KeyId, EncryptionAlgorithm.Aes256Gcm, null, null, CancellationToken.None);

		result.Success.ShouldBeTrue(result.ErrorMessage);
		result.PreviousKey.ShouldNotBeNull().Status.ShouldBe(KeyStatus.DecryptOnly);
		result.NewKey.ShouldNotBeNull().Status.ShouldBe(KeyStatus.Active);
	}

	[Fact]
	public async Task AskTheVaultWhichVersionIsCurrentWhenTheListingCannotSay()
	{
		// Two versions created at once by two callers: the same second, and neither replaced the other. The
		// listing does not say which is current, and the vault lists the one that is NOT current first.
		using var vault = new StubVault();
		var listedFirst = vault.AddVersion(created: 1_700_000_000);
		var current = vault.AddVersion(created: 1_700_000_000);
		using var sut = vault.CreateProvider();

		(await sut.GetKeyVersionAsync(StubVault.KeyId, listedFirst.Number, CancellationToken.None))
			.ShouldNotBeNull().Status.ShouldBe(KeyStatus.DecryptOnly);
		(await sut.GetKeyVersionAsync(StubVault.KeyId, current.Number, CancellationToken.None))
			.ShouldNotBeNull().Status.ShouldBe(KeyStatus.Active);

		// It agrees with what a lookup of the key itself returns.
		(await sut.GetKeyAsync(StubVault.KeyId, CancellationToken.None)).ShouldNotBeNull().Version.ShouldBe(current.Number);
	}

	[Fact]
	public async Task ReadAVersionWithTheListingAndOneReadAndNothingElse()
	{
		using var vault = new StubVault();
		_ = vault.AddVersion();
		_ = vault.AddVersion();
		using var sut = vault.CreateProvider();

		_ = await sut.GetKeyVersionAsync(StubVault.KeyId, vault.Versions[0].Number, CancellationToken.None);

		vault.Requests.Select(static r => r.Path).ShouldBe(
		[
			"/keys/" + StubVault.KeyName + "/versions",
			"/keys/" + StubVault.KeyName + "/" + vault.Versions[0].Id,
		]);
	}
}
