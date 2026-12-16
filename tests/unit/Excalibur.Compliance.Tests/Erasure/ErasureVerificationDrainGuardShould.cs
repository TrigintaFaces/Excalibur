// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Erasure;

using Excalibur.Dispatch;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// A store that does not advance its enumeration must be REPORTED, never waited on.
/// </summary>
/// <remarks>
/// <para>
/// Erasure verification reads the whole matching audit set, so it drains every page. `IAuditStore` is a
/// pluggable provider interface, which makes that store a consumer's code: the loop cannot assume the
/// token advances. A store that keeps returning a token it has already returned makes an unguarded drain
/// spin and accumulate until the process dies — with no exception, no timeout and no log line, so the
/// only symptom is a machine out of memory, long after the fact, in a process nobody is watching.
/// </para>
/// <para>
/// Measured rather than imagined: that is exactly what happened here, at <b>68 GB</b> of working set and
/// 92% CPU over eighty minutes. The blank-token case that triggered it is now normalised away by
/// <see cref="AuditPage"/>; this arm covers the case normalisation cannot reach — a token that is
/// well-formed and simply never changes.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ErasureVerificationDrainGuardShould
{
	private readonly IErasureStore _erasureStore = A.Fake<IErasureStore>();
	private readonly IKeyManagementProvider _keyProvider = KeyDestructionFakes.ProviderThatReportsDestruction();
	private readonly IDataInventoryService _inventoryService = A.Fake<IDataInventoryService>();
	private readonly IAuditStore _auditStore = A.Fake<IAuditStore>();

	private readonly ErasureOptions _erasureOptions = new()
	{
		VerificationMethods = VerificationMethod.KeyManagementSystem | VerificationMethod.AuditLog
	};

	private readonly NullLogger<ErasureVerificationService> _logger = NullLogger<ErasureVerificationService>.Instance;

	[Fact]
	public async Task Refuse_a_store_that_keeps_reissuing_the_same_continuation_token()
	{
		var requestId = Guid.NewGuid();
		A.CallTo(() => _erasureStore.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(CompletedStatus(requestId));

		// A constant, well-formed token: the page is valid in every respect except that presenting it
		// back returns the same token again, so the enumeration never moves. Normalisation cannot catch
		// this -- the token is not blank.
		A.CallTo(() => _auditStore.QueryAsync(A<AuditQuery>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new AuditPage([], "a-token-that-never-advances")));

		var sut = CreateService();

		// Verification REPORTS rather than throws -- an outer catch turns any fault into a Critical
		// failure on the result. So the property is "the enumeration stops and the consumer is told",
		// not "an exception escapes". Asserting the exception type would have been asserting the
		// mechanism I assumed instead of the behaviour that matters; this arm failed that way first.
		var result = await sut.VerifyErasureAsync(requestId, CancellationToken.None)
			.ConfigureAwait(false);

		result.Verified.ShouldBeFalse("a store that cannot advance has not been verified");
		result.Failures.ShouldNotBeEmpty();
		result.Failures.ShouldContain(
			f => f.Reason.Contains("already returned", StringComparison.Ordinal),
			"the reported reason must name the provider defect -- the alternative to reporting it is an "
			+ "unbounded loop whose only symptom is a machine out of memory");
	}

	[Fact]
	public async Task Still_drain_a_store_that_advances_normally()
	{
		// The LIVENESS half. Without it, a guard that refused every multi-page enumeration would pass the
		// arm above while making paging unusable -- and would look identical to a correct guard.
		var requestId = Guid.NewGuid();
		A.CallTo(() => _erasureStore.GetStatusAsync(requestId, A<CancellationToken>._))
			.Returns(CompletedStatus(requestId));

		var calls = 0;
		A.CallTo(() => _auditStore.QueryAsync(A<AuditQuery>._, A<CancellationToken>._))
			.ReturnsLazily(() =>
			{
				calls++;
				return Task.FromResult(calls switch
				{
					1 => new AuditPage([], "page-2"),
					2 => new AuditPage([], "page-3"),
					_ => AuditPage.Empty
				});
			});

		var sut = CreateService();

		// Reaching a result at all is the assertion: an over-eager guard would throw here instead.
		var result = await sut.VerifyErasureAsync(requestId, CancellationToken.None).ConfigureAwait(false);

		_ = result.ShouldNotBeNull();
		calls.ShouldBe(3, "three distinct tokens must be followed to exhaustion, not refused as a repeat");
	}

	private static ErasureStatus CompletedStatus(Guid requestId) => new()
	{
		TenantPartition = KeyedTenantPartition.Untenanted,
		TenantId = TenantDefaults.DefaultTenantId,
		RequestId = requestId,
		DataSubjectIdHash = "hash-abc123",
		IdType = DataSubjectIdType.UserId,
		Scope = ErasureScope.User,
		LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
		Status = ErasureRequestStatus.Completed,
		RequestedBy = "test-admin",
		RequestedAt = DateTimeOffset.UtcNow.AddHours(-1),
		UpdatedAt = DateTimeOffset.UtcNow,
		KeysDeleted = 1
	};

	private ErasureVerificationService CreateService() => new(
		_erasureStore,
		_keyProvider,
		_inventoryService,
		_auditStore,
		Microsoft.Extensions.Options.Options.Create(_erasureOptions),
		_logger);
}
