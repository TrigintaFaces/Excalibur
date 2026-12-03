// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>The evidence-backed result of an ordinary prepared outbox submission.</summary>
public enum OutboxStageResult
{
    /// <summary>Acceptance could not be established; preserve and reconcile the original submission.</summary>
    Unknown = 0,
    /// <summary>The complete submission and its receipt were atomically accepted under the owning provider's storage-lifetime guarantees.</summary>
    Staged = 1,
    /// <summary>An authoritative receipt matched the complete immutable submission.</summary>
    AlreadyStaged = 2,
    /// <summary>The retained identity belongs to a different immutable submission.</summary>
    Conflict = 3,
    /// <summary>Admission expired without acceptance evidence; this does not establish that an earlier attempt never committed.</summary>
    AdmissionExpired = 4,
}
