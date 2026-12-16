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

    /// <summary>
    /// The message identity is held by a durable row belonging to a DIFFERENT tenant, read from the store
    /// rather than inferred. Retrying is futile: the identity and owner of a committed row never change.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This exists because <see cref="Unknown"/> says "acceptance could not be established", which obliges
    /// the caller to retry — correct when the cause is transient, and a permanent stall when it is not. A
    /// store that has READ the cause reports it, so the caller can decide instead of retrying forever.
    /// </para>
    /// <para>
    /// A reconciler must NOT treat this as acceptance and must not advance a checkpoint past it: no
    /// evidence about its own submission exists. It should stop and surface the message — to a dead-letter
    /// destination or an operator — because no amount of retrying will change the answer.
    /// </para>
    /// </remarks>
    IdentityNotAvailable = 5,
}
