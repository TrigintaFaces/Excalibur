// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Collections.Frozen;

using Excalibur.Dispatch.Routing;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>Registry of complete compiled response factories for callers without a local invocation record.</summary>
/// <remarks>Full and lean factories share validation and are published together as one immutable contract.</remarks>
public static partial class ResultFactoryRegistry
{
    private static readonly ConcurrentDictionary<Type, InvocationResultContract> Contracts = new();
    private static readonly Lock RegistrationLock = new();
    private static volatile FrozenDictionary<Type, InvocationResultContract>? _frozenContracts;

    internal static bool IsCacheFrozen => _frozenContracts is not null;

    /// <summary>Registers full and lean factories for the response type.</summary>
    /// <typeparam name="T">The declared response type.</typeparam>
    public static void RegisterFactory<T>()
    {
        lock (RegistrationLock)
        {
            if (Contracts.TryAdd(typeof(T), InvocationResultContract<T>.Instance) && _frozenContracts is not null)
            {
                _frozenContracts = Contracts.ToFrozenDictionary();
            }
        }
    }

    internal static InvocationResultContract? GetContract(Type resultType)
    {
        var frozen = _frozenContracts;
        return (frozen is not null && frozen.TryGetValue(resultType, out var contract)) || Contracts.TryGetValue(resultType, out contract)
            ? contract
            : null;
    }

    internal static Func<object?, RoutingDecision?, object?, IAuthorizationResult?, MessageDisposition, IMessageResult>? GetFactory(Type resultType) =>
        GetContract(resultType) is { } contract ? contract.CreateResult : null;

    internal static Func<object?, MessageDisposition, IMessageResult>? GetLeanFactory(Type resultType) =>
        GetContract(resultType) is { } contract ? contract.CreateLeanResult : null;

    internal static void FreezeCache()
    {
        lock (RegistrationLock)
        {
            _frozenContracts ??= Contracts.ToFrozenDictionary();
        }
    }

    // The compatibility cache reset has never removed explicit RegisterFactory registrations.
    internal static void ClearCache()
    {
        lock (RegistrationLock)
        {
            _frozenContracts = null;
        }
    }
}
