// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.A3.Authorization;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Excalibur.A3.Governance.SeparationOfDuties;

/// <summary>
/// Refuses to start a host whose resolved <see cref="IGrantStore"/> does not pass grant writes through
/// separation-of-duties enforcement.
/// </summary>
/// <remarks>
/// Enforcement is installed by decorating the <see cref="IGrantStore"/> registration that exists when
/// separation of duties is registered. A grant store registered afterwards replaces it, and every grant write
/// would then bypass the check while the host appeared to enforce it. That configuration fails here, at start,
/// instead.
/// </remarks>
internal sealed class SoDGrantWriteEnforcementStartupCheck(IServiceScopeFactory scopes) : IHostedService
{
	/// <inheritdoc />
	public Task StartAsync(CancellationToken cancellationToken)
	{
		using var scope = scopes.CreateScope();
		var activityGroupGrants = scope.ServiceProvider.GetService<IActivityGroupGrantStore>();
		if (activityGroupGrants is not null and not SoDEnforcingActivityGroupGrantStore)
		{
			throw new InvalidOperationException(
				$"Separation-of-duties enforcement is registered, but the resolved {nameof(IActivityGroupGrantStore)} " +
				$"({activityGroupGrants.GetType().Name}) does not pass activity-group grant writes through it, so every " +
				"activity-group grant would bypass the separation-of-duties check. Register the activity-group grant store " +
				"before calling AddSeparationOfDuties.");
		}

		var store = scope.ServiceProvider.GetService<IGrantStore>();
		if (store is null || store.GetService(typeof(SoDEnforcingGrantStore)) is not null)
		{
			return Task.CompletedTask;
		}

		throw new InvalidOperationException(
			$"Separation-of-duties enforcement is registered, but the resolved {nameof(IGrantStore)} " +
			$"({store.GetType().Name}) does not pass grant writes through it, so every grant written through the store " +
			"would bypass the separation-of-duties check. Register the grant store before calling AddSeparationOfDuties, " +
			$"or, if it is your own decorator, forward {nameof(IServiceProvider.GetService)} to the store it wraps.");
	}

	/// <inheritdoc />
	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
