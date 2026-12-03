// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

namespace Excalibur.Outbox.Tests;

/// <summary>
/// The outbox and inbox processors require the container's <see cref="IMeterFactory"/>. Tests that hand a
/// processor a bare or faked service provider wrap it with <see cref="With"/> so the processor finds one; every
/// other request still goes to the wrapped provider, so a test that configures or inspects it is unaffected.
/// </summary>
internal static class MeteredServiceProvider
{
	private static readonly global::Tests.Shared.Helpers.TestMeterFactory SharedFactory = new();

	// A null provider stays null, so a constructor's null guard is still the thing under test.
	public static IServiceProvider With(IServiceProvider inner) => inner is null ? null! : new Provider(inner);

	private sealed class Provider(IServiceProvider inner) : IServiceProvider
	{
		public object? GetService(Type serviceType) =>
			serviceType == typeof(IMeterFactory)
				? inner.GetService(serviceType) as IMeterFactory ?? SharedFactory
				: inner.GetService(serviceType);
	}
}
