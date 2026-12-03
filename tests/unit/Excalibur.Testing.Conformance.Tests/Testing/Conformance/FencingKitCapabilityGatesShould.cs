// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection.Fencing;
using Excalibur.Testing.Conformance;

namespace Excalibur.Testing.Conformance.Tests.Testing.Conformance;

/// <summary>
/// The fencing kit has two arms gated on a capability the deriving suite declares. An arm that does not run
/// must say so through the kit's skip channel, because a silent return is indistinguishable from a pass.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Testing")]
public sealed class FencingKitCapabilityGatesShould
{
	/// <summary>
	/// RED input: a gate that asserts its own branch condition and returns, which cannot fail and records
	/// nothing, so a suite that never declared the capability reports the arm as passed.
	/// </summary>
	[Fact]
	public async Task RecordASkipWhenTheStoreCannotHoldAnUnadvancedMark()
	{
		var probe = new Probe(holdsUnadvancedMark: false, mintsItsOwnTokens: true);
		await probe.InitializeAsync();

		await probe.UnadvancedMark_IsReportedAsNoTokenAndRefusesEveryToken();

		probe.Skips.ShouldHaveSingleItem().Arm.ShouldBe(nameof(Probe.UnadvancedMark_IsReportedAsNoTokenAndRefusesEveryToken));
		probe.UnadvancedMarksCreated.ShouldBe(0);
	}

	[Fact]
	public async Task RecordASkipWhenTheProviderDoesNotMintItsOwnTokens()
	{
		var probe = new Probe(holdsUnadvancedMark: false, mintsItsOwnTokens: false);
		await probe.InitializeAsync();

		await probe.ConcurrentEstablishes_YieldDistinctTokens();

		probe.Skips.ShouldHaveSingleItem().Arm.ShouldBe(nameof(Probe.ConcurrentEstablishes_YieldDistinctTokens));
	}

	/// <summary>LIVENESS: a suite that declares the capability runs the arm and records no skip.</summary>
	[Fact]
	public async Task RunTheArmWhenTheStoreDeclaresAnUnadvancedMark()
	{
		var probe = new Probe(holdsUnadvancedMark: true, mintsItsOwnTokens: true);
		await probe.InitializeAsync();

		await probe.UnadvancedMark_IsReportedAsNoTokenAndRefusesEveryToken();

		probe.Skips.ShouldBeEmpty();
		probe.UnadvancedMarksCreated.ShouldBe(1);
	}

	private sealed class Probe(bool holdsUnadvancedMark, bool mintsItsOwnTokens) : FencingTokenProviderConformanceTestKit
	{
		internal List<ConformanceArmSkip> Skips { get; } = [];

		internal int UnadvancedMarksCreated { get; private set; }

		protected override bool StoreCanHoldAnUnadvancedMark => holdsUnadvancedMark;

		protected override bool ProviderMintsItsOwnTokens => mintsItsOwnTokens;

		// Collected here rather than left on the process-wide ledger, which other suites write to.
		protected override void OnArmSkipped(ConformanceArmSkip skip) => Skips.Add(skip);

		protected override Task<IFencingTokenProvider> CreateProviderAsync()
		{
			// A provider that has issued nothing: no token, and every presented token refused.
			var provider = A.Fake<IFencingTokenProvider>();
			_ = A.CallTo(() => provider.GetTokenAsync(A<string>._, A<CancellationToken>._)).Returns(new ValueTask<long?>((long?)null));
			_ = A.CallTo(() => provider.ValidateTokenAsync(A<string>._, A<long>._, A<CancellationToken>._)).Returns(new ValueTask<bool>(false));
			return Task.FromResult(provider);
		}

		protected override Task CreateUnadvancedMarkAsync(string resourceId)
		{
			UnadvancedMarksCreated++;
			return Task.CompletedTask;
		}
	}
}
