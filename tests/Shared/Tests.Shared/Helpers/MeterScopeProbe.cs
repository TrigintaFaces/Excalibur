// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Microsoft.Extensions.DependencyInjection;

using Shouldly;

namespace Tests.Shared.Helpers;

/// <summary>
/// Reads which meters currently publish instruments with a given name, and which factory owns each.
/// </summary>
/// <remarks>
/// A meter created by a container's <see cref="IMeterFactory"/> carries that factory as its
/// <see cref="Meter.Scope"/>; a meter built with <c>new Meter(...)</c> has no scope and is shared by every
/// host and every test container in the process.
/// </remarks>
public static class MeterScopeProbe
{
	/// <summary>
	/// Returns the scopes of every live meter named <paramref name="meterName"/> that has published at
	/// least one instrument. A <see langword="null"/> entry is a process-wide meter.
	/// </summary>
	public static IReadOnlyList<object?> ScopesOf(string meterName)
	{
		var scopes = new List<object?>();
		using var listener = new MeterListener
		{
			InstrumentPublished = (instrument, _) =>
			{
				if (instrument.Meter.Name == meterName && !scopes.Contains(instrument.Meter.Scope))
				{
					scopes.Add(instrument.Meter.Scope);
				}
			},
		};
		listener.Start();
		return scopes;
	}

	/// <summary>
	/// Asserts that a meter named <paramref name="meterName"/> was created by the
	/// <see cref="IMeterFactory"/> of <paramref name="provider"/>.
	/// </summary>
	public static void ShouldBeCreatedByTheContainersFactory(this IServiceProvider provider, string meterName)
	{
		var factory = provider.GetRequiredService<IMeterFactory>();
		var scopes = ScopesOf(meterName);
		scopes.Any(scope => ReferenceEquals(scope, factory)).ShouldBeTrue(
			$"no instrument of meter '{meterName}' was created by this container's IMeterFactory; "
			+ $"observed scopes: [{string.Join(", ", scopes.Select(s => s?.GetType().Name ?? "<process-wide>"))}]");
	}
}
