// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;

using Excalibur.Testing;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace Excalibur.Tests.Testing.Conformance;

/// <summary>
/// Proves that the tenant-confinement AND retention arms in <see cref="SagaStoreConformanceTestKit"/>
/// actually BIND -- that each goes RED against a store carrying the defect it names, and GREEN against one
/// that does not.
/// </summary>
/// <remarks>
/// <para>
/// The type name says "TenantArms" and the retention arms live here too. That is deliberate: the
/// conformance suite-wiring baseline exempts this probe by its exact identity, so renaming the class would
/// retire one baseline entry and introduce another -- growth in a list that is shrink-only. One probe,
/// already accounted for, is cheaper than a second kit-deriving type.
/// </para>
/// <para>
/// <see cref="ISagaStore"/> states its confinement guarantee in falsifiable terms: a confined load "returns
/// the caller's own saga state and never another tenant's", and a confined save "can neither overwrite nor
/// be overwritten by another tenant's state for the same sagaId". Until these arms existed, nothing in the
/// kit asserted either half -- the guarantee was written and unenforced.
/// </para>
/// <para>
/// The fakes implement <see cref="ISagaStore"/> DIRECTLY, inheriting no first-party base, so the arms bind
/// the interface's own requirement rather than re-testing an inherited convenience.
/// </para>
/// <para>
/// The verdict matrix each test below pins, one cell at a time:
/// </para>
/// <code>
///                   LoadSafety   LoadLiveness   NoOverwrite   Untenanted
/// Partitioned       GREEN        GREEN          GREEN         GREEN
/// Blind             RED          green          RED           green
/// AnswersNothing    RED          RED            RED           RED
/// </code>
/// <para>
/// The lower-case greens are load-bearing. A blind store passes the liveness arms -- it answers everyone,
/// including the right caller. The load-safety arm also requires an owner-read witness before crossing
/// the boundary, so an inert store must now fail that precondition rather than pass by returning nothing.
/// Sentinel-only read and update faults remain healthy for ordinary A/B; their controls require the kit
/// to cross the ordinary/untenanted boundary in each direction.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "Store")]
public sealed class SagaStoreTenantArmsBindShould
{
	#region Load confinement

	/// <summary>
	/// SAFETY-DETECTION: the confinement arm must FAIL against a store keyed without the tenant.
	/// </summary>
	[Fact]
	public async Task Red_LoadSafety_WhenTheStoreIsKeyedWithoutTheTenant()
	{
		var probe = new ArmProbe(FakeMode.Blind);

		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(
			probe.RunLoadSafetyArmAsync).ConfigureAwait(false);

		thrown.Message.ShouldContain(
			"Tenant confinement violated",
			Case.Sensitive,
			"the arm must fail with the confinement diagnostic, not some incidental error");
	}

	/// <summary>LIVENESS: the same arm must PASS against a store that partitions by tenant.</summary>
	[Fact]
	public Task Green_LoadSafety_WhenTheStoreIsPartitionedByTenant() =>
		new ArmProbe(FakeMode.Partitioned).RunLoadSafetyArmAsync();

	/// <summary>
	/// Preserves the inert-store witness: the strengthened safety arm must refuse a missing owner-read
	/// witness before it can report that a foreign read is safely empty.
	/// </summary>
	[Fact]
	public async Task Red_LoadSafety_WhenTheOwnerReadWitnessIsInert()
	{
		var probe = new ArmProbe(FakeMode.AnswersNothing);
		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(
			probe.RunLoadSafetyArmAsync).ConfigureAwait(false);

		thrown.Message.ShouldContain("confinement is inert", Case.Sensitive);
	}

	/// <summary>Ordinary A/B isolation alone cannot detect a read leaking across the untenanted boundary.</summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Red_LoadSafety_WhenOnlyOneDirectionAcrossTheUntenantedBoundaryLeaks(bool untenantedCaller)
	{
		var probe = new ArmProbe(untenantedCaller ? FakeMode.UntenantedReadsAcross : FakeMode.TenantReadsUntenanted);
		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(
			probe.RunLoadSafetyArmAsync).ConfigureAwait(false);

		probe.FaultsObserved.ShouldBeGreaterThan(0, "the selected foreign read must actually execute");
		thrown.Message.ShouldContain("Tenant confinement violated", Case.Sensitive);
		thrown.Message.ShouldContain(TenantScope.UntenantedSentinel, Case.Sensitive);
	}

	/// <summary>
	/// LIVENESS-DETECTION: the own-saga arm must FAIL against a store that resolves nothing.
	/// </summary>
	/// <remarks>
	/// Empty foreign reads alone cannot establish isolation: the crossing arm also requires an owner-read
	/// witness. This focused liveness arm independently detects a store that silently restarts every
	/// business process from nothing on each load.
	/// </remarks>
	[Fact]
	public async Task Red_LoadLiveness_WhenTheStoreAnswersNothing()
	{
		var probe = new ArmProbe(FakeMode.AnswersNothing);

		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(
			probe.RunLoadLivenessArmAsync).ConfigureAwait(false);

		thrown.Message.ShouldContain("confinement is inert", Case.Sensitive);
	}

	/// <summary>LIVENESS: the same arm must PASS when the store resolves its own saga.</summary>
	[Fact]
	public Task Green_LoadLiveness_WhenTheStoreResolvesItsOwnSaga() =>
		new ArmProbe(FakeMode.Partitioned).RunLoadLivenessArmAsync();

	#endregion

	#region Save confinement

	/// <summary>
	/// SAVE-DETECTION: the no-overwrite arm must FAIL against a store whose WRITES are keyed on the saga
	/// identifier alone.
	/// </summary>
	/// <remarks>
	/// This is the defect the load arms cannot see. A store may filter reads by tenant correctly and still
	/// key its writes on the identifier, at which point the second tenant's save destroys the first
	/// tenant's in-flight business process -- silently, with no error on either side.
	/// </remarks>
	[Fact]
	public async Task Red_NoOverwrite_WhenWritesAreKeyedOnTheSagaIdAlone()
	{
		var probe = new ArmProbe(FakeMode.Blind);

		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(
			probe.RunNoOverwriteArmAsync).ConfigureAwait(false);

		thrown.Message.ShouldContain(
			"OVERWROTE",
			Case.Sensitive,
			"the arm must name the overwrite -- that is the diagnosis a provider author acts on");
	}

	/// <summary>LIVENESS: the same arm must PASS when each partition holds its own state.</summary>
	[Fact]
	public Task Green_NoOverwrite_WhenEachPartitionHoldsItsOwnState() =>
		new ArmProbe(FakeMode.Partitioned).RunNoOverwriteArmAsync();

	/// <summary>Independent inserts and ordinary A/B writes cannot detect a sentinel-only update overwrite.</summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Red_NoOverwrite_WhenOnlyOneDirectionAcrossTheUntenantedBoundaryUpdatesForeignState(bool untenantedWriter)
	{
		var probe = new ArmProbe(untenantedWriter ? FakeMode.UntenantedUpdatesAcross : FakeMode.TenantUpdatesUntenanted);
		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(
			probe.RunNoOverwriteArmAsync).ConfigureAwait(false);

		probe.FaultsObserved.ShouldBeGreaterThan(0, "the selected foreign update must actually execute");
		thrown.Message.ShouldContain("OVERWROTE", Case.Sensitive);
		thrown.Message.ShouldContain(TenantScope.UntenantedSentinel, Case.Sensitive);
	}

	#endregion

	#region Untenanted partition

	/// <summary>
	/// UNTENANTED-DETECTION: the arm must FAIL when the reserved partition resolves nothing.
	/// </summary>
	[Fact]
	public async Task Red_Untenanted_WhenTheReservedPartitionResolvesNothing()
	{
		var probe = new ArmProbe(FakeMode.AnswersNothing);

		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(
			probe.RunUntenantedArmAsync).ConfigureAwait(false);

		thrown.Message.ShouldContain("untenanted partition", Case.Sensitive);
	}

	/// <summary>LIVENESS: the same arm must PASS when the untenanted partition round-trips.</summary>
	[Fact]
	public Task Green_Untenanted_WhenTheReservedPartitionRoundTrips() =>
		new ArmProbe(FakeMode.Partitioned).RunUntenantedArmAsync();

	#endregion

	#region Retention

	/// <summary>
	/// SAFETY-DETECTION: the western arm must FAIL against a store that compares wall-clocks.
	/// </summary>
	/// <remarks>
	/// The data-loss direction. The store reads a completion of <c>07:00-05:00</c> as the local reading
	/// 07:00, finds it earlier than an 11:00Z threshold, and deletes a saga four hours inside its
	/// retention window.
	/// </remarks>
	[Fact]
	public async Task Red_Western_WhenTheStoreComparesWallClocksInsteadOfInstants()
	{
		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(
			new ArmProbe(FakeMode.RetentionOffsetDiscarding).RunWesternArmAsync).ConfigureAwait(false);

		thrown.Message.ShouldContain(
			"silent data loss",
			Case.Sensitive,
			"the arm must name the consequence a provider author acts on, not merely report a count");
	}

	/// <summary>LIVENESS: the same arm must PASS against a store that compares instants.</summary>
	[Fact]
	public Task Green_Western_WhenTheStoreComparesInstants() =>
		new ArmProbe(FakeMode.RetentionCorrect).RunWesternArmAsync();

	/// <summary>
	/// LIVENESS-DETECTION: the eastern arm must FAIL against the same store, in the other direction.
	/// </summary>
	/// <remarks>
	/// The inert direction. The store reads a completion of <c>17:00+05:00</c> as 17:00, finds it later
	/// than a 13:00Z threshold, and retains an overdue saga — against every future threshold it outruns.
	/// One arm cannot detect both directions, which is why the kit carries two.
	/// </remarks>
	[Fact]
	public async Task Red_Eastern_WhenTheStoreComparesWallClocksInsteadOfInstants()
	{
		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(
			new ArmProbe(FakeMode.RetentionOffsetDiscarding).RunEasternArmAsync).ConfigureAwait(false);

		thrown.Message.ShouldContain("retains the saga indefinitely", Case.Sensitive);
	}

	/// <summary>LIVENESS: the same arm must PASS against a store that compares instants.</summary>
	[Fact]
	public Task Green_Eastern_WhenTheStoreComparesInstants() =>
		new ArmProbe(FakeMode.RetentionCorrect).RunEasternArmAsync();

	/// <summary>
	/// The western arm alone cannot detect a store that purges nothing — which is what the eastern arm
	/// is for.
	/// </summary>
	/// <remarks>
	/// Pins the pairing itself. An inert store satisfies "the saga still inside its window survived",
	/// because it deletes nothing at all; only the eastern arm separates retention from inaction. The
	/// inert mutant also reports the count a correct store would return, so the failure must come from
	/// reading the row back.
	/// </remarks>
	[Fact]
	public async Task Red_Eastern_ButGreen_Western_WhenTheStorePurgesNothing()
	{
		await new ArmProbe(FakeMode.RetentionInert).RunWesternArmAsync().ConfigureAwait(false);

		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(
			new ArmProbe(FakeMode.RetentionInert).RunEasternArmAsync).ConfigureAwait(false);

		thrown.Message.ShouldContain("still readable", Case.Sensitive);
	}

	/// <summary>
	/// SAFETY-DETECTION: the confinement arm must FAIL against a store whose confined purge spans every
	/// partition.
	/// </summary>
	/// <remarks>
	/// The mutant reports a count of ONE — the number of rows in the caller's own scope — while deleting
	/// the foreign partition's row as well. Every summary the arm could read is correct, and the defect is
	/// visible only by reading the foreign row back. An arm that asserted the count and stopped would
	/// certify this store.
	/// </remarks>
	[Fact]
	public async Task Red_Confinement_WhenTheConfinedPurgeSpansEveryPartition()
	{
		var probe = new ArmProbe(FakeMode.RetentionTenantBlind);

		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(
			probe.RunConfinementArmAsync).ConfigureAwait(false);

		probe.ForeignRowsDeleted.ShouldBeGreaterThan(
			0,
			"the mutant must actually have crossed the boundary, or this test proves nothing about the arm");

		thrown.Message.ShouldContain(
			"deleted the equally overdue saga",
			Case.Sensitive,
			"the arm must detect the crossing by reading the foreign row, not by inspecting the count");
	}

	/// <summary>LIVENESS: the same arm must PASS against a store confined to its own scope.</summary>
	[Fact]
	public Task Green_Confinement_WhenThePurgeStaysInItsOwnPartition() =>
		new ArmProbe(FakeMode.RetentionCorrect).RunConfinementArmAsync();

	/// <summary>
	/// The confinement arm must also FAIL against a store that purges nothing for the scope that asked.
	/// </summary>
	/// <remarks>
	/// The safety half of this arm — "the foreign partition survived" — is satisfied by a store that
	/// deletes nothing anywhere, so the arm carries its own liveness half and this pins it.
	/// </remarks>
	[Fact]
	public async Task Red_Confinement_WhenRetentionIsInertForTheCallingScope()
	{
		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(
			new ArmProbe(FakeMode.RetentionInert).RunConfinementArmAsync).ConfigureAwait(false);

		thrown.Message.ShouldContain(
			"Retention is inert for the scope that asked for it",
			Case.Sensitive,
			"the arm must detect inaction by reading the owner's own row back, since the reported count is "
			+ "exactly what a correct store would have returned");
	}

	/// <summary>
	/// LIVENESS-DETECTION: the estate arm must FAIL against a sweep that applies the tenant discriminator.
	/// </summary>
	/// <remarks>
	/// This is the defect no other arm in the kit can see, and the reason the confinement arm needs a
	/// dual. The mutant reports the count of every eligible saga across the estate while deleting only the
	/// caller's own, so the arm must catch it by reading each partition back.
	/// </remarks>
	[Fact]
	public async Task Red_Estate_WhenTheSweepSilentlyAppliesTheTenantDiscriminator()
	{
		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(
			new ArmProbe(FakeMode.RetentionEstateConfined).RunEstateArmAsync).ConfigureAwait(false);

		thrown.Message.ShouldContain("readable", Case.Sensitive);
		thrown.Message.ShouldContain("applies no tenant discriminator", Case.Sensitive);
	}

	/// <summary>LIVENESS: the same arm must PASS against a sweep that reaches every partition.</summary>
	[Fact]
	public Task Green_Estate_WhenTheSweepReachesEveryPartition() =>
		new ArmProbe(FakeMode.RetentionCorrect).RunEstateArmAsync();

	/// <summary>The estate arm must also FAIL against a sweep that reports success and removes nothing.</summary>
	[Fact]
	public async Task Red_Estate_WhenTheSweepRemovesNothing()
	{
		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(
			new ArmProbe(FakeMode.RetentionInert).RunEstateArmAsync).ConfigureAwait(false);

		thrown.Message.ShouldContain(
			"left the overdue saga",
			Case.Sensitive,
			"the arm must detect inaction by reading a partition back, since the reported count is exactly "
			+ "what a correct sweep would have returned");
	}

	/// <summary>
	/// A store that confines its estate sweep must NOT be caught by the confinement arm.
	/// </summary>
	/// <remarks>
	/// The negative control for the arm above. If the confinement arm also failed here, the estate arm
	/// would be redundant and this suite could not tell which property either arm measures.
	/// </remarks>
	[Fact]
	public Task Green_Confinement_WhenOnlyTheEstateSweepIsDefective() =>
		new ArmProbe(FakeMode.RetentionEstateConfined).RunConfinementArmAsync();

	/// <summary>
	/// A store that does not implement the purges must SKIP the retention arms, not fail them.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The contract declares purge-by-age an optional capability and fixes how a store declines it: the
	/// default interface implementation throws <see cref="NotSupportedException"/>. The partitioned fake
	/// implements neither purge, so it declines exactly as an unsupporting provider does.
	/// </para>
	/// <para>
	/// The gate is deliberately not an overridable predicate. A <c>virtual bool SupportsX =&gt; false</c>
	/// is declined by writing nothing at all, so there is no line in the deriving suite's file for a
	/// reviewer to find and no entry in a diff — and the resulting skip is indistinguishable in a test
	/// runner from a pass. Here the store's own behaviour decides, and a store that implements the member
	/// cannot opt out.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task SkipRatherThanFail_WhenTheStoreDoesNotImplementPurge()
	{
		var probe = new ArmProbe(FakeMode.Partitioned);

		await probe.RunWesternArmAsync().ConfigureAwait(false);
		await probe.RunEasternArmAsync().ConfigureAwait(false);
		await probe.RunConfinementArmAsync().ConfigureAwait(false);
		await probe.RunEstateArmAsync().ConfigureAwait(false);

		probe.SkippedArms.Count.ShouldBe(
			4,
			"each retention arm must record a skip with its reason rather than returning early — an arm "
			+ "that returned early is indistinguishable from one that ran and passed");

		probe.SkippedArms.ShouldAllBe(
			static reason => reason.Contains("does not implement", StringComparison.Ordinal),
			"the recorded reason must name the missing capability");
	}

	#endregion

	#region Harness

	/// <summary>The single decision each fake varies.</summary>
	private enum FakeMode
	{
		/// <summary>Tenant is part of the saga key. The conformant shape.</summary>
		Partitioned,

		/// <summary>Instant comparison, scope-confined purge, estate sweep spanning every scope.</summary>
		RetentionCorrect,

		/// <summary>The purge compares the stored wall-clock reading rather than the instant.</summary>
		RetentionOffsetDiscarding,

		/// <summary>Both purges report a correct count and delete nothing.</summary>
		RetentionInert,

		/// <summary>The confined purge deletes every scope's rows while reporting only its own count.</summary>
		RetentionTenantBlind,

		/// <summary>The estate sweep deletes only the caller's scope while reporting the estate's count.</summary>
		RetentionEstateConfined,

		/// <summary>Keyed on the saga identifier alone -- reads AND writes.</summary>
		Blind,

		/// <summary>Partitioned writes, but every load resolves nothing.</summary>
		AnswersNothing,

		/// <summary>Only an untenanted missing-key read falls through to another tenant's row.</summary>
		UntenantedReadsAcross,

		/// <summary>Only an ordinary tenant's missing-key read falls through to an untenanted row.</summary>
		TenantReadsUntenanted,

		/// <summary>Only an untenanted update overwrites the ordinary tenant's same-id state as well.</summary>
		UntenantedUpdatesAcross,

		/// <summary>Only an ordinary tenant's update overwrites the untenanted same-id state as well.</summary>
		TenantUpdatesUntenanted,
	}

	/// <summary>
	/// Drives the real kit arms against a supplied fake. Subclassing is the only way in: calling the arms
	/// THROUGH the kit is the point -- a reimplemented copy would prove things about the copy.
	/// </summary>
	private sealed class ArmProbe(FakeMode mode) : SagaStoreConformanceTestKit
	{
		// ONE backing set shared by every store this probe hands out, so that even a kit which called
		// CreateStore more than once could not satisfy a confinement arm by instance separation.
		private readonly ConcurrentDictionary<string, SagaState> _sagas = new(StringComparer.Ordinal);

		private readonly List<string> _skipped = [];

		public int FaultsObserved { get; private set; }

		/// <summary>Gets how many rows outside the caller's own scope a confined purge removed.</summary>
		public int ForeignRowsDeleted { get; private set; }

		/// <summary>Gets the reasons recorded for arms that declined to run.</summary>
		public IReadOnlyList<string> SkippedArms => _skipped;

		// The fake is backed by an in-process dictionary, so a read is immediately consistent and the
		// propagation window would only slow a deliberately-failing arm to its deadline. Lowering it
		// cannot hide a failure; it makes one surface at once.
		protected override TimeSpan RetentionPropagationTimeout => TimeSpan.Zero;

		// Registered through a real container, exactly as a provider's own extension would: the fake is
		// resolved rather than handed over, so this harness exercises the same resolution path the arms
		// use against real providers.
		protected override void ConfigureProvider(IServiceCollection services) =>
			services.AddSingleton<ISagaStore>(
				sp => new FakeSagaStore(
					mode,
					sp.GetRequiredService<ITenantContext>(),
					_sagas,
					() => FaultsObserved++,
					() => ForeignRowsDeleted++));

		// Captured here instead of read from the shared ledger: the ledger is static and every other
		// suite in the run writes to it, so asserting against it would make a test a function of what
		// else ran.
		protected override void OnArmSkipped(ConformanceArmSkip skip) => _skipped.Add(skip.Reason);

		public Task RunLoadSafetyArmAsync() => TenantScopedLoad_MustNotSeeAnotherTenantsSaga();

		public Task RunLoadLivenessArmAsync() => TenantScopedLoad_MustSeeItsOwnSaga();

		public Task RunNoOverwriteArmAsync() =>
			TenantPartitions_MustNotOverwriteEachOthersSagaWithTheSameId();

		public Task RunUntenantedArmAsync() => UntenantedPartition_MustRoundTripItsOwnSaga();

		public Task RunWesternArmAsync() =>
			PurgeCompletedBeforeAsync_DoesNotPurgeASagaCompletedAfterTheThreshold_ExpressedInAWesternOffset();

		public Task RunEasternArmAsync() =>
			PurgeCompletedBeforeAsync_PurgesASagaCompletedBeforeTheThreshold_ExpressedInAnEasternOffset();

		public Task RunConfinementArmAsync() => PurgeCompletedBeforeAsync_PurgesOnlyTheCallingTenantsSagas();

		public Task RunEstateArmAsync() => PurgeAllTenantsCompletedBeforeAsync_PurgesEveryPartition();
	}

	/// <summary>A minimal saga store whose partitioning decision is fixed by construction.</summary>
	private sealed class FakeSagaStore(
		FakeMode mode,
		ITenantContext tenantContext,
		ConcurrentDictionary<string, SagaState> sagas,
		Action recordFault,
		Action recordForeignDeletion) : ISagaStore
	{
		private string Tenant => tenantContext.TenantId ?? TenantScope.UntenantedSentinel;

		/// <summary>
		/// Purges by completion age, confined to the caller's own scope.
		/// </summary>
		/// <remarks>
		/// <para>
		/// A non-retention mode throws, which is how the contract says a store declines this optional
		/// capability — so those modes reproduce an unsupporting provider exactly, and the retention arms
		/// record a skip against them rather than failing them.
		/// </para>
		/// <para>
		/// Each retention mutant leaves the whole surface PRESENT and makes the BEHAVIOUR wrong. Deleting a
		/// member the arm calls would prove only that the arm calls it. <c>RetentionInert</c> and
		/// <c>RetentionTenantBlind</c> go further and report the count a CORRECT store would return, so an
		/// arm that leaned on the count instead of reading the rows back stays green against them.
		/// </para>
		/// </remarks>
		public Task<int> PurgeCompletedBeforeAsync(DateTimeOffset threshold, CancellationToken cancellationToken)
		{
			RequireRetentionMode(nameof(PurgeCompletedBeforeAsync));

			// The count a correct store returns: eligible rows in the caller's own scope.
			var ownScope = EligibleKeys(threshold).Where(IsOwnScope).ToList();

			if (mode == FakeMode.RetentionInert)
			{
				return Task.FromResult(ownScope.Count);
			}

			var toRemove = mode == FakeMode.RetentionTenantBlind
				? EligibleKeys(threshold)
				: ownScope;

			foreach (var key in toRemove)
			{
				if (!IsOwnScope(key))
				{
					recordForeignDeletion();
				}

				_ = sagas.TryRemove(key, out _);
			}

			// Deliberately the OWN-SCOPE count even when more was removed: a mutant whose summary looks
			// correct is the one that tests whether the arm reads the rows back.
			return Task.FromResult(ownScope.Count);
		}

		/// <summary>Purges by completion age across every scope.</summary>
		/// <remarks>
		/// <c>RetentionEstateConfined</c> is the defect no other arm in the kit can see: the operator-level
		/// sweep quietly inherits the ordinary tenant discriminator while still reporting the whole
		/// estate's eligible count. Confinement is a safety property, and a sweep that reaches only one
		/// partition satisfies it completely.
		/// </remarks>
		public Task<int> PurgeAllTenantsCompletedBeforeAsync(
			DateTimeOffset threshold,
			CancellationToken cancellationToken)
		{
			RequireRetentionMode(nameof(PurgeAllTenantsCompletedBeforeAsync));

			var estate = EligibleKeys(threshold);

			if (mode == FakeMode.RetentionInert)
			{
				return Task.FromResult(estate.Count);
			}

			var toRemove = mode == FakeMode.RetentionEstateConfined
				? estate.Where(IsOwnScope).ToList()
				: estate;

			foreach (var key in toRemove)
			{
				_ = sagas.TryRemove(key, out _);
			}

			return Task.FromResult(estate.Count);
		}

		private void RequireRetentionMode(string member)
		{
			if (mode is FakeMode.RetentionCorrect
				or FakeMode.RetentionOffsetDiscarding
				or FakeMode.RetentionInert
				or FakeMode.RetentionTenantBlind
				or FakeMode.RetentionEstateConfined)
			{
				return;
			}

			throw new NotSupportedException(
				$"This fake does not support {member} under mode '{mode}'.");
		}

		private bool IsOwnScope(string key) => key.StartsWith(Tenant + "|", StringComparison.Ordinal);

		private List<string> EligibleKeys(DateTimeOffset threshold) =>
			sagas
				.Where(entry => entry.Value.Completed
					&& entry.Value.CompletedAt is { } completedAt
					&& IsDue(completedAt, threshold))
				.Select(static entry => entry.Key)
				.ToList();

		/// <summary>Decides eligibility the way the mode says the store compares times.</summary>
		/// <remarks>
		/// <c>RetentionOffsetDiscarding</c> models a column with no offset — the client keeps the
		/// wall-clock reading and throws the zone away — so eligibility is decided on <c>DateTime</c>
		/// rather than on the instant. That is the whole defect, in one comparison.
		/// </remarks>
		private bool IsDue(DateTimeOffset completedAt, DateTimeOffset threshold) =>
			mode == FakeMode.RetentionOffsetDiscarding
				? completedAt.DateTime < threshold.DateTime
				: completedAt < threshold;

		/// <summary>
		/// The baseline keying fault omits the tenant under <see cref="FakeMode.Blind"/>. The directional
		/// faults below keep this normal key and broaden only the selected foreign read or update.
		/// </summary>
		private string KeyFor(Guid sagaId) =>
			mode == FakeMode.Blind ? sagaId.ToString("N") : $"{Tenant}|{sagaId:N}";

		public Task<TSagaState?> LoadAsync<TSagaState>(Guid sagaId, CancellationToken cancellationToken)
			where TSagaState : SagaState
		{
			if (mode == FakeMode.AnswersNothing)
			{
				return Task.FromResult<TSagaState?>(null);
			}

			if (sagas.TryGetValue(KeyFor(sagaId), out var state))
			{
				return Task.FromResult(state as TSagaState);
			}

			var untenantedCaller = string.Equals(Tenant, TenantScope.UntenantedSentinel, StringComparison.Ordinal);
			if ((mode == FakeMode.UntenantedReadsAcross && untenantedCaller)
				|| (mode == FakeMode.TenantReadsUntenanted && !untenantedCaller))
			{
				foreach (var candidate in sagas)
				{
					if (candidate.Value.SagaId == sagaId && IsUntenantedKey(candidate.Key) != untenantedCaller)
					{
						recordFault();
						return Task.FromResult(candidate.Value as TSagaState);
					}
				}
			}

			return Task.FromResult<TSagaState?>(null);
		}

		public Task SaveAsync<TSagaState>(TSagaState sagaState, CancellationToken cancellationToken)
			where TSagaState : SagaState
		{
			ArgumentNullException.ThrowIfNull(sagaState);

			var ownKey = KeyFor(sagaState.SagaId);
			var isUpdate = sagas.ContainsKey(ownKey);
			sagas[ownKey] = sagaState;

			var untenantedWriter = string.Equals(Tenant, TenantScope.UntenantedSentinel, StringComparison.Ordinal);
			if (isUpdate && ((mode == FakeMode.UntenantedUpdatesAcross && untenantedWriter)
				|| (mode == FakeMode.TenantUpdatesUntenanted && !untenantedWriter)))
			{
				foreach (var victim in sagas)
				{
					if (victim.Value.SagaId == sagaState.SagaId && IsUntenantedKey(victim.Key) != untenantedWriter)
					{
						sagas[victim.Key] = sagaState;
						recordFault();
					}
				}
			}

			return Task.CompletedTask;
		}

		private static bool IsUntenantedKey(string key) =>
			key.StartsWith(TenantScope.UntenantedSentinel + "|", StringComparison.Ordinal);
	}

	#endregion
}
