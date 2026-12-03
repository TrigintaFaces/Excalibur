// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Erasure;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// Locks the rule that erasure coverage is established by what a contributor reports having erased, per
/// location — never by the kind of store it declares it can erase.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect.</b> The gate treated a discovered location as covered when any registered contributor
/// declared that location's store kind. A declared store kind is a ROUTING fact: it says who should be
/// asked. It is not an answer. One contributor declaring a kind therefore covered every location of that
/// kind in every data category, including rows it had never heard of, and a contributor that ran and
/// erased nothing discharged the gate for rows it never touched.
/// </para>
/// <para>
/// <b>Why that is severe rather than untidy.</b> The certificate attests a per-ROW property — this
/// subject's data in this table is gone — while the gate evaluated a per-STORE-KIND one. The two are
/// different propositions, and the artifact that carries the difference is a signed erasure certificate
/// an auditor reads. Success with zero records affected is an absence of evidence, not coverage: "there
/// was nothing to erase" and "I erased nothing" are different facts, and only the contributor can tell
/// them apart, which is why coverage is keyed to its reported discharges.
/// </para>
/// <para>
/// <b>The control is not optional.</b> "No location is ever reported covered" satisfies the first arm
/// perfectly, and is how this class of fix hides. The second arm pins that a contributor which DOES
/// report erasing the location still discharges it, so an implementation that simply stopped covering
/// anything fails rather than looks fixed.
/// </para>
/// <para>
/// <b>The third arm is the mechanism.</b> Two locations of the same store kind, one erased and one not,
/// is the only arrangement that distinguishes a per-location predicate from a per-kind one. A
/// request-level arm cannot see it, because with a single location both predicates agree.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class CoverageIsWhatAContributorErasedShould
{
	/// <summary>Builds a discovered location in the Projection store.</summary>
	/// <param name="table">The table the location sits in.</param>
	/// <param name="field">The field the location sits in.</param>
	/// <returns>A discovered location whose key is protected by a surviving key.</returns>
	private static DataLocation Discovered(string table, string field) =>
		new()
		{
			TableName = table,
			FieldName = field,
			DataCategory = "Identity",
			RecordId = "record-1",
			KeyId = "a-key-that-was-not-deleted",
			StoreKind = DataStoreKind.Projection
		};

	/// <summary>Evaluates coverage over discovered locations and the results actually reported.</summary>
	/// <param name="locations">The discovered locations.</param>
	/// <param name="results">What the contributor reported having erased.</param>
	/// <returns>The coverage outcome.</returns>
	private static CoverageOutcome Evaluate(
		IReadOnlyList<DataLocation> locations,
		params ErasureContributorResult[] results) =>
		ErasureCoverageEvaluator.Evaluate(
			locations: locations,
			deletedKeyIds: [],
			annotatedScan: new PersonalDataAnnotationScan(new HashSet<PersonalDataCategory>(), ScanEstablished: true),
			inventory: null,
			contributorResults: results);

	[Fact]
	public void Refuse_coverage_when_a_contributor_of_the_right_kind_erased_nothing()
	{
		// The contributor declares Projection and the location IS a Projection location, so the
		// per-kind predicate covers it. It discharged no location at all, so there is no evidence
		// this subject's row is gone.
		var outcome = Evaluate(
			[Discovered("ReadModels", "Email")],
			ErasureContributorResult.Succeeded(0));

		outcome.UncoveredStoreKinds.ShouldContain(
			DataStoreKind.Projection.Value,
			"a contributor that erased nothing cannot discharge a location it never reported touching");
	}

	[Fact]
	public void Accept_coverage_when_the_contributor_reports_erasing_that_location()
	{
		// The liveness arm. Without it, an implementation that covers nothing at all passes the arm
		// above and looks fixed.
		var outcome = Evaluate(
			[Discovered("ReadModels", "Email")],
			ErasureContributorResult.Succeeded(1, [new DataLocationKey("ReadModels", "Email")]));

		outcome.UncoveredStoreKinds.ShouldBeEmpty(
			"a location the contributor reported erasing is covered");
	}

	[Fact]
	public void Judge_each_location_separately_when_two_share_a_store_kind()
	{
		// The mechanism. Both locations are Projection locations and one contributor declares
		// Projection, so a per-kind predicate covers BOTH. Only one was actually erased.
		var outcome = Evaluate(
			[Discovered("ReadModels", "Email"), Discovered("Ledgers", "TaxId")],
			ErasureContributorResult.Succeeded(1, [new DataLocationKey("ReadModels", "Email")]));

		outcome.UncoveredStoreKinds.ShouldContain(
			DataStoreKind.Projection.Value,
			"erasing one location of a store kind does not discharge a different location of the same kind");
	}

	[Fact]
	public void Name_the_table_and_field_a_consumer_must_act_on()
	{
		// Coverage is judged per pair, so a report naming only the store kind leaves the consumer unable
		// to act: "uncovered store: Projection" does not say which table to register or erase. A discovered
		// pair that nobody registered is reachable -- the inventory's discovered set is a subject-scoped
		// store read, independent of the registry, and a discovered-only location is a supported shape.
		var outcome = Evaluate([Discovered("Ledgers", "TaxId")], ErasureContributorResult.Succeeded(0));

		outcome.UncoveredLocations.ShouldContain(
			"Ledgers.TaxId",
			"the gate must name the pair, not only its store kind, or the consumer cannot act on it");
	}
}
