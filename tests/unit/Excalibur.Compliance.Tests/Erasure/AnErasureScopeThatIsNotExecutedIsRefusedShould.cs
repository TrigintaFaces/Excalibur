// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// Execution always destroys the subject-wide key, so a request that asks for less (<see cref="ErasureScope.Selective"/>)
/// or for something else (<see cref="ErasureScope.Tenant"/>) cannot be honoured. It must be refused rather than
/// executed as a whole-subject erasure the requester did not ask for.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AnErasureScopeThatIsNotExecutedIsRefusedShould
{
	/// <summary>SAFETY. A category-scoped request is refused at submission and nothing is filed.</summary>
	[Fact]
	public async Task Refuse_a_selective_request_at_submission()
	{
		var harness = NewHarness(out _);
		var request = Request(ErasureScope.Selective, dataCategories: ["marketing"]);

		var ex = await Should.ThrowAsync<ErasureOperationException>(
			() => harness.Service.RequestErasureAsync(request, CancellationToken.None));

		ex.Message.ShouldContain("ErasureScope.Selective", Case.Sensitive);
		(await harness.Store.GetStatusAsync(request.RequestId, CancellationToken.None)).ShouldBeNull();
	}

	/// <summary>SAFETY. A tenant-scoped request is refused at submission and nothing is filed.</summary>
	[Fact]
	public async Task Refuse_a_tenant_scoped_request_at_submission()
	{
		var harness = NewHarness(out _);
		var request = Request(ErasureScope.Tenant, tenantId: TenantDefaults.DefaultTenantId);

		var ex = await Should.ThrowAsync<ErasureOperationException>(
			() => harness.Service.RequestErasureAsync(request, CancellationToken.None));

		ex.Message.ShouldContain("ErasureScope.Tenant", Case.Sensitive);
		(await harness.Store.GetStatusAsync(request.RequestId, CancellationToken.None)).ShouldBeNull();
	}

	/// <summary>
	/// SAFETY. A selective request already on file (filed before submission refused it) is not executed: no
	/// key is destroyed and the request ends terminal rather than being re-offered forever.
	/// </summary>
	[Fact]
	public async Task Refuse_to_execute_a_selective_request_already_on_file()
	{
		var harness = NewHarness(out var admin);
		var request = Request(ErasureScope.Selective, dataCategories: ["marketing"]);
		await harness.Store.SaveRequestAsync(request, DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

		var result = await harness.Service.ExecuteAsync(request.RequestId, CancellationToken.None);

		result.Success.ShouldBeFalse();
		A.CallTo(() => admin.DeleteKeyAsync(A<string>._, A<int>._, A<CancellationToken>._)).MustNotHaveHappened();
		(await harness.StatusOfAsync(request.RequestId)).ShouldBe(ErasureRequestStatus.Failed);
	}

	/// <summary>
	/// A selective request an earlier run had already started (its claim lapsed mid-erasure, possibly after
	/// destroying keys) is carried through rather than refused as unsupported and recorded
	/// <see cref="ErasureRequestStatus.Failed"/>, which would claim nothing was erased.
	/// </summary>
	[Fact]
	public async Task Not_record_a_recovered_in_progress_selective_request_as_failed()
	{
		var harness = NewHarness(out var admin);
		var request = Request(ErasureScope.Selective, dataCategories: ["marketing"]);
		await harness.Store.SaveRequestAsync(request, DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

		// An earlier run took custody and its claim has already lapsed: the request is in progress and recoverable.
		var earlier = await harness.Store.ClaimForExecutionAsync(
			request.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.Zero, CancellationToken.None);
		earlier.Outcome.ShouldBe(ErasureClaimOutcome.Granted);

		_ = await harness.Service.ExecuteAsync(request.RequestId, CancellationToken.None);

		// The recovered run carries the erasure through rather than refusing it on scope.
		A.CallTo(() => admin.DeleteKeyAsync(A<string>._, A<int>._, A<CancellationToken>._)).MustHaveHappened();
	}

	/// <summary>LIVENESS. A whole-subject request is still accepted and executed.</summary>
	[Fact]
	public async Task Still_accept_and_execute_a_user_scoped_request()
	{
		var harness = NewHarness(out var admin);

		_ = await harness.SubmitAndExecuteAsync("subject-user-scope");

		A.CallTo(() => admin.DeleteKeyAsync(A<string>._, A<int>._, A<CancellationToken>._)).MustHaveHappened();
	}

	private static ErasureLifecycleHarness NewHarness(out IKeyManagementAdmin admin)
	{
		admin = KeyDestructionFakes.AdminThatReportsAGenerationForEveryKey();
		return new ErasureLifecycleHarness(admin, KeyDestructionFakes.ProviderThatReportsDestruction());
	}

	private static ErasureRequest Request(
		ErasureScope scope,
		IReadOnlyList<string>? dataCategories = null,
		string? tenantId = null) => new()
	{
		DataSubjectId = "subject-" + scope,
		IdType = DataSubjectIdType.UserId,
		LegalBasis = ErasureLegalBasis.DataSubjectRequest,
		RequestedBy = "test",
		Scope = scope,
		DataCategories = dataCategories,
		TenantId = tenantId,
	};
}
