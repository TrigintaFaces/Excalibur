// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.ComponentModel.DataAnnotations;

namespace Excalibur.Compliance.SqlServer;

/// <summary>
/// Configuration options for the SQL Server key escrow service.
/// </summary>
public sealed class SqlServerKeyEscrowOptions
{
	/// <summary>
	/// Gets or sets the SQL Server connection string.
	/// </summary>
	[Required]
	public string ConnectionString { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the schema for the escrow tables. Defaults to "compliance".
	/// </summary>
	public string Schema { get; set; } = "compliance";

	/// <summary>
	/// Gets or sets the name of the key escrow table. Defaults to "KeyEscrow".
	/// </summary>
	public string TableName { get; set; } = "KeyEscrow";

	/// <summary>
	/// Gets or sets the name of the recovery tokens table. Defaults to "RecoveryTokens".
	/// </summary>
	public string TokensTableName { get; set; } = "RecoveryTokens";

	/// <summary>
	/// Gets or sets the name of the per-batch key-wrap table. Defaults to "KeyEscrowWrap".
	/// </summary>
	/// <remarks>
	/// Holds one row per recovery-token batch: the escrowed key wrapped under a KEK derived from that batch's
	/// quorum secret (multi-recipient envelope). Recovery cannot unwrap the key with the master key alone.
	/// </remarks>
	public string WrapTableName { get; set; } = "KeyEscrowWrap";

	/// <summary>
	/// Gets the fully qualified table name for the key escrow table.
	/// </summary>
	public string FullyQualifiedTableName => $"[{Schema}].[{TableName}]";

	/// <summary>
	/// Gets the fully qualified table name for the recovery tokens table.
	/// </summary>
	public string FullyQualifiedTokensTableName => $"[{Schema}].[{TokensTableName}]";

	/// <summary>
	/// Gets the fully qualified table name for the per-batch key-wrap table.
	/// </summary>
	public string FullyQualifiedWrapTableName => $"[{Schema}].[{WrapTableName}]";

	/// <summary>
	/// Gets or sets the command timeout in seconds. Defaults to 30.
	/// </summary>
	public int CommandTimeoutSeconds { get; set; } = 30;

	/// <summary>
	/// Gets or sets whether to automatically expire old tokens during operations.
	/// Defaults to true.
	/// </summary>
	public bool AutoExpireTokens { get; set; } = true;

	/// <summary>
	/// Gets or sets the default token expiration time. Defaults to 24 hours.
	/// </summary>
	public TimeSpan DefaultTokenExpiration { get; set; } = TimeSpan.FromHours(24);

	/// <summary>
	/// Gets or sets the number of custodian shares generated when recovery tokens are requested without
	/// a custodian count.
	/// </summary>
	/// <value>5 by default. Must be at least <see cref="DefaultThreshold"/> and no greater than 255.</value>
	public int DefaultCustodianCount { get; set; } = 5;

	/// <summary>
	/// Gets or sets the number of custodian shares that must be combined to recover a key when recovery
	/// tokens are requested without a threshold.
	/// </summary>
	/// <value>3 by default. Must be at least 2 and no greater than <see cref="DefaultCustodianCount"/>.</value>
	/// <remarks>This is a default, not a minimum: a caller that passes an explicit threshold gets that threshold.</remarks>
	public int DefaultThreshold { get; set; } = 3;
}
