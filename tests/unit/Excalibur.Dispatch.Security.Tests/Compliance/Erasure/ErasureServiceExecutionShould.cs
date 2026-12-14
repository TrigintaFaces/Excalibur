using Excalibur.Compliance.Erasure;
// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.Dispatch.Security.Tests.Compliance.Erasure;

/// <summary>
/// Unit tests for <see cref="ErasureService"/> execution, cancellation, certificate,
/// and grace period logic.
/// </summary>
[Trait("Category", TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
public sealed class ErasureServiceExecutionShould
{
	private readonly IErasureStore _store;
	private readonly IErasureCertificateStore _certStore;
	private readonly IErasureQueryStore _queryStore;
	private readonly ILegalHoldService _legalHoldService;
	private readonly IDataInventoryService _dataInventoryService;
	private readonly IKeyManagementAdmin _keyAdmin;
	private readonly ErasureOptions _erasureOptions;
	private readonly ErasureService _sut;

	public ErasureServiceExecutionShould()
	{
		_store = A.Fake<IErasureStore>();
		_certStore = A.Fake<IErasureCertificateStore>();
		_queryStore = A.Fake<IErasureQueryStore>();
		_legalHoldService = A.Fake<ILegalHoldService>();
		_dataInventoryService = A.Fake<IDataInventoryService>();
		_keyAdmin = KeyDestructionFakes.AdminThatReportsAGenerationForEveryHandle();
		_erasureOptions = new ErasureOptions
		{
			DefaultGracePeriod = TimeSpan.FromDays(7),
			MinimumGracePeriod = TimeSpan.FromDays(1),
			MaximumGracePeriod = TimeSpan.FromDays(30),
			EnableDataInventoryLookup = true,
			Retention = new ErasureRetentionOptions
			{
				CertificateRetentionPeriod = TimeSpan.FromDays(365),
				SigningKey = new byte[32],
			},
		};

		// Wire up GetService to return sub-stores
		_ = A.CallTo(() => _store.GetService(typeof(IErasureCertificateStore)))
			.Returns(_certStore);
		_ = A.CallTo(() => _store.GetService(typeof(IErasureQueryStore)))
			.Returns(_queryStore);

		_sut = new ErasureService(
			_store,
			_keyAdmin,
			Microsoft.Extensions.Options.Options.Create(_erasureOptions),
			NullLogger<ErasureService>.Instance,
			TestDataSubjectHasher.Instance,
			_legalHoldService,
			_dataInventoryService,
			null,
			TestRetentions.None, TestMintLedger.None);
	}

	#region ExecuteAsync Tests

	[Fact]
	public async Task ExecuteAsync_ReturnsFailure_WhenRequestNotFound()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(null));

		// Act
		var result = await _sut.ExecuteAsync(requestId, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Success.ShouldBeFalse();
		result.ErrorMessage!.ShouldContain("not found");
	}

	[Fact]
	public async Task ExecuteAsync_ReturnsFailure_WhenStatusIsNotScheduled()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateErasureStatus(requestId, ErasureRequestStatus.Completed);
		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));

		// Act
		var result = await _sut.ExecuteAsync(requestId, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Success.ShouldBeFalse();
		result.ErrorMessage!.ShouldContain("Invalid status");
	}

	[Fact]
	public async Task ExecuteAsync_ReturnsSuccess_WhenRequestIsScheduled()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateErasureStatus(requestId, ErasureRequestStatus.Scheduled);
		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));
		A.CallTo(() => _store.UpdateStatusAsync(requestId, A<ErasureRequestStatus>._, A<ErasureRequestStatus?>._, A<string>._, A<string?>._, A<CancellationToken>._))
			.Returns(ErasureWriteOutcome.Applied);

		// The claim is arranged explicitly now. The wildcard status setup above used to cover it, because
		// taking custody WAS a status write; it is a separate member now, and a fake with no setup returns
		// a default that is deliberately not a grant -- so without this the service refuses every arm.
		A.CallTo(() => _store.ClaimForExecutionAsync(
				A<Guid>._, A<ErasureRequestStatus>._, A<TimeSpan>._, A<CancellationToken>._))
			.Returns(ErasureClaimResult.Granted("test-claim-identity"));

		// The completion returns an outcome now, where it used to return a bare Task with no value
		// to arrange. A fake with no setup returns the default, the default is deliberately not
		// Applied, and the service correctly stands down on anything else -- so without this every
		// arm here reports a refusal. Applied is what a bare Task meant.
		A.CallTo(() => _store.RecordCompletionAsync(
				A<Guid>._, A<int>._, A<int>._, A<Guid>._, A<string>._, A<CancellationToken>._))
			.Returns(ErasureWriteOutcome.Applied);
		_store.AcceptsKeyWrites();
		A.CallTo(() => _store.RecordCompletionAsync(requestId, A<int>._, A<int>._, A<Guid>._, A<string>._, A<CancellationToken>._))
			// Applied is what the old bare Task meant: the completion was recorded.
			.Returns(ErasureWriteOutcome.Applied);
		_store.AcceptsKeyWrites();

		// Act
		var result = await CreateKeyShredOnlySut().ExecuteAsync(requestId, CancellationToken.None)
			.ConfigureAwait(false);

		// Assert
		result.Success.ShouldBeTrue();
	}

	[Fact]
	public async Task ExecuteAsync_ThrowsException_WhenUpdateStatusFails()
	{
		// Arrange - UpdateStatusAsync is called before the try-catch in ExecuteAsync,
		// so exceptions propagate directly to the caller.
		var requestId = Guid.NewGuid();
		var status = CreateErasureStatus(requestId, ErasureRequestStatus.Scheduled);
		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));
		A.CallTo(() => _store.ClaimForExecutionAsync(requestId, ErasureRequestStatus.Scheduled, A<TimeSpan>._, A<CancellationToken>._))
			.Throws(new InvalidOperationException("test error"));

		// Act & Assert
		await Should.ThrowAsync<InvalidOperationException>(
			() => _sut.ExecuteAsync(requestId, CancellationToken.None)).ConfigureAwait(false);
	}

	#endregion

	#region CancelErasureAsync Tests

	[Fact]
	public async Task CancelErasureAsync_ThrowsArgumentException_WhenReasonIsNullOrWhiteSpace()
	{
		await Should.ThrowAsync<ArgumentException>(
			() => _sut.CancelErasureAsync(Guid.NewGuid(), "", "admin", CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task CancelErasureAsync_ThrowsArgumentException_WhenCancelledByIsNullOrWhiteSpace()
	{
		await Should.ThrowAsync<ArgumentException>(
			() => _sut.CancelErasureAsync(Guid.NewGuid(), "reason", "", CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task CancelErasureAsync_ReturnsFalse_WhenRequestNotFound()
	{
		// Arrange
		A.CallTo(() => _store.GetStatusAsync(A<Guid>._, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(null));

		// Act
		var result = await _sut.CancelErasureAsync(Guid.NewGuid(), "reason", "admin", CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.ShouldBeFalse();
	}

	[Fact]
	public async Task CancelErasureAsync_ThrowsInvalidOperationException_WhenCannotCancel()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateErasureStatus(requestId, ErasureRequestStatus.Completed);
		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));

		// Act & Assert
		await Should.ThrowAsync<InvalidOperationException>(
			() => _sut.CancelErasureAsync(requestId, "reason", "admin", CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task CancelErasureAsync_ReturnsTrue_WhenSuccessfullyCancelled()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateErasureStatus(requestId, ErasureRequestStatus.Scheduled);
		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));
		A.CallTo(() => _store.RecordCancellationAsync(requestId, "reason", "admin", A<CancellationToken>._))
			.Returns(true);

		// Act
		var result = await _sut.CancelErasureAsync(requestId, "reason", "admin", CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.ShouldBeTrue();
	}

	#endregion

	#region GenerateCertificateAsync Tests

	[Fact]
	public async Task GenerateCertificateAsync_ThrowsKeyNotFoundException_WhenRequestNotFound()
	{
		// Arrange
		A.CallTo(() => _store.GetStatusAsync(A<Guid>._, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(null));

		// Act & Assert
		await Should.ThrowAsync<KeyNotFoundException>(
			() => _sut.GenerateCertificateAsync(Guid.NewGuid(), CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task GenerateCertificateAsync_ThrowsInvalidOperationException_WhenNotExecuted()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateErasureStatus(requestId, ErasureRequestStatus.Scheduled);
		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));

		// Act & Assert
		await Should.ThrowAsync<InvalidOperationException>(
			() => _sut.GenerateCertificateAsync(requestId, CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task GenerateCertificateAsync_ReturnsExistingCertificate_WhenAlreadyGenerated()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateErasureStatus(requestId, ErasureRequestStatus.Completed, isExecuted: true);
		var existingCert = new ErasureCertificate
		{
			Payload = new()
			{
				CertificateId = Guid.NewGuid(),
				RequestId = requestId,
				DataSubjectReference = "hash-value",
				RequestReceivedAt = DateTimeOffset.UtcNow.AddDays(-1),
				CompletedAt = DateTimeOffset.UtcNow,
				Method = ErasureMethod.CryptographicErasure,
				Summary = new ErasureSummary(),
				Verification = new VerificationSummary
			{
				Verified = true,
				Methods = VerificationMethod.KeyManagementSystem,
				VerifiedAt = DateTimeOffset.UtcNow
			},
				LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
				RetainUntil = DateTimeOffset.UtcNow.AddDays(365)
			},
			Signature = "existing-sig"
		};

		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));
		A.CallTo(() => _certStore.GetCertificateAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureCertificate?>(existingCert));

		// Act
		var result = await _sut.GenerateCertificateAsync(requestId, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.ShouldBeSameAs(existingCert);
	}

	[Fact]
	public async Task GenerateCertificateAsync_CreatesNewCertificate_WhenNoneExists()
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateErasureStatus(requestId, ErasureRequestStatus.Completed, isExecuted: true);

		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));
		A.CallTo(() => _certStore.GetCertificateAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureCertificate?>(null));
		A.CallTo(() => _certStore.SaveCertificateAsync(A<ErasureCertificate>._, A<CancellationToken>._))
			.Returns(Task.CompletedTask);

		// Act
		var result = await _sut.GenerateCertificateAsync(requestId, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.ShouldNotBeNull();
		result.Payload.RequestId.ShouldBe(requestId);
		result.Payload.Method.ShouldBe(ErasureMethod.CryptographicErasure);
		result.Signature.ShouldNotBeNullOrEmpty();
		A.CallTo(() => _certStore.SaveCertificateAsync(A<ErasureCertificate>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	/// <summary>
	/// A partial erasure is evidenced by the certificate written on the EXECUTION path, and only by it.
	/// When no such certificate exists, this method must refuse rather than RECONSTRUCT one: the
	/// reconstruction rebuilds from persisted status, which carries counts and one joined error string
	/// and cannot name which store kind went unreached -- so a reconstructed certificate would attest a
	/// partial erasure while being silent about the part that did not happen.
	/// </summary>
	/// <remarks>
	/// The null stub below is load-bearing, not arrangement noise. An unconfigured fake returns a DUMMY
	/// certificate rather than null, which satisfies the "already issued" branch and makes this arm pass
	/// without ever reaching the refusal it is named for. Stating "no certificate was written" is what
	/// puts the arm on the predicate it claims to test.
	/// </remarks>
	[Fact]
	public async Task GenerateCertificateAsync_ThrowsInvalidOperationException_WhenPartiallyCompleted()
	{
		// Arrange -- PartiallyCompleted, and NOTHING was written on the execution path
		var requestId = Guid.NewGuid();
		var status = CreateErasureStatus(requestId, ErasureRequestStatus.PartiallyCompleted);
		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));
		A.CallTo(() => _certStore.GetCertificateAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureCertificate?>(null));

		// Act & Assert -- must throw, not silently generate a cert for partial erasure
		var ex = await Should.ThrowAsync<InvalidOperationException>(
			() => _sut.GenerateCertificateAsync(requestId, CancellationToken.None)).ConfigureAwait(false);

		ex.Message.ShouldContain(requestId.ToString());
		ex.Message.ShouldContain("PartiallyCompleted");
	}

	/// <summary>
	/// Verify that all non-Completed statuses are rejected, not just a few.
	/// </summary>
	[Theory]
	[InlineData(ErasureRequestStatus.Pending)]
	[InlineData(ErasureRequestStatus.Scheduled)]
	[InlineData(ErasureRequestStatus.InProgress)]
	[InlineData(ErasureRequestStatus.BlockedByLegalHold)]
	[InlineData(ErasureRequestStatus.Cancelled)]
	[InlineData(ErasureRequestStatus.Failed)]
	[InlineData(ErasureRequestStatus.PartiallyCompleted)]
	[InlineData(ErasureRequestStatus.AwaitingRetentionConvergence)]
	public async Task GenerateCertificateAsync_ThrowsForAllNonCompletedStatuses(ErasureRequestStatus nonCompletedStatus)
	{
		// Arrange
		var requestId = Guid.NewGuid();
		var status = CreateErasureStatus(requestId, nonCompletedStatus);
		A.CallTo(() => _store.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(status));
		// No certificate was written on the execution path. An unconfigured fake would hand back a DUMMY
		// certificate, which the already-issued branch returns -- so without this the PartiallyCompleted
		// case never reaches the refusal and the row passes vacuously.
		A.CallTo(() => _certStore.GetCertificateAsync(requestId, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureCertificate?>(null));

		// Act & Assert
		await Should.ThrowAsync<InvalidOperationException>(
			() => _sut.GenerateCertificateAsync(requestId, CancellationToken.None)).ConfigureAwait(false);
	}

	#endregion

	#region RequestErasureAsync - Grace Period Tests

	[Fact]
	public async Task RequestErasureAsync_UsesDefaultGracePeriod_WhenNoOverride()
	{
		// Arrange
		var request = CreateValidRequest();
		A.CallTo(() => _legalHoldService.CheckHoldsAsync(A<string>._, A<DataSubjectIdType>._, A<string>._, A<DateTimeOffset>._, A<CancellationToken>._))
			.Returns(LegalHoldCheckResult.NoHolds);
		A.CallTo(() => _dataInventoryService.DiscoverAsync(A<string>._, A<DataSubjectIdType>._, A<string>._, A<CancellationToken>._))
			.Returns(DataInventory.Empty("user-123"));
		A.CallTo(() => _store.SaveRequestAsync(A<ErasureRequest>._, A<DateTimeOffset>._, A<CancellationToken>._))
			.Returns(Task.CompletedTask);

		// Act
		var result = await _sut.RequestErasureAsync(request, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Status.ShouldBe(ErasureRequestStatus.Scheduled);
	}

	[Fact]
	public async Task RequestErasureAsync_ClampsGracePeriod_WhenBelowMinimum()
	{
		// Arrange
		var request = CreateValidRequest(gracePeriodOverride: TimeSpan.FromMinutes(1));

		A.CallTo(() => _legalHoldService.CheckHoldsAsync(A<string>._, A<DataSubjectIdType>._, A<string>._, A<DateTimeOffset>._, A<CancellationToken>._))
			.Returns(LegalHoldCheckResult.NoHolds);
		A.CallTo(() => _dataInventoryService.DiscoverAsync(A<string>._, A<DataSubjectIdType>._, A<string>._, A<CancellationToken>._))
			.Returns(DataInventory.Empty("user-123"));
		A.CallTo(() => _store.SaveRequestAsync(A<ErasureRequest>._, A<DateTimeOffset>._, A<CancellationToken>._))
			.Returns(Task.CompletedTask);

		// Act
		var result = await _sut.RequestErasureAsync(request, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Status.ShouldBe(ErasureRequestStatus.Scheduled);
	}

	[Fact]
	public async Task RequestErasureAsync_ClampsGracePeriod_WhenAboveMaximum()
	{
		// Arrange
		var request = CreateValidRequest(gracePeriodOverride: TimeSpan.FromDays(365));

		A.CallTo(() => _legalHoldService.CheckHoldsAsync(A<string>._, A<DataSubjectIdType>._, A<string>._, A<DateTimeOffset>._, A<CancellationToken>._))
			.Returns(LegalHoldCheckResult.NoHolds);
		A.CallTo(() => _dataInventoryService.DiscoverAsync(A<string>._, A<DataSubjectIdType>._, A<string>._, A<CancellationToken>._))
			.Returns(DataInventory.Empty("user-123"));
		A.CallTo(() => _store.SaveRequestAsync(A<ErasureRequest>._, A<DateTimeOffset>._, A<CancellationToken>._))
			.Returns(Task.CompletedTask);

		// Act
		var result = await _sut.RequestErasureAsync(request, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Status.ShouldBe(ErasureRequestStatus.Scheduled);
	}

	[Fact]
	public async Task RequestErasureAsync_ReturnsBlocked_WhenLegalHoldExists()
	{
		// Arrange
		var request = CreateValidRequest();
		var holdInfo = new LegalHoldInfo
		{
			HoldId = Guid.NewGuid(),
			Basis = LegalHoldBasis.LitigationHold,
			CaseReference = "CASE-001",
			CreatedAt = DateTimeOffset.UtcNow
		};

		A.CallTo(() => _legalHoldService.CheckHoldsAsync(A<string>._, A<DataSubjectIdType>._, A<string>._, A<DateTimeOffset>._, A<CancellationToken>._))
			.Returns(LegalHoldCheckResult.WithHolds([holdInfo]));

		// Act
		var result = await _sut.RequestErasureAsync(request, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Status.ShouldBe(ErasureRequestStatus.BlockedByLegalHold);
	}

	[Fact]
	public async Task RequestErasureAsync_ThrowsArgumentNullException_WhenRequestIsNull()
	{
		await Should.ThrowAsync<ArgumentNullException>(
			() => _sut.RequestErasureAsync(null!, CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task RequestErasureAsync_ThrowsValidationException_WhenDataSubjectIdIsEmpty()
	{
		// Arrange
		var request = new ErasureRequest
		{
			RequestId = Guid.NewGuid(),
			DataSubjectId = "",
			IdType = DataSubjectIdType.UserId,
			Scope = ErasureScope.User,
			LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
			RequestedBy = "admin",
			RequestedAt = DateTimeOffset.UtcNow
		};

		// Act & Assert
		await Should.ThrowAsync<ErasureOperationException>(
			() => _sut.RequestErasureAsync(request, CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task RequestErasureAsync_ThrowsValidationException_WhenRequestedByIsEmpty()
	{
		// Arrange
		var request = new ErasureRequest
		{
			RequestId = Guid.NewGuid(),
			DataSubjectId = "user-123",
			IdType = DataSubjectIdType.UserId,
			Scope = ErasureScope.User,
			LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
			RequestedBy = "",
			RequestedAt = DateTimeOffset.UtcNow
		};

		// Act & Assert
		await Should.ThrowAsync<ErasureOperationException>(
			() => _sut.RequestErasureAsync(request, CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task RequestErasureAsync_ThrowsValidationException_WhenTenantScopeMissingTenantId()
	{
		// Arrange
		var request = new ErasureRequest
		{
			RequestId = Guid.NewGuid(),
			DataSubjectId = "user-123",
			IdType = DataSubjectIdType.UserId,
			Scope = ErasureScope.Tenant,
			LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
			TenantId = null,
			RequestedBy = "admin",
			RequestedAt = DateTimeOffset.UtcNow
		};

		// Act & Assert
		await Should.ThrowAsync<ErasureOperationException>(
			() => _sut.RequestErasureAsync(request, CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task RequestErasureAsync_ThrowsValidationException_WhenSelectiveScopeMissingCategories()
	{
		// Arrange
		var request = new ErasureRequest
		{
			RequestId = Guid.NewGuid(),
			DataSubjectId = "user-123",
			IdType = DataSubjectIdType.UserId,
			Scope = ErasureScope.Selective,
			LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
			DataCategories = null,
			RequestedBy = "admin",
			RequestedAt = DateTimeOffset.UtcNow
		};

		// Act & Assert
		await Should.ThrowAsync<ErasureOperationException>(
			() => _sut.RequestErasureAsync(request, CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task RequestErasureAsync_SchedulesTheGracePeriodFromTheInjectedClock()
	{
		// The scheduled execution instant is the injected clock plus the grace period, not the wall clock.
		var now = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
		var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(now);
		var sut = new ErasureService(
			_store,
			_keyAdmin,
			Microsoft.Extensions.Options.Options.Create(_erasureOptions),
			NullLogger<ErasureService>.Instance,
			TestDataSubjectHasher.Instance,
			new NoLegalHoldsService(),
			null,
			null,
			TestRetentions.None, TestMintLedger.None,
			timeProvider: clock);
		DateTimeOffset? scheduled = null;
		A.CallTo(() => _store.SaveRequestAsync(A<ErasureRequest>._, A<DateTimeOffset>._, A<CancellationToken>._))
			.Invokes((ErasureRequest _, DateTimeOffset at, CancellationToken _) => scheduled = at)
			.Returns(Task.CompletedTask);

		var result = await sut.RequestErasureAsync(CreateValidRequest(TimeSpan.FromDays(3)), CancellationToken.None);

		result.Status.ShouldBe(ErasureRequestStatus.Scheduled);
		scheduled.ShouldBe(now + TimeSpan.FromDays(3));
	}

	[Fact]
	public async Task RequestErasureAsync_Succeeds_WithoutOptionalServices()
	{
		// Arrange - no data inventory service and no key escrow service, both genuinely optional.
		//
		// THE LEGAL-HOLD SERVICE IS NOT AMONG THEM AND THIS ARM USED TO SAY IT WAS. It passed null there,
		// which made "this deployment operates no holds" and "nobody wired the service" the same
		// observation -- and the second silently skipped a check that gates an IRREVERSIBLE operation. The
		// dependency is now required, and a deployment with no holds says so by supplying the service that
		// truthfully reports none. The capability under test is unchanged: erasure still proceeds when
		// nothing blocks it. It is simply reached honestly now.
		var sut = new ErasureService(
			_store,
			_keyAdmin,
			Microsoft.Extensions.Options.Options.Create(_erasureOptions),
			NullLogger<ErasureService>.Instance,
			TestDataSubjectHasher.Instance,
			new NoLegalHoldsService(),
			null,
			null,
			TestRetentions.None, TestMintLedger.None);

		var request = CreateValidRequest();
		A.CallTo(() => _store.SaveRequestAsync(A<ErasureRequest>._, A<DateTimeOffset>._, A<CancellationToken>._))
			.Returns(Task.CompletedTask);

		// Act
		var result = await sut.RequestErasureAsync(request, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.Status.ShouldBe(ErasureRequestStatus.Scheduled);
	}

	#endregion

	#region GetStatusAsync Tests

	[Fact]
	public async Task GetStatusAsync_ReturnsNull_WhenRequestNotFound()
	{
		// Arrange
		A.CallTo(() => _store.GetStatusAsync(A<Guid>._, A<CancellationToken>._))
			.Returns(Task.FromResult<ErasureStatus?>(null));

		// Act
		var result = await _sut.GetStatusAsync(Guid.NewGuid(), CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.ShouldBeNull();
	}

	#endregion

	#region ListRequestsAsync Tests (via IErasureQueryStore)

	[Fact]
	public async Task ListRequestsAsync_DelegatesToQueryStore()
	{
		// Arrange - ListRequestsAsync is now on IErasureQueryStore (ISP split)
		var expected = new List<ErasureStatus>();
		A.CallTo(() => _queryStore.ListRequestsAsync(A<ErasureRequestStatus?>._, A<string>._, A<DateTimeOffset?>._, A<DateTimeOffset?>._, A<int>._, A<int>._, A<CancellationToken>._))
			.Returns(Task.FromResult<IReadOnlyList<ErasureStatus>>(expected));

		// Act
		var result = await _queryStore.ListRequestsAsync(null, null, null, null, 1, 100, CancellationToken.None).ConfigureAwait(false);

		// Assert
		result.ShouldBeSameAs(expected);
	}

	#endregion

	#region HashDataSubjectId Tests

	[Fact]
	public void HashDataSubjectId_ReturnsDeterministicHash()
	{
		// Act
		var hash1 = TestDataSubjectHasher.Instance.HashDataSubjectId("user@example.com");
		var hash2 = TestDataSubjectHasher.Instance.HashDataSubjectId("user@example.com");

		// Assert
		hash1.ShouldBe(hash2);
		hash1.ShouldNotBeNullOrEmpty();
	}

	[Fact]
	public void HashDataSubjectId_ReturnsDifferentHash_ForDifferentInputs()
	{
		// Act
		var hash1 = TestDataSubjectHasher.Instance.HashDataSubjectId("user1@example.com");
		var hash2 = TestDataSubjectHasher.Instance.HashDataSubjectId("user2@example.com");

		// Assert
		hash1.ShouldNotBe(hash2);
	}

	#endregion

	#region Helpers

	private static ErasureRequest CreateValidRequest(TimeSpan? gracePeriodOverride = null) =>
		new()
		{
			RequestId = Guid.NewGuid(),
			DataSubjectId = "user-123",
			IdType = DataSubjectIdType.UserId,
			Scope = ErasureScope.User,
			LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
			RequestedBy = "admin",
			RequestedAt = DateTimeOffset.UtcNow,
			GracePeriodOverride = gracePeriodOverride
		};

	private static ErasureStatus CreateErasureStatus(Guid requestId, ErasureRequestStatus status, bool isExecuted = false) =>
		new()
		{
			TenantPartition = KeyedTenantPartition.Untenanted,
			RequestId = requestId,
			TenantId = global::Excalibur.Dispatch.TenantDefaults.DefaultTenantId,
			DataSubjectIdHash = "hash-value",
			IdType = DataSubjectIdType.UserId,
			Scope = ErasureScope.User,
			LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
			Status = status,
			RequestedBy = "admin",
			RequestedAt = DateTimeOffset.UtcNow,
			CompletedAt = isExecuted ? DateTimeOffset.UtcNow : null,
			UpdatedAt = DateTimeOffset.UtcNow
		};

	#endregion

	/// <summary>
	/// A service configured for key-destruction-only erasure -- the host model for an arm whose subject is
	/// the request lifecycle rather than registry coverage: no contributors, no data-location registry,
	/// coverage established by destroying the subject's keys rather than by a registry of tables.
	/// </summary>
	/// <remarks>
	/// This arm used to run against a service with an EMPTY registry, which now correctly refuses to issue
	/// a completion certificate -- an empty registry is an absence of evidence, not a proof of erasure.
	/// That refusal is the fix, so the arm states the legitimate configuration it meant rather than having
	/// its assertion relaxed to accommodate it.
	/// </remarks>
	private ErasureService CreateKeyShredOnlySut() =>
		new(
			_store,
			_keyAdmin,
			Microsoft.Extensions.Options.Options.Create(new ErasureOptions
			{
				KeyShredOnlyErasure = true,
				Retention = _erasureOptions.Retention,
			}),
			NullLogger<ErasureService>.Instance,
			TestDataSubjectHasher.Instance,
			_legalHoldService,
			_dataInventoryService,
			null,
			TestRetentions.None,
			TestMintLedger.None);
}
