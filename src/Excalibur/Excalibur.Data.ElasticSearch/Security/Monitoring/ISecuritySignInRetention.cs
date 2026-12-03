// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Data.ElasticSearch.Security;

/// <summary>
/// Deletes the failed sign-ins a security monitor stored once they are older than the configured retention
/// period. The hosted monitoring loop calls it on every pass when the registered monitor provides it.
/// </summary>
internal interface ISecuritySignInRetention
{
	/// <summary>
	/// Deletes stored failed sign-ins older than <see cref="SecurityMonitoringOptions.SignInRetentionPeriod"/>,
	/// up to a bounded number per call.
	/// </summary>
	/// <param name="cancellationToken"> The cancellation token. </param>
	/// <returns> The number of sign-ins deleted by this call. </returns>
	Task<long> DeleteExpiredSignInsAsync(CancellationToken cancellationToken);
}
