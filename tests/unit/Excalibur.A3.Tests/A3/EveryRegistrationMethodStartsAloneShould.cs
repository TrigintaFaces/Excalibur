// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;
using Excalibur.Domain;

using Tests.Shared.Helpers;

namespace Excalibur.Tests.A3;

/// <summary>
/// Calls every public <c>Add*</c> registration method of the access-control packages alone, on a real host
/// with container validation on, and requires each to start or to be refused by a message of the
/// framework's own.
/// </summary>
/// <remarks>
/// A method listed in <see cref="CannotStartAlone"/> registers a service whose dependency it does not
/// register. Each entry says which dependency, and the second arm fails when an entry no longer applies,
/// so the list can only shrink to what is true.
/// </remarks>
[Collection("ApplicationContext")]
[Trait("Category", "Unit")]
[Trait("Component", "A3")]
public sealed class EveryRegistrationMethodStartsAloneShould : IDisposable
{
	// The lightweight composition takes its tenant from ITenantContext and registers none, and the two
	// partial registrations below are steps of AddExcaliburA3() that lean on it for the same services.
	private static readonly Dictionary<string, string> CannotStartAlone = new(StringComparer.Ordinal)
	{
		["A3CoreServiceCollectionExtensions.AddExcaliburA3Core()"] = "ITenantContext",
		["A3ServiceCollectionExtensions.AddA3DispatchServices()"] = "IGrantRepository",
		["AuthorizationServiceCollectionExtensions.AddExcaliburAuthorization()"] = "IAuthorizationPolicyProvider",
	};

	private static readonly Lazy<IReadOnlyList<(string Name, RegistrationOutcome? Outcome, string Detail)>> Rows = new(() =>
	[
		.. RegistrationProbe.Survey(typeof(A3ServiceCollectionExtensions).Assembly),
		.. RegistrationProbe.Survey(typeof(A3CoreServiceCollectionExtensions).Assembly),
	]);

	public EveryRegistrationMethodStartsAloneShould() =>
		ApplicationContext.Init(new Dictionary<string, string?> { ["ApplicationName"] = "TestApp" });

	public void Dispose() => ApplicationContext.Reset();

	/// <summary>SAFETY: no method registers a service the container cannot construct, beyond the listed ones.</summary>
	[Fact]
	public void Start_or_be_refused_by_name()
	{
		var broken = Rows.Value
			.Where(static r => r.Outcome == RegistrationOutcome.CannotBeConstructed && !CannotStartAlone.ContainsKey(r.Name))
			.Select(static r => $"{r.Name}: {r.Detail}");

		broken.ShouldBeEmpty();
	}

	/// <summary>SAFETY: every listed exception still fails, and for the dependency it names.</summary>
	[Fact]
	public void Keep_the_exception_list_true()
	{
		foreach (var (name, dependency) in CannotStartAlone)
		{
			var row = Rows.Value.SingleOrDefault(r => r.Name == name);

			row.Outcome.ShouldBe(RegistrationOutcome.CannotBeConstructed, $"{name} starts alone now; remove it from the list");
			row.Detail.ShouldContain(dependency, customMessage: row.Detail);
		}
	}

	/// <summary>
	/// LIVENESS: the survey found the entry points and ran them. A survey that enumerated nothing, or that
	/// could not tell a host that starts from one that does not, would pass both arms above.
	/// </summary>
	[Fact]
	public void Survey_the_real_entry_points()
	{
		Rows.Value.ShouldContain(r => r.Name == "A3ServiceCollectionExtensions.AddExcaliburA3()"
			&& r.Outcome == RegistrationOutcome.RefusedAtStartup);
		Rows.Value.Count(static r => r.Outcome is not null).ShouldBeGreaterThanOrEqualTo(4);
	}
}
