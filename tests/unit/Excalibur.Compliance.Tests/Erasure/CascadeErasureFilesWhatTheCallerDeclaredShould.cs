// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Erasure;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// A cascade files an erasure for every related subject, and each one becomes a signed certificate. The legal
/// basis, identifier type and tenant on those requests must be what the caller declared, never a hard-coded
/// claim that the related subject asked to be erased.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class CascadeErasureFilesWhatTheCallerDeclaredShould
{
	private readonly IErasureService _erasure = A.Fake<IErasureService>();
	private readonly ICascadeRelationshipResolver _resolver = A.Fake<ICascadeRelationshipResolver>();
	private readonly List<ErasureRequest> _filed = [];

	public CascadeErasureFilesWhatTheCallerDeclaredShould()
	{
		A.CallTo(() => _erasure.RequestErasureAsync(A<ErasureRequest>._, A<CancellationToken>._))
			.ReturnsLazily((ErasureRequest r, CancellationToken _) =>
			{
				_filed.Add(r);
				return ErasureResult.Scheduled(r.RequestId, DateTimeOffset.UtcNow.AddHours(72), null);
			});
		A.CallTo(() => _resolver.GetRelatedSubjectsAsync(A<string>._, A<CancellationToken>._))
			.Returns(new List<string>());
	}

	/// <summary>SAFETY. Related subjects are filed under the basis the caller declared for them.</summary>
	[Fact]
	public async Task File_related_subjects_under_the_declared_basis_tenant_and_id_type()
	{
		Relate("primary", "related");

		var result = await Sut().EraseWithCascadeAsync("primary", new CascadeErasureOptions
		{
			LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
			RelatedSubjectLegalBasis = ErasureLegalBasis.DataNoLongerNecessary,
			IdType = DataSubjectIdType.Email,
			TenantId = "tenant-a",
		}, CancellationToken.None);

		result.Success.ShouldBeTrue();
		var related = _filed.Single(r => r.DataSubjectId == "related");
		related.LegalBasis.ShouldBe(ErasureLegalBasis.DataNoLongerNecessary);
		related.IdType.ShouldBe(DataSubjectIdType.Email);
		related.TenantId.ShouldBe("tenant-a");
		_filed.Single(r => r.DataSubjectId == "primary").LegalBasis.ShouldBe(ErasureLegalBasis.ConsentWithdrawal);
	}

	/// <summary>
	/// SAFETY. Without a declared basis for related subjects, a cascade that finds any is refused before
	/// anything is filed — rather than certifying them under a request they never made.
	/// </summary>
	[Fact]
	public async Task Refuse_a_cascade_that_reaches_related_subjects_with_no_declared_basis()
	{
		Relate("primary", "related");

		var result = await Sut().EraseWithCascadeAsync("primary", new CascadeErasureOptions(), CancellationToken.None);

		result.Success.ShouldBeFalse();
		result.ErrorMessage.ShouldNotBeNull().ShouldContain(nameof(CascadeErasureOptions.RelatedSubjectLegalBasis));
		_filed.ShouldBeEmpty();
	}

	/// <summary>LIVENESS. A cascade with no related subjects needs no related basis and still files the primary.</summary>
	[Fact]
	public async Task Still_erase_the_primary_alone_without_a_related_basis()
	{
		var result = await Sut().EraseWithCascadeAsync("primary", new CascadeErasureOptions(), CancellationToken.None);

		result.Success.ShouldBeTrue();
		_filed.Single().DataSubjectId.ShouldBe("primary");
	}

	/// <summary>Identifiers that differ only by case are distinct subjects and are both erased.</summary>
	[Fact]
	public async Task Erase_subjects_whose_identifiers_differ_only_by_case()
	{
		Relate("primary", "Bob", "bob");

		_ = await Sut().EraseWithCascadeAsync("primary", new CascadeErasureOptions
		{
			RelatedSubjectLegalBasis = ErasureLegalBasis.DataNoLongerNecessary,
		}, CancellationToken.None);

		_filed.Select(r => r.DataSubjectId).ShouldBe(["primary", "Bob", "bob"], ignoreOrder: true);
	}

	/// <summary>A caller's cancellation propagates rather than being reported as a failed cascade.</summary>
	[Fact]
	public async Task Propagate_cancellation()
	{
		using var cancelled = new CancellationTokenSource();
		await cancelled.CancelAsync();
		A.CallTo(() => _erasure.RequestErasureAsync(A<ErasureRequest>._, A<CancellationToken>._))
			.Throws(new OperationCanceledException(cancelled.Token));

		_ = await Should.ThrowAsync<OperationCanceledException>(() => Sut().EraseWithCascadeAsync(
			"primary", new CascadeErasureOptions(), cancelled.Token));
	}

	private void Relate(string subject, params string[] related) =>
		A.CallTo(() => _resolver.GetRelatedSubjectsAsync(subject, A<CancellationToken>._))
			.Returns(related.ToList());

	private CascadeErasureService Sut() =>
		new(_erasure, _resolver, NullLogger<CascadeErasureService>.Instance);
}
