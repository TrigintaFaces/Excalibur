// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows.SqlServer;

/// <summary>
/// Configuration options for the SQL Server durable workflow instance index.
/// </summary>
public sealed class SqlServerWorkflowInstanceIndexOptions
{
    /// <summary>
    /// Gets or sets the SQL Server connection string.
    /// </summary>
    /// <value>The connection string used to reach the instance-index table.</value>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the schema name for the instance-index table.
    /// </summary>
    /// <value>The database schema name. Defaults to <c>dbo</c>.</value>
    public string SchemaName { get; set; } = "dbo";

    /// <summary>
    /// Gets or sets the table name for the instance index.
    /// </summary>
    /// <value>The table name. Defaults to <c>workflow_instance_index</c>.</value>
    public string TableName { get; set; } = "workflow_instance_index";

    /// <summary>
    /// Gets or sets the command timeout in seconds.
    /// </summary>
    /// <value>The timeout duration. Defaults to 30 seconds.</value>
    public int CommandTimeoutSeconds { get; set; } = 30;
}
