// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Data.CloudNative;

using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Excalibur.Outbox;
using Excalibur.Outbox.CosmosDb;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring Cosmos DB outbox stores on <see cref="IOutboxBuilder"/>.
/// </summary>
public static class OutboxBuilderCosmosDbExtensions
{
	/// <summary>
	/// Configures the outbox builder to use Azure Cosmos DB for outbox storage.
	/// </summary>
	/// <param name="builder">The outbox builder.</param>
	/// <param name="configure">Configuration action for the CosmosDb outbox builder.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="builder"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddOutbox(outbox =&gt;
	/// {
	///     outbox.UseCosmosDb(cosmos =&gt;
	///     {
	///         cosmos.ConnectionString(connectionString)
	///               .DatabaseName("myapp")
	///               .ContainerName("outbox");
	///     });
	/// }));
	/// </code>
	/// </example>
	public static IOutboxBuilder UseCosmosDb(
		this IOutboxBuilder builder,
		Action<ICosmosDbOutboxBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		var options = new CosmosDbOutboxOptions();
		var cosmosBuilder = new CosmosDbOutboxBuilder(options);
		configure(cosmosBuilder);

		var hasBuilderConnection = cosmosBuilder.ClientInstance is not null
			|| cosmosBuilder.ClientFactoryFunc is not null;

		RegisterOptionsAndServices(builder, cosmosBuilder, options, hasBuilderConnection);

		return builder;
	}

	private static void RegisterOptionsAndServices(
		IOutboxBuilder builder,
		CosmosDbOutboxBuilder cosmosBuilder,
		CosmosDbOutboxOptions options,
		bool hasBuilderConnection)
	{
		// Register store-specific options from builder state
		_ = builder.Services.Configure<CosmosDbOutboxOptions>(opt =>
		{
			opt.DatabaseName = options.DatabaseName;
			opt.ContainerName = options.ContainerName;
		});

		// Register BindConfiguration if set
		if (cosmosBuilder.BindConfigurationPath is not null)
		{
			builder.Services.AddOptions<CosmosDbOutboxOptions>()
				.BindConfiguration(cosmosBuilder.BindConfigurationPath)
				.ValidateOnStart();
		}

		// Register ValidateOnStart
		builder.Services.AddOptions<CosmosDbOutboxOptions>().ValidateOnStart();

		// Register validator
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<CosmosDbOutboxOptions>, CosmosDbOutboxOptionsValidator>());

		// Register CosmosClient based on connection path
		if (hasBuilderConnection)
		{
			RegisterBuilderManagedClient(builder.Services, cosmosBuilder, options);
		}
		else if (cosmosBuilder.EndpointValue is not null)
		{
			var endpoint = cosmosBuilder.EndpointValue;
			var authKey = cosmosBuilder.AuthKeyValue!;
			builder.Services.TryAddSingleton(_ => new CosmosClient(endpoint, authKey, new CosmosClientOptions { UseSystemTextJsonSerializerWithOptions = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase } }));

			// Map to options so the store can create its own client
			var endpointCapture = endpoint;
			var authKeyCapture = authKey;
			_ = builder.Services.Configure<CosmosDbOutboxOptions>(opt =>
			{
				opt.Connection.AccountEndpoint = endpointCapture;
				opt.Connection.AccountKey = authKeyCapture;
			});
		}
		else if (cosmosBuilder.ConnectionStringValue is not null)
		{
			var connStr = cosmosBuilder.ConnectionStringValue;
			builder.Services.TryAddSingleton(_ => new CosmosClient(connStr, new CosmosClientOptions { UseSystemTextJsonSerializerWithOptions = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase } }));

			// Map to options so the store can create its own client
			_ = builder.Services.Configure<CosmosDbOutboxOptions>(opt =>
			{
				opt.Connection.ConnectionString = connStr;
			});
		}

		// Register store services. AddTenantAwareStore emits the
		// ITenantPartitionedCapability<ICloudNativeOutboxStore> marker as part of THIS registration, so the
		// marker cannot exist without the store it attests. It is the partitioned seam and not the scoped one
		// because this store reads no ambient tenant on any path: it persists the tenant on the document it
		// writes and hands that value back when the change feed reads it, so the owning tenant is
		// re-established from the row. That seam takes no ITenantContext, so there is no dependency here to be
		// handed to the factory and silently discarded.
		//
		// Without this the contract is not merely unattested, it is INVISIBLE: this provider registers no
		// IOutboxStore at all, so the outbox gate keyed on that contract never fires, and a host selecting
		// row-discriminator multi-tenancy starts cleanly with an outbox nothing confines. An ungated store is
		// silent where a refused one is loud.
		builder.Services.AddTenantAwareStore<ICloudNativeOutboxStore, CosmosDbOutboxStore>(
			static sp => ActivatorUtilities.CreateInstance<CosmosDbOutboxStore>(sp));
		builder.Services.TryAddSingleton<ICloudNativeOutboxStore>(sp => sp.GetRequiredService<CosmosDbOutboxStore>());

		// DECLARED AT THE SAME SEAM THAT REGISTERS THE STORE, and inseparably from it. Cosmos DB implements
		// the change-feed PEER contract rather than IOutboxStore, so the staging validator -- which lives
		// in a layer that cannot reference this one -- has no type to resolve. Without this declaration a
		// correctly configured host calling UseOutbox() was refused startup and told to call
		// AddSqlServerOutbox(), advice that is wrong for it.
		//
		// The declaration cannot be made without a store beside it: its interface member is internal to
		// the abstractions assembly, so a cloned bare marker does not compile.
		_ = builder.Services.DeclareOutboxStagingCapability();

		// Change-feed durability default + non-durable startup warning, shared with the Cosmos data provider.
		// Registering here means an outbox-only consumer (no AddExcaliburCosmosDb) still gets the default
		// checkpoint store and is warned when continuation is non-durable, instead of silently replaying from
		// the start position on every restart.
		_ = builder.Services.AddCosmosDbChangeFeedDurabilityDefaults();
	}

	private static void RegisterBuilderManagedClient(
		IServiceCollection services,
		CosmosDbOutboxBuilder cosmosBuilder,
		CosmosDbOutboxOptions options)
	{
		// Set sentinel so the store's options validation passes
		const string sentinel =
			"AccountEndpoint=https://builder-managed.documents.azure.com:443/;AccountKey=YnVpbGRlci1tYW5hZ2VkLWtleQ==;";

		options.Connection.ConnectionString = sentinel;

		_ = services.Configure<CosmosDbOutboxOptions>(opt =>
		{
			opt.Connection.ConnectionString = sentinel;
		});

		if (cosmosBuilder.ClientInstance is not null)
		{
			var client = cosmosBuilder.ClientInstance;
			services.TryAddSingleton(client);
		}
		else if (cosmosBuilder.ClientFactoryFunc is not null)
		{
			var factory = cosmosBuilder.ClientFactoryFunc;
			services.TryAddSingleton(factory);
		}
	}
}
