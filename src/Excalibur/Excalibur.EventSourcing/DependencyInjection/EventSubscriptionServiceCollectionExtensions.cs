// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers scoped live event subscriptions.</summary>
public static class EventSubscriptionServiceCollectionExtensions
{
    /// <summary>Registers a scoped manager for the selected default event store.</summary>
    /// <param name="builder">The event sourcing builder.</param>
    /// <returns>The builder for fluent configuration.</returns>
    /// <remarks>
    /// Resolves the final outer event store registered with the <c>default</c> key, the event serializer,
    /// logger factory and governing tenant context from the consuming scope. These dependencies must
    /// already be configured when the manager is resolved. Dispose the scope asynchronously to join
    /// its subscriptions before releasing their dependencies. Subscription setup requires the selected
    /// store to expose <see cref="IEventStoreStreamReader"/>. Repeated calls preserve an existing manager registration.
    /// </remarks>
    public static IEventSourcingBuilder AddSubscriptions(this IEventSourcingBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.TryAddScoped<IEventSubscriptionManager>(static services => new EventSubscriptionManager(
            services.GetRequiredKeyedService<IEventStore>("default"),
            services.GetRequiredService<IEventSerializer>(),
            services.GetRequiredService<ILoggerFactory>(),
            services.GetRequiredService<ITenantContext>(),
            StoredEventResolver.ReplayPipeline(services)));
        return builder;
    }
}
