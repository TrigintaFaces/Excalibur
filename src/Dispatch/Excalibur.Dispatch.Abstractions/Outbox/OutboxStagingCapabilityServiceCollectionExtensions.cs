// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Outbox;

using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Lets an outbox provider declare that it registered a store able to stage messages.
/// </summary>
public static class OutboxStagingCapabilityServiceCollectionExtensions
{
    /// <summary>
    /// Declares that this host has an outbox store able to stage messages.
    /// </summary>
    /// <param name="services">The service collection the store was registered into.</param>
    /// <returns>The same collection, for chaining.</returns>
    /// <remarks>
    /// <para>
    /// Call this at the SAME seam that registers the store, on the same collection. A provider whose
    /// store implements <see cref="Excalibur.Dispatch.IOutboxStore"/> need not call it -- that contract resolves and the
    /// staging validator can see it directly. A provider implementing the change-feed peer contract
    /// instead must, because no <see cref="Excalibur.Dispatch.IOutboxStore"/> exists for the validator to find and the
    /// layer it lives in cannot reference the peer contract to check for it.
    /// </para>
    /// <para>
    /// Without this, a correctly configured change-feed host was refused startup and told to call a SQL
    /// registration method -- advice that is wrong for it and would make its configuration worse if
    /// followed.
    /// </para>
    /// </remarks>
    public static IServiceCollection DeclareOutboxStagingCapability(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IOutboxStagingCapability, OutboxStagingCapabilityMarker>();
        return services;
    }
}

/// <summary>
/// The only implementation of <see cref="IOutboxStagingCapability"/>.
/// </summary>
/// <remarks>
/// Internal, and the interface's own member is internal too, so no assembly outside this one can
/// register a declaration beside a store that does not exist -- the clone fails to compile.
/// </remarks>
internal sealed class OutboxStagingCapabilityMarker : IOutboxStagingCapability
{
    void IOutboxStagingCapability.AssertDeclaredBesideAStore()
    {
        // Never invoked. The type-level unimplementability outside this assembly is the mechanism.
    }
}
