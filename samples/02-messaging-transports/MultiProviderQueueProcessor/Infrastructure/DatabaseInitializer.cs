// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// Database Initialization Helper

using Elastic.Clients.Elasticsearch;

namespace MultiProviderQueueProcessor.Infrastructure;

/// <summary>
/// Extension methods for database initialization.
/// </summary>
public static class DatabaseInitializer
{
	/// <summary>
	/// Reports required SQL provisioning and initializes Elasticsearch indices (development only).
	/// </summary>
	public static async Task InitializeDatabaseAsync(this IServiceProvider services)
	{
		var logger = services.GetRequiredService<ILogger<Program>>();

		// SQL schemas must already exist; startup does not provision or migrate them.
		LogSqlServerProvisioningInstructions(logger);

		// Initialize ElasticSearch indices
		await InitializeElasticSearchAsync(services, logger);
	}

	private static void LogSqlServerProvisioningInstructions(ILogger logger)
	{
		logger.LogInformation(
			"SQL Server schema must be provisioned before processing messages. " +
			"Run this sample's sql/create-schema.sql with SQLCMD from the canonical provider Scripts directory; " +
			"see README.md for commands. Startup does not create or upgrade SQL tables.");
	}

	private static async Task InitializeElasticSearchAsync(IServiceProvider services, ILogger logger)
	{
		try
		{
			var client = services.GetService<ElasticsearchClient>();
			if (client == null)
			{
				logger.LogWarning("ElasticSearch client not configured, skipping index initialization");
				return;
			}

			// Check if orders index exists
			var existsResponse = await client.Indices.ExistsAsync("orders");

			if (!existsResponse.Exists)
			{
				logger.LogInformation("Creating 'orders' ElasticSearch index");

				// Create index with basic mappings
				// Note: In production, configure nested object mappings for Items
				var createResponse = await client.Indices.CreateAsync("orders", c => c
					.Mappings(m => m
						.Properties<Projections.OrderProjection>(p => p
							.Keyword(k => k!.CustomerId!)
							.Keyword(k => k!.Status!)
							.Keyword(k => k!.Currency!)
							.Keyword(k => k!.TrackingNumber!)
							.Keyword(k => k!.Carrier!)
							.Text(t => t!.CancellationReason!)
							.Date(d => d!.CreatedAt)
							.Date(d => d!.ShippedAt)
							.Date(d => d!.CancelledAt)
							.Date(d => d!.LastModified))));

				if (!createResponse.IsValidResponse)
				{
					logger.LogError("Failed to create orders index: {Error}", createResponse.DebugInformation);
				}
				else
				{
					logger.LogInformation("Created 'orders' ElasticSearch index");
				}
			}
			else
			{
				logger.LogDebug("'orders' ElasticSearch index already exists");
			}
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex, "ElasticSearch initialization failed (service may not be running)");
		}
	}
}
