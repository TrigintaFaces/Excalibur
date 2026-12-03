// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Dispatch.Delivery.Pipeline;
using Excalibur.Dispatch.Validation.Context;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery.Pipeline;

/// <summary>
/// A result that can be built in a combination its own meaning forbids ("continue, but failed";
/// "valid, with a failure reason") cannot be trusted by the code that reads it. These types may only be
/// produced through their named factories, so the forbidden combinations have no expression.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class ClosedResultConstructionShould
{
	/// <summary>
	/// The compile-time half: with no public constructor and no public setter there is no source a
	/// caller can write that builds one of these types outside a factory.
	/// </summary>
	[Theory]
	[InlineData(typeof(MiddlewareResult))]
	[InlineData(typeof(ContextValidationResult))]
	public void Offer_no_public_constructor_and_no_public_setter(Type resultType)
	{
		PublicConstructionPaths(resultType).ShouldBeEmpty();
	}

	/// <summary>
	/// The control for the arm above: the same probe must report a type that IS openly constructible,
	/// or an empty answer would say nothing.
	/// </summary>
	[Fact]
	public void Report_an_openly_constructible_type_when_given_one()
	{
		PublicConstructionPaths(typeof(OpenlyConstructible)).ShouldBe(
			["Void .ctor(Boolean)", "Error.set"], ignoreOrder: true);
	}

	[Fact]
	public void Read_an_unassigned_middleware_result_as_a_stop_with_a_stated_error()
	{
		// A struct always has a default value, so the default has to be one of the legal states. It is the
		// failing one: a pipeline handed a result nobody produced must stop rather than continue past a
		// decision that was never made.
		var result = default(MiddlewareResult);

		result.ContinueExecution.ShouldBeFalse();
		result.Success.ShouldBeFalse();
		result.Error.ShouldNotBeNullOrWhiteSpace();
	}

	private static string[] PublicConstructionPaths(Type type) =>
	[
		.. type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Select(static c => c.ToString()!),
		.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
			.Where(static p => p.SetMethod is { IsPublic: true })
			.Select(static p => p.Name + ".set"),
	];

	private sealed class OpenlyConstructible(bool success)
	{
		public bool Success { get; } = success;

		public string? Error { get; init; }
	}
}
