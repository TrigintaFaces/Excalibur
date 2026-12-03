// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using Excalibur.Dispatch;

using Excalibur.Compliance.Erasure;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// Binds the instant an erasure pass judges a legal hold's LAPSE against: one instant for the whole pass.
/// </summary>
/// <remarks>
/// <para>
/// <b>"In force" is two facts.</b> Whether a hold has ARRIVED is read fresh before every key destruction;
/// the sibling suite <see cref="AHoldArrivingBetweenKeyDestructionsStopsTheNextOneShould"/> binds that.
/// Whether an observed hold has LAPSED is judged against one instant taken before the pass's first hold
/// check. This suite binds the second, and nothing else did.
/// </para>
/// <para>
/// <b>Why the hold arrives mid-pass here.</b> A hold already in force when the pass begins is refused at
/// the run-level check before any key is touched, with or without the pin, so that fixture cannot tell the
/// two apart. The only hold whose lapse can fall between two key destructions is one that arrived after
/// the run-level check. It is placed through the real service into the real store, and the clock is moved
/// past its expiry, both from inside the first key's destruction.
/// </para>
/// <para>
/// <b>The assertion is the property, not a call count:</b> the keys destroyed are the same whether or not
/// the clock moved past the hold's expiry during the pass.
/// </para>
/// <para>
/// <b>RED input.</b> Have the executor take a fresh instant for each per-key check (or have the hold
/// service read its own clock instead of the supplied instant): with the clock moved, the hold reads as
/// lapsed at the second key and BOTH keys are destroyed. Separately, have the hold service drop holds
/// created after the supplied instant: the hold is never observed and both theory cases fail.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AHoldLapsingBetweenKeyDestructionsDoesNotFlickerShould
{
	private const string Subject = "user-hold-lapsing-mid-destruction";

	private static readonly DateTimeOffset PassStart = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
	private static readonly string[] DiscoveredKeys = ["subject-key-1", "subject-key-2"];

	private readonly FakeTimeProvider _clock = new(PassStart);
	private readonly IKeyManagementAdmin _keyAdmin = KeyDestructionFakes.AdminThatReportsAGenerationForEveryKey();
	private readonly IDataInventoryService _dataInventory = A.Fake<IDataInventoryService>();
	private readonly InMemoryErasureStore _store;
	private readonly LegalHoldService _holds;

	public AHoldLapsingBetweenKeyDestructionsDoesNotFlickerShould()
	{
		var tenantOptions = Options.Create(new TenantContextOptions());
		_store = new InMemoryErasureStore(
			TestDataSubjectHasher.Instance, UntenantedContext.Instance, tenantOptions, _clock);
		_holds = new LegalHoldService(
			new InMemoryLegalHoldStore(UntenantedContext.Instance, tenantOptions),
			TestDataSubjectHasher.Instance,
			NullLogger<LegalHoldService>.Instance,
			_clock);

		A.CallTo(() => _dataInventory.DiscoverAsync(
				A<string>._, A<DataSubjectIdType>._, A<string?>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new DataInventory
			{
				DataSubjectId = Subject,
				AssociatedKeys =
				[
					new KeyReference { KeyId = "subject-key-1", KeyScope = EncryptionKeyScope.User },
					new KeyReference { KeyId = "subject-key-2", KeyScope = EncryptionKeyScope.User },
				],
			}));
	}

	/// <summary>
	/// COHERENCE. A hold observed mid-pass stops the next destruction whether or not the clock has since
	/// moved past its expiry: the destroyed set does not depend on where the clock stood at each key.
	/// </summary>
	/// <param name="clockPassesTheExpiryMidPass">Whether the clock moves past the hold's expiry between keys.</param>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Destroy_the_same_keys_whether_or_not_the_clock_passes_the_holds_expiry_mid_pass(
		bool clockPassesTheExpiryMidPass)
	{
		var requestId = await ScheduleAsync().ConfigureAwait(false);
		var destroyed = new List<string>();

		A.CallTo(() => _keyAdmin.DeleteKeyAsync(A<string>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily(async (string keyId, int _, CancellationToken _) =>
			{
				destroyed.Add(keyId);

				if (destroyed.Count == 1)
				{
					// The hold is created strictly AFTER the instant the pass took, so a hold check that
					// excluded holds created after its lapse instant would not see it at all.
					_clock.Advance(TimeSpan.FromSeconds(1));
					await PlaceHoldExpiringInAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);

					if (clockPassesTheExpiryMidPass)
					{
						_clock.Advance(TimeSpan.FromMinutes(2));
					}
				}

				return KeyDestructionOutcome.CompletedAt(_clock.GetUtcNow());
			});

		_ = await BuildService().ExecuteAsync(requestId, CancellationToken.None).ConfigureAwait(false);

		destroyed.Count.ShouldBe(
			1,
			customMessage: "a hold observed during the pass had not lapsed at the instant the pass judges "
			+ "lapse against, so it is in force for the whole pass and must stop every later destruction. "
			+ "Two keys destroyed means lapse was judged against a fresh clock reading per key, so the pass "
			+ "acted on a hold set that was never simultaneously true. Destroyed: "
			+ string.Join(", ", destroyed));

		var status = await _store.GetStatusAsync(requestId, CancellationToken.None).ConfigureAwait(false);
		status.ShouldNotBeNull().Status.ShouldNotBe(ErasureRequestStatus.Completed);
	}

	/// <summary>
	/// LIVENESS. A hold whose expiry had already passed when the pass began does not block it, even though
	/// nothing has released the hold.
	/// </summary>
	/// <remarks>
	/// Without this arm the coherence arm is satisfied by an executor that passes an instant no hold can
	/// ever have lapsed by, which would leave every erasure blocked by any hold that was ever placed.
	/// </remarks>
	[Fact]
	public async Task Still_erase_when_the_hold_had_already_lapsed_before_the_pass_began()
	{
		await PlaceHoldExpiringInAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
		_clock.Advance(TimeSpan.FromMinutes(2));

		var requestId = await ScheduleAsync().ConfigureAwait(false);
		var destroyed = new List<string>();

		A.CallTo(() => _keyAdmin.DeleteKeyAsync(A<string>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily((string keyId, int _, CancellationToken _) =>
			{
				destroyed.Add(keyId);
				return Task.FromResult(KeyDestructionOutcome.CompletedAt(_clock.GetUtcNow()));
			});

		_ = await BuildService().ExecuteAsync(requestId, CancellationToken.None).ConfigureAwait(false);

		// Both discovered keys, not an exact count: the pass also destroys the subject's own derived key.
		DiscoveredKeys.ShouldBeSubsetOf(
			destroyed,
			customMessage: "the only hold had lapsed before the pass began, so it is not in force and must "
			+ "not block the erasure. Destroyed: " + string.Join(", ", destroyed));
	}

	private Task PlaceHoldExpiringInAsync(TimeSpan lifetime) =>
		_holds.CreateHoldAsync(
			new LegalHoldRequest
			{
				DataSubjectId = Subject,
				IdType = DataSubjectIdType.UserId,
				Basis = LegalHoldBasis.LegalObligation,
				CaseReference = "CASE-HOLD-WITH-AN-EXPIRY",
				Description = "a hold carrying a stated expiry",
				ExpiresAt = _clock.GetUtcNow().Add(lifetime),
				CreatedBy = "legal-counsel",
			},
			CancellationToken.None);

	private async Task<Guid> ScheduleAsync()
	{
		var request = new ErasureRequest
		{
			DataSubjectId = Subject,
			IdType = DataSubjectIdType.UserId,
			LegalBasis = ErasureLegalBasis.ConsentWithdrawal,
			RequestedBy = "compliance-admin",
		};

		await _store.SaveRequestAsync(request, _clock.GetUtcNow().AddSeconds(-1), CancellationToken.None)
			.ConfigureAwait(false);

		return request.RequestId;
	}

	private ErasureService BuildService() =>
		new(
			_store,
			_keyAdmin,
			Options.Create(new ErasureOptions
			{
				KeyShredOnlyErasure = true,
				Retention = new ErasureRetentionOptions { SigningKey = new byte[32] },
			}),
			NullLogger<ErasureService>.Instance,
			TestDataSubjectHasher.Instance,
			_holds,
			_dataInventory,
			null,
			TestAnnotationSource.None,
			TestRetentions.None,
			TestMintLedger.None,
			contributors: null,
			timeProvider: _clock);
}
