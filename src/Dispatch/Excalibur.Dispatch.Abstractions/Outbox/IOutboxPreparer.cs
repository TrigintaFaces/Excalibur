// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>Freezes ordinary outbox submissions through the selected provider and its metadata configuration.</summary>
/// <remarks>
/// Discover this capability on the selected outer store. Decorators must mediate it or withhold it;
/// callers must not bypass configured payload transforms by resolving an inner concrete provider.
/// Preparation copies and encodes caller-owned values before asynchronous processing, without persistence.
/// </remarks>
public interface IOutboxPreparer
{
    /// <summary>Prepares one encoded envelope with a fixed admission deadline.</summary>
    /// <param name="message">The caller-owned envelope to freeze.</param>
    /// <param name="admissionExpiresAt">The fixed deadline, normalized to UTC without losing tick precision.</param>
    /// <param name="cancellationToken">The operation cancellation token.</param>
    /// <returns>A privately owned immutable ordinary staging capability.</returns>
    /// <remarks>
    /// The deadline is part of submission identity and must be retained across retries. Provider time
    /// authorizes admission atomically with staging. Client clock skew can affect availability and retention,
    /// but cannot authorize insertion after expiry. A far-future deadline retains receipt evidence longer.
    /// </remarks>
    ValueTask<IPreparedOutboxStage> PrepareMessageAsync(OutboundMessage message, DateTimeOffset admissionExpiresAt,
        CancellationToken cancellationToken);
}
