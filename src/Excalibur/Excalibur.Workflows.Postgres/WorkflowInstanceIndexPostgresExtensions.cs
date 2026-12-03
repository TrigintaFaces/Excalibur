// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Workflows;
using Excalibur.Workflows.Postgres;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registration extensions for the PostgreSQL durable workflow instance index.
/// </summary>
public static class WorkflowInstanceIndexPostgresExtensions
{
    /// <summary>
    /// Wires the durable PostgreSQL <see cref="IWorkflowInstanceIndex"/>, replacing the in-process default so
    /// waiting instances are resumed after a restart and by any node.
    /// </summary>
    /// <remarks>
    /// Provision <c>Scripts/001_CreateWorkflowInstanceIndexSchema.sql</c> before the first workflow starts;
    /// the index never creates its table.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the connection string and table.</param>
    /// <returns>The same service collection, for chaining.</returns>
    public static IServiceCollection AddPostgresWorkflowInstanceIndex(
        this IServiceCollection services,
        Action<PostgresWorkflowInstanceIndexOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        _ = services.AddOptions<PostgresWorkflowInstanceIndexOptions>()
            .Configure(configure)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<
            IValidateOptions<PostgresWorkflowInstanceIndexOptions>, PostgresWorkflowInstanceIndexOptionsValidator>());

        // A plain Add, so it replaces the in-process index AddWorkflows registers with TryAdd, in either order.
        services.RemoveAll<IWorkflowInstanceIndex>();
        services.RemoveAll<IWorkflowStoreAdmin>();
        services.AddSingleton<PostgresWorkflowInstanceIndex>();
        services.AddSingleton<IWorkflowInstanceIndex>(static sp => sp.GetRequiredService<PostgresWorkflowInstanceIndex>());
        services.AddSingleton<IWorkflowStoreAdmin>(static sp => sp.GetRequiredService<PostgresWorkflowInstanceIndex>());
        return services;
    }
}
