// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.RegularExpressions;

namespace Boundary.Tests;

/// <summary>
/// Structural guard that a contract does not acquire a SECOND conformance kit without the split being
/// recorded.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect this locks, and it is a false guarantee statement rather than untidiness.</b> A contract
/// covered by two independent kits — typically a shared test base under <c>tests/Shared/**</c> and a
/// shipped kit in <c>Excalibur.Testing.Conformance</c> — has two different per-provider coverage sets, and
/// neither is a superset of the other. A guarantee document that measures one of them and then states a
/// gap over the CONTRACT is wrong, and wrong in the direction that manufactures work.
/// </para>
/// <para>
/// <b>Measured cost.</b> The leader-election guarantee doc measured the shared base. Its warning box was
/// correctly scoped — "no arm of THIS KIT enforces mutual exclusion on those three" — and its Known-gaps
/// bullet twelve lines below dropped the scope and asserted that three of seven providers were UNVERIFIED
/// and that this was the subsystem's most significant gap. Mutual exclusion was bound on all three the
/// whole time, by the classes deriving the shipped kit. Three lanes were allocated against a split-brain
/// gap that did not exist, and it was caught only because someone grepped for an unrelated symbol.
/// </para>
/// <para>
/// <b>What this test does and does not establish.</b> It detects that two kits exist for one stem. It
/// cannot read a guarantee document and cannot know whether a coverage sentence names its kit — that is a
/// REVIEW_ARCH judgement and is stated here so nobody reads a green as "the guarantee docs are scoped
/// correctly". What it buys is that a NEW fork cannot arrive silently, which is the condition under which
/// the original defect was invisible.
/// </para>
/// <para>
/// <b>Why a name stem rather than the contract type.</b> Resolving the contract a kit exercises needs
/// semantic analysis, and keying on a naming convention is weaker — a kit that renames away from the
/// convention becomes invisible to this check, which is a real limit and is why this is a no-growth guard
/// rather than a completeness claim. The convention holds across all 68 kit declarations measured when
/// this was written, so the stem is a sound discriminator today and the baseline records what it found.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Architecture")]
[Trait("Pattern", "Regression")]
public sealed class OneContractHasOneConformanceKitShould
{
	/// <summary>
	/// The forks present when this guard was written. A stem here is KNOWN to carry more than one kit.
	/// </summary>
	/// <remarks>
	/// This is a no-growth list, not an allowlist of acceptable design. Consolidating a contract onto one
	/// kit is the direction; each of these is debt. Removing an entry when its fork is consolidated is the
	/// point, and <see cref="Report_a_baseline_entry_whose_fork_was_consolidated" /> makes a stale entry
	/// visible so the list cannot quietly outlive the debt it records.
	/// </remarks>
	private static readonly string[] KnownForks =
	[
		"EventStore",
		"InboxStore",
		"LeaderElection",
		"SagaStore",
		"Store",
		"Transport",
	];

	private static readonly Regex KitDeclaration = new(
		@"\bclass\s+(?<name>[A-Za-z0-9]+)Conformance(TestKit|TestBase|Kit|Base)\b",
		RegexOptions.Compiled | RegexOptions.CultureInvariant,
		TimeSpan.FromSeconds(5));

	/// <summary>
	/// SAFETY: no contract acquires a second conformance kit that the baseline does not already record.
	/// </summary>
	[Fact]
	public void Refuse_a_new_contract_fork()
	{
		var forks = ForkedStems(EnumerateKits());

		forks.Except(KnownForks, StringComparer.Ordinal).ShouldBeEmpty(
			"a contract has acquired a SECOND conformance kit. Two kits mean two per-provider coverage "
			+ "sets, neither a superset of the other, so any guarantee statement measured against one of "
			+ "them is wrong about the contract. Either consolidate onto one kit, or -- if the split is "
			+ "deliberate -- add the stem to KnownForks AND make every coverage sentence in the affected "
			+ "ARCHITECTURE.md name the kit it measures, including the Known-gaps bullets.");
	}

	/// <summary>
	/// LIVENESS: the scan actually finds kits, and finds the forks the baseline records.
	/// </summary>
	/// <remarks>
	/// Without this, a scan that matched nothing — a moved directory, a renamed convention, a regex that
	/// stopped compiling against the source shape — would satisfy the safety arm above forever. An empty
	/// result is the cheapest way for this guard to be silently inert.
	/// </remarks>
	[Fact]
	public void Find_the_kits_and_the_forks_it_claims_to_measure()
	{
		var kits = EnumerateKits();

		kits.Count.ShouldBeGreaterThan(
			40,
			"the scan must actually find conformance kits -- 68 declarations were present when this guard "
			+ "was written. A near-zero count means the convention or the layout moved and this guard is "
			+ "measuring nothing while reporting a pass.");

		ForkedStems(kits).ShouldNotBeEmpty(
			"the baseline records six forks, so the scan must find forks. If this is empty while the "
			+ "baseline is not, the detection logic broke rather than the debt being paid -- and the "
			+ "sibling arm below is what tells those two apart.");
	}

	/// <summary>
	/// A baseline entry whose fork was consolidated is reported, so the list cannot outlive the debt.
	/// </summary>
	/// <remarks>
	/// Deliberately a report rather than a failure: consolidating a fork is good, and a contributor who
	/// does it should not be met with a red build telling them to edit a list they have never heard of.
	/// The assertion is that the stale entry is NAMED, so the next reader of this file removes it.
	/// </remarks>
	[Fact]
	public void Report_a_baseline_entry_whose_fork_was_consolidated()
	{
		var forks = ForkedStems(EnumerateKits());
		var consolidated = KnownForks.Except(forks, StringComparer.Ordinal).ToArray();

		consolidated.ShouldBeEmpty(
			"these stems are in KnownForks but no longer carry more than one kit, so the fork was "
			+ "consolidated and the baseline entry is stale. Remove them from KnownForks. This failing is "
			+ "GOOD NEWS -- it means debt was paid -- and it fails rather than warns because a baseline "
			+ "that outlives its debt is how a list stops describing anything.");
	}

	/// <summary>
	/// NON-VACUITY: the fork detection reports a planted second kit for one stem.
	/// </summary>
	/// <remarks>
	/// The three arms above all read the real tree, so none of them can show that the detection would
	/// notice a fork it has not already been told about. This one plants one.
	/// </remarks>
	[Fact]
	public void Detect_a_planted_second_kit_for_one_stem()
	{
		string[] planted =
		[
			"WidgetStoreConformanceTestKit",
			"WidgetStoreConformanceTestBase",
			"GadgetStoreConformanceTestKit",
		];

		var forks = ForkedStems(planted);

		forks.ShouldBe(
			["WidgetStore"],
			ignoreOrder: true,
			customMessage: "the stem with two kits must be reported and the stem with one must not. If "
			+ "this reports GadgetStore too, the detection is flagging every kit rather than the forks.");
	}

	/// <summary>
	/// NON-VACUITY: a differently-suffixed pair is still one fork.
	/// </summary>
	/// <remarks>
	/// The real <c>Store</c> entry is exactly this shape -- <c>StoreConformanceKit</c> alongside
	/// <c>StoreConformanceTestKit</c> -- so a detection that only compared TestKit against TestBase would
	/// miss it, and would have missed it in the measured tree.
	/// </remarks>
	[Fact]
	public void Treat_a_differently_suffixed_pair_as_one_fork() =>
		ForkedStems(["ThingConformanceKit", "ThingConformanceTestKit"]).ShouldBe(["Thing"]);

	private static IReadOnlyList<string> EnumerateKits()
	{
		var root = TestHelpers.GetRepositoryRoot();
		var names = new List<string>();

		foreach (var area in new[] { "src", "tests" })
		{
			var directory = Path.Combine(root, area);
			if (!Directory.Exists(directory))
			{
				continue;
			}

			foreach (var path in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
			{
				if (path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
					|| path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
				{
					continue;
				}

				foreach (var match in KitDeclaration.Matches(File.ReadAllText(path)).Cast<Match>())
				{
					names.Add(match.Value["class ".Length..].Trim());
				}
			}
		}

		return [.. names.Distinct(StringComparer.Ordinal)];
	}

	/// <summary>
	/// Reduces kit type names to the stems carrying more than one kit.
	/// </summary>
	/// <remarks>
	/// Takes the NAMES rather than reading the tree, so the non-vacuity arms can plant a fork without
	/// writing a file. That separation is the only reason those arms can exist.
	/// </remarks>
	private static IReadOnlyList<string> ForkedStems(IEnumerable<string> kitNames) =>
		[.. kitNames
			.Select(static name => StemOf(name))
			.Where(static stem => stem.Length > 0)
			.GroupBy(static stem => stem, StringComparer.Ordinal)
			.Where(static group => group.Count() > 1)
			.Select(static group => group.Key)];

	private static string StemOf(string kitName)
	{
		var marker = kitName.IndexOf("Conformance", StringComparison.Ordinal);
		return marker <= 0 ? string.Empty : kitName[..marker];
	}
}
