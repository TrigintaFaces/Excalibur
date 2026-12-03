// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.ComponentModel.DataAnnotations;

using Amazon;

using Excalibur.Data.DynamoDb;

namespace Excalibur.Saga.DynamoDb;

/// <summary>
/// Configuration options for the DynamoDB saga store.
/// </summary>
public sealed class DynamoDbSagaOptions
{
	/// <summary>
	/// Gets or sets the connection and credential options for DynamoDB.
	/// </summary>
	/// <value>Connection options including service URL, region, and credentials.</value>
	public DynamoDbConnectionOptions Connection { get; set; } = new();

	/// <summary>
	/// Gets or sets the table name for sagas.
	/// </summary>
	/// <value>Defaults to "sagas".</value>
	[Required]
	public string TableName { get; set; } = "sagas";

	/// <summary>
	/// Gets or sets the maximum retry attempts for DynamoDB operations.
	/// </summary>
	/// <value>Defaults to 3.</value>
	[Range(1, int.MaxValue)]
	public int MaxRetryAttempts { get; set; } = 3;

	/// <summary>
	/// Gets or sets the timeout in seconds for DynamoDB operations.
	/// </summary>
	/// <value>Defaults to 30 seconds.</value>
	[Range(1, int.MaxValue)]
	public int TimeoutInSeconds { get; set; } = 30;

	/// <summary>
	/// Gets or sets a value indicating whether to use consistent reads.
	/// </summary>
	/// <value>Defaults to <see langword="true"/>.</value>
	public bool UseConsistentReads { get; set; } = true;

	/// <summary>
	/// Gets or sets the default TTL in seconds for sagas.
	/// </summary>
	/// <remarks>
	/// Set to 0 for no expiration. When set, completed sagas will be automatically
	/// deleted by DynamoDB after the specified time.
	/// Requires TTL to be enabled on the DynamoDB table with the "ttl" attribute.
	/// </remarks>
	/// <value>Defaults to 0 (no TTL).</value>
	[Range(0, int.MaxValue)]
	public int DefaultTtlSeconds { get; set; }

	/// <summary>
	/// Gets or sets the name of the TTL attribute on the table.
	/// </summary>
	/// <value>Defaults to "ttl".</value>
	[Required]
	public string TtlAttributeName { get; set; } = "ttl";

	/// <summary>
	/// Gets or sets a value indicating whether to create the table if it doesn't exist.
	/// </summary>
	/// <value>Defaults to <see langword="true"/>.</value>
	public bool CreateTableIfNotExists { get; set; } = true;

	/// <summary>
	/// Gets or sets the table that holds the durable timeout store's saga scopes.
	/// </summary>
	/// <value>The timeout table name. Defaults to "saga_timeout_scopes".</value>
	[Required]
	public string TimeoutTableName { get; set; } = "saga_timeout_scopes";

	/// <summary>
	/// Gets or sets how long a claimed timeout stays leased to its processor before another may claim it.
	/// </summary>
	/// <value>The lease in seconds. Defaults to 120.</value>
	/// <remarks>
	/// DynamoDB offers no server clock, so leases are judged on each host's clock: a host whose clock runs
	/// ahead of the claimer's by <c>d</c> sees the lease end <c>d</c> early. Keep host clock skew well below
	/// this value. Hosted delivery renews each timeout's lease immediately before delivering it.
	/// </remarks>
	[Range(1, int.MaxValue)]
	public int TimeoutLeaseSeconds { get; set; } = 120;

	/// <summary>
	/// Gets the AWS region endpoint.
	/// </summary>
	/// <returns>The AWS region endpoint, or null if not configured.</returns>
	public RegionEndpoint? GetRegionEndpoint() =>
		string.IsNullOrWhiteSpace(Connection.Region) ? null : RegionEndpoint.GetBySystemName(Connection.Region);

	/// <summary>
	/// Validates the options and throws if invalid.
	/// </summary>
	/// <exception cref="InvalidOperationException">Thrown when required options are missing.</exception>
	public void Validate()
	{
		var hasLocalConfig = !string.IsNullOrWhiteSpace(Connection.ServiceUrl);
		var hasAwsConfig = !string.IsNullOrWhiteSpace(Connection.Region);

		if (!hasLocalConfig && !hasAwsConfig)
		{
			throw new InvalidOperationException(
				"Either Connection.ServiceUrl (for local development) or Connection.Region (for AWS) must be provided.");
		}

		if (string.IsNullOrWhiteSpace(TableName))
		{
			throw new InvalidOperationException("TableName is required.");
		}
	}
}
