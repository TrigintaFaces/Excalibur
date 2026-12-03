// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Frozen;

namespace Excalibur.Workflows;

/// <summary>
/// A registered workflow: its name, definition version, body and input type. Registered as a DI singleton
/// and aggregated by <see cref="WorkflowRegistry"/>.
/// </summary>
/// <param name="Name">The workflow name.</param>
/// <param name="Version">The definition version. Versions start at 1.</param>
/// <param name="Body">The type-erased workflow body.</param>
/// <param name="InputType">The registered input type, which a resume reads the journaled input back as.</param>
internal sealed record WorkflowDescriptor(string Name, int Version, ErasedWorkflowBody Body, Type InputType);

/// <summary>
/// Resolves registered workflow definitions by (name, version) to their descriptors. Built once from the registered <see cref="WorkflowDescriptor"/> set at composition time as an
/// explicit static map — no reflection — so version resolution is native-AOT-safe.
/// </summary>
/// <remarks>
/// Multiple versions of the same workflow name may be registered simultaneously. A new instance binds the
/// latest registered version (<see cref="ResolveLatest"/>); an in-flight instance replays against the exact
/// version pinned in its journal (<see cref="Resolve"/>), so a definition upgrade never changes how an
/// already-running instance replays.
/// </remarks>
internal sealed class WorkflowRegistry
{
    private readonly FrozenDictionary<(string Name, int Version), WorkflowDescriptor> _bodies;
    private readonly FrozenDictionary<string, int> _latestVersionByName;

    public WorkflowRegistry(IEnumerable<WorkflowDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(descriptors);

        var map = new Dictionary<(string, int), WorkflowDescriptor>();
        var latest = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var descriptor in descriptors)
        {
            if (descriptor.Version < 1)
            {
                throw new InvalidOperationException(
                    $"Workflow '{descriptor.Name}' has invalid definition version {descriptor.Version}; "
                    + "versions start at 1.");
            }

            if (!map.TryAdd((descriptor.Name, descriptor.Version), descriptor))
            {
                throw new InvalidOperationException(
                    $"Workflow '{descriptor.Name}' version {descriptor.Version} is registered more than once.");
            }

            if (!latest.TryGetValue(descriptor.Name, out var current) || descriptor.Version > current)
            {
                latest[descriptor.Name] = descriptor.Version;
            }
        }

        _bodies = map.ToFrozenDictionary();
        _latestVersionByName = latest.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>
    /// Resolves the latest registered version of a workflow — the version a new instance binds.
    /// </summary>
    /// <param name="name">The workflow name.</param>
    /// <returns>The latest registered version's descriptor.</returns>
    /// <exception cref="InvalidOperationException">No workflow is registered under the name.</exception>
    internal WorkflowDescriptor ResolveLatest(string name)
    {
        if (!_latestVersionByName.TryGetValue(name, out var version))
        {
            throw new InvalidOperationException(
                $"No workflow is registered under the name '{name}'. Register it with AddWorkflow(...).");
        }

        return _bodies[(name, version)];
    }

    /// <summary>
    /// Resolves a specific registered definition version — the version an in-flight instance replays against.
    /// </summary>
    /// <param name="name">The workflow name.</param>
    /// <param name="version">The pinned definition version from the instance's journal.</param>
    /// <returns>The registered descriptor for that exact version.</returns>
    /// <exception cref="WorkflowVersionNotRegisteredException">
    /// The pinned version is no longer registered — resolution fails loud rather than silently replaying
    /// against a different definition.
    /// </exception>
    internal WorkflowDescriptor Resolve(string name, int version)
    {
        if (!_bodies.TryGetValue((name, version), out var body))
        {
            throw new WorkflowVersionNotRegisteredException(name, version);
        }

        return body;
    }
}
