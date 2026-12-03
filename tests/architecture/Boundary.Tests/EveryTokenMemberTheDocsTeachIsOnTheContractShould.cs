// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.RegularExpressions;

using Excalibur.A3;

namespace Boundary.Tests;

/// <summary>
/// Derives the access-token members our PUBLISHED pages teach from the pages themselves, and asserts
/// each one is still on <see cref="IAccessToken"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is the self-maintaining half of a pair, and it exists because the other half is a
/// convention.</b> A hand-written fixture in the A3 unit tests reads the four members taught today
/// through an <see cref="IAccessToken"/>-typed variable, so removing one is a compile error. But it pins
/// the members someone remembered to list. Add a fifth member to a published page and forget the
/// fixture, and the gap reopens silently -- the fixture still compiles, still passes, and no longer
/// covers the surface we advertise.
/// </para>
/// <para>
/// <b>So this one enumerates from the DOCS rather than from a list.</b> The population is whatever the
/// pages currently teach: a member added to a page is covered the moment it is added, with nothing to
/// remember. That is the difference between a convention and a control, and it is the reason to pay for
/// a second test over the same surface.
/// </para>
/// <para>
/// <b>Why the surface needs guarding at all.</b> Measured: dropping
/// <c>IAuthorizationPolicy</c> from <see cref="IAccessToken"/>'s inheritance list produced exactly one
/// compile error in the owning assembly, and it named none of the members that disappeared. The concrete
/// class implements them implicitly, so it keeps every one and compiles clean; the loss is on the
/// INTERFACE. Before these two tests, nothing in the repository read those members through the interface,
/// so the break was invisible to every gate we own and would have surfaced first in a consumer's build,
/// on a line our own page told them to write.
/// </para>
/// <para>
/// <b>Scope, stated so this is not over-read.</b> It establishes that a taught member EXISTS on the
/// contract. It says nothing about whether the taught call still COMPILES -- argument counts and types
/// are the sibling fixture's job, because only a real compile can check those. And it says nothing about
/// behaviour.
/// </para>
/// </remarks>
[Trait("Category", "Architecture")]
public sealed class EveryTokenMemberTheDocsTeachIsOnTheContractShould
{
	/// <summary>The published documentation root, relative to the repository root.</summary>
	private const string DocsRoot = "docs-site/docs";

	/// <summary>
	/// Matches a member read off a variable named <c>token</c>, which is what every fenced block
	/// declaring <c>IAccessToken token = ...</c> uses.
	/// </summary>
	private static readonly Regex TokenMemberRead = new(
		@"\btoken\.(?<member>[A-Za-z_][A-Za-z0-9_]*)",
		RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
		TimeSpan.FromSeconds(5));

	/// <summary>
	/// Every member the published pages read off a token is declared on the access-token contract.
	/// </summary>
	/// <remarks>
	/// The LIVENESS half is the population assertion below: without it, a regex that matched nothing
	/// would report success over an empty set, which is the shape of a check that cannot fail.
	/// </remarks>
	[Fact]
	public void DeclareEveryMemberThePublishedPagesReadOffAToken()
	{
		var docsDirectory = Path.Combine(TestHelpers.GetRepositoryRoot(), DocsRoot);
		Directory.Exists(docsDirectory).ShouldBeTrue(
			$"the published documentation must be at '{DocsRoot}'. If it moved, this test is measuring "
			+ "nothing and must be re-pointed rather than deleted.");

		var taught = new SortedDictionary<string, string>(StringComparer.Ordinal);
		foreach (var file in Directory.EnumerateFiles(docsDirectory, "*.md", SearchOption.AllDirectories))
		{
			var text = File.ReadAllText(file);

			// Only pages that actually declare an IAccessToken-typed variable named `token` are teaching
			// THIS contract. Without this filter the regex would also collect `token.` reads from pages
			// about cancellation tokens, JWTs and transport tokens, and the failure would name a member
			// that was never claimed to be ours.
			if (!text.Contains("IAccessToken token", StringComparison.Ordinal))
			{
				continue;
			}

			foreach (var match in TokenMemberRead.Matches(text).Cast<Match>())
			{
				var member = match.Groups["member"].Value;
				taught.TryAdd(member, Path.GetRelativePath(docsDirectory, file).Replace('\\', '/'));
			}
		}

		// LIVENESS: the pages DO teach members off a token. A zero here means the filter or the pattern
		// stopped matching, not that the surface is safe.
		taught.ShouldNotBeEmpty(
			"the published pages teach access-token members today, so finding none means this test's own "
			+ "filter or pattern has drifted and it is no longer guarding anything");

		// WALK THE INHERITED INTERFACES. GetMembers() on an INTERFACE type does not include members
		// inherited from its base interfaces -- unlike a class, where it does. Reading the declaring
		// interface alone reported HasGrant, IsAuthorized and TenantId as ABSENT while all three were
		// reachable, which is a false positive in the direction that fails a correct tree. Caught by
		// running this test before committing it.
		var contractMembers = new[] { typeof(IAccessToken) }
			.Concat(typeof(IAccessToken).GetInterfaces())
			.SelectMany(static contract => contract.GetMembers())
			.Select(static member => member.Name)
			.ToHashSet(StringComparer.Ordinal);

		// CONTROL: the member set is non-trivial. An empty or near-empty set would make the assertion
		// below fail for every taught member and read as a surface regression.
		contractMembers.Count.ShouldBeGreaterThan(
			5,
			"the access-token contract and its bases expose more than a handful of members; a tiny set "
			+ "means this reflection walk is reading the wrong type and every finding below is noise");

		var missing = taught
			.Where(entry => !contractMembers.Contains(entry.Key))
			.Select(static entry => $"{entry.Key} (taught in {entry.Value})")
			.ToArray();

		missing.ShouldBeEmpty(
			"every member a published page reads off an IAccessToken must exist on that contract. A "
			+ "consumer following the page gets a compile error otherwise, and we would not -- the "
			+ "concrete class keeps its members implicitly, so our own build stays green. Either restore "
			+ "the member or rewrite the page in the same change; deleting the example without replacing "
			+ "it is not a fix.");
	}
}
