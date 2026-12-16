// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.RegularExpressions;

namespace Boundary.Tests.Architecture;

/// <summary>
/// Every telemetry name the framework DECLARES must be SUBSCRIBED by the observability registration, or
/// the signal is emitted and silently dropped.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists, and why the sibling test did not catch it.</b>
/// <c>DispatchTelemetryConstantsUsageShould</c> asserts that every declared name starts with
/// <c>Excalibur.</c> — a NAMING convention. A name can satisfy that perfectly and be subscribed by
/// nothing, which is exactly what shipped: <c>Excalibur.AuditLoggingMiddleware</c> sits under the audit
/// concern root by deliberate design, shares a prefix with no subscribed wildcard, and its spans were
/// dropped for every consumer who called <c>AddDispatchObservability()</c>. The meter list was worse — it
/// carried only <c>Excalibur.Dispatch.*</c> while the source list already covered four more namespaces, so
/// <c>Excalibur.EventSourcing.ProjectionCapacity</c> emitted traces that arrived and metrics that did not.
/// </para>
/// <para>
/// <b>The predicate here IS the requirement.</b> It asks whether each declared name is matched by a
/// subscribed pattern, not whether the name looks right. Both files are read from SOURCE rather than by
/// reflection, because the constants are <c>internal</c> to one assembly and the subscriptions are fluent
/// calls in another, so neither is enumerable at run time.
/// </para>
/// <para>
/// <b>Known limit, stated rather than implied.</b> This reads the two files' literals. A subscription
/// added dynamically, or a source constructed from an interpolated string, is invisible to it — so a PASS
/// means the declared constants are covered, not that every <c>ActivitySource</c> in the framework is.
/// </para>
/// </remarks>
public sealed class EveryDeclaredTelemetryNameIsSubscribedTests
{
	private static readonly string RepoRoot = TestHelpers.GetRepositoryRoot();

	private static readonly string ConstantsFile = Path.Combine(
		RepoRoot, "src", "Dispatch", "Excalibur.Dispatch", "Diagnostics", "DispatchTelemetryConstants.cs");

	private static readonly string ObservabilityFile = Path.Combine(
		RepoRoot,
		"src",
		"Dispatch",
		"Excalibur.Dispatch.Observability",
		"ObservabilityServiceCollectionExtensions.cs");

	[Fact]
	public void EveryDeclaredActivitySourceNameIsMatchedByASubscribedPattern()
	{
		var declared = DeclaredNames("ActivitySources");
		var patterns = SubscribedPatterns("AddSource");

		AssertEveryNameCovered(declared, patterns, "AddSource");
	}

	[Fact]
	public void EveryDeclaredMeterNameIsMatchedByASubscribedPattern()
	{
		var declared = DeclaredNames("Meters");
		var patterns = SubscribedPatterns("AddMeter");

		AssertEveryNameCovered(declared, patterns, "AddMeter");
	}

	/// <summary>
	/// The non-vacuity arm. If the parsers ever stop finding anything — a file moves, a shape changes —
	/// the two arms above would pass over empty sets and report nothing. This fails instead.
	/// </summary>
	[Fact]
	public void FindTheDeclarationsAndTheSubscriptionsAtAll()
	{
		File.Exists(ConstantsFile).ShouldBeTrue($"telemetry constants not found at {ConstantsFile}");
		File.Exists(ObservabilityFile).ShouldBeTrue($"observability registration not found at {ObservabilityFile}");

		DeclaredNames("ActivitySources").ShouldNotBeEmpty("parsed zero ActivitySource constants");
		DeclaredNames("Meters").ShouldNotBeEmpty("parsed zero Meter constants");
		SubscribedPatterns("AddSource").ShouldNotBeEmpty("parsed zero AddSource patterns");
		SubscribedPatterns("AddMeter").ShouldNotBeEmpty("parsed zero AddMeter patterns");
	}

	private static void AssertEveryNameCovered(
		IReadOnlyCollection<string> declared, IReadOnlyCollection<string> patterns, string call)
	{
		var uncovered = declared.Where(name => !patterns.Any(p => Matches(p, name))).ToList();

		uncovered.ShouldBeEmpty(
			$"these declared telemetry names are matched by no {call} pattern, so the framework emits them "
			+ $"and the consumer never receives them: {string.Join(", ", uncovered)}. Subscribed patterns "
			+ $"were: {string.Join(", ", patterns)}.");
	}

	/// <summary>
	/// OpenTelemetry's wildcard semantics, which are the whole reason this test is not trivial:
	/// <c>"A.*"</c> matches <c>A.B</c> and does NOT match <c>A</c> itself, so a namespace needs both forms.
	/// </summary>
	private static bool Matches(string pattern, string name) =>
		pattern.EndsWith('*')
			? name.StartsWith(pattern[..^1], StringComparison.Ordinal)
			: string.Equals(pattern, name, StringComparison.Ordinal);

	private static List<string> DeclaredNames(string nestedClass)
	{
		var text = File.ReadAllText(ConstantsFile);
		var start = text.IndexOf($"static class {nestedClass}", StringComparison.Ordinal);
		start.ShouldBeGreaterThan(-1, $"nested class {nestedClass} not found in {ConstantsFile}");

		// Bound the scan to this nested class: take everything up to the next nested class declaration.
		var next = text.IndexOf("static class ", start + 1, StringComparison.Ordinal);
		var block = next > start ? text[start..next] : text[start..];

		return Regex.Matches(block, "=\\s*\"(Excalibur\\.[^\"]+)\"")
			.Select(m => m.Groups[1].Value)
			.Distinct(StringComparer.Ordinal)
			.ToList();
	}

	private static List<string> SubscribedPatterns(string call) =>
		Regex.Matches(File.ReadAllText(ObservabilityFile), Regex.Escape(call) + "\\(\\s*\"([^\"]+)\"")
			.Select(m => m.Groups[1].Value)
			.Where(p => p.StartsWith("Excalibur", StringComparison.Ordinal))
			.Distinct(StringComparer.Ordinal)
			.ToList();
}
