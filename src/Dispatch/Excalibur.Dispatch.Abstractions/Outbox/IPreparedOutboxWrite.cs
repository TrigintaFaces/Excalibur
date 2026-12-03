// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>Describes an immutable provider-encoded outbox submission without granting execution authority.</summary>
/// <remarks>
/// The selected provider has already encoded metadata and applied configured payload transforms.
/// Implementations privately own all values. Ordinary and transaction-owned execution are separate capabilities.
/// </remarks>
public interface IPreparedOutboxWrite
{
    /// <summary>Gets the owning provider's immutable outbox row identifier.</summary>
    string MessageId { get; }

    /// <summary>Gets the immutable message tenant provenance, independent of later ambient context.</summary>
    string? TenantId { get; }

    /// <summary>Returns a caller-owned copy of the complete, versioned canonical persisted wire representation.</summary>
    /// <returns>A fresh byte array covering the exact payload, encoded headers/metadata, routing and transport values, and the provider/table ownership binding.</returns>
    /// <remarks>
    /// The representation must be unambiguous and stable. Mutating the returned array cannot affect this
    /// handle. Staging consumes precisely the encoded values represented here, without reserializing caller objects.
    /// </remarks>
    byte[] GetCanonicalWireBytes();

}
