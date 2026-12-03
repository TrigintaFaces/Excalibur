// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Compliance.Azure;

using Excalibur.Dispatch.Integration.Tests.KeyManagement.Fixtures;

using Excalibur.Testing.Conformance;

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Integration.Tests.KeyManagement;

/// <summary>
/// Conformance tests binding <see cref="KeyManagementProviderConformanceTestKit"/> to the REAL
/// <see cref="AzureKeyVaultProvider"/> over the real Azure SDK clients, against the Lowkey Vault emulator
/// (see <see cref="LowkeyVaultContainerFixture"/>) -- not a mocked <c>KeyClient</c>.
/// </summary>
/// <remarks>
/// <para>
/// Key Vault is the one provider in the family with a soft-delete recovery window: a deleted key is not
/// found by name, yet its material is recoverable until it is purged. The emulator reproduces that (a
/// deleted key answers 404 by name, 200 under deleted keys, and 409 on re-creation of its name), so the
/// deletion and recoverability arms run here against the behaviour they were written to pin.
/// </para>
/// <para>
/// No arm is overridden or weakened. A red arm is a finding about the provider, the kit's contract, or the
/// emulator -- not something to be made green in this file.
/// </para>
/// <para>
/// <b>Isolation without a fresh server per test:</b> <see cref="AzureKeyVaultProvider.ListKeysAsync"/>
/// filters by <see cref="AzureKeyVaultOptions.KeyNamePrefix"/>, so <see cref="CreateProvider"/> mints a new
/// random prefix on every call and each provider instance sees only the keys it created.
/// </para>
/// </remarks>
[Collection(LowkeyVaultTestCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "Compliance")]
[Trait("Pattern", "PROVIDER")]
public sealed class AzureKeyVaultKeyManagementProviderConformanceTests : KeyManagementProviderConformanceTestKit, IDisposable
{
	private readonly LowkeyVaultContainerFixture _fixture;
	private readonly List<IMemoryCache> _caches = [];
	private readonly Dictionary<IKeyManagementProvider, string> _prefixes = new(ReferenceEqualityComparer.Instance);

	public AzureKeyVaultKeyManagementProviderConformanceTests(LowkeyVaultContainerFixture fixture) => _fixture = fixture;

	/// <inheritdoc />
	protected override IKeyManagementProvider CreateProvider()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"KeyManagementProviderConformanceTestKit arms against AzureKeyVaultProvider must run against a "
			+ "real Key Vault API (Lowkey Vault) -- never skipped. "
			+ (_fixture.InitializationError ?? "Lowkey Vault container required."));

		return OpenProvider($"cf-{Guid.NewGuid():N}-");
	}

	/// <inheritdoc />
	/// <remarks>
	/// Key Vault has no conditional create: creating a key and adding a version to one are the same request.
	/// Callers that provision one absent key at the same moment therefore each create a version, and this
	/// suite is held to the non-atomic contract. What keeps that from being a free pass is the arm itself: it
	/// fails unless a round really does produce two versions, which against this emulator every round does.
	/// </remarks>
	protected override bool ProvisionsAtomically => false;

	/// <inheritdoc />
	/// <remarks>A second provider over the same key name prefix, with a cache of its own.</remarks>
	protected override IKeyManagementProvider OpenSecondInstance(IKeyManagementProvider provider) =>
		OpenProvider(_prefixes[provider]);

	private AzureKeyVaultProvider OpenProvider(string keyNamePrefix)
	{
		var cache = new MemoryCache(new MemoryCacheOptions());
		_caches.Add(cache);

		var provider = new AzureKeyVaultProvider(
			Microsoft.Extensions.Options.Options.Create(_fixture.CreateProviderOptions(keyNamePrefix)),
			cache,
			NullLogger<AzureKeyVaultProvider>.Instance);

		_prefixes[provider] = keyNamePrefix;
		return provider;
	}

	/// <inheritdoc />
	/// <remarks>
	/// Key Vault names versions with opaque identifiers, so this provider reports an ordinal it records on
	/// each version it mints, starting well above one; versions it did not mint report a derived number. The
	/// kit's version-count arm is therefore recorded as skipped. What still shows that provisioning and
	/// rotation produce one version each is this provider's own unit tests, which read the vault's version
	/// listing directly; no arm of this suite counts versions.
	/// </remarks>
	protected override bool NumbersVersionsDenselyFromOne => false;

	public void Dispose()
	{
		foreach (var cache in _caches)
		{
			cache.Dispose();
		}
	}

	#region Suite wiring guard

	[Fact]
	public override Task ConformanceSuite_ShouldWireEveryArm() => base.ConformanceSuite_ShouldWireEveryArm();

	#endregion Suite wiring guard

	#region GetKey Tests

	[Fact]
	public Task GetKeyAsync_NonExistent_ShouldReturnNull_Test() =>
		GetKeyAsync_NonExistent_ShouldReturnNull();

	[Fact]
	public Task GetKeyAsync_NullKeyId_ShouldThrowArgumentException_Test() =>
		GetKeyAsync_NullKeyId_ShouldThrowArgumentException();

	[Fact]
	public Task GetKeyAsync_ExistingKey_ShouldReturnLatestVersion_Test() =>
		GetKeyAsync_ExistingKey_ShouldReturnLatestVersion();

	#endregion GetKey Tests

	#region GetKeyVersion Tests

	[Fact]
	public Task GetKeyVersionAsync_NonExistentVersion_ShouldReturnNull_Test() =>
		GetKeyVersionAsync_NonExistentVersion_ShouldReturnNull();

	[Fact]
	public Task GetKeyVersionAsync_ExistingVersion_ShouldReturnCorrectMetadata_Test() =>
		GetKeyVersionAsync_ExistingVersion_ShouldReturnCorrectMetadata();

	#endregion GetKeyVersion Tests

	#region ListKeys Tests

	[Fact]
	public Task ListKeysAsync_NoKeys_ShouldReturnEmptyList_Test() =>
		ListKeysAsync_NoKeys_ShouldReturnEmptyList();

	[Fact]
	public Task ListKeysAsync_FilterByStatus_ShouldFilterCorrectly_Test() =>
		ListKeysAsync_FilterByStatus_ShouldFilterCorrectly();

	[Fact]
	public Task ListKeysAsync_FilterByPurpose_ShouldFilterCorrectly_Test() =>
		ListKeysAsync_FilterByPurpose_ShouldFilterCorrectly();

	#endregion ListKeys Tests

	#region RotateKey Tests

	[Fact]
	public Task RotateKeyAsync_NewKey_ShouldCreateVersion1_Test() =>
		RotateKeyAsync_NewKey_ShouldCreateVersion1();

	[Fact]
	public Task RotateKeyAsync_ExistingKey_ShouldCreateNewVersionAndMarkOldDecryptOnly_Test() =>
		RotateKeyAsync_ExistingKey_ShouldCreateNewVersionAndMarkOldDecryptOnly();

	/// <returns>A completed task when the arm passes.</returns>
	[Fact]
	public Task RotateKeyAsync_NewKey_ShouldCreateAnActiveVersionThatResolves_Test() =>
		RotateKeyAsync_NewKey_ShouldCreateAnActiveVersionThatResolves();

	/// <returns>A completed task when the arm passes.</returns>
	[Fact]
	public Task CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldAllResolve_Test() =>
		CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldAllResolve();

	[Fact]
	public Task RotateKeyAsync_NullKeyId_ShouldThrowArgumentException_Test() =>
		RotateKeyAsync_NullKeyId_ShouldThrowArgumentException();

	#endregion RotateKey Tests

	#region DeleteKey Tests

	[Fact]
	public Task DeleteKeyAsync_NonExistent_ShouldReturnFalse_Test() =>
		DeleteKeyAsync_NonExistent_ShouldReturnFalse();

	[Fact]
	public Task DeleteKeyAsync_ExistingKey_ShouldScheduleForDestruction_Test() =>
		DeleteKeyAsync_ExistingKey_ShouldScheduleForDestruction();

	/// <returns>A completed task when the arm passes.</returns>
	[Fact]
	public Task CreateKeyIfAbsentAsync_WhenAbsent_ShouldCreateOneActiveVersion_Test() =>
		CreateKeyIfAbsentAsync_WhenAbsent_ShouldCreateOneActiveVersion();

	/// <returns>A completed task when the arm passes.</returns>
	[Fact]
	public Task CreateKeyIfAbsentAsync_WhenPresent_ShouldNotRotateOrDemote_Test() =>
		CreateKeyIfAbsentAsync_WhenPresent_ShouldNotRotateOrDemote();

	/// <returns>A completed task when the arm passes.</returns>
	[Fact]
	public Task CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldNotDemoteEachOther_Test() =>
		CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldNotDemoteEachOther();

	/// <returns>A completed task when the arm passes.</returns>
	[Fact]
	public Task IsKeyDestroyedAsync_AfterZeroRetentionDelete_ShouldAgreeWithTheReportedOutcome_Test() =>
		IsKeyDestroyedAsync_AfterZeroRetentionDelete_ShouldAgreeWithTheReportedOutcome();

	/// <returns>A completed task when the arm passes.</returns>
	[Fact]
	public Task IsKeyDestroyedAsync_ForALiveKey_ShouldReportNotDestroyed_Test() =>
		IsKeyDestroyedAsync_ForALiveKey_ShouldReportNotDestroyed();

	/// <summary>
	/// The arm this deriver exists for. Key Vault answers a soft-deleted key as not found by name for its
	/// whole recovery window, so the lookup cannot tell "recoverable" from "gone"; the destruction status
	/// must, and here it is asked of a vault that really is holding the deleted key.
	/// </summary>
	/// <returns>A completed task when the arm passes.</returns>
	[Fact]
	public Task IsKeyDestroyedAsync_WhileStillRecoverable_ShouldReportNotDestroyed_Test() =>
		IsKeyDestroyedAsync_WhileStillRecoverable_ShouldReportNotDestroyed();

	/// <returns>A completed task when the arm passes.</returns>
	[Fact]
	public Task Generation_ShouldBeStable_AcrossARotation_Test() =>
		Generation_ShouldBeStable_AcrossARotation();

	/// <returns>A completed task when the arm passes.</returns>
	[Fact]
	public Task Generation_ShouldChange_WhenAHandleIsReprovisionedAfterDestruction_Test() =>
		Generation_ShouldChange_WhenAHandleIsReprovisionedAfterDestruction();

	#endregion DeleteKey Tests


	#region SuspendKey Tests

	[Fact]
	public Task SuspendKeyAsync_NonExistent_ShouldReturnFalse_Test() =>
		SuspendKeyAsync_NonExistent_ShouldReturnFalse();

	[Fact]
	public Task SuspendKeyAsync_ExistingKey_ShouldSuspendAllVersions_Test() =>
		SuspendKeyAsync_ExistingKey_ShouldSuspendAllVersions();

	[Fact]
	public Task SuspendKeyAsync_NullReason_ShouldThrowArgumentException_Test() =>
		SuspendKeyAsync_NullReason_ShouldThrowArgumentException();

	#endregion SuspendKey Tests

	#region ReactivateKey Tests

	[Fact]
	public Task ReactivateKeyAsync_NonExistent_ShouldReturnFalse_Test() =>
		ReactivateKeyAsync_NonExistent_ShouldReturnFalse();

	[Fact]
	public Task ReactivateKeyAsync_SuspendedKey_ShouldRestoreToActive_Test() =>
		ReactivateKeyAsync_SuspendedKey_ShouldRestoreToActive();

	#endregion ReactivateKey Tests

	#region GetActiveKey Tests

	[Fact]
	public Task GetActiveKeyAsync_NoActiveKey_ShouldReturnNull_Test() =>
		GetActiveKeyAsync_NoActiveKey_ShouldReturnNull();

	[Fact]
	public Task GetActiveKeyAsync_ActiveKeyExists_ShouldReturnActiveKey_Test() =>
		GetActiveKeyAsync_ActiveKeyExists_ShouldReturnActiveKey();

	[Fact]
	public Task GetActiveKeyAsync_FilterByPurpose_ShouldFilterCorrectly_Test() =>
		GetActiveKeyAsync_FilterByPurpose_ShouldFilterCorrectly();

	[Fact]
	public Task GetActiveKeyAsync_SuspendedKey_ShouldNotReturn_Test() =>
		GetActiveKeyAsync_SuspendedKey_ShouldNotReturn();

	#endregion GetActiveKey Tests

	#region Disposable Tests

	[Fact]
	public Task Disposed_Provider_ShouldThrowObjectDisposedException_Test() =>
		Disposed_Provider_ShouldThrowObjectDisposedException();

	#endregion Disposable Tests
}
