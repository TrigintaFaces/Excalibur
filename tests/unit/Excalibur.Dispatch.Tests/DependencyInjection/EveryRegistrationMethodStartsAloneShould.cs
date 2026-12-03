// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;

using Tests.Shared.Helpers;

namespace Excalibur.Dispatch.Tests.DependencyInjection;

/// <summary>
/// Calls every public <c>Add*</c> registration method of the core package alone, on a real host with
/// container validation on, and requires each to start or to be refused by a message of the framework's own.
/// </summary>
/// <remarks>
/// Three methods used to register a hosted service or a handler whose dependency they did not register:
/// the durable pipeline preset, poison-message handling and transport validation. The last could not be
/// constructed by any container at all, because the hosted service it registered had no public constructor.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class EveryRegistrationMethodStartsAloneShould
{
	private static readonly Lazy<IReadOnlyList<(string Name, RegistrationOutcome? Outcome, string Detail)>> Rows =
		new(() => RegistrationProbe.Survey(typeof(DispatchServiceCollectionExtensions).Assembly));

	/// <summary>SAFETY: no method registers a service the container cannot construct.</summary>
	[Fact]
	public void Start_or_be_refused_by_name()
	{
		Rows.Value
			.Where(static r => r.Outcome == RegistrationOutcome.CannotBeConstructed)
			.Select(static r => $"{r.Name}: {r.Detail}")
			.ShouldBeEmpty();
	}

	/// <summary>
	/// SAFETY: the three that could not be constructed were surveyed, and each now starts or is refused by
	/// name. The durable preset is refused: it turns the durable inbox on, and the inbox store is the
	/// application's to choose.
	/// </summary>
	/// <param name="method">The registration method.</param>
	/// <param name="expected">What calling it alone now does.</param>
	[Theory]
	[InlineData("DispatchConfigurationServiceCollectionExtensions.AddDispatchWithDurability(Action`1)", RegistrationOutcome.RefusedAtStartup)]
	[InlineData("PoisonMessageServiceCollectionExtensions.AddPoisonMessageHandling(Action`1)", RegistrationOutcome.Starts)]
	[InlineData("ServiceCollectionTransportExtensions.AddTransportValidation(Action`1)", RegistrationOutcome.Starts)]
	public void Start_the_registrations_that_could_not(string method, RegistrationOutcome expected)
	{
		var rows = Rows.Value.Where(r => r.Name == method && r.Outcome is not null).ToArray();

		rows.ShouldNotBeEmpty();
		rows.ShouldAllBe(r => r.Outcome == expected, string.Join(" | ", rows.Select(static r => r.Detail)));
	}

	/// <summary>
	/// LIVENESS: the survey ran the real entry points and can tell the outcomes apart. A survey that
	/// enumerated nothing, or reported every host as started, would pass the arms above.
	/// </summary>
	[Fact]
	public void Survey_the_real_entry_points()
	{
		Rows.Value.ShouldContain(static r => r.Name == "DispatchServiceCollectionExtensions.AddDispatch(Action`1)"
			&& r.Outcome == RegistrationOutcome.Starts);
		Rows.Value.ShouldContain(static r => r.Outcome == RegistrationOutcome.RefusedAtStartup);
		Rows.Value.Count(static r => r.Outcome is not null).ShouldBeGreaterThanOrEqualTo(40);
	}
}
