// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// <see cref="VerificationMethod.DecryptionFailure"/> exists to catch a discovered location whose key is still
/// live. It must fail on exactly that case, and it must read the inventory with the hash the request holds.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class DecryptionFailureVerificationCannotPassOverALiveKeyShould
{
	private const string SubjectHash = "hash-abc123";

	private readonly IErasureStore _erasureStore = A.Fake<IErasureStore>();
	private readonly IKeyManagementProvider _keyProvider = KeyDestructionFakes.ProviderThatReportsDestruction();
	private readonly IDataInventoryService _inventory = A.Fake<IDataInventoryService>();
	private readonly IAuditStore _auditStore = A.Fake<IAuditStore>();
	private readonly Guid _requestId = Guid.NewGuid();
	private readonly Guid _certificateId = Guid.NewGuid();

	/// <summary>
	/// SAFETY. A discovered location whose key was never deleted (so it is absent from the certificate's
	/// deleted-key list) and is not destroyed fails verification.
	/// </summary>
	[Fact]
	public async Task Fail_when_a_discovered_location_key_was_never_destroyed()
	{
		Arrange(locationKey: "forgotten-key", certificateDeletedKey: "subject-key");
		_keyProvider.ReportsDestroyed("subject-key", true);
		_keyProvider.ReportsDestroyed("forgotten-key", false);

		var result = await CreateService().VerifyErasureAsync(_requestId, CancellationToken.None);

		result.Verified.ShouldBeFalse("a discovered location's key is live, so the data is still decryptable");
		result.Failures.ShouldContain(f =>
			f.FailedMethod == VerificationMethod.DecryptionFailure && f.Reason.Contains("forgotten-key"));
	}

	/// <summary>The inventory is read by the hash the request holds, typed as a hash.</summary>
	[Fact]
	public async Task Read_the_inventory_by_hash()
	{
		Arrange(locationKey: "subject-key", certificateDeletedKey: "subject-key");
		_keyProvider.ReportsDestroyed("subject-key", true);

		_ = await CreateService().VerifyErasureAsync(_requestId, CancellationToken.None);

		A.CallTo(() => _inventory.DiscoverAsync(SubjectHash, DataSubjectIdType.Hash, A<string?>._, A<CancellationToken>._))
			.MustHaveHappened();
	}

	/// <summary>LIVENESS. Every discovered location's key is confirmed destroyed: the method passes.</summary>
	[Fact]
	public async Task Pass_when_every_discovered_location_key_is_confirmed_destroyed()
	{
		Arrange(locationKey: "subject-key", certificateDeletedKey: "subject-key");
		_keyProvider.ReportsDestroyed("subject-key", true);

		var result = await CreateService().VerifyErasureAsync(_requestId, CancellationToken.None);

		result.Failures.ShouldNotContain(f => f.FailedMethod == VerificationMethod.DecryptionFailure);
		result.Methods.HasFlag(VerificationMethod.DecryptionFailure).ShouldBeTrue();
	}

	private void Arrange(string locationKey, string certificateDeletedKey)
	{
		A.CallTo(() => _erasureStore.GetStatusAsync(_requestId, A<CancellationToken>._)).Returns(new ErasureStatus
		{
			TenantPartition = KeyedTenantPartition.Untenanted,
			TenantId = TenantDefaults.DefaultTenantId,
			RequestId = _requestId,
			DataSubjectIdHash = SubjectHash,
			IdType = DataSubjectIdType.UserId,
			Scope = ErasureScope.User,
			LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
			Status = ErasureRequestStatus.Completed,
			RequestedBy = "test",
			RequestedAt = DateTimeOffset.UtcNow.AddHours(-1),
			UpdatedAt = DateTimeOffset.UtcNow,
			KeysDeleted = 1,
			CertificateId = _certificateId,
		});

		var certificates = A.Fake<IErasureCertificateStore>();
		A.CallTo(() => certificates.GetCertificateByIdAsync(_certificateId, A<CancellationToken>._))
			.Returns(new ErasureCertificate
			{
				Payload = new()
				{
					CertificateId = _certificateId,
					RequestId = _requestId,
					DataSubjectReference = SubjectHash,
					RequestReceivedAt = DateTimeOffset.UtcNow.AddHours(-2),
					CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
					Method = ErasureMethod.CryptographicErasure,
					Summary = new ErasureSummary { KeysDeleted = 1 },
					Verification = new VerificationSummary
					{
						Verified = true,
						Methods = VerificationMethod.KeyManagementSystem,
						VerifiedAt = DateTimeOffset.UtcNow,
						DeletedKeyIds = [certificateDeletedKey],
					},
					LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
					RetainUntil = DateTimeOffset.UtcNow.AddYears(7),
				},
				Signature = "test-signature",
			});
		A.CallTo(() => _erasureStore.GetService(typeof(IErasureCertificateStore))).Returns(certificates);

		A.CallTo(() => _inventory.DiscoverAsync(A<string>._, A<DataSubjectIdType>._, A<string?>._, A<CancellationToken>._))
			.Returns(new DataInventory
			{
				DataSubjectId = SubjectHash,
				Locations =
				[
					new DataLocation
					{
						TableName = "Orders",
						FieldName = "Payload",
						DataCategory = "Operational",
						RecordId = "order-1",
						KeyId = locationKey,
					},
				],
			});
	}

	private ErasureVerificationService CreateService() => new(
		_erasureStore,
		_keyProvider,
		_inventory,
		_auditStore,
		Microsoft.Extensions.Options.Options.Create(new ErasureOptions
		{
			VerificationMethods = VerificationMethod.KeyManagementSystem | VerificationMethod.DecryptionFailure,
		}),
		NullLogger<ErasureVerificationService>.Instance);
}
