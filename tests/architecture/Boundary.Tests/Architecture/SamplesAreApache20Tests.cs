// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Generic;
using System.IO;
using System.Linq;

using Boundary.Tests;

using Shouldly;

using Xunit;

namespace Boundary.Tests.Architecture;

/// <summary>
/// Every sample source file carries the Apache-2.0 SPDX header, because a sample is code a consumer
/// copies into their own application.
/// </summary>
/// <remarks>
/// <para>
/// <b>WHY THIS IS A TEST AND NOT A CONFIG SETTING.</b> The repository's own <c>.editorconfig</c> declares
/// the samples header template, and an <c>.editorconfig</c> template is not a check: it tells
/// <c>dotnet format</c> and the IDE what to write, and nothing fails when a file disagrees with it.
/// Measured — <c>samples/Directory.Build.props</c> does not import the repository root props, so samples
/// inherit neither <c>EnforceCodeStyleInBuild</c> nor <c>TreatWarningsAsErrors</c>; IDE0073 therefore
/// never runs over them during a build, and restoring the restrictive licence on a sample file built
/// clean. The repository's licence gate is invoked as <c>-Root src</c>, so it does not look here either.
/// This test is the only thing that can fail.
/// </para>
/// <para>
/// <b>WHY THE LICENCE DIFFERS FROM src/ ON PURPOSE.</b> Samples exist to be copied. A sample carrying the
/// restrictive set is one a consumer cannot legally use for the purpose it was published for, and they
/// cannot detect the problem from the sample — it looks like every other sample — nor easily recover from
/// it, because by then the code is in their product. That is why the state this test pins was a defect
/// worth fixing rather than untidiness: the samples tree held a mix of restrictive, permissive, and
/// unlicensed files.
/// </para>
/// <para>
/// <b>ENFORCING FROM THE START, with no report-only mode.</b> Sibling architecture checks here gate behind
/// <c>ARCH_ENFORCE</c> because they grandfather existing debt. There is no debt to grandfather: every
/// sample file carries the correct header as of the change that added this test, so a report-only mode
/// would only be a way for the next regression to pass quietly.
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Architecture")]
public sealed class SamplesAreApache20Tests
{
	private static readonly string RepoRoot = TestHelpers.GetRepositoryRoot();

	private const string Expected = "SPDX-License-Identifier: Apache-2.0";

	/// <summary>
	/// Every sample source file declares Apache-2.0.
	/// </summary>
	/// <remarks>
	/// RED-detecting mutant: change one sample file's identifier to the restrictive set, or delete its
	/// header entirely. Both were the actual prior state of hundreds of files in this tree.
	/// </remarks>
	[Fact]
	public void EverySampleSourceFileDeclaresApache20()
	{
		var offenders = new List<string>();

		foreach (var file in SampleSourceFiles())
		{
			var header = ReadHeader(file);

			if (!header.Contains(Expected, System.StringComparison.Ordinal))
			{
				var declared = header
					.Split('\n')
					.FirstOrDefault(static l => l.Contains("SPDX-License-Identifier:", System.StringComparison.Ordinal));

				offenders.Add(
					$"{Path.GetRelativePath(RepoRoot, file)} -> {declared?.Trim() ?? "<no SPDX-License-Identifier>"}");
			}
		}

		offenders.ShouldBeEmpty(
			"a sample is code a consumer copies into their own application, so every sample file must be "
			+ "permissively licensed. A sample under the restrictive set, or under no stated licence, is one "
			+ "they cannot legally use for the purpose it was published for — and they cannot tell from "
			+ "looking at it. Offenders:\n" + string.Join("\n", offenders));
	}

	/// <summary>
	/// LIVENESS: the enumeration actually finds the samples.
	/// </summary>
	/// <remarks>
	/// Without this arm the assertion above is satisfied by finding NO files — a moved samples directory, a
	/// renamed folder, or a bad exclusion pattern would all report success while checking nothing. The
	/// floor is deliberately well below the current population so ordinary growth or pruning does not
	/// break it, while a glob that silently matches nothing still fails.
	/// </remarks>
	[Fact]
	public void FindTheSamplesAtAll()
	{
		SampleSourceFiles().Count.ShouldBeGreaterThan(
			300,
			"this check is vacuous if the enumeration returns nothing, and an empty result is "
			+ "indistinguishable from every file passing. If the samples tree legitimately shrank below "
			+ "this floor, lower it deliberately rather than deleting the arm.");
	}

	private static List<string> SampleSourceFiles()
	{
		var samples = Path.Combine(RepoRoot, "samples");

		if (!Directory.Exists(samples))
		{
			return [];
		}

		return [.. Directory
			.EnumerateFiles(samples, "*.cs", SearchOption.AllDirectories)
			.Where(static f =>
				!f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", System.StringComparison.Ordinal)
				&& !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", System.StringComparison.Ordinal)
				&& !f.EndsWith(".g.cs", System.StringComparison.Ordinal)
				&& !f.EndsWith(".generated.cs", System.StringComparison.Ordinal)
				&& !f.EndsWith(".Designer.cs", System.StringComparison.Ordinal))];
	}

	private static string ReadHeader(string file)
	{
		// The identifier belongs at the top. Reading a bounded prefix rather than the whole file keeps a
		// stray mention deeper in a sample -- a string literal, a doc comment about licensing -- from
		// satisfying the check.
		using var reader = new StreamReader(file);

		var lines = new List<string>();
		for (var i = 0; i < 6; i++)
		{
			var line = reader.ReadLine();
			if (line is null)
			{
				break;
			}

			lines.Add(line);
		}

		return string.Join('\n', lines);
	}
}
