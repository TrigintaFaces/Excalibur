// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Data;

/// <summary>Identifies one immutable historical scan shared with a forward CDC operation.</summary>
/// <remarks>
/// The consumer selects a stable source date and scans <c>FromUtc &lt;= date &lt; CutoffUtc</c>,
/// newest first, using a unique key to break date ties. CDC uses transaction commit positions;
/// a later change to an older row must still be delivered. This value is not a database snapshot.
/// </remarks>
public sealed record BackfillWindow
{
    /// <summary>Creates a window, normalizing its dates to UTC.</summary>
    /// <param name="operationId">The durable identity shared by CDC and backfill.</param>
    /// <param name="cutoffUtc">The exclusive historical upper bound.</param>
    /// <param name="fromUtc">The inclusive lower bound, or null for all retained history.</param>
    public BackfillWindow(Guid operationId, DateTimeOffset cutoffUtc, DateTimeOffset? fromUtc = null)
    {
        if (operationId == Guid.Empty)
        {
            throw new ArgumentException("A durable operation identity is required.", nameof(operationId));
        }
        if (fromUtc >= cutoffUtc)
        {
            throw new ArgumentOutOfRangeException(nameof(fromUtc), "The historical lower bound must precede the cutoff.");
        }
        OperationId = operationId;
        CutoffUtc = cutoffUtc.ToUniversalTime();
        FromUtc = fromUtc?.ToUniversalTime();
    }

    /// <summary>Gets the durable operation identity. Reuse it when resuming this operation.</summary>
    public Guid OperationId { get; }

    /// <summary>Gets the exclusive historical upper bound in UTC.</summary>
    public DateTimeOffset CutoffUtc { get; }

    /// <summary>Gets the inclusive historical lower bound in UTC, or null.</summary>
    public DateTimeOffset? FromUtc { get; }
}
