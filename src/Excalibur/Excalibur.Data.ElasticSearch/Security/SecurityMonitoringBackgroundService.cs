// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0



using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Data.ElasticSearch.Security;

/// <summary>
/// Background service for security monitoring operations: every
/// <see cref="SecurityMonitoringOptions.MonitoringInterval"/> it processes the claimable security alerts and
/// deletes the stored failed sign-ins older than <see cref="SecurityMonitoringOptions.SignInRetentionPeriod"/>.
/// </summary>
/// <remarks>
/// A step that throws is logged as an error and does not stop the service or the other step; the next pass runs
/// after the interval.
/// </remarks>
internal sealed partial class SecurityMonitoringBackgroundService(
	IElasticsearchSecurityMonitor securityMonitor,
	IOptions<SecurityMonitoringOptions> options,
	ILogger<SecurityMonitoringBackgroundService> logger)
	: BackgroundService
{
	/// <inheritdoc/>
	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		var settings = options.Value;

		if (!settings.Enabled)
		{
			LogDisabled();
			return;
		}

		LogStarted();

		while (!stoppingToken.IsCancellationRequested)
		{
			try
			{
				try
				{
					_ = await securityMonitor.ProcessSecurityAlertsAsync(stoppingToken).ConfigureAwait(false);
				}
				catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
				{
					// A pass that fails is reported and the loop goes on: the alerts it did not process are
					// still pending for the next pass, and one failed read must not end processing for the host.
					LogAlertProcessingFailed(ex);
				}

				// The monitor this package registers stores failed sign-ins, which are personal data, and
				// deletes them here once they are older than the retention period. A monitor the application
				// registered instead owns its own storage and is asked nothing.
				if (securityMonitor is ISecuritySignInRetention retention)
				{
					try
					{
						_ = await retention.DeleteExpiredSignInsAsync(stoppingToken).ConfigureAwait(false);
					}
					catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
					{
						LogSignInRetentionFailed(ex);
					}
				}

				await Task.Delay(settings.MonitoringInterval, stoppingToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				break;
			}
		}

		LogStopped();
	}
}
