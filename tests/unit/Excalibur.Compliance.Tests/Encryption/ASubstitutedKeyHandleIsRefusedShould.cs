// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Encryption;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Compliance.Tests.Encryption;

/// <summary>
/// Pins the refusal of a key-management provider that returns metadata for a DIFFERENT handle than the
/// one requested.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS IS A COMPLIANCE DEFECT AND NOT A CONFIGURATION ERROR. Erasure derives the key to destroy from
/// the handle it REQUESTED and records the destruction against that handle. A later compliance read looks
/// up the handle the ENVELOPE recorded. Nothing compared the two, so a provider that substituted a handle
/// wrote an envelope naming a key the framework will never derive again — and the consequence is not a
/// failed encryption but a permanently wrong answer on an auditor-facing path: the key is destroyed, the
/// data is unrecoverable, and the read reports the subject as NOT ERASED, forever.
/// </para>
/// <para>
/// WHY IT IS REACHABLE. <c>IKeyManagementProvider</c> is a consumer-implementable contract — the framework
/// ships a conformance kit for it, which is advertisement by construction — and the substitution happened
/// at a point with no guard. So the path is one a consumer who did exactly what the documentation invites
/// can take.
/// </para>
/// <para>
/// WHY FAIL-CLOSED IS THE RIGHT DIRECTION HERE, when the project's own rule is that optional
/// infrastructure fails OPEN. Refusing an encryption is loud and recoverable: the caller gets an exception
/// naming both handles. Admitting it is silent and unrecoverable, and the thing lost is a data subject's
/// erasure evidence. The discriminator the project uses is SILENCE, not severity, and this is the silent
/// side.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ASubstitutedKeyHandleIsRefusedShould
{
	private const string Requested = "subject-key-handle";
	private const string Substituted = "a-different-handle";

	[Fact]
	public async Task RefuseAnEncryptionWhoseProviderReturnedADifferentHandle()
	{
		var keyProvider = A.Fake<IKeyManagementProvider>(o => o.Implements<IKeyMaterialProvider>());

		// The substitution: asked for one handle, hands back metadata for another.
		_ = A.CallTo(() => keyProvider.GetKeyAsync(Requested, A<CancellationToken>._))
			.Returns(Task.FromResult<KeyMetadata?>(Metadata(Substituted)));

		using var provider = new AesGcmEncryptionProvider(
			keyProvider,
			NullLogger<AesGcmEncryptionProvider>.Instance);

		var failure = await Should.ThrowAsync<EncryptionException>(
			() => provider.EncryptAsync(
				"personal data"u8.ToArray(),
				new EncryptionContext { KeyId = Requested, TenantId = TenantDefaults.DefaultTenantId },
				CancellationToken.None));

		failure.ErrorCode.ShouldBe(
			EncryptionErrorCode.KeyNotFound,
			"the requested handle was not served, so from the caller's point of view the key they asked "
			+ "for was not found. Any other code invites a retry against a provider that will substitute "
			+ "again.");

		failure.Message.ShouldContain(
			Requested,
			Case.Sensitive);

		failure.Message.ShouldContain(
			Substituted,
			Case.Sensitive);
	}

	[Fact]
	public async Task StillEncryptWhenTheProviderHonoursTheRequestedHandle()
	{
		// THE LIVENESS HALF, and it is not ceremony: a guard comparing a requested handle to a returned
		// one is satisfied trivially by a provider that refuses everything, and an over-broad version of
		// this guard would refuse every legitimate encryption. This arm fails if the comparison is
		// inverted or if it is applied where it must not be.
		var keyProvider = A.Fake<IKeyManagementProvider>(o => o.Implements<IKeyMaterialProvider>());

		_ = A.CallTo(() => keyProvider.GetKeyAsync(Requested, A<CancellationToken>._))
			.Returns(Task.FromResult<KeyMetadata?>(Metadata(Requested)));
		_ = A.CallTo(() => ((IKeyMaterialProvider)keyProvider).GetKeyMaterialAsync(
				A<string>._, A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new byte[32]));

		using var provider = new AesGcmEncryptionProvider(
			keyProvider,
			NullLogger<AesGcmEncryptionProvider>.Instance);

		var envelope = await provider.EncryptAsync(
			"personal data"u8.ToArray(),
			new EncryptionContext { KeyId = Requested, TenantId = TenantDefaults.DefaultTenantId },
			CancellationToken.None);

		envelope.KeyId.ShouldBe(
			Requested,
			"a provider that honoured the request must still encrypt, and the envelope must record the "
			+ "handle that was asked for — which is the handle erasure will derive and destroy.");
	}

	[Fact]
	public async Task StillEncryptOnTheActiveKeyPathWhereNoHandleWasRequested()
	{
		// THE OVER-GUARD SIDE, which the other liveness arm does NOT cover and which is the half that
		// usually has no arm at all. When no handle is requested the provider returns whichever key is
		// ACTIVE, so its handle legitimately differs from the (empty) requested one. A guard that
		// dropped its emptiness term would compare them anyway and refuse EVERY ordinary encryption in
		// the framework -- and that failure would read as correct enforcement rather than as a break.
		var keyProvider = A.Fake<IKeyManagementProvider>(o => o.Implements<IKeyMaterialProvider>());

		_ = A.CallTo(() => keyProvider.GetActiveKeyAsync(A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult<KeyMetadata?>(Metadata("whichever-key-is-active")));
		_ = A.CallTo(() => ((IKeyMaterialProvider)keyProvider).GetKeyMaterialAsync(
				A<string>._, A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new byte[32]));

		using var provider = new AesGcmEncryptionProvider(
			keyProvider,
			NullLogger<AesGcmEncryptionProvider>.Instance);

		var envelope = await provider.EncryptAsync(
			"personal data"u8.ToArray(),
			new EncryptionContext { TenantId = TenantDefaults.DefaultTenantId },
			CancellationToken.None);

		envelope.KeyId.ShouldBe(
			"whichever-key-is-active",
			"the active-key path must still encrypt and must record the handle the provider chose. This "
			+ "is not a substitution: nothing was requested, so nothing was substituted.");
	}

	private static KeyMetadata Metadata(string keyId) => new()
	{
		KeyId = keyId,
		Version = 1,
		Status = KeyStatus.Active,
		Algorithm = EncryptionAlgorithm.Aes256Gcm,
		CreatedAt = DateTimeOffset.UnixEpoch,
		IsFipsCompliant = true,
	};
}
