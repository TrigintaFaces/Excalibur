// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Cdc.CosmosDb;

/// <summary>
/// Single-owner lease over one processor name, held by a state store that fences its checkpoint writes
/// with it. A processor whose store offers this stands by while another instance holds the lease.
/// </summary>
internal interface ICosmosDbCdcProcessorLease
{
	/// <summary>
	/// Acquires or renews the lease for <paramref name="processorName"/>.
	/// </summary>
	/// <returns>
	/// <see langword="true"/> when this store instance holds the lease after the call; <see langword="false"/>
	/// when another instance holds a lease it has renewed within the lease duration.
	/// </returns>
	Task<bool> TryAcquireAsync(string processorName, CancellationToken cancellationToken);
}
