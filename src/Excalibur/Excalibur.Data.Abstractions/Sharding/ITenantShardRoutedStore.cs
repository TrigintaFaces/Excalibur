// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Data.Sharding;

/// <summary>
/// Declares that a store sends every tenant-confined operation to the store of the tenant's shard, as resolved
/// through <see cref="ITenantShardMap"/>, so one tenant's rows are never written to another shard's database or
/// schema.
/// </summary>
/// <remarks>
/// <para>
/// The sharding tenant-isolation strategy places each tenant's data in the location its shard declares. A store
/// that keeps every tenant in one shared database still confines its reads by a tenant column, but it does not
/// keep the promise sharding makes, so a host composed for sharding refuses to start while any tenant-owned
/// contract resolves to a store that does not implement this interface.
/// </para>
/// <para>
/// Implement it only on a store that resolves its physical location from the shard map for every operation that
/// reads or writes tenant rows. The declaration is read at startup; nothing checks it at run time.
/// </para>
/// </remarks>
public interface ITenantShardRoutedStore
{
}
