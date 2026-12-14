// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>
/// The ownership and retry state returned together by an atomic inbox retry admission.
/// </summary>
/// <remarks>
/// The count belongs to the successful acquisition, not to an earlier inventory read. Present the
/// complete receipt on failure so a changed count cannot be overwritten under an otherwise matching term.
/// </remarks>
/// <param name="Token">The store's opaque ownership term.</param>
/// <param name="RetryCount">The number of recorded failures at admission, before this attempt.</param>
public readonly record struct InboxRetryLease(LeaseToken Token, int RetryCount);
