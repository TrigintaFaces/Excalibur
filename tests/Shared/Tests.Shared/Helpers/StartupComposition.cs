// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests.Shared.Helpers;

/// <summary>
/// Builds the host a consumer's Development environment builds: a real generic host whose container
/// validates every descriptor and every scope.
/// </summary>
/// <remarks>
/// A plain <c>BuildServiceProvider()</c> resolves nothing, so a registration whose dependency nothing
/// registers passes there and fails in the consumer's process. The generic host turns both validations on
/// in Development and off elsewhere, which is how a composition that cannot start ships unnoticed.
/// Call <c>StartAsync</c> on the result to run start-up validation and the hosted services, or
/// <c>Services.ValidateStartupGates()</c> to run the validation alone when a hosted service would open a
/// connection the test does not own.
/// </remarks>
public static class StartupComposition
{
	/// <summary>Builds a host over <paramref name="configure"/> with container validation on.</summary>
	/// <param name="configure">The registrations under test.</param>
	/// <param name="validateContainer">
	/// <see langword="false"/> to build the host the way a Production environment does, with container
	/// validation off, so that the framework's own start-up refusals can be observed on their own.
	/// </param>
	/// <returns>The built, unstarted host.</returns>
	public static IHost Build(Action<IServiceCollection> configure, bool validateContainer = true)
	{
		ArgumentNullException.ThrowIfNull(configure);

		var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
		_ = builder.Services.AddLogging();
		configure(builder.Services);
		builder.ConfigureContainer(new DefaultServiceProviderFactory(
			new ServiceProviderOptions { ValidateOnBuild = validateContainer, ValidateScopes = validateContainer }));

		return builder.Build();
	}
}
