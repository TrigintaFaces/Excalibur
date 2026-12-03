// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch;

/// <summary>
/// Records that the tenant-aware registration seam attested one store type for one contract.
/// </summary>
/// <remarks>
/// Emitted only by that seam, in the same act that registers the store, so a store type nothing attested
/// cannot carry one. The multi-tenancy startup gate compares the store each tenant-owned registration
/// resolves to against these records.
/// </remarks>
/// <param name="Contract">The contract, or for a generic contract its capability family, the store was attested for.</param>
/// <param name="StoreType">The concrete store type the seam derived the mechanism from.</param>
internal sealed record TenantStoreAttestation(Type Contract, Type StoreType);
