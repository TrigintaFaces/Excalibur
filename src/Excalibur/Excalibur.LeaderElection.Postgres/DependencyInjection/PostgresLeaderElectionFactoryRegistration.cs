// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection;
using Excalibur.LeaderElection.Postgres;

using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Exposes the registered <see cref="PostgresLeaderElectionFactory"/> under the <see cref="ILeaderElectionFactory"/>
/// abstraction: keyed <c>"postgres"</c>, the <c>"default"</c> key, and unkeyed, as the SQL Server provider does.
/// </summary>
internal static class PostgresLeaderElectionFactoryRegistration
{
	internal static void Register(IServiceCollection services)
	{
		services.TryAddKeyedSingleton<ILeaderElectionFactory>("postgres", (sp, _) =>
			sp.GetRequiredService<PostgresLeaderElectionFactory>());
		services.TryAddKeyedSingleton<ILeaderElectionFactory>("default", (sp, _) =>
			sp.GetRequiredKeyedService<ILeaderElectionFactory>("postgres"));
		services.TryAddSingleton<ILeaderElectionFactory>(sp => sp.GetRequiredKeyedService<ILeaderElectionFactory>("default"));
	}
}
