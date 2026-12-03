// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Data.DynamoDb.Snapshots;
using Excalibur.EventSourcing;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for configuring DynamoDB snapshot store services.
/// </summary>
public static class DynamoDbSnapshotStoreExtensions
{
	/// <summary>
	/// Adds DynamoDB snapshot store services to the service collection.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">Action to configure the snapshot store options.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <example>
	/// <code>
	/// services.AddDynamoDbSnapshotStore(options =>
	/// {
	///     options.Connection.Region = "us-east-1";
	///     options.TableName = "snapshots";
	/// });
	/// </code>
	/// </example>
	public static IServiceCollection AddDynamoDbSnapshotStore(
		this IServiceCollection services,
		Action<DynamoDbSnapshotStoreOptions> configure)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configure);

		_ = services.AddOptions<DynamoDbSnapshotStoreOptions>()
			.Configure(configure)
			.ValidateOnStart();

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<DynamoDbSnapshotStoreOptions>, DynamoDbSnapshotStoreOptionsValidator>());

		_ = services.AddDefaultTenantContext();

		// AddTenantAwareStore builds the store (injecting ITenantContext, since this store's constructors
		// declare one) AND emits the ITenantScopingCapability<ISnapshotStore> marker inseparably. A bare
		// AddSingleton here registered a store that honors the ambient tenant while attesting nothing, so
		// RowDiscriminator rejected a snapshot store that was in fact tenant-scoped.
		_ = services.AddTenantAwareStore<ISnapshotStore, DynamoDbSnapshotStore>();

		// The seam registers the store under its own concrete type, so the contract needs an alias to stay
		// resolvable, at the same singleton lifetime it had before.
		services.TryAddSingleton<ISnapshotStore>(sp => sp.GetRequiredService<DynamoDbSnapshotStore>());

		// The contract is also published under the provider key and as the keyed "default" store. The
		// event sourcing core reads the keyed "default" store and not the plain registration above: its
		// snapshot manager writes through it and its erasure contributor deletes through it. A store
		// published only as the plain contract is one neither of them can see, so the built-in manager
		// writes no snapshot and an erasure leaves a snapshot written by any other route at rest.
		services.TryAddKeyedSingleton<ISnapshotStore>("dynamodb", (sp, _) => sp.GetRequiredService<DynamoDbSnapshotStore>());
		services.TryAddKeyedSingleton<ISnapshotStore>("default", (sp, _) =>
			sp.GetRequiredKeyedService<ISnapshotStore>("dynamodb"));

		return services;
	}

}
