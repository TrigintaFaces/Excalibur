// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Encryption;
using Excalibur.Compliance.Erasure;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// A run whose claim is taken over before it records completion must not leave a signed "complete" certificate
/// behind: <see cref="IErasureCertificateStore.GetCertificateAsync"/> is public, and it would hand an auditor a
/// valid completion certificate for a request that is still in progress under another instance.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ASupersededRunLeavesNoCompletionCertificateShould
{
	/// <summary>SAFETY. Superseded between destruction and its completion record: no certificate is retrievable.</summary>
	[Fact]
	public async Task Leave_no_certificate_when_another_instance_took_the_request_over()
	{
		string? supersedingClaim = null;
		using var keys = new InMemoryKeyManagementProvider(NullLogger<InMemoryKeyManagementProvider>.Instance);
		var harness = new ErasureLifecycleHarness(
			keys,
			keys,
			erasureOptions: ZeroGraceWithAnAlreadyLapsedClaim(),
			decorateStore: inner =>
			{
				var store = A.Fake<IErasureStore>(o => o.Wrapping(inner));
				A.CallTo(() => store.RecordCompletionAsync(
						A<Guid>._, A<int>._, A<int>._, A<Guid>._, A<string>._, A<CancellationToken>._))
					.ReturnsLazily(async (Guid id, int keysDeleted, int records, Guid certificateId, string claim, CancellationToken ct) =>
					{
						// Another instance takes the lapsed request over just before this run records completion.
						var takeover = await inner.ClaimForExecutionAsync(
							id, ErasureRequestStatus.InProgress, TimeSpan.FromMinutes(15), ct);
						supersedingClaim = takeover.ClaimIdentity;
						return await inner.RecordCompletionAsync(id, keysDeleted, records, certificateId, claim, ct);
					});
				return store.HidingTheSubjectSeal();
			});

		var (requestId, _, result) = await harness.SubmitAndExecuteAsync("subject-superseded");

		supersedingClaim.ShouldNotBeNull("the premise: another instance must have taken the request over");
		result.Success.ShouldBeFalse();
		(await harness.StatusOfAsync(requestId)).ShouldBe(ErasureRequestStatus.InProgress);
		(await harness.Store.GetCertificateAsync(requestId, CancellationToken.None)).ShouldBeNull(
			"a superseded run must not leave a signed completion certificate for a request it did not complete");
	}

	/// <summary>LIVENESS. A run that keeps its claim still leaves the completion certificate the request names.</summary>
	[Fact]
	public async Task Still_leave_the_certificate_the_completed_request_names()
	{
		using var keys = new InMemoryKeyManagementProvider(NullLogger<InMemoryKeyManagementProvider>.Instance);
		var harness = new ErasureLifecycleHarness(
			keys,
			keys,
			erasureOptions: new ErasureOptions
			{
				MinimumGracePeriod = TimeSpan.Zero,
				DefaultGracePeriod = TimeSpan.Zero,
				KeyShredOnlyErasure = true,
				Retention = new ErasureRetentionOptions { SigningKey = new byte[32] },
			});

		var (requestId, _, result) = await harness.SubmitAndExecuteAsync("subject-kept-claim");

		result.Success.ShouldBeTrue(result.ErrorMessage);
		var status = await harness.Store.GetStatusAsync(requestId, CancellationToken.None);
		var certificate = await harness.Store.GetCertificateAsync(requestId, CancellationToken.None);
		certificate.ShouldNotBeNull();
		certificate.Payload.CertificateId.ShouldBe(status!.CertificateId!.Value);
	}

	/// <summary>
	/// SAFETY, the partial path. A run that destroyed the key, had a contributor fail, and was superseded before
	/// it recorded the partial outcome leaves no partial certificate either.
	/// </summary>
	/// <remarks>
	/// RED input: the partial path wrote its certificate before the fenced status write, so the superseded run
	/// left a signed partial certificate for a request another instance held.
	/// </remarks>
	[Fact]
	public async Task Leave_no_partial_certificate_when_another_instance_took_the_request_over()
	{
		string? supersedingClaim = null;
		using var keys = new InMemoryKeyManagementProvider(NullLogger<InMemoryKeyManagementProvider>.Instance);
		var harness = new ErasureLifecycleHarness(
			keys,
			keys,
			contributors: [new SucceedingContributor(), new FailingContributor()],
			erasureOptions: ZeroGraceWithAnAlreadyLapsedClaim(),
			decorateStore: inner =>
			{
				var store = A.Fake<IErasureStore>(o => o.Wrapping(inner));
				A.CallTo(() => store.UpdateStatusAsync(
						A<Guid>._, ErasureRequestStatus.PartiallyCompleted, A<ErasureRequestStatus?>._, A<string?>._,
						A<string?>._, A<CancellationToken>._))
					.ReturnsLazily(async (Guid id, ErasureRequestStatus status, ErasureRequestStatus? expected, string? error, string? claim, CancellationToken ct) =>
					{
						var takeover = await inner.ClaimForExecutionAsync(
							id, ErasureRequestStatus.InProgress, TimeSpan.FromMinutes(15), ct);
						supersedingClaim = takeover.ClaimIdentity;
						return await inner.UpdateStatusAsync(id, status, expected, error, claim, ct);
					});
				return store.HidingTheSubjectSeal();
			});

		var (requestId, _, result) = await harness.SubmitAndExecuteAsync("subject-superseded-partial");

		supersedingClaim.ShouldNotBeNull("the premise: the run must have reached the partial outcome and been superseded");
		(await harness.StatusOfAsync(requestId)).ShouldBe(ErasureRequestStatus.InProgress);
		(await harness.Store.GetCertificateAsync(requestId, CancellationToken.None)).ShouldBeNull(
			"a superseded run must not leave a signed partial certificate for a request it did not record");
	}

	/// <summary>LIVENESS, the partial path. A run that keeps its claim still leaves its partial certificate.</summary>
	[Fact]
	public async Task Still_leave_the_partial_certificate_when_the_claim_is_kept()
	{
		using var keys = new InMemoryKeyManagementProvider(NullLogger<InMemoryKeyManagementProvider>.Instance);
		var options = ZeroGraceWithAnAlreadyLapsedClaim();
		options.Execution.ClaimDuration = TimeSpan.FromMinutes(15);
		var harness = new ErasureLifecycleHarness(keys, keys, contributors: [new SucceedingContributor(), new FailingContributor()], erasureOptions: options);

		var (requestId, _, _) = await harness.SubmitAndExecuteAsync("subject-kept-partial");

		(await harness.StatusOfAsync(requestId)).ShouldBe(ErasureRequestStatus.PartiallyCompleted);
		(await harness.Store.GetCertificateAsync(requestId, CancellationToken.None)).ShouldNotBeNull(
			"the partial outcome this run recorded is evidenced");
	}

	private sealed class SucceedingContributor : IErasureContributor
	{
		public string Name => "succeeding";

		public IReadOnlySet<DataStoreKind> CoveredStoreKinds { get; } = new HashSet<DataStoreKind>();

		public Task<ErasureContributorResult> EraseAsync(ErasureContributorContext context, CancellationToken cancellationToken) =>
			Task.FromResult(ErasureContributorResult.Succeeded(3));
	}

	private sealed class FailingContributor : IErasureContributor
	{
		public string Name => "failing";

		public IReadOnlySet<DataStoreKind> CoveredStoreKinds { get; } = new HashSet<DataStoreKind>();

		public Task<ErasureContributorResult> EraseAsync(ErasureContributorContext context, CancellationToken cancellationToken) =>
			Task.FromResult(ErasureContributorResult.Failed("the store was unreachable"));
	}

	private static ErasureOptions ZeroGraceWithAnAlreadyLapsedClaim()
	{
		var options = new ErasureOptions
		{
			MinimumGracePeriod = TimeSpan.Zero,
			DefaultGracePeriod = TimeSpan.Zero,
			KeyShredOnlyErasure = true,
			Retention = new ErasureRetentionOptions { SigningKey = new byte[32] },
		};
		options.Execution.ClaimDuration = TimeSpan.Zero;
		return options;
	}
}
