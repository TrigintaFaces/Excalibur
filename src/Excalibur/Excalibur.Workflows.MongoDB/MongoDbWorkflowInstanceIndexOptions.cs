// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Workflows.MongoDB;

/// <summary>
/// Configuration options for the MongoDB durable workflow instance index.
/// </summary>
public sealed class MongoDbWorkflowInstanceIndexOptions
{
    /// <summary>
    /// Gets or sets the MongoDB connection string.
    /// </summary>
    /// <value>The connection string used to reach the instance-index collection.</value>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the database that holds the instance-index collection.
    /// </summary>
    /// <value>The database name. Defaults to <c>excalibur</c>.</value>
    public string DatabaseName { get; set; } = "excalibur";

    /// <summary>
    /// Gets or sets the collection name for the instance index.
    /// </summary>
    /// <value>The collection name. Defaults to <c>workflow_instance_index</c>.</value>
    public string CollectionName { get; set; } = "workflow_instance_index";
}
