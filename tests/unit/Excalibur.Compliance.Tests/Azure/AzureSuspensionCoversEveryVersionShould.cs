// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;

using Azure;

using Excalibur.Compliance;

namespace Excalibur.Compliance.Tests.Azure;

/// <summary>
/// Suspending a key suspends the KEY: every version is disabled, so nothing written before the last rotation
/// stays decryptable through an older version. Reactivating re-enables exactly the versions suspension
/// disabled, and a version someone had disabled beforehand stays disabled.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AzureSuspensionCoversEveryVersionShould
{
	private const string SuspendedTag = "excalibur:suspended";

	[Fact]
	public async Task DisableEveryVersionOfTheKey()
	{
		using var vault = TwoVersionVault();
		using var sut = vault.CreateProvider();

		(await sut.SuspendKeyAsync(StubVault.KeyId, "incident", CancellationToken.None)).ShouldBeTrue();

		vault.Versions.ShouldAllBe(v => !v.Enabled);
		(await sut.GetKeyVersionAsync(StubVault.KeyId, vault.Versions[0].Number, CancellationToken.None)).ShouldNotBeNull().Status.ShouldBe(KeyStatus.Suspended);
		(await sut.GetKeyVersionAsync(StubVault.KeyId, vault.Versions[1].Number, CancellationToken.None)).ShouldNotBeNull().Status.ShouldBe(KeyStatus.Suspended);
	}

	[Fact]
	public async Task ReEnableEveryVersionItDisabled()
	{
		using var vault = TwoVersionVault();
		using var sut = vault.CreateProvider();
		_ = await sut.SuspendKeyAsync(StubVault.KeyId, "incident", CancellationToken.None);

		(await sut.ReactivateKeyAsync(StubVault.KeyId, CancellationToken.None)).ShouldBeTrue();

		vault.Versions.ShouldAllBe(v => v.Enabled);
		vault.Versions.ShouldAllBe(v => !v.Tags.ContainsKey(SuspendedTag) || v.Tags[SuspendedTag] != "true");
		(await sut.GetKeyAsync(StubVault.KeyId, CancellationToken.None)).ShouldNotBeNull().Status.ShouldBe(KeyStatus.Active);
	}

	[Fact]
	public async Task ReactivateAKeyWhoseVersionsCarryNoOtherTags()
	{
		// An update that sends no tags leaves a version's tags as they were, so a mark cannot be cleared by
		// removing it when it is the only tag there is. The stub vault keeps tags it is not sent.
		using var vault = TwoVersionVault();
		using var sut = vault.CreateProvider();
		_ = await sut.SuspendKeyAsync(StubVault.KeyId, "incident", CancellationToken.None);
		_ = await sut.ReactivateKeyAsync(StubVault.KeyId, CancellationToken.None);

		(await sut.GetKeyAsync(StubVault.KeyId, CancellationToken.None)).ShouldNotBeNull().Status.ShouldBe(KeyStatus.Active);

		// And a second suspension still covers every version: none is mistaken for one disabled beforehand.
		_ = await sut.SuspendKeyAsync(StubVault.KeyId, "again", CancellationToken.None);
		_ = await sut.ReactivateKeyAsync(StubVault.KeyId, CancellationToken.None);
		vault.Versions.ShouldAllBe(v => v.Enabled);
	}

	[Fact]
	public async Task LeaveDisabledAVersionThatWasDisabledBeforeTheSuspension()
	{
		using var vault = new StubVault();
		var retired = vault.AddVersion(enabled: false);
		_ = vault.AddVersion();
		using var sut = vault.CreateProvider();

		_ = await sut.SuspendKeyAsync(StubVault.KeyId, "incident", CancellationToken.None);
		retired.Tags.ShouldNotContainKey(SuspendedTag);

		_ = await sut.ReactivateKeyAsync(StubVault.KeyId, CancellationToken.None);

		retired.Enabled.ShouldBeFalse("reactivation undoes the suspension, not a disablement that predates it");
		vault.Versions[^1].Enabled.ShouldBeTrue();
	}

	[Fact]
	public async Task NotReportSuccessWhenDisablingStopsPartWay_AndFinishOnARepeat()
	{
		using var vault = TwoVersionVault();
		vault.UpdatesBeforeFailure = 1;
		using var sut = vault.CreateProvider();

		_ = await Should.ThrowAsync<RequestFailedException>(
			() => sut.SuspendKeyAsync(StubVault.KeyId, "incident", CancellationToken.None));

		vault.Versions.Count(static v => v.Enabled).ShouldBe(1, "the arrangement must leave the job half done");

		vault.UpdatesBeforeFailure = int.MaxValue;

		(await sut.SuspendKeyAsync(StubVault.KeyId, "incident", CancellationToken.None)).ShouldBeTrue();
		vault.Versions.ShouldAllBe(v => !v.Enabled);
	}

	[Theory]
	[InlineData(HttpStatusCode.NotFound)]
	[InlineData(HttpStatusCode.Forbidden)]
	public async Task ReactivateAKeyTheVaultRefusesToReturn(HttpStatusCode refusal)
	{
		using var vault = TwoVersionVault();
		vault.DisabledReadStatus = refusal;
		using var sut = vault.CreateProvider();
		_ = await sut.SuspendKeyAsync(StubVault.KeyId, "incident", CancellationToken.None);

		(await sut.ReactivateKeyAsync(StubVault.KeyId, CancellationToken.None)).ShouldBeTrue();

		vault.Versions.ShouldAllBe(v => v.Enabled);
	}

	[Fact]
	public async Task ReportAKeyThatDoesNotExistAsNotSuspendedAndNotReactivated()
	{
		using var vault = new StubVault();
		using var sut = vault.CreateProvider();

		(await sut.SuspendKeyAsync(StubVault.KeyId, "incident", CancellationToken.None)).ShouldBeFalse();
		(await sut.ReactivateKeyAsync(StubVault.KeyId, CancellationToken.None)).ShouldBeFalse();
	}

	[Theory]
	[InlineData(HttpStatusCode.NotFound)]
	[InlineData(HttpStatusCode.Forbidden)]
	[InlineData(HttpStatusCode.OK)]
	public async Task RefuseToRotateASuspendedKey(HttpStatusCode disabledRead)
	{
		using var vault = TwoVersionVault();
		vault.DisabledReadStatus = disabledRead;
		using var sut = vault.CreateProvider();
		_ = await sut.SuspendKeyAsync(StubVault.KeyId, "incident", CancellationToken.None);

		var ex = await Should.ThrowAsync<InvalidOperationException>(
			() => sut.RotateKeyAsync(StubVault.KeyId, EncryptionAlgorithm.Aes256Gcm, null, null, CancellationToken.None));

		ex.Message.ShouldContain("suspended");
		vault.Requests.ShouldNotContain(r => r.Method == "POST");
		vault.Versions.Count.ShouldBe(2);
	}

	[Fact]
	public async Task NotCreateAKeyOverASuspendedOneWhenProvisioning()
	{
		using var vault = TwoVersionVault();
		using var sut = vault.CreateProvider();
		_ = await sut.SuspendKeyAsync(StubVault.KeyId, "incident", CancellationToken.None);

		var found = await sut.CreateKeyIfAbsentAsync(StubVault.KeyId, EncryptionAlgorithm.Aes256Gcm, null, CancellationToken.None);

		found.Status.ShouldBe(KeyStatus.Suspended);
		vault.Versions.Count.ShouldBe(2);
	}

	private static StubVault TwoVersionVault()
	{
		var vault = new StubVault();
		_ = vault.AddVersion();
		_ = vault.AddVersion();
		return vault;
	}
}
