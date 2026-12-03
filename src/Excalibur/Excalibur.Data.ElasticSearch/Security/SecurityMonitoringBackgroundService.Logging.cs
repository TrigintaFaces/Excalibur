// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.ElasticSearch.Diagnostics;

using Microsoft.Extensions.Logging;

namespace Excalibur.Data.ElasticSearch.Security;

internal sealed partial class SecurityMonitoringBackgroundService
{
	// Source-generated logging methods

	[LoggerMessage(DataElasticsearchEventId.SecurityMonitoringStarted, LogLevel.Information,
		"Security monitoring background service started")]
	private partial void LogStarted();

	[LoggerMessage(DataElasticsearchEventId.SecurityMonitoringStopped, LogLevel.Information,
		"Security monitoring background service stopped")]
	private partial void LogStopped();

	[LoggerMessage(DataElasticsearchEventId.SecurityMonitoringDisabled, LogLevel.Information,
		"Security monitoring background service is disabled by configuration and will not poll for alerts")]
	private partial void LogDisabled();

	[LoggerMessage(DataElasticsearchEventId.SecurityAlertProcessingFailed, LogLevel.Error,
		"A security alert processing pass failed; the alerts it did not process stay pending and the next pass runs after the monitoring interval")]
	private partial void LogAlertProcessingFailed(Exception exception);

	[LoggerMessage(DataElasticsearchEventId.SecuritySignInRetentionFailed, LogLevel.Error,
		"Deleting stored failed sign-ins older than the retention period failed; they stay stored and the next pass tries again after the monitoring interval")]
	private partial void LogSignInRetentionFailed(Exception exception);
}
