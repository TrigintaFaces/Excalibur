// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Cdc.SqlServer;

/// <summary>Opts database configuration into a previously persisted CDC/backfill cutover.</summary>
public interface ISqlServerCdcCutoverOptions
{
    /// <summary>Gets the coordinator's durable initialization, or null for ordinary CDC processing.</summary>
    /// <returns>The attached immutable cutover, without changing configuration.</returns>
    /// <remarks>A method keeps this runtime value outside configuration-property binding.</remarks>
    SqlServerCdcCutover? GetCutover();
}
