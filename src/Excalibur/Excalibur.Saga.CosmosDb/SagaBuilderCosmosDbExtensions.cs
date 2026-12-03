// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;

using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Excalibur.Saga;
using Excalibur.Saga.CosmosDb;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring Cosmos DB saga stores on <see cref="ISagaBuilder"/>.
/// </summary>
public static class SagaBuilderCosmosDbExtensions
{
	/// <summary>
	/// Configures the saga builder to use Azure Cosmos DB for saga state storage.
	/// </summary>
	/// <param name="builder">The saga builder.</param>
	/// <param name="configure">Configuration action for the CosmosDb saga builder.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="builder"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddSagas(saga =&gt;
	/// {
	///     saga.UseCosmosDb(cosmos =&gt;
	///     {
	///         cosmos.ConnectionString(connectionString)
	///               .DatabaseName("myapp")
	///               .ContainerName("sagas");
	///     });
	/// }));
	/// </code>
	/// </example>
	public static ISagaBuilder UseCosmosDb(
		this ISagaBuilder builder,
		Action<ICosmosDbSagaBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		var options = new CosmosDbSagaOptions();
		var cosmosBuilder = new CosmosDbSagaBuilder(options);
		configure(cosmosBuilder);

		var hasBuilderConnection = cosmosBuilder.ClientInstance is not null
			|| cosmosBuilder.ClientFactoryFunc is not null;

		RegisterOptionsAndServices(builder, cosmosBuilder, options, hasBuilderConnection);

		return builder;
	}

	private static void RegisterOptionsAndServices(
		ISagaBuilder builder,
		CosmosDbSagaBuilder cosmosBuilder,
		CosmosDbSagaOptions options,
		bool hasBuilderConnection)
	{
		// Register store-specific options from builder state.
		//
		// The connection travels with the database and container names. It is not enough to hand it to the
		// CosmosClient registered below: the store's options are validated independently, and a connection
		// that exists only inside a client registration leaves those options describing no account at all.
		// Because the builder's connection verbs are mutually exclusive, at most one of these is non-null,
		// and the client-instance path leaves both null and supplies its own value afterwards.
		_ = builder.Services.Configure<CosmosDbSagaOptions>(opt =>
		{
			opt.DatabaseName = options.DatabaseName;
			opt.ContainerName = options.ContainerName;

			if (cosmosBuilder.ConnectionStringValue is not null)
			{
				opt.Client.ConnectionString = cosmosBuilder.ConnectionStringValue;
			}
			else if (cosmosBuilder.EndpointValue is not null)
			{
				opt.Client.AccountEndpoint = cosmosBuilder.EndpointValue;
				opt.Client.AccountKey = cosmosBuilder.AuthKeyValue;
			}
		});

		// Register BindConfiguration if set
		if (cosmosBuilder.BindConfigurationPath is not null)
		{
			builder.Services.AddOptions<CosmosDbSagaOptions>()
				.BindConfiguration(cosmosBuilder.BindConfigurationPath)
				.ValidateOnStart();
		}

		// Register ValidateOnStart
		builder.Services.AddOptions<CosmosDbSagaOptions>().ValidateOnStart();

		// Register validator
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<CosmosDbSagaOptions>, CosmosDbSagaOptionsValidator>());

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
		}
		else if (cosmosBuilder.ConnectionStringValue is not null)
		{
			var connStr = cosmosBuilder.ConnectionStringValue;
			builder.Services.TryAddSingleton(_ => new CosmosClient(connStr, new CosmosClientOptions { UseSystemTextJsonSerializerWithOptions = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase } }));
		}

		// Register store services
		_ = builder.Services.AddDefaultTenantContext();
		// AddTenantAwareStore emits ITenantScopingCapability<ISagaStore> as part of THIS registration, so
		// the attestation cannot exist without the store it describes. This store's constructor declares an
		// ITenantContext, so the seam resolves it fail-closed before the factory runs and emits the ambient-
		// scoped marker. Without it, row-discriminator multi-tenancy refuses every host that reaches the
		// store through THIS path, while the sibling entry point in the same package looks done.
		_ = builder.Services.AddTenantAwareStore<ISagaStore, CosmosDbSagaStore>();
		builder.Services.AddKeyedSingleton<ISagaStore>("cosmosdb", (sp, _) => sp.GetRequiredService<CosmosDbSagaStore>());
		builder.Services.TryAddKeyedSingleton<ISagaStore>("default", (sp, _) =>
			sp.GetRequiredKeyedService<ISagaStore>("cosmosdb"));

		// The durable timeout store shares the registered CosmosClient. Registered before WithTimeouts() can add
		// the in-memory default, so timeouts survive a restart alongside the saga state waiting for them.
		builder.Services.TryAddSingleton(sp => Excalibur.Saga.Storage.Durable.DurableSagaTimeoutStore.WithHostServices(new CosmosDbSagaTimeoutStore(
			sp.GetRequiredService<CosmosClient>(),
			sp.GetRequiredService<IOptions<CosmosDbSagaOptions>>().Value,
			sp.GetRequiredService<ITenantContext>()), sp));
		builder.Services.TryAddSingleton<ISagaTimeoutStore>(sp => sp.GetRequiredService<CosmosDbSagaTimeoutStore>());
	}

	private static void RegisterBuilderManagedClient(
		IServiceCollection services,
		CosmosDbSagaBuilder cosmosBuilder,
		CosmosDbSagaOptions options)
	{
		// Set sentinel so the store's options validation passes
		options.Client.ConnectionString =
			"AccountEndpoint=https://builder-managed.documents.azure.com:443/;AccountKey=YnVpbGRlci1tYW5hZ2VkLWtleQ==;";

		_ = services.Configure<CosmosDbSagaOptions>(opt =>
		{
			opt.Client.ConnectionString = options.Client.ConnectionString;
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
