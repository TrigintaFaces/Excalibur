// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Workflows;
using Excalibur.Workflows.MongoDB;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registration extensions for the MongoDB durable workflow instance index.
/// </summary>
public static class WorkflowInstanceIndexMongoDbExtensions
{
    /// <summary>
    /// Wires the durable MongoDB <see cref="IWorkflowInstanceIndex"/>, replacing the in-process default so
    /// waiting instances are resumed after a restart and by any node.
    /// </summary>
    /// <remarks>
    /// The collection and its due-entry index are created on first use. MongoDB 4.2 or later is required:
    /// every claim and release compares against the server's clock through <c>$$NOW</c>.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the connection string, database and collection.</param>
    /// <returns>The same service collection, for chaining.</returns>
    public static IServiceCollection AddMongoDbWorkflowInstanceIndex(
        this IServiceCollection services,
        Action<MongoDbWorkflowInstanceIndexOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        _ = services.AddOptions<MongoDbWorkflowInstanceIndexOptions>()
            .Configure(configure)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<
            IValidateOptions<MongoDbWorkflowInstanceIndexOptions>, MongoDbWorkflowInstanceIndexOptionsValidator>());

        // A plain Add, so it replaces the in-process index AddWorkflows registers with TryAdd, in either order.
        services.RemoveAll<IWorkflowInstanceIndex>();
        services.RemoveAll<IWorkflowStoreAdmin>();
        services.AddSingleton<MongoDbWorkflowInstanceIndex>();
        services.AddSingleton<IWorkflowInstanceIndex>(static sp => sp.GetRequiredService<MongoDbWorkflowInstanceIndex>());
        services.AddSingleton<IWorkflowStoreAdmin>(static sp => sp.GetRequiredService<MongoDbWorkflowInstanceIndex>());
        return services;
    }
}
