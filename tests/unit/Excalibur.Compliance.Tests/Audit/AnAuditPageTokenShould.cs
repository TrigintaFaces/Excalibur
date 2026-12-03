// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Compliance.Tests.Audit;

/// <summary>
/// Locks the audit page token: it round-trips for the enumeration that issued it, and is refused for
/// every other one.
/// </summary>
/// <remarks>
/// <para>
/// <b>The arm that carries the rest is the partition one.</b> A token is a serialized cursor inside ONE
/// tenant's result set. A store that opened a token and applied its cursor without checking the partition
/// against the one it resolved for itself would have re-derived the tenant from caller input, which is the
/// fail-open these stores already closed by refusing to read the tenant off the query. There is no member
/// that yields the cursor without that check, so the mistake is not available to make — these arms prove
/// the check is load-bearing rather than decorative.
/// </para>
/// <para>
/// <b>The refusal arms are paired with a round-trip arm deliberately.</b> "Every malformed or foreign
/// token is refused" is satisfied perfectly by a codec that refuses everything, which is how this class
/// of fix hides. The round-trip arm is what fails if acceptance stops working.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AnAuditPageTokenShould
{
	private const string Store = "postgres:audit.audit_events";
	private const string Fingerprint = "f3a9c1";
	private const string Tenant = "tenant-a";

	/// <summary>Issues a token for the canonical enumeration used by these arms.</summary>
	/// <returns>The encoded token.</returns>
	private static string IssueToken() =>
		AuditPageTokenCodec.Format(Store, Fingerprint, descending: true, Tenant, watermark: 9_001, lastTimestampTicks: 777, lastSequence: 42);

	[Fact]
	public void RoundTrip_ForTheEnumerationThatIssuedIt()
	{
		var opened = AuditPageTokenCodec.TryOpen(
			IssueToken(), Store, Fingerprint, descending: true, Tenant, out var watermark, out var ticks, out var cursor);

		opened.ShouldBeTrue("a token must be accepted by the enumeration that issued it");
		watermark.ShouldBe(9_001L, "the watermark closes the enumeration set and must survive the round trip");
		ticks.ShouldBe(777L, "the timestamp half of the cursor must survive -- the sort is timestamp-first");
		cursor.ShouldBe(42L, "and the sequence half breaks ties within one timestamp");
	}

	[Fact]
	public void Refuse_aTokenFromAnotherPartition()
	{
		// THE SECURITY ARM. The partition the store resolved for itself is "tenant-b"; the token carries
		// "tenant-a". Accepting it would apply one tenant's cursor inside another tenant's result set.
		var opened = AuditPageTokenCodec.TryOpen(
			IssueToken(), Store, Fingerprint, descending: true, "tenant-b", out var watermark, out var ticks, out var cursor);

		opened.ShouldBeFalse("a cursor from one tenant's result set must never be applied inside another's");
		watermark.ShouldBe(0L, "a refused token must not leak the watermark it carried");
		cursor.ShouldBe(0L, "a refused token must not leak the cursor it carried");
	}

	[Fact]
	public void Refuse_aTokenWhoseAbsentPartitionIsNotTheOneResolved()
	{
		// An ABSENT partition and a partition that happens to be named must not collide. A sentinel chosen
		// carelessly -- the empty string, say -- would make an unpartitioned token acceptable to a tenant
		// named empty, and vice versa.
		var untenanted = AuditPageTokenCodec.Format(
			Store, Fingerprint, descending: true, partition: null, watermark: 1, lastTimestampTicks: 1, lastSequence: 1);

		AuditPageTokenCodec.TryOpen(untenanted, Store, Fingerprint, true, Tenant, out _, out _, out _)
			.ShouldBeFalse("an unpartitioned token must not open a partitioned enumeration");

		AuditPageTokenCodec.TryOpen(untenanted, Store, Fingerprint, true, string.Empty, out _, out _, out _)
			.ShouldBeFalse("absent and empty are different partitions and must not be conflated");

		AuditPageTokenCodec.TryOpen(untenanted, Store, Fingerprint, true, null, out _, out _, out _)
			.ShouldBeTrue("an unpartitioned token must open the unpartitioned enumeration that issued it");
	}

	[Fact]
	public void Refuse_aTokenFromAnotherStoreOrQueryOrDirection()
	{
		var token = IssueToken();

		AuditPageTokenCodec.TryOpen(token, "sqlserver:audit.AuditEvents", Fingerprint, true, Tenant, out _, out _, out _)
			.ShouldBeFalse("one store's token must not be applied by another");

		AuditPageTokenCodec.TryOpen(token, Store, "a-different-query", true, Tenant, out _, out _, out _)
			.ShouldBeFalse("a token must not be carried to a different predicate and silently answer it");

		AuditPageTokenCodec.TryOpen(token, Store, Fingerprint, descending: false, Tenant, out _, out _, out _)
			.ShouldBeFalse("a token issued descending must not resume an ascending walk");
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("not-a-token")]
	[InlineData("v2|x|y|d|z|1|2|3")]
	[InlineData("v1|x|y|d|z|1|2")]
	[InlineData("v1|x|y|d|z|1|2|3|4")]
	[InlineData("v1|x|y|X|z|1|2|3")]
	public void Refuse_aMalformedToken(string? malformed)
	{
		// Version, field count and direction are each checked, so a future encoding is a refusal rather
		// than a misread. The encoded fields here are deliberately not valid Base64Url in some cases and
		// valid-but-wrong in others; both must be refused.
		AuditPageTokenCodec.TryOpen(malformed, Store, Fingerprint, true, Tenant, out var watermark, out var ticks, out var cursor)
			.ShouldBeFalse($"a malformed token must be refused: {malformed ?? "<null>"}");

		watermark.ShouldBe(0L);
		cursor.ShouldBe(0L);
	}

	[Fact]
	public void RoundTrip_valuesContainingTheFieldSeparator()
	{
		// The separator is a character Base64Url never produces, which is why the fields are encoded
		// rather than embedded raw. A store identity or a tenant containing it must survive -- otherwise a
		// consumer-chosen tenant name could split the token and shift every field one place left, which
		// would make a DIFFERENT enumeration's token parse successfully.
		var awkwardStore = "store|with|bars";
		var awkwardTenant = "tenant|b";

		var token = AuditPageTokenCodec.Format(
			awkwardStore, Fingerprint, descending: false, awkwardTenant, watermark: 7, lastTimestampTicks: 70, lastSequence: 3);

		AuditPageTokenCodec.TryOpen(token, awkwardStore, Fingerprint, false, awkwardTenant, out var watermark, out var ticks, out var cursor)
			.ShouldBeTrue("an encoded field containing the separator must round-trip");
		watermark.ShouldBe(7L);
		cursor.ShouldBe(3L);

		AuditPageTokenCodec.TryOpen(token, awkwardStore, Fingerprint, false, "tenant", out _, out _, out _)
			.ShouldBeFalse("and a prefix of it must not be accepted as the partition");
	}

	[Fact]
	public void Refuse_toIssueATokenWithNoStoreOrNoFingerprint()
	{
		// Both are what make a token refusable later. A token issued without them is one that cannot be
		// told apart from another enumeration's, so it fails loudly at the moment of issue rather than
		// becoming a token that opens too much.
		_ = Should.Throw<ArgumentException>(() =>
			AuditPageTokenCodec.Format(" ", Fingerprint, true, Tenant, 1, 1, 1));

		_ = Should.Throw<ArgumentException>(() =>
			AuditPageTokenCodec.Format(Store, " ", true, Tenant, 1, 1, 1));
	}
}
