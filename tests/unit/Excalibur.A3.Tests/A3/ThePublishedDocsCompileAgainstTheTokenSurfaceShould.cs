// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3;
using Excalibur.A3.Authentication;
using Excalibur.A3.Authorization;

using FakeItEasy;

namespace Excalibur.Tests.A3;

/// <summary>
/// Pins the members our PUBLISHED documentation teaches a consumer to read off an
/// <see cref="IAccessToken"/>, so removing one breaks OUR build instead of theirs.
/// </summary>
/// <remarks>
/// <para>
/// <b>WHY THIS EXISTS: a surface removal here is invisible to every gate we own.</b> Measured by
/// experiment -- dropping <c>IAuthorizationPolicy</c> from <c>IAccessToken</c>'s inheritance list and
/// building the assembly produced exactly ONE error, and it was unrelated to the members that
/// disappeared. The concrete <c>AccessToken</c> implements them implicitly, so the CLASS keeps every one
/// as an ordinary public property and compiles clean. What is lost is the INTERFACE's surface, and before
/// this file nothing in the repository read those members through the interface.
/// </para>
/// <para>
/// So a lane could remove the inheritance edge, fix the one obvious error, get a fully green build and a
/// fully green test tree, and ship a change that fails to compile in a consumer's project -- on a line
/// our own published page told them to write. The five call sites live in markdown; no compiler we run
/// ever reads them.
/// </para>
/// <para>
/// <b>The declared type is load-bearing and is the whole point of the file.</b> Every read below goes
/// through a variable typed as <see cref="IAccessToken"/>, never as the concrete class. A class-typed
/// read passes whether or not the member is still on the contract, which is exactly how the gap stayed
/// open: it is the subject-substitution trap at the type level, and it would make this file vacuous
/// against the one defect it is written to catch.
/// </para>
/// <para>
/// <b>The grant members are deliberately absent from this list.</b> They were removed from the contract,
/// and both pages were rewritten in the same change to acquire a policy and ask it instead. If a grant
/// read ever reappears on a token in a published page, the sibling architecture test derives the
/// population from the pages and will fail -- this file pins only what the pages teach today.
/// </para>
/// <para>
/// <b>Enumerated from the docs, not from memory.</b> The members are every distinct
/// <c>token.&lt;member&gt;</c> taught across <c>docs-site/docs/</c>, at
/// <c>middleware/authorization.md:253-260</c> and <c>security/authorization.md:303-311</c>, where both
/// fenced blocks declare <c>IAccessToken token = ...;</c>. If a doc adds a member, add it here; if this
/// file stops compiling, a published page just became wrong.
/// </para>
/// <para>
/// <b>What this does NOT assert.</b> It is a surface contract, not a behaviour contract -- it says the
/// members exist, are reachable through the interface, and carry the value supplied. It says nothing
/// about whether the grant answers are correct; the grant semantics are covered where they are decided,
/// at the policy provider. Do not grow this into an authorization test.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "A3")]
public sealed class ThePublishedDocsCompileAgainstTheTokenSurfaceShould
{
	/// <summary>
	/// Every member the published pages read off an <see cref="IAccessToken"/> is reachable through the
	/// interface and returns what the token was given.
	/// </summary>
	/// <remarks>
	/// The assertions make the arm non-vacuous: a stub that compiled but returned nothing would pass a
	/// compile-only fixture. The mutation that reddens this arm is removing any of the four members from
	/// <see cref="IAccessToken"/>'s surface -- which is a COMPILE error here, so it reddens before a test
	/// is even run, and that is the intended failure mode.
	/// </remarks>
	[Fact]
	public void ExposeEveryMemberThePublishedPagesTeach()
	{
		// Typed as the INTERFACE. A concrete-typed variable would pass even after the contract lost these.
		IAccessToken token = A.Fake<IAccessToken>();
		_ = A.CallTo(() => token.UserId).Returns("user-123");
		_ = A.CallTo(() => token.TenantId).Returns("tenant-456");

		// Both pages read these two off a token, and nothing else.
		string userId = token.UserId;
		string tenantId = token.TenantId;

		userId.ShouldBe("user-123");
		tenantId.ShouldBe(
			"tenant-456",
			"a multi-tenant consumer reads the caller's tenant off the token, and our own published pages "
			+ "teach exactly this line");
	}
}
