// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Data.ElasticSearch.Security;

/// <summary>
/// Where a security alert is in its processing.
/// </summary>
public enum SecurityAlertStatus
{
	/// <summary>
	/// The alert was generated and has not been claimed. The security monitor processes stored alerts in this state.
	/// </summary>
	Pending = 0,

	/// <summary>
	/// A host has claimed the alert and is processing it. The claim is honoured for
	/// <see cref="SecurityMonitoringOptions.AlertClaimLeaseDuration"/>; an alert still in this state after that
	/// is claimed and processed again.
	/// </summary>
	Claimed = 1,

	/// <summary>
	/// The alert's processing finished. An alert in this state is not processed again.
	/// </summary>
	Processed = 2,
}
