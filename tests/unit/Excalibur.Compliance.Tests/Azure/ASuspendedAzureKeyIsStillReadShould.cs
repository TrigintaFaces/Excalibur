// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;

using Azure;

using Excalibur.Compliance;

namespace Excalibur.Compliance.Tests.Azure;

/// <summary>
/// Suspending a key disables it in the vault, and a vault may then refuse to return it. A refused read is
/// not "no such key": the provider consults what the vault lists, which still shows a disabled version, and
/// reports that version as suspended. Whichever status the vault refuses with, the answer is the same.
/// </summary>
/// <remarks>
/// SAFETY and LIVENESS are paired: a refused read of a DISABLED version reports Suspended, and a refused read
/// of a key that is not disabled is not turned into a suspended key -- it stays what it was, absent for a
/// not-found and an error for a forbidden read.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ASuspendedAzureKeyIsStillReadShould
{
	[Theory]
	[InlineData(HttpStatusCode.NotFound)]
	[InlineData(HttpStatusCode.Forbidden)]
	public async Task ReportADisabledKeyAsSuspendedWhenTheVaultRefusesTheRead(HttpStatusCode refusal)
	{
		using var vault = new StubVault { DisabledReadStatus = refusal };
		_ = vault.AddVersion(enabled: false);
		using var sut = vault.CreateProvider();

		var key = await sut.GetKeyAsync(StubVault.KeyId, CancellationToken.None);

		key.ShouldNotBeNull();
		key.Version.ShouldBe(vault.Versions[0].Number);
		key.Status.ShouldBe(KeyStatus.Suspended);
	}

	[Theory]
	[InlineData(HttpStatusCode.NotFound)]
	[InlineData(HttpStatusCode.Forbidden)]
	public async Task ReportADisabledVersionAsSuspendedWhenTheVaultRefusesTheRead(HttpStatusCode refusal)
	{
		using var vault = new StubVault { DisabledReadStatus = refusal };
		_ = vault.AddVersion(enabled: false);
		_ = vault.AddVersion();
		using var sut = vault.CreateProvider();

		var key = await sut.GetKeyVersionAsync(StubVault.KeyId, vault.Versions[0].Number, CancellationToken.None);

		key.ShouldNotBeNull();
		key.Version.ShouldBe(vault.Versions[0].Number);
		key.Status.ShouldBe(KeyStatus.Suspended);
	}

	[Theory]
	[InlineData(HttpStatusCode.NotFound)]
	[InlineData(HttpStatusCode.Forbidden)]
	public async Task ListASuspendedKeyTheVaultRefusesToReturn(HttpStatusCode refusal)
	{
		using var vault = new StubVault { DisabledReadStatus = refusal };
		_ = vault.AddVersion(enabled: false);
		using var sut = vault.CreateProvider();

		var suspended = await sut.ListKeysAsync(KeyStatus.Suspended, null, CancellationToken.None);

		suspended.ShouldHaveSingleItem().KeyId.ShouldBe(StubVault.KeyId);
		(await sut.ListKeysAsync(KeyStatus.Active, null, CancellationToken.None)).ShouldBeEmpty();
	}

	[Theory]
	[InlineData(HttpStatusCode.NotFound)]
	[InlineData(HttpStatusCode.Forbidden)]
	public async Task ReportTheVersionThatWrappedADataKeyAsSuspendedRatherThanGone(HttpStatusCode refusal)
	{
		using var vault = new StubVault { DisabledReadStatus = refusal };
		var version = vault.AddVersion(enabled: false);
		using var sut = vault.CreateProvider();

		var wrapping = await sut.GetWrappingKeyVersionAsync(
			StubVault.KeyId,
			new WrappedDataKey { CiphertextBlob = [1, 2, 3], WrappingKeyId = StubVault.Kid(version.Id), Algorithm = "RSA-OAEP-256" },
			CancellationToken.None);

		wrapping.ShouldNotBeNull();
		wrapping.Status.ShouldBe(KeyStatus.Suspended);
	}

	[Fact]
	public async Task ReportAKeyThatDoesNotExistAsAbsent()
	{
		using var vault = new StubVault();
		using var sut = vault.CreateProvider();

		(await sut.GetKeyAsync(StubVault.KeyId, CancellationToken.None)).ShouldBeNull();
	}

	[Fact]
	public async Task SurfaceAForbiddenReadOfAKeyThatIsNotDisabled()
	{
		using var vault = new StubVault { ForbidEveryRead = true };
		_ = vault.AddVersion();
		using var sut = vault.CreateProvider();

		var ex = await Should.ThrowAsync<RequestFailedException>(() => sut.GetKeyAsync(StubVault.KeyId, CancellationToken.None));

		ex.Status.ShouldBe(403);
	}

	[Fact]
	public async Task NotConsultTheVersionListingWhenTheReadSucceeds()
	{
		using var vault = new StubVault();
		_ = vault.AddVersion();
		using var sut = vault.CreateProvider();

		_ = await sut.GetKeyAsync(StubVault.KeyId, CancellationToken.None);

		vault.Requests.ShouldHaveSingleItem().Path.TrimEnd('/').ShouldBe("/keys/" + StubVault.KeyName);
	}
}
