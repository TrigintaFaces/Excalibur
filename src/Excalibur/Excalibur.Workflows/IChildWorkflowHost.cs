// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows;

/// <summary>What a replay context needs from the executor to start a child and read how it ended.</summary>
internal interface IChildWorkflowHost
{
    /// <summary>Starts the child journal-first, then its index entry. Idempotent.</summary>
    ValueTask EnsureStartedAsync(string parentInstanceId, ChildWorkflowScheduled scheduled, CancellationToken cancellationToken);

    /// <summary>Returns how the child ended (without a step ordinal or stamp), or <see langword="null"/> while it runs.</summary>
    ValueTask<ChildWorkflowCompleted?> GetOutcomeAsync(string childInstanceId, CancellationToken cancellationToken);
}
