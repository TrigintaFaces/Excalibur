// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>Records the acknowledged outcome of background inbox recovery.</summary>
/// <remarks>
/// This is not successful message processing. A failed entry can begin another lifecycle through
/// ordinary admission, which clears this disposition without resetting its failure count.
/// </remarks>
public enum InboxRecoveryDisposition
{
	/// <summary>No outcome is acknowledged for the current lifecycle, including legacy entries without this field.</summary>
	None = 0,

	/// <summary>The selected dead-letter queue acknowledged enqueue under its own retention contract.</summary>
	DeadLetterAcknowledged = 1,

	/// <summary>The caller explicitly selected disposal without a retaining dead-letter queue.</summary>
	Discarded = 2,
}
