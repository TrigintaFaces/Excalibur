// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Workflows;
using Excalibur.Workflows.SqlServer;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registration extensions for the SQL Server durable workflow instance index.
/// </summary>
public static class WorkflowInstanceIndexSqlServerExtensions
{
    /// <summary>
    /// Wires the durable SQL Server <see cref="IWorkflowInstanceIndex"/>, replacing the in-process default so
    /// waiting instances are resumed after a restart and by any node.
    /// </summary>
    /// <remarks>
    /// Provision <c>Scripts/002_CreateWorkflowInstanceIndexSchema.sql</c> before the first workflow starts;
    /// the index never creates its table.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the connection string and table.</param>
    /// <returns>The same service collection, for chaining.</returns>
    public static IServiceCollection AddSqlServerWorkflowInstanceIndex(
        this IServiceCollection services,
        Action<SqlServerWorkflowInstanceIndexOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        _ = services.AddOptions<SqlServerWorkflowInstanceIndexOptions>()
            .Configure(configure)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<
            IValidateOptions<SqlServerWorkflowInstanceIndexOptions>, SqlServerWorkflowInstanceIndexOptionsValidator>());

        // A plain Add, so it replaces the in-process index AddWorkflows registers with TryAdd, in either order.
        services.RemoveAll<IWorkflowInstanceIndex>();
        services.RemoveAll<IWorkflowStoreAdmin>();
        services.AddSingleton<SqlServerWorkflowInstanceIndex>();
        services.AddSingleton<IWorkflowInstanceIndex>(static sp => sp.GetRequiredService<SqlServerWorkflowInstanceIndex>());
        services.AddSingleton<IWorkflowStoreAdmin>(static sp => sp.GetRequiredService<SqlServerWorkflowInstanceIndex>());
        return services;
    }
}
