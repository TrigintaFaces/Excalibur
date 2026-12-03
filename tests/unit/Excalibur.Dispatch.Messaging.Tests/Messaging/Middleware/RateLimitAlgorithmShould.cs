// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Dispatch.Resilience;

namespace Excalibur.Dispatch.Tests.Messaging.Middleware;

/// <summary>
/// Locks the numeric contract of <see cref="RateLimitAlgorithm"/>, and that there is only one of it.
/// </summary>
/// <remarks>
/// <para>
/// These values were asserted against a SECOND enum until this contract was collapsed. Two public enums
/// named the same four algorithms with different numeric assignments -- one starting at
/// <c>TokenBucket = 0</c>, the other at <c>Unknown = 0</c> -- so a value carried numerically between the
/// middleware and the security subsystem selected a DIFFERENT algorithm, silently. Configuration binding
/// accepts a number as readily as a name, which is what made that reachable rather than theoretical.
/// </para>
/// <para>
/// The numbering kept is the one with <c>Unknown = 0</c>, so these assertions all moved up by one. That is
/// the breaking half of the change and it is deliberate: the alternative was a shared value type whose
/// default silently names a real algorithm.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Middleware)]
[Trait("Priority", "0")]
public sealed class RateLimitAlgorithmShould
{
	#region The numeric contract -- frozen at RC, so each value is pinned

	[Fact]
	public void HaveUnknownAsZero()
	{
		// The whole reason this numbering was the one kept. See DefaultIsNotAnAlgorithm below for the
		// property it buys.
		((int)RateLimitAlgorithm.Unknown).ShouldBe(0);
	}

	[Fact]
	public void HaveTokenBucketAsOne() => ((int)RateLimitAlgorithm.TokenBucket).ShouldBe(1);

	[Fact]
	public void HaveSlidingWindowAsTwo() => ((int)RateLimitAlgorithm.SlidingWindow).ShouldBe(2);

	[Fact]
	public void HaveFixedWindowAsThree() => ((int)RateLimitAlgorithm.FixedWindow).ShouldBe(3);

	[Fact]
	public void HaveConcurrencyAsFour() => ((int)RateLimitAlgorithm.Concurrency).ShouldBe(4);

	#endregion

	#region The collapse itself -- the arm this bead exists for

	[Fact]
	public void BeTheONLYRateLimitAlgorithmEnumInTheFramework()
	{
		// THE STRUCTURAL LOCK, and the only arm here that would catch the defect coming back. Pinning the
		// numbers proves this enum is self-consistent; it says nothing about a SECOND enum appearing
		// beside it with its own numbering, which is exactly what shipped before. Reintroducing a parallel
		// definition reddens this and nothing else.
		//
		// The previous resolution of that collision was a RENAME -- the removed type's own remarks said so
		// -- which bought a clean compile and left the numeric divergence in place. A name check would
		// therefore have passed throughout; only a count discriminates.
		var loaded = AppDomain.CurrentDomain.GetAssemblies()
			.Where(static a => !a.IsDynamic && (a.GetName().Name ?? string.Empty).StartsWith("Excalibur", StringComparison.Ordinal))
			.ToArray();

		// Control: the subject itself must be reachable, or "found exactly one" could be a zero dressed up.
		loaded.ShouldContain(
			typeof(RateLimitAlgorithm).Assembly,
			"the assembly declaring the canonical enum must be loaded, or this arm is measuring nothing");

		var declarations = loaded
			.SelectMany(static a =>
			{
				try
				{
					return a.GetExportedTypes();
				}
				catch (ReflectionTypeLoadException)
				{
					return [];
				}
			})
			.Where(static t => t.IsEnum && string.Equals(t.Name, nameof(RateLimitAlgorithm), StringComparison.Ordinal))
			.Select(static t => t.FullName ?? t.Name)
			.OrderBy(static n => n, StringComparer.Ordinal)
			.ToArray();

		declarations.ShouldBe(
			["Excalibur.Dispatch.Resilience.RateLimitAlgorithm"],
			customMessage: "exactly one public enum may name the rate-limit algorithms, and it must be the "
				+ "one in the lowest package so every layer above names the same value. A second "
				+ "declaration is how a number came to mean two different algorithms, and a rename does "
				+ "not fix that -- it only hides the collision from the compiler. Found: "
				+ string.Join(", ", declarations));
	}

	[Fact]
	public void DefaultIsNotAnAlgorithm()
	{
		// STRENGTHENED from the arm this replaces, which asserted the default IS TokenBucket -- i.e. that a
		// value nobody set names a real algorithm. That is the defect the Unknown member removes, so the
		// assertion is inverted deliberately rather than renumbered.
		RateLimitAlgorithm unset = default;

		unset.ShouldBe(RateLimitAlgorithm.Unknown);
		unset.ShouldNotBe(RateLimitAlgorithm.TokenBucket);
	}

	#endregion

	#region Enum definition

	[Fact]
	public void HaveFiveDefinedValues() => Enum.GetValues<RateLimitAlgorithm>().Length.ShouldBe(5);

	[Fact]
	public void BePublicEnum() => typeof(RateLimitAlgorithm).IsPublic.ShouldBeTrue();

	[Theory]
	[InlineData("Unknown")]
	[InlineData("TokenBucket")]
	[InlineData("SlidingWindow")]
	[InlineData("FixedWindow")]
	[InlineData("Concurrency")]
	public void HaveExpectedName(string expectedName) =>
		Enum.GetNames<RateLimitAlgorithm>().ShouldContain(expectedName);

	[Fact]
	public void AllAlgorithmsAreDifferent()
	{
		var algorithms = Enum.GetValues<RateLimitAlgorithm>();

		algorithms.Distinct().Count().ShouldBe(algorithms.Length);
	}

	#endregion

	#region Parse and convert

	[Theory]
	[InlineData("Unknown", RateLimitAlgorithm.Unknown)]
	[InlineData("TokenBucket", RateLimitAlgorithm.TokenBucket)]
	[InlineData("SlidingWindow", RateLimitAlgorithm.SlidingWindow)]
	[InlineData("FixedWindow", RateLimitAlgorithm.FixedWindow)]
	[InlineData("Concurrency", RateLimitAlgorithm.Concurrency)]
	public void ParseFromString(string input, RateLimitAlgorithm expected) =>
		Enum.Parse<RateLimitAlgorithm>(input).ShouldBe(expected);

	[Fact]
	public void ThrowForInvalidParseInput() =>
		Should.Throw<ArgumentException>(() => Enum.Parse<RateLimitAlgorithm>("InvalidAlgorithm"));

	[Theory]
	[InlineData("Unknown", RateLimitAlgorithm.Unknown)]
	[InlineData("TokenBucket", RateLimitAlgorithm.TokenBucket)]
	[InlineData("SlidingWindow", RateLimitAlgorithm.SlidingWindow)]
	[InlineData("FixedWindow", RateLimitAlgorithm.FixedWindow)]
	[InlineData("Concurrency", RateLimitAlgorithm.Concurrency)]
	public void TryParseValidValues(string input, RateLimitAlgorithm expected)
	{
		Enum.TryParse<RateLimitAlgorithm>(input, out var result).ShouldBeTrue();
		result.ShouldBe(expected);
	}

	[Fact]
	public void TryParseReturnsFalseForInvalidInput() =>
		Enum.TryParse<RateLimitAlgorithm>("InvalidValue", out _).ShouldBeFalse();

	[Theory]
	[InlineData(0, RateLimitAlgorithm.Unknown)]
	[InlineData(1, RateLimitAlgorithm.TokenBucket)]
	[InlineData(2, RateLimitAlgorithm.SlidingWindow)]
	[InlineData(3, RateLimitAlgorithm.FixedWindow)]
	[InlineData(4, RateLimitAlgorithm.Concurrency)]
	public void ConvertFromInt(int value, RateLimitAlgorithm expected) =>
		((RateLimitAlgorithm)value).ShouldBe(expected);

	[Theory]
	[InlineData(RateLimitAlgorithm.Unknown, 0)]
	[InlineData(RateLimitAlgorithm.TokenBucket, 1)]
	[InlineData(RateLimitAlgorithm.SlidingWindow, 2)]
	[InlineData(RateLimitAlgorithm.FixedWindow, 3)]
	[InlineData(RateLimitAlgorithm.Concurrency, 4)]
	public void ConvertToInt(RateLimitAlgorithm algorithm, int expected) =>
		((int)algorithm).ShouldBe(expected);

	#endregion

	#region Usage

	[Fact]
	public void CanBeUsedInSwitchExpression()
	{
		var algorithm = RateLimitAlgorithm.TokenBucket;

		// Unknown gets its own arm rather than falling to the discard, because it is a real member now and
		// a limiter must never be built from it.
		var description = algorithm switch
		{
			RateLimitAlgorithm.Unknown => "no algorithm selected",
			RateLimitAlgorithm.TokenBucket => "Smooth rate limiting",
			RateLimitAlgorithm.SlidingWindow => "Accurate rate limiting",
			RateLimitAlgorithm.FixedWindow => "Simple rate limiting",
			RateLimitAlgorithm.Concurrency => "Parallel execution limit",
			_ => throw new ArgumentOutOfRangeException(nameof(algorithm)),
		};

		description.ShouldBe("Smooth rate limiting");
	}

	#endregion
}
