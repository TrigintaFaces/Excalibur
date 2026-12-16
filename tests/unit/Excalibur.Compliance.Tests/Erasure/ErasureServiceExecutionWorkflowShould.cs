using Microsoft.Extensions.Logging.Abstractions;

using Excalibur.Compliance.Erasure;

using Excalibur.Compliance;using Excalibur.Dispatch;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// Tests the full erasure execution workflow including contributors,
/// concurrent execution guards, and key deletion error handling.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ErasureServiceExecutionWorkflowShould
{
	private readonly IErasureStore _store = A.Fake<IErasureStore>();
	private readonly IKeyManagementAdmin _keyAdmin = KeyDestructionFakes.AdminThatReportsEveryKeyDestroyed();
	private readonly ILegalHoldService _legalHoldService = A.Fake<ILegalHoldService>();
	private readonly IDataInventoryService _dataInventoryService = A.Fake<IDataInventoryService>();

	private ErasureService CreateSut(
		IEnumerable<IErasureContributor>? contributors = null,
		bool keyShredOnly = false,
		bool dataInventoryLookup = true)
	{
		var options = Microsoft.Extensions.Options.Options.Create(new ErasureOptions
		{
			EnableDataInventoryLookup = dataInventoryLookup,
			// Opt-in per arm, defaulting OFF so no other arm's host model changes. An arm whose subject is
			// crypto-shred states that it is a key-destruction-only host rather than letting the service
			// infer a misconfiguration from an empty data-location registry.
			KeyShredOnlyErasure = keyShredOnly,
			Retention = new ErasureRetentionOptions { SigningKey = new byte[32] },
		});

		// Annotated coverage is pinned EMPTY: these arms' subject is contributor/key-deletion coverage,
		// and the production default would otherwise scan the whole test assembly. See TestAnnotationSource.
		return new ErasureService(
			_store,
			_keyAdmin,
			options,
			NullLogger<ErasureService>.Instance,
			TestDataSubjectHasher.Instance,
			_legalHoldService,
			_dataInventoryService,
			null,
			TestAnnotationSource.None,
			TestRetentions.None, TestMintLedger.None,
			contributors);
	}

	[Fact]
	public async Task Execute_erasure_with_multiple_contributors()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateStatus(requestId, ErasureRequestStatus.Scheduled);

		var contributor1 = A.Fake<IErasureContributor>();
		A.CallTo(() => contributor1.Name).Returns("EventStore");
		A.CallTo(() => contributor1.EraseAsync(A<ErasureContributorContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult(ErasureContributorResult.Succeeded(
				10,
				[new DataLocationKey("Events", "Data")])));

		var contributor2 = A.Fake<IErasureContributor>();
		A.CallTo(() => contributor2.Name).Returns("SnapshotStore");
		A.CallTo(() => contributor2.EraseAsync(A<ErasureContributorContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult(ErasureContributorResult.Succeeded(
				3,
				[new DataLocationKey("Snapshots", "State")])));

		SetupScheduledExecution(requestId, status);
		SetupNoLegalHolds();

		// A CONFIGURED host: two declared obligations, each NAMED as discharged by the contributor that
		// owns it. An empty registry would model a misconfigured host, which this arm is not about.
		var inventory = new DataInventory
		{
			DataSubjectId = "hash",
			Locations = [],
			DeclaredLocations =
			[
				new DataLocationKey("Events", "Data"),
				new DataLocationKey("Snapshots", "State"),
			],
			AssociatedKeys = [],
		};
		A.CallTo(() => _dataInventoryService.DiscoverAsync(
				A<string>._, DataSubjectIdType.Hash, A<string?>._, A<CancellationToken>._))
			.Returns(Task.FromResult(inventory));

		var sut = CreateSut([contributor1, contributor2]);

		// Act
		var result = await sut.ExecuteAsync(requestId, CancellationToken.None);

		// Assert
		result.Success.ShouldBeTrue();
		result.RecordsAffected.ShouldBe(13);
		A.CallTo(() => contributor1.EraseAsync(A<ErasureContributorContext>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => contributor2.EraseAsync(A<ErasureContributorContext>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	/// <summary>
	/// LIVENESS. With the lookup enabled, FILING a request reports the inventory summary.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>The assertion is on the RETURNED SUMMARY, not on whether the service was called.</b> An earlier
	/// version of this pair asserted the call and exercised execution instead of filing — and it PASSED
	/// with the option both on and off, because two other call sites consult the inventory during
	/// execution and neither is gated by this option. The arm was green, and vacuous: its predicate was
	/// "the inventory was consulted at some point" where the requirement is "this step ran".
	/// </para>
	/// <para>
	/// Paired with the safety arm below, and neither is sufficient alone: without this one, an option that
	/// suppressed the summary permanently would satisfy the arm below while removing the step entirely.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task Report_the_inventory_summary_when_the_lookup_is_enabled()
	{
		SetupEmptyInventory();
		SetupNoLegalHolds();
		var sut = CreateSut(dataInventoryLookup: true);

		var result = await sut.RequestErasureAsync(LookupArmRequest(), CancellationToken.None);

		result.InventorySummary.ShouldNotBeNull(
			"with the lookup enabled, filing a request must consult the inventory and report what it "
			+ "found; a null summary here means the step did not run");
	}

	/// <summary>
	/// SAFETY. With the lookup disabled, filing a request reports no inventory summary.
	/// </summary>
	/// <remarks>
	/// This is the property the option actually governs, stated narrowly on purpose. It does NOT mean an
	/// erasure never consults the inventory: the execution path does so independently of this option, to
	/// decide which keys to destroy and to derive the certificate's locations. Asserting the broader
	/// property would fail, and asserting it loosely would pass vacuously.
	/// </remarks>
	[Fact]
	public async Task Report_no_inventory_summary_when_the_lookup_is_disabled()
	{
		SetupEmptyInventory();
		SetupNoLegalHolds();
		var sut = CreateSut(dataInventoryLookup: false);

		var result = await sut.RequestErasureAsync(LookupArmRequest(), CancellationToken.None);

		result.InventorySummary.ShouldBeNull(
			"with the lookup disabled, the filing path must not consult the inventory, so there is nothing "
			+ "for it to summarise; a summary here means the option is inert");
	}

	private static ErasureRequest LookupArmRequest() => new()
	{
		DataSubjectId = "subject-lookup-arm",
		IdType = DataSubjectIdType.UserId,
		Scope = ErasureScope.User,
		LegalBasis = ErasureLegalBasis.DataSubjectRequest,
		RequestedBy = "test-admin",
	};

	private void SetupEmptyInventory() =>
		A.CallTo(() => _dataInventoryService.DiscoverAsync(
				A<string>._, A<DataSubjectIdType>._, A<string?>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new DataInventory
			{
				DataSubjectId = "hash",
				Locations = [],
				DeclaredLocations = [],
				AssociatedKeys = [],
			}));

	[Fact]
	public async Task Continue_execution_when_contributor_fails()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateStatus(requestId, ErasureRequestStatus.Scheduled);

		var failingContributor = A.Fake<IErasureContributor>();
		A.CallTo(() => failingContributor.Name).Returns("FailingStore");
		A.CallTo(() => failingContributor.EraseAsync(A<ErasureContributorContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new ErasureContributorResult
			{
				Success = false,
				ErrorMessage = "Connection refused"
			}));

		var successContributor = A.Fake<IErasureContributor>();
		A.CallTo(() => successContributor.Name).Returns("SuccessStore");
		A.CallTo(() => successContributor.EraseAsync(A<ErasureContributorContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new ErasureContributorResult { Success = true, RecordsAffected = 5 }));

		SetupScheduledExecution(requestId, status);
		SetupNoLegalHolds();

		var sut = CreateSut([failingContributor, successContributor]);

		// Act
		var result = await sut.ExecuteAsync(requestId, CancellationToken.None);

		// Assert - execution continues but reports partial success (Sprint 672 T.2: no false compliance)
		result.Success.ShouldBeFalse();
		result.RecordsAffected.ShouldBe(5);
	}

	[Fact]
	public async Task Continue_execution_when_contributor_throws()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateStatus(requestId, ErasureRequestStatus.Scheduled);

		var throwingContributor = A.Fake<IErasureContributor>();
		A.CallTo(() => throwingContributor.Name).Returns("ThrowingStore");
		A.CallTo(() => throwingContributor.EraseAsync(A<ErasureContributorContext>._, A<CancellationToken>._))
			.Throws(new InvalidOperationException("Unexpected error"));

		SetupScheduledExecution(requestId, status);
		SetupNoLegalHolds();

		var sut = CreateSut([throwingContributor]);

		// Act
		var result = await sut.ExecuteAsync(requestId, CancellationToken.None);

		// Assert - execution completes but reports failure (Sprint 672 T.2: no false compliance)
		result.Success.ShouldBeFalse();
	}

	[Fact]
	public async Task Fail_execution_when_concurrent_claim_detected()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateStatus(requestId, ErasureRequestStatus.Scheduled);

		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));
		// Simulate another caller already claimed this request
		A.CallTo(() => _store.ClaimForExecutionAsync(requestId, ErasureRequestStatus.Scheduled, A<TimeSpan>._, A<CancellationToken>._))
			.Returns(ErasureClaimResult.AlreadyClaimed());

		// The completion returns an outcome now, where it used to return a bare Task with no value
		// to arrange. A fake with no setup returns the default, the default is deliberately not
		// Applied, and the service correctly stands down on anything else -- so without this every
		// arm here reports a refusal. Applied is what a bare Task meant.
		A.CallTo(() => _store.RecordCompletionAsync(
				A<Guid>._, A<int>._, A<int>._, A<Guid>._, A<string>._, A<CancellationToken>._))
			.Returns(ErasureWriteOutcome.Applied);
		_store.AcceptsKeyWrites();
		SetupNoLegalHolds();

		var sut = CreateSut();

		// Act
		var result = await sut.ExecuteAsync(requestId, CancellationToken.None);

		// Assert
		result.Success.ShouldBeFalse();
	}

	[Fact]
	public async Task Delete_multiple_keys_discovered_from_inventory()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateStatus(requestId, ErasureRequestStatus.Scheduled);

		var inventory = new DataInventory
		{
			DataSubjectId = "hash",
			Locations = [],
			AssociatedKeys =
			[
				new KeyReference { KeyId = "key-a", KeyScope = EncryptionKeyScope.User },
				new KeyReference { KeyId = "key-b", KeyScope = EncryptionKeyScope.User },
				new KeyReference { KeyId = "key-c", KeyScope = EncryptionKeyScope.Tenant },
			],
		};

		SetupScheduledExecution(requestId, status);
		A.CallTo(() => _dataInventoryService.DiscoverAsync(
				A<string>._, DataSubjectIdType.Hash, A<string?>._, A<CancellationToken>._))
			.Returns(Task.FromResult(inventory));
		A.CallTo(() => _keyAdmin.DeleteKeyAsync(A<string>._, A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult(KeyDestructionOutcome.CompletedAt(DateTimeOffset.UtcNow)));
		SetupNoLegalHolds();

		// Key-destruction-only host: no contributors, no registry, erasure effected by shredding keys.
		var sut = CreateSut(keyShredOnly: true);

		// Act
		var result = await sut.ExecuteAsync(requestId, CancellationToken.None);

		// Assert
		result.Success.ShouldBeTrue();
		// Crypto-shred: erasure now also destroys the per-subject key (status.DataSubjectIdHash) in
		// addition to the 3 inventory keys -> 4 keys deleted.
		result.KeysDeleted.ShouldBe(4);
		A.CallTo(() => _keyAdmin.DeleteKeyAsync("key-a", A<int>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => _keyAdmin.DeleteKeyAsync("key-b", A<int>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => _keyAdmin.DeleteKeyAsync("key-c", A<int>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task Handle_partial_key_deletion_failure()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateStatus(requestId, ErasureRequestStatus.Scheduled);

		var inventory = new DataInventory
		{
			DataSubjectId = "hash",
			Locations = [],
			AssociatedKeys =
			[
				new KeyReference { KeyId = "key-ok", KeyScope = EncryptionKeyScope.User },
				new KeyReference { KeyId = "key-fail", KeyScope = EncryptionKeyScope.User },
			],
		};

		SetupScheduledExecution(requestId, status);
		A.CallTo(() => _dataInventoryService.DiscoverAsync(
				A<string>._, DataSubjectIdType.Hash, A<string?>._, A<CancellationToken>._))
			.Returns(Task.FromResult(inventory));
		A.CallTo(() => _keyAdmin.DeleteKeyAsync("key-ok", A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult(KeyDestructionOutcome.CompletedAt(DateTimeOffset.UtcNow)));
		A.CallTo(() => _keyAdmin.DeleteKeyAsync("key-fail", A<int>._, A<CancellationToken>._))
			.Throws(new InvalidOperationException("KMS timeout"));
		SetupNoLegalHolds();

		var sut = CreateSut();

		// Act
		var result = await sut.ExecuteAsync(requestId, CancellationToken.None);

		// Assert - execution partially succeeds (Sprint 672 T.2: partial key deletion = not fully successful)
		result.Success.ShouldBeFalse();
		result.KeysDeleted.ShouldBe(1);
	}

	[Fact]
	public async Task Not_attest_erasure_complete_when_key_deletion_is_only_scheduled_irreversible()
	{
		// nu7nrf STAY-FIXED lock (SAFETY). A key merely SCHEDULED for irreversible destruction is still
		// recoverable until its disclosed IrreversibleAt instant, so it is NOT erased yet -- KeyDestructionState's
		// own contract: "No erasure may be attested as complete before then." ErasureService (ErasureService.cs:590)
		// registers an error for a ScheduledIrreversible outcome, so the request is NOT marked Completed and NO
		// Verified=true / CryptographicErasure-complete certificate is stamped. The LIVENESS pair is the existing
		// Handle_key_deletion_across_scopes test (a Completed outcome DOES count and DOES attest).
		//
		// RED against the pre-fix bool-returning DeleteKeyAsync (nu7nrf, FIXED-BY 6cd758d576) that could not
		// distinguish "scheduled" from "irrecoverable now" and would have falsely attested the erasure complete.
		var requestId = Guid.NewGuid();
		var status = CreateStatus(requestId, ErasureRequestStatus.Scheduled);

		var inventory = new DataInventory
		{
			DataSubjectId = "hash",
			Locations = [],
			AssociatedKeys =
			[
				new KeyReference { KeyId = "key-scheduled", KeyScope = EncryptionKeyScope.User },
			],
		};

		SetupScheduledExecution(requestId, status);
		A.CallTo(() => _dataInventoryService.DiscoverAsync(
				A<string>._, DataSubjectIdType.Hash, A<string?>._, A<CancellationToken>._))
			.Returns(Task.FromResult(inventory));

		// Every key (the inventory key AND the crypto-shred per-subject key) resolves to ScheduledIrreversible:
		// nothing is irrecoverable-now, so nothing may be attested erased.
		A.CallTo(() => _keyAdmin.DeleteKeyAsync(A<string>._, A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult(
				new KeyDestructionOutcome(KeyDestructionState.ScheduledIrreversible, DateTimeOffset.UtcNow.AddDays(30))));
		SetupNoLegalHolds();

		var sut = CreateSut();

		// Act
		var result = await sut.ExecuteAsync(requestId, CancellationToken.None);

		// SAFETY: not attested complete, and a scheduled-but-recoverable key is NOT counted as deleted.
		result.Success.ShouldBeFalse(
			"a key only SCHEDULED for irreversible destruction is still recoverable, so the erasure MUST NOT be " +
			"attested complete -- a scheduled deletion that reports success is the false-attestation nu7nrf fixes.");
		result.KeysDeleted.ShouldBe(
			0,
			"a scheduled-but-not-yet-irreversible key must not count toward KeysDeleted -- only a Completed " +
			"(irrecoverable-now) outcome may.");
	}

	[Fact]
	public async Task Generate_certificate_for_completed_erasure()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = new ErasureStatus
		{
			TenantPartition = KeyedTenantPartition.Untenanted,
            TenantId = global::Excalibur.Dispatch.TenantDefaults.DefaultTenantId,
			RequestId = requestId,
			DataSubjectIdHash = "abc123hash",
			IdType = DataSubjectIdType.UserId,
			Scope = ErasureScope.User,
			LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
			Status = ErasureRequestStatus.Completed,
			RequestedAt = DateTimeOffset.UtcNow.AddHours(-1),
			CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
			RequestedBy = "admin",
			UpdatedAt = DateTimeOffset.UtcNow,
			KeysDeleted = 2,
			RecordsAffected = 5,
		};

		var certStore = A.Fake<IErasureCertificateStore>();
		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));
		A.CallTo(() => _store.GetService(typeof(IErasureCertificateStore)))
			.Returns(certStore);
		A.CallTo(() => certStore.GetCertificateAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureCertificate?>(null));

		var sut = CreateSut();

		// Act
		var cert = await sut.GenerateCertificateAsync(requestId, CancellationToken.None);

		// Assert
		cert.ShouldNotBeNull();
		cert.Payload.RequestId.ShouldBe(requestId);
		// bd-412fo4: Method now reflects the actual mechanism (was hardcoded CryptographicErasure). This
		// fixture has KeysDeleted=2 AND RecordsAffected=5 (key deletion + contributor row-delete) -> Hybrid.
		cert.Payload.Method.ShouldBe(ErasureMethod.Hybrid);
		cert.Signature.ShouldNotBeNullOrWhiteSpace();
		cert.Payload.Summary.ShouldNotBeNull();
		A.CallTo(() => certStore.SaveCertificateAsync(A<ErasureCertificate>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task Return_existing_certificate_if_already_generated()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = new ErasureStatus
		{
			TenantPartition = KeyedTenantPartition.Untenanted,
            TenantId = global::Excalibur.Dispatch.TenantDefaults.DefaultTenantId,
			RequestId = requestId,
			DataSubjectIdHash = "abc123hash",
			IdType = DataSubjectIdType.UserId,
			Scope = ErasureScope.User,
			LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
			Status = ErasureRequestStatus.Completed,
			RequestedAt = DateTimeOffset.UtcNow.AddHours(-1),
			CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
			RequestedBy = "admin",
			UpdatedAt = DateTimeOffset.UtcNow,
		};

		var existingCert = new ErasureCertificate
		{
			Payload = new()
			{
				CertificateId = Guid.NewGuid(),
				RequestId = requestId,
				DataSubjectReference = "hash-abc123",
				RequestReceivedAt = DateTimeOffset.UtcNow.AddHours(-1),
				CompletedAt = DateTimeOffset.UtcNow,
				Method = ErasureMethod.CryptographicErasure,
				Summary = new ErasureSummary(),
				Verification = new VerificationSummary
			{
				Verified = true,
				Methods = VerificationMethod.KeyManagementSystem,
				VerifiedAt = DateTimeOffset.UtcNow,
			},
				LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
				RetainUntil = DateTimeOffset.UtcNow.AddYears(7)
			},
			Signature = "existing-sig"
		};

		var certStore = A.Fake<IErasureCertificateStore>();
		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));
		A.CallTo(() => _store.GetService(typeof(IErasureCertificateStore)))
			.Returns(certStore);
		A.CallTo(() => certStore.GetCertificateAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureCertificate?>(existingCert));

		var sut = CreateSut();

		// Act
		var cert = await sut.GenerateCertificateAsync(requestId, CancellationToken.None);

		// Assert - should return existing, not create new
		cert.ShouldBeSameAs(existingCert);
		A.CallTo(() => certStore.SaveCertificateAsync(A<ErasureCertificate>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task Throw_when_generating_certificate_for_non_executed_request()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateStatus(requestId, ErasureRequestStatus.Scheduled);

		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));

		var sut = CreateSut();

		// Act & Assert
		await Should.ThrowAsync<InvalidOperationException>(
			() => sut.GenerateCertificateAsync(requestId, CancellationToken.None));
	}

	[Fact]
	public async Task Throw_when_generating_certificate_for_unknown_request()
	{
		// Arrange
		A.CallTo(() => _store.GetStatusAsync(A<Guid>._, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(null));

		var sut = CreateSut();

		// Act & Assert
		await Should.ThrowAsync<KeyNotFoundException>(
			() => sut.GenerateCertificateAsync(Guid.NewGuid(), CancellationToken.None));
	}

	[Fact]
	public async Task Clamp_grace_period_to_maximum()
	{
		// Arrange
		var request = new ErasureRequest
		{
			DataSubjectId = "user-1",
			IdType = DataSubjectIdType.UserId,
			LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
			RequestedBy = "admin",
			GracePeriodOverride = TimeSpan.FromDays(365), // way over max
		};
		SetupNoLegalHolds();

		DateTimeOffset capturedScheduledTime = default;
		A.CallTo(() => _store.SaveRequestAsync(request, A<DateTimeOffset>._, A<CancellationToken>._))
			.Invokes(call => capturedScheduledTime = call.GetArgument<DateTimeOffset>(1))
			.Returns(Task.CompletedTask);

		var sut = CreateSut();

		// Act
		await sut.RequestErasureAsync(request, CancellationToken.None);

		// Assert - should be clamped to default max (30 days)
		var maxGracePeriod = new ErasureOptions().MaximumGracePeriod;
		var expectedMin = DateTimeOffset.UtcNow.Add(maxGracePeriod).AddMinutes(-5);
		var expectedMax = DateTimeOffset.UtcNow.Add(maxGracePeriod).AddMinutes(5);
		capturedScheduledTime.ShouldBeGreaterThan(expectedMin);
		capturedScheduledTime.ShouldBeLessThan(expectedMax);
	}

	private static ErasureStatus CreateStatus(Guid requestId, ErasureRequestStatus status) =>
		new()
		{
			TenantPartition = KeyedTenantPartition.Untenanted,
            TenantId = global::Excalibur.Dispatch.TenantDefaults.DefaultTenantId,
			RequestId = requestId,
			DataSubjectIdHash = "abc123hash",
			IdType = DataSubjectIdType.UserId,
			Scope = ErasureScope.User,
			LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
			Status = status,
			RequestedAt = DateTimeOffset.UtcNow.AddHours(-1),
			RequestedBy = "admin",
			UpdatedAt = DateTimeOffset.UtcNow,
		};

	private void SetupScheduledExecution(Guid requestId, ErasureStatus status)
	{
		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));
		A.CallTo(() => _store.ClaimForExecutionAsync(requestId, ErasureRequestStatus.Scheduled, A<TimeSpan>._, A<CancellationToken>._))
			.Returns(ErasureClaimResult.Granted("test-claim-identity"));

		// The completion returns an outcome now, where it used to return a bare Task with no value to
		// arrange -- so a fake with no setup returns the default, the default is deliberately not
		// Applied, and the service correctly stands down on anything else. Applied is what a bare Task
		// meant for every arm that used this helper.
		A.CallTo(() => _store.RecordCompletionAsync(
				A<Guid>._, A<int>._, A<int>._, A<Guid>._, A<string>._, A<CancellationToken>._))
			.Returns(ErasureWriteOutcome.Applied);
		_store.AcceptsKeyWrites();

		A.CallTo(() => _dataInventoryService.DiscoverAsync(
				A<string>._, DataSubjectIdType.Hash, A<string?>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new DataInventory
			{
				DataSubjectId = "hash",
				Locations = [],
				AssociatedKeys = [],
			}));
	}

	private void SetupNoLegalHolds()
	{
		A.CallTo(() => _legalHoldService.CheckHoldsAsync(
				A<string>._, A<DataSubjectIdType>._, A<string?>._, A<DateTimeOffset>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new LegalHoldCheckResult
			{
				HasActiveHolds = false,
				ActiveHolds = [],
			}));
	}
}
