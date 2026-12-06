// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text.RegularExpressions;

namespace Boundary.Tests;

/// <summary>
/// No NEW shipped exception filter decides "was this cancellation mine?" by reading the thrown
/// exception's own <c>CancellationToken</c>, and the population that already does so can only shrink.
/// </summary>
/// <remarks>
/// <para>
/// <b>The measurement behind this guard.</b> Against a real SQL Server 2022 with
/// <c>Microsoft.Data.SqlClient</c> 7.1.1 — the version this repository pins — entering a client call
/// with an ALREADY-CANCELLED token produces a <c>TaskCanceledException</c> carrying
/// <c>CancellationToken.None</c>: its <c>IsCancellationRequested</c> reads <b>false</b> on a genuine
/// caller cancellation. The same probe showed a cancellation arriving mid-flight DOES carry the token,
/// which is why the defect is intermittent and why it reproduces far more often under CI timing than
/// locally. Both of the client's network paths (native, and managed via the
/// <c>Switch.Microsoft.Data.SqlClient.UseManagedNetworkingOnWindows</c> AppContext switch) behaved
/// identically, so this is not a platform quirk.
/// </para>
/// <para>
/// <b>Why that matters rather than being a curiosity.</b> <c>TaskCanceledException</c> derives from
/// <c>OperationCanceledException</c>, so it still matches <c>catch (OperationCanceledException ex)</c>.
/// A <c>when (ex.CancellationToken.IsCancellationRequested)</c> filter then evaluates <b>false</b>, the
/// clause does not run, and the cancellation falls through to whatever catch comes next — in this tree
/// typically an error log, a failure record, a metric increment, a breaker trip or a lease relinquish.
/// A clean shutdown is recorded as a fault, and the damage is proportional to what that next clause
/// writes.
/// </para>
/// <para>
/// <b>The canonical form is already the majority here.</b> The pattern Microsoft's own
/// <c>BackgroundService</c> guidance teaches tests the AMBIENT token —
/// <c>catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)</c> — which asks
/// the question the code actually means: "are WE shutting down?". That question is answerable from our
/// own state and does not depend on whether a third-party library threaded a token into an exception it
/// constructed.
/// </para>
/// <para>
/// <b>This is a RATCHET over a recorded population, not a clean-tree assertion, and the distinction is
/// deliberate.</b> The existing sites do not share one fix, so a uniform sweep is a regression rather
/// than a cleanup — measured, with adversarial review: naming the method's own
/// <c>cancellationToken</c> everywhere would have been nine no-ops, three false credits, and eight
/// REGRESSIONS at sites where the await was made on a LINKED token. The ledger beside this file records
/// the population per file with that classification; this guard refuses an addition and refuses a stale
/// row, so the only direction available is down. <b>Read the ledger's header before burning any row
/// down.</b>
/// </para>
/// <para>
/// <b>The ambient token to use is the one the AWAIT was made on — not whichever token the method
/// happens to take.</b> This is the way a site gets "fixed" wrongly, and it is measured, not
/// hypothetical: where an operation is awaited on a token linked from a caller's token plus a local
/// one, the thrown exception carries the LINKED token, and the caller's own token reads uncancelled. A
/// subscription that stops via its own source therefore cancels the linked token while the caller's
/// token is still live. Substituting the method's <c>cancellationToken</c> parameter at such a site
/// stops recognising the cancellation that actually happens — a regression, not a cleanup. Name the
/// linked token there.
/// </para>
/// <para>
/// <b>Scope, stated so a reader does not over-read a pass.</b> This guard bans one PREDICATE:
/// <c>IsCancellationRequested</c> read from a caught exception inside a filter. It deliberately permits
/// <c>ex.CancellationToken</c> for IDENTITY comparison (<c>ex.CancellationToken.Equals(inner.Token)</c>),
/// which is a legitimate way to distinguish which of two linked tokens fired and does not depend on the
/// unreliable flag. It also cannot see a filter that delegates to a helper method, so a green here is
/// not proof that every cancellation path is correct — only that this specific defeatable predicate is
/// not SPREADING.
/// </para>
/// <para>
/// RED by construction, on all three failure directions: the control arm plants the banned shape in a
/// string and requires the pattern to match it (so a regex that stops matching fails here instead of
/// reporting a clean sweep); the liveness arm requires a legitimate identity comparison NOT to match
/// (so a guard that rejected everything would not pass); and the ledger arm refuses an absent or empty
/// ledger, because a ratchet over an unreadable population would admit every site silently.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class CancellationFiltersTestTheAmbientTokenShould
{
	/// <summary>
	/// An exception filter reading <c>IsCancellationRequested</c> off a caught exception. The identifier
	/// is captured so the failure message can name it, and the <c>when</c> keyword anchors the match to a
	/// filter rather than to an ordinary statement that happens to read the property for logging.
	/// </summary>
	private static readonly Regex FilterOnCaughtExceptionToken = new(
		@"\bwhen\s*\([^)]*?\b(?<identifier>[A-Za-z_][A-Za-z0-9_]*)\.CancellationToken\.IsCancellationRequested",
		RegexOptions.CultureInvariant,
		TimeSpan.FromSeconds(5));

	/// <summary>
	/// The shipped source roots. <c>tests/</c> is excluded deliberately: a test may assert something
	/// about the property on purpose, and a conformance arm may need to observe it.
	/// </summary>
	private static readonly string[] ShippedRoots = ["src"];

	private const string LedgerRelativePath =
		"tests/architecture/Boundary.Tests/cancellation-filter-token.baseline.txt";

	[Fact]
	public void Reject_ANewFilterThatReadsTheCaughtExceptionsOwnCancellationToken()
	{
		var ledger = ReadLedger();
		var found = ScanShippedFilters();

		var additions = found
			.Where(entry => entry.Value > (ledger.TryGetValue(entry.Key, out var allowed) ? allowed : 0))
			.Select(entry => string.Create(
				CultureInfo.InvariantCulture,
				$"  {entry.Key}: {entry.Value} site(s), ledger allows {(ledger.TryGetValue(entry.Key, out var a) ? a : 0)}"))
			.OrderBy(static line => line, StringComparer.Ordinal)
			.ToList();

		additions.ShouldBeEmpty(
			"A shipped exception filter here decides whether a cancellation was its own by reading the THROWN "
			+ "EXCEPTION's CancellationToken. Measured on Microsoft.Data.SqlClient 7.1.1 against SQL Server "
			+ "2022: a call entered with an already-cancelled token throws TaskCanceledException carrying "
			+ "CancellationToken.None, so that predicate is FALSE for a genuine cancellation and the clause is "
			+ "skipped. The cancellation then reaches the next catch and is recorded as a fault. Test the "
			+ "AMBIENT token instead -- the one THE AWAIT WAS MADE ON, which at a linked-source site is the "
			+ "LINKED token and not the method's own parameter."
			+ Environment.NewLine
			+ "The existing population is recorded in " + LedgerRelativePath + " and may only shrink; this "
			+ "failure means a site was ADDED."
			+ Environment.NewLine
			+ string.Join(Environment.NewLine, additions));
	}

	[Fact]
	public void Reject_AStaleLedgerRow_SoTheRecordedPopulationCanOnlyShrink()
	{
		// This arm is what makes the ledger a ratchet rather than an allowlist. Without it a burned-down
		// site leaves its row behind, the row keeps admitting a site that no longer exists, and the ledger
		// silently regains the headroom somebody just spent work removing.
		var ledger = ReadLedger();
		var found = ScanShippedFilters();

		var stale = ledger
			.Where(row => (found.TryGetValue(row.Key, out var actual) ? actual : 0) < row.Value)
			.Select(row => string.Create(
				CultureInfo.InvariantCulture,
				$"  {row.Key}: ledger says {row.Value}, tree has {(found.TryGetValue(row.Key, out var n) ? n : 0)}"))
			.OrderBy(static line => line, StringComparer.Ordinal)
			.ToList();

		stale.ShouldBeEmpty(
			"These ledger rows claim more offending sites than the tree now holds. That is the GOOD direction "
			+ "-- somebody fixed one -- but the row must come down with it, or the ledger keeps headroom for a "
			+ "site that no longer exists and a future addition slips in under it. Update "
			+ LedgerRelativePath + " in the same change."
			+ Environment.NewLine
			+ string.Join(Environment.NewLine, stale));
	}

	/// <summary>
	/// The control: the pattern must match the shape this guard exists to reject. Without it, a regex that
	/// silently stopped matching would report an empty offender list, which is indistinguishable from a
	/// clean tree.
	/// </summary>
	[Fact]
	public void Match_ThePlantedBannedShape_SoAnEmptyResultMeansSomething()
	{
		const string Planted = "\t\tcatch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)";

		var match = FilterOnCaughtExceptionToken.Match(Planted);

		match.Success.ShouldBeTrue(
			"the pattern no longer matches the shape it bans, so the sweep above could not fail and its pass "
			+ "would mean nothing");
		match.Groups["identifier"].Value.ShouldBe("ex");
	}

	/// <summary>
	/// The liveness half of the control: an IDENTITY comparison against a caught exception's token is
	/// permitted and must NOT be reported. A guard that rejected everything would satisfy the arms above
	/// while making a legitimate pattern unwritable.
	/// </summary>
	[Fact]
	public void Permit_AnIdentityComparisonAgainstTheCaughtExceptionsToken()
	{
		const string Permitted = "\t\tcatch (OperationCanceledException ex) when (ex.CancellationToken.Equals(inner.Token))";

		FilterOnCaughtExceptionToken.IsMatch(Permitted).ShouldBeFalse(
			"comparing a caught exception's token for IDENTITY is a legitimate way to distinguish which of two "
			+ "linked tokens fired, and does not rely on the unreliable IsCancellationRequested flag");
	}

	/// <summary>
	/// The ledger itself must be present and populated. A ratchet whose recorded population reads as empty
	/// would treat every existing site as an addition — loud and wrong — and one that silently defaulted to
	/// "allow everything" would be worse: it would pass over any tree at all.
	/// </summary>
	[Fact]
	public void Read_ANonEmptyLedger_SoTheRatchetIsNotMeasuringNothing()
	{
		var ledger = ReadLedger();

		ledger.ShouldNotBeEmpty(
			$"{LedgerRelativePath} is missing, empty, or unparseable. The arms above compare the tree against "
			+ "it, so an unreadable ledger makes both of them meaningless rather than strict.");
		ledger.Values.Sum().ShouldBeGreaterThan(
			0,
			"every ledger row reads as zero sites, which cannot be the recorded state of a population this "
			+ "guard was created to bound");
	}

	private static Dictionary<string, int> ReadLedger()
	{
		var repositoryRoot = TestHelpers.GetRepositoryRoot();
		var path = Path.Combine(repositoryRoot, LedgerRelativePath.Replace('/', Path.DirectorySeparatorChar));
		var ledger = new Dictionary<string, int>(StringComparer.Ordinal);

		if (!File.Exists(path))
		{
			return ledger;
		}

		foreach (var line in File.ReadAllLines(path))
		{
			var trimmed = line.Trim();
			if (trimmed.Length == 0 || trimmed.StartsWith('#'))
			{
				continue;
			}

			var separator = trimmed.LastIndexOf('|');
			if (separator <= 0
				|| !int.TryParse(
					trimmed.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
			{
				throw new InvalidOperationException(
					$"Unparseable row in {LedgerRelativePath}: '{line}'. Expected '<path>|<count>'. Reported "
					+ "rather than skipped: a silently dropped row would quietly tighten the ratchet onto a "
					+ "site that is recorded.");
			}

			ledger[trimmed[..separator]] = count;
		}

		return ledger;
	}

	private static Dictionary<string, int> ScanShippedFilters()
	{
		var repositoryRoot = TestHelpers.GetRepositoryRoot();
		var found = new Dictionary<string, int>(StringComparer.Ordinal);

		foreach (var relativeRoot in ShippedRoots)
		{
			var root = Path.Combine(repositoryRoot, relativeRoot.Replace('/', Path.DirectorySeparatorChar));
			if (!Directory.Exists(root))
			{
				throw new InvalidOperationException(
					$"Shipped root '{relativeRoot}' does not exist under {repositoryRoot}. This guard cannot report "
					+ "a clean sweep over a root it never read.");
			}

			foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
			{
				var count = 0;
				foreach (var line in File.ReadAllLines(file))
				{
					// A doc comment or an ordinary comment may legitimately DESCRIBE the banned shape --
					// including the remarks on this very guard's own rationale elsewhere in the tree.
					var trimmed = line.TrimStart();
					if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*'))
					{
						continue;
					}

					if (FilterOnCaughtExceptionToken.IsMatch(line))
					{
						count++;
					}
				}

				if (count > 0)
				{
					found[Path.GetRelativePath(repositoryRoot, file).Replace('\\', '/')] = count;
				}
			}
		}

		return found;
	}
}
