// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Excalibur.Data.Postgres.Persistence;

/// <summary>
/// Hosted service to initialize the Postgres persistence provider on startup.
/// </summary>
/// <remarks>
/// No longer takes <c>IOptions&lt;PostgresPersistenceOptions&gt;</c>. It passed that value to
/// <c>InitializeAsync</c>, and because it resolved the options from DI it handed the provider the SAME
/// instance the provider's own constructor had been given — which the provider then compared by
/// reference and skipped. It was the only caller in the repository that supplied options to that
/// parameter, and it supplied the one value that made it a no-op.
/// </remarks>
internal sealed class PostgresPersistenceInitializer(
	PostgresPersistenceProvider provider,
	ILogger<PostgresPersistenceInitializer> logger)
	: IHostedService
{
	private readonly PostgresPersistenceProvider _provider = provider ?? throw new ArgumentNullException(nameof(provider));
	private readonly ILogger<PostgresPersistenceInitializer> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

	/// <inheritdoc/>
	public async Task StartAsync(CancellationToken cancellationToken)
	{
		try
		{
			_logger.LogInformation("Initializing Postgres persistence provider");
			await _provider.InitializeAsync(cancellationToken).ConfigureAwait(false);
			_logger.LogInformation("Postgres persistence provider initialized successfully");
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Failed to initialize Postgres persistence provider");

			// Deliberately not rethrown: a database that is briefly unreachable at startup must not stop the
			// application from starting. This warm-up is the only thing that was skipped -- the provider is
			// usable as constructed, so operations attempted later open their own connections and succeed once
			// the database is reachable again.
		}
	}

	/// <inheritdoc/>
	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
