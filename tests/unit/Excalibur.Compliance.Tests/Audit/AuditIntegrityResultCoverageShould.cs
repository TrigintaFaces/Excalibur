// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Compliance.Tests.Audit;

/// <summary>
/// What a verification result may say about the records it examined.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AuditIntegrityResultCoverageShould
{
	private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
	private static readonly DateTimeOffset End = Start.AddDays(1);
	private static readonly DateTimeOffset AsOf = Start.AddHours(6);

	[Fact]
	public void Carry_the_examined_range_without_changing_the_verdict()
	{
		var verified = AuditIntegrityResult.Verified(5, Start, End, isHashChained: true);

		var stated = verified.WithCoverage(10, 14, AsOf);

		stated.FirstSequenceNumber.ShouldBe(10);
		stated.LastSequenceNumber.ShouldBe(14);
		stated.CoveredAsOf.ShouldBe(AsOf);
		stated.Outcome.ShouldBe(AuditIntegrityOutcome.Verified);
		stated.EventsVerified.ShouldBe(5);
		stated.StartDate.ShouldBe(Start);
		stated.EndDate.ShouldBe(End);
	}

	[Fact]
	public void Carry_the_examined_range_on_a_violation_too()
	{
		var violated = AuditIntegrityResult
			.ViolationsDetected(2, Start, End, "evt-9", "broken", compromisedChainCount: 1, isHashChained: true)
			.WithCoverage(3, 9, AsOf);

		violated.Outcome.ShouldBe(AuditIntegrityOutcome.ViolationsDetected);
		violated.FirstViolationEventId.ShouldBe("evt-9");
		violated.LastSequenceNumber.ShouldBe(9);
	}

	[Fact]
	public void State_no_range_until_a_store_supplies_one()
	{
		var verified = AuditIntegrityResult.Verified(5, Start, End, isHashChained: true);

		verified.FirstSequenceNumber.ShouldBeNull();
		verified.LastSequenceNumber.ShouldBeNull();
		verified.CoveredAsOf.ShouldBeNull();
	}

	[Fact]
	public void Accept_a_range_of_one_record()
	{
		var stated = AuditIntegrityResult.Verified(1, Start, End, isHashChained: true).WithCoverage(7, 7, AsOf);

		stated.FirstSequenceNumber.ShouldBe(stated.LastSequenceNumber);
	}

	[Fact]
	public void Refuse_a_range_on_a_verification_that_examined_nothing()
	{
		var empty = AuditIntegrityResult.NoEventsInScope(Start, End);

		_ = Should.Throw<InvalidOperationException>(() => empty.WithCoverage(1, 1, AsOf));
	}

	[Fact]
	public void Refuse_a_range_that_ends_before_it_begins()
	{
		var verified = AuditIntegrityResult.Verified(5, Start, End, isHashChained: true);

		_ = Should.Throw<ArgumentOutOfRangeException>(() => verified.WithCoverage(14, 10, AsOf));
	}
}
