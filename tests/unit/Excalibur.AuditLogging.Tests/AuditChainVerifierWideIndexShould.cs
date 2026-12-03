// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;

namespace Excalibur.AuditLogging.Tests;

/// <summary>
/// The index a strategy reports a break at is as wide as the count of records the walk examined.
/// </summary>
/// <remarks>
/// The two are compared to decide which record a break is attributed to. While the index was 32 bits wide
/// and the count 64, an index past two thousand million wrapped to a negative number, compared as less
/// than the count, and a break at the record following the range was attributed to a record inside it.
/// A chain of that length is not walked here: the arm supplies the index a strategy would report at that
/// depth and asserts which record the verifier names.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "AuditLogging")]
public sealed class AuditChainVerifierWideIndexShould
{
	private const long BeyondThirtyTwoBits = 3_000_000_000L;

	private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

	[Fact]
	public async Task Attribute_a_break_reported_past_two_thousand_million_links_to_the_record_following_the_range()
	{
		var result = await AuditChainVerifier.VerifyAsync(
			new ReportsAnUntaggedRecordAt(BeyondThirtyTwoBits),
			[AuditChainPartition.FromList(anchorPriorTag: null, [Record("in-range-1"), Record("in-range-2")], Record("following"))],
			Start,
			Start.AddDays(1),
			isHashChained: true,
			CancellationToken.None);

		result.Outcome.ShouldBe(AuditIntegrityOutcome.ViolationsDetected);
		result.FirstViolationEventId.ShouldBe("following");
	}

	[Fact]
	public void Carry_an_index_past_two_thousand_million_unchanged()
	{
		new AuditChainVerificationResult(false, BeyondThirtyTwoBits, AuditChainBreak.SuccessorLinkBroken)
			.FirstBrokenIndex.ShouldBe(BeyondThirtyTwoBits);
	}

	private sealed class ReportsAnUntaggedRecordAt(long index) : IAuditIntegrityStrategy
	{
		public ValueTask<string> ComputeTagAsync(
			ReadOnlyMemory<byte> canonicalContent, string? priorTag, CancellationToken cancellationToken) =>
			ValueTask.FromResult("tag");

		public ValueTask<bool> VerifyAsync(
			ReadOnlyMemory<byte> canonicalContent, string? priorTag, string tag, CancellationToken cancellationToken) =>
			ValueTask.FromResult(false);

		public async ValueTask<AuditChainVerificationResult> VerifyChainAsync(
			IAsyncEnumerable<AuditChainLink> chain,
			string? anchorPriorTag,
			AuditChainLink? successor,
			CancellationToken cancellationToken)
		{
			await foreach (var _ in chain.WithCancellation(cancellationToken).ConfigureAwait(false))
			{
			}

			return new AuditChainVerificationResult(false, index, AuditChainBreak.UntaggedRecord);
		}
	}

	private static AuditEvent Record(string eventId) =>
		new()
		{
			EventId = eventId,
			EventType = AuditEventType.Authentication,
			Action = "Login",
			Outcome = AuditOutcome.Success,
			Timestamp = Start.AddHours(1),
			ActorId = "actor-1",
		};
}
