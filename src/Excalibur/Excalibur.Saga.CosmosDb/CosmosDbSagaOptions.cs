// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.ComponentModel.DataAnnotations;

using Excalibur.Data.CosmosDb;

namespace Excalibur.Saga.CosmosDb;

/// <summary>
/// Configuration options for the Cosmos DB saga store.
/// </summary>
public sealed class CosmosDbSagaOptions
{
	/// <summary>
	/// Gets or sets the shared client/connection options.
	/// </summary>
	public CosmosDbClientOptions Client { get; set; } = new();

	/// <summary>
	/// Gets or sets the database name.
	/// </summary>
	/// <value>Defaults to "excalibur".</value>
	[Required]
	public string DatabaseName { get; set; } = "excalibur";

	/// <summary>
	/// Gets or sets the container name for sagas.
	/// </summary>
	/// <value>Defaults to "sagas".</value>
	[Required]
	public string ContainerName { get; set; } = "sagas";

	/// <summary>
	/// Gets or sets the partition key path.
	/// </summary>
	/// <remarks>
	/// Uses sagaType as partition key for efficient queries within saga type boundaries.
	/// </remarks>
	/// <value>Defaults to "/sagaType".</value>
	[Required]
	public string PartitionKeyPath { get; set; } = "/sagaType";

	/// <summary>
	/// Gets or sets a value indicating whether to create the container if it doesn't exist.
	/// </summary>
	/// <value>Defaults to <see langword="true"/>.</value>
	public bool CreateContainerIfNotExists { get; set; } = true;

	/// <summary>
	/// Gets or sets the throughput for the container when created.
	/// </summary>
	/// <value>Defaults to 400 RU/s.</value>
	[Range(1, int.MaxValue)]
	public int ContainerThroughput { get; set; } = 400;

	/// <summary>
	/// Gets or sets the default time to live for sagas in seconds.
	/// </summary>
	/// <remarks>
	/// Set to -1 for no expiration (default). Set to a positive value to enable automatic cleanup
	/// of completed sagas. Per-document TTL can be set for individual documents.
	/// </remarks>
	/// <value>Defaults to -1 (no expiration).</value>
	public int DefaultTtlSeconds { get; set; } = -1;

	/// <summary>
	/// Gets or sets the container, in <see cref="DatabaseName"/>, that holds the durable timeout store's saga scopes.
	/// </summary>
	/// <value>The timeout container name. Defaults to "saga_timeout_scopes"; its partition key path is <c>/id</c>.</value>
	[Required]
	public string TimeoutContainerName { get; set; } = "saga_timeout_scopes";

	/// <summary>
	/// Gets or sets how long a claimed timeout stays leased to its processor before another may claim it.
	/// </summary>
	/// <value>The lease in seconds, judged on the Cosmos DB service clock. Defaults to 120.</value>
	/// <remarks>
	/// Hosted delivery renews each timeout's lease immediately before delivering it, so the lease only has to
	/// cover one delivery. A delivery that outlasts it can be delivered a second time by another processor.
	/// </remarks>
	[Range(1, int.MaxValue)]
	public int TimeoutLeaseSeconds { get; set; } = 120;

	/// <summary>
	/// Validates the options and throws if invalid.
	/// </summary>
	/// <exception cref="InvalidOperationException">Thrown when required options are missing.</exception>
	public void Validate()
	{
		Client.Validate();

		if (string.IsNullOrWhiteSpace(DatabaseName))
		{
			throw new InvalidOperationException("Database name is required.");
		}

		if (string.IsNullOrWhiteSpace(ContainerName))
		{
			throw new InvalidOperationException("Container name is required.");
		}
	}
}
