// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Dispatch.Routing;

namespace Excalibur.Dispatch.Tests.Routing;

/// <summary>
/// A routing decision that names a transport and also carries a failure reason, or that failed without
/// saying why, cannot be acted on. It may only be produced through its named factories.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class RoutingDecisionConstructionShould
{
	/// <summary>
	/// The compile-time half: with no public constructor and no public setter, neither an object
	/// initializer nor a <c>with</c> expression can assign a member, so the factories are the only source.
	/// </summary>
	[Fact]
	public void Offer_no_public_constructor_and_no_public_setter()
	{
		PublicConstructionPaths(typeof(RoutingDecision)).ShouldBeEmpty();
	}

	/// <summary>
	/// The control for the arm above: the same probe must report a record that IS openly constructible.
	/// </summary>
	[Fact]
	public void Report_an_openly_constructible_record_when_given_one()
	{
		PublicConstructionPaths(typeof(OpenRecord)).ShouldBe(["Void .ctor()", "Transport.set"], ignoreOrder: true);
	}

	private static string[] PublicConstructionPaths(Type type) =>
	[
		.. type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Select(static c => c.ToString()!),
		.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
			.Where(static p => p.SetMethod is { IsPublic: true })
			.Select(static p => p.Name + ".set"),
	];

	private sealed record OpenRecord
	{
		public string? Transport { get; init; }
	}
}
