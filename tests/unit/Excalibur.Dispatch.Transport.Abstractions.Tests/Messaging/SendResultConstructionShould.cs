// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Dispatch.Transport;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Messaging;

/// <summary>
/// A send result that says it succeeded while carrying an error, or that it succeeded without naming the
/// message, cannot be acted on. It may only be produced through its named factories.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class SendResultConstructionShould
{
	/// <summary>
	/// The compile-time half: with no public constructor and no public setter there is no source a
	/// transport author can write that builds a result outside a factory.
	/// </summary>
	[Fact]
	public void Offer_no_public_constructor_and_no_public_setter()
	{
		PublicConstructionPaths(typeof(SendResult)).ShouldBeEmpty();
	}

	/// <summary>
	/// The control for the arm above: the same probe must report a type that IS openly constructible.
	/// </summary>
	[Fact]
	public void Report_an_openly_constructible_type_when_given_one()
	{
		PublicConstructionPaths(typeof(SendError)).ShouldContain("Code.set");
	}

	private static string[] PublicConstructionPaths(Type type) =>
	[
		.. type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Select(static c => c.ToString()!),
		.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
			.Where(static p => p.SetMethod is { IsPublic: true })
			.Select(static p => p.Name + ".set"),
	];
}
