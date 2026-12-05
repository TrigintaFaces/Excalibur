// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.ComponentModel.DataAnnotations;

namespace Excalibur.Data.CosmosDb;

/// <summary>
/// Resilience and performance configuration for Cosmos DB client.
/// </summary>
/// <remarks>
/// <para>
/// Follows the <c>CosmosClientOptions</c> pattern of separating retry and timeout settings
/// from core connection configuration.
/// </para>
/// </remarks>
public sealed class CosmosDbClientResilienceOptions
{
	/// <summary>
	/// Gets or sets the maximum retry attempts for <b>rate-limited</b> requests — those the service
	/// rejects with HTTP 429.
	/// </summary>
	/// <remarks>
	/// This bounds rate-limit retries ONLY. It does not bound retries of a connection failure, a
	/// timeout, or any other transient fault: those are governed by the Cosmos client's own endpoint
	/// retry behaviour, which this option cannot reach. Setting it to <c>0</c> therefore does not make
	/// an unreachable endpoint fail fast, and an operation against one can outlast any value set here.
	/// Bound such an operation with a deadline on the <see cref="System.Threading.CancellationToken"/>
	/// you pass to the call: every operation on these stores accepts one, and no setting on this type
	/// can substitute for it.
	/// </remarks>
	/// <value>Defaults to 9.</value>
	[Range(0, int.MaxValue)]
	public int MaxRetryAttempts { get; set; } = 9;

	/// <summary>
	/// Gets or sets the maximum cumulative wait, in seconds, spent retrying <b>rate-limited</b>
	/// requests.
	/// </summary>
	/// <remarks>
	/// Scoped exactly as <see cref="MaxRetryAttempts"/> is: it is not an overall budget for an
	/// operation, and it does not bound a retry of any fault other than a rate-limit rejection.
	/// </remarks>
	/// <value>Defaults to 30 seconds.</value>
	[Range(1, int.MaxValue)]
	public int MaxRetryWaitTimeInSeconds { get; set; } = 30;

	/// <summary>
	/// Gets or sets the request timeout in seconds.
	/// </summary>
	/// <value>Defaults to 30 seconds.</value>
	[Range(1, int.MaxValue)]
	public int RequestTimeoutInSeconds { get; set; } = 30;

	/// <summary>
	/// Gets or sets a value indicating whether to enable content response on write operations.
	/// </summary>
	/// <remarks>
	/// Setting this to false reduces RU consumption for write operations.
	/// </remarks>
	/// <value>Defaults to <see langword="false"/>.</value>
	public bool EnableContentResponseOnWrite { get; set; }
}
