// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Shouldly;

using Xunit;

namespace Excalibur.Compliance.Tests.Audit;

/// <summary>
/// A page must treat a BLANK continuation token as no continuation.
/// </summary>
/// <remarks>
/// <para>
/// Measured, not hypothesised. A store implementation returning <c>""</c> to mean "no more pages" — the
/// natural choice for anyone who does not expect a null — made a drain loop spin on
/// <c>while (token is not null)</c> and accumulate pages until the process had taken <b>68 GB</b> of
/// working set at 92% CPU. There was no exception, no timeout and no diagnostic: the only symptom was a
/// machine running out of memory, eighty minutes later, in a process nobody was watching.
/// </para>
/// <para>
/// `IAuditStore` is a pluggable provider interface, so that store is a CONSUMER's code. The framework
/// cannot assume the token is well-formed, and the fix belongs at the boundary where the value enters
/// rather than in each loop that reads it — which is what makes the mistake inexpressible instead of
/// merely unlikely. Normalising here means no drain loop anywhere, ours or a consumer's, can be hung by
/// a blank token.
/// </para>
/// </remarks>
public class AnAuditPageShould
{
	[Theory]
	[InlineData("")]
	[InlineData(" ")]
	[InlineData("\t")]
	[InlineData("\r\n")]
	[InlineData("   \t  ")]
	public void Treat_a_blank_continuation_token_as_no_continuation(string blank)
	{
		var page = new AuditPage([], blank);

		page.NextPageToken.ShouldBeNull(
			"a blank token is not a position, so presenting it back cannot continue anything -- and a loop "
			+ "that treats it as a continuation never terminates");
		page.HasMore.ShouldBeFalse();
	}

	[Fact]
	public void Preserve_a_real_continuation_token()
	{
		// The liveness half. Without it, normalising everything to null would pass the arm above and
		// silently truncate every enumeration at one page -- the defect this contract exists to remove.
		var page = new AuditPage([], "a-real-token");

		page.NextPageToken.ShouldBe("a-real-token");
		page.HasMore.ShouldBeTrue();
	}

	[Fact]
	public void Treat_an_absent_token_as_no_continuation()
	{
		var page = new AuditPage([], null);

		page.NextPageToken.ShouldBeNull();
		page.HasMore.ShouldBeFalse();
	}

	[Fact]
	public void Normalise_through_a_with_expression_too()
	{
		// `with` runs the same initialisation, so a blank assigned this way must normalise as well. A
		// record that normalised only in its constructor would leave the hazard reachable through the
		// copy path, which is how every provider builds its next page.
		var page = new AuditPage([], "real") with { NextPageToken = "" };

		page.NextPageToken.ShouldBeNull();
		page.HasMore.ShouldBeFalse();
	}

	[Fact]
	public void Expose_an_exhausted_empty_page()
	{
		AuditPage.Empty.Records.ShouldBeEmpty();
		AuditPage.Empty.NextPageToken.ShouldBeNull();
		AuditPage.Empty.HasMore.ShouldBeFalse();
	}
}
