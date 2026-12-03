// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Amazon.DynamoDBv2;

using Excalibur.Data.CloudNative;
using Excalibur.Outbox;
using Excalibur.Outbox.DynamoDb;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring DynamoDB outbox stores on <see cref="IOutboxBuilder"/>.
/// </summary>
public static class OutboxBuilderDynamoDbExtensions
{
	/// <summary>
	/// Configures the outbox builder to use AWS DynamoDB for outbox storage.
	/// </summary>
	/// <param name="builder">The outbox builder.</param>
	/// <param name="configure">Configuration action for the DynamoDB outbox builder.</param>
	/// <returns>The builder for fluent chaining.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="builder"/> or <paramref name="configure"/> is null.
	/// </exception>
	/// <example>
	/// <code>
	/// services.AddExcalibur(x => x.AddOutbox(outbox =&gt;
	/// {
	///     outbox.UseDynamoDb(dynamo =&gt;
	///     {
	///         dynamo.ServiceUrl("http://localhost:8000")
	///               .TableName("outbox");
	///     });
	/// }));
	/// </code>
	/// </example>
	public static IOutboxBuilder UseDynamoDb(
		this IOutboxBuilder builder,
		Action<IDynamoDBOutboxBuilder> configure)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(configure);

		var dynamoBuilder = new DynamoDBOutboxBuilder();
		configure(dynamoBuilder);

		var hasBuilderClient = dynamoBuilder.ClientInstance is not null
			|| dynamoBuilder.ClientFactoryFunc is not null;

		RegisterOptionsAndServices(builder, dynamoBuilder, hasBuilderClient);

		return builder;
	}

	private static void RegisterOptionsAndServices(
		IOutboxBuilder builder,
		DynamoDBOutboxBuilder dynamoBuilder,
		bool hasBuilderClient)
	{
		// Register store-specific options from builder state
		_ = builder.Services.Configure<DynamoDbOutboxOptions>(opt =>
		{
			if (dynamoBuilder.TableNameValue is not null)
			{
				opt.TableName = dynamoBuilder.TableNameValue;
			}

			if (dynamoBuilder.ServiceUrlValue is not null)
			{
				opt.Connection.ServiceUrl = dynamoBuilder.ServiceUrlValue;
			}

			if (dynamoBuilder.RegionValue is not null)
			{
				opt.Connection.Region = dynamoBuilder.RegionValue.SystemName;
			}
		});

		// Register BindConfiguration if set
		if (dynamoBuilder.BindConfigurationPath is not null)
		{
			builder.Services.AddOptions<DynamoDbOutboxOptions>()
				.BindConfiguration(dynamoBuilder.BindConfigurationPath)
				.ValidateOnStart();
		}

		// Register ValidateOnStart
		builder.Services.AddOptions<DynamoDbOutboxOptions>().ValidateOnStart();

		// Register validator
		builder.Services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<DynamoDbOutboxOptions>, DynamoDbOutboxOptionsValidator>());

		// Register IAmazonDynamoDB based on connection path
		if (hasBuilderClient)
		{
			RegisterBuilderManagedClient(builder.Services, dynamoBuilder);
		}
		else if (dynamoBuilder.ServiceUrlValue is not null)
		{
			var serviceUrl = dynamoBuilder.ServiceUrlValue;
			builder.Services.TryAddSingleton<IAmazonDynamoDB>(_ =>
				new AmazonDynamoDBClient(new AmazonDynamoDBConfig { ServiceURL = serviceUrl }));
		}
		else if (dynamoBuilder.RegionValue is not null)
		{
			var region = dynamoBuilder.RegionValue;
			builder.Services.TryAddSingleton<IAmazonDynamoDB>(_ =>
				new AmazonDynamoDBClient(region));
		}

		// Register store services. AddTenantAwareStore emits the
		// ITenantPartitionedCapability<ICloudNativeOutboxStore> marker as part of THIS registration, so the
		// marker cannot exist without the store it attests. It is the partitioned seam and not the scoped one
		// because this store reads no ambient tenant on any path: it persists the tenant on the item it
		// writes and hands that value back when the stream reads it, so the owning tenant is
		// re-established from the row. That seam takes no ITenantContext, so there is no dependency here to be
		// handed to the factory and silently discarded.
		//
		// Without this the contract is not merely unattested, it is INVISIBLE: this provider registers no
		// IOutboxStore at all, so the outbox gate keyed on that contract never fires, and a host selecting
		// row-discriminator multi-tenancy starts cleanly with an outbox nothing confines. An ungated store is
		// silent where a refused one is loud.
		builder.Services.AddTenantAwareStore<ICloudNativeOutboxStore, DynamoDbOutboxStore>(
			static sp => ActivatorUtilities.CreateInstance<DynamoDbOutboxStore>(sp));
		builder.Services.TryAddSingleton<ICloudNativeOutboxStore>(sp => sp.GetRequiredService<DynamoDbOutboxStore>());

		// DECLARED AT THE SAME SEAM THAT REGISTERS THE STORE, and inseparably from it. DynamoDB implements
		// the change-feed PEER contract rather than IOutboxStore, so the staging validator -- which lives
		// in a layer that cannot reference this one -- has no type to resolve. Without this declaration a
		// correctly configured host calling UseOutbox() was refused startup and told to call
		// AddSqlServerOutbox(), advice that is wrong for it.
		//
		// The declaration cannot be made without a store beside it: its interface member is internal to
		// the abstractions assembly, so a cloned bare marker does not compile.
		_ = builder.Services.DeclareOutboxStagingCapability();
	}

	private static void RegisterBuilderManagedClient(
		IServiceCollection services,
		DynamoDBOutboxBuilder dynamoBuilder)
	{
		if (dynamoBuilder.ClientInstance is not null)
		{
			var client = dynamoBuilder.ClientInstance;
			services.TryAddSingleton(client);
		}
		else if (dynamoBuilder.ClientFactoryFunc is not null)
		{
			var factory = dynamoBuilder.ClientFactoryFunc;
			services.TryAddSingleton(factory);
		}
	}
}
