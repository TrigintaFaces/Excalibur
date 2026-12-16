// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>Publishes complete compiled handler plans keyed by handler and message identity.</summary>
/// <remarks>Freeze prepares a frozen index of stable cells. Late registration and replacement remain supported.</remarks>
public static partial class HandlerInvokerRegistry
{
    private static readonly Lock RegistrationLock = new();
    private static readonly ConcurrentDictionary<InvocationKey, InvocationCell> Registrations = new();
    private static readonly ConcurrentDictionary<Type, Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>>> CompatibilityInvokers = new();
    private static volatile FrozenDictionary<InvocationKey, InvocationCell>? _frozenRegistrations;
    private static long _registrationGeneration;
    private static long _resetEpoch;
    private static long _nextVersion;

    /// <summary>Gets whether the registry's lookup index has been frozen.</summary>
    public static bool IsCacheFrozen => _frozenRegistrations is not null;

    internal static long RegistrationGeneration => Volatile.Read(ref _registrationGeneration);
    internal static long ResetEpoch => Volatile.Read(ref _resetEpoch);

    /// <summary>Registers a compiled handler returning a Task without a response.</summary>
    /// <remarks>A response action requires its exact declared response overload.</remarks>
    public static void RegisterInvoker<THandler, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] TMessage>(
        Func<THandler, TMessage, IMessageContext, CancellationToken, Task> invoker)
        where THandler : class
        where TMessage : IDispatchMessage
    {
        ArgumentNullException.ThrowIfNull(invoker);
        ValidateDeclaredResponse<TMessage>(null);
        PublishManual(CreateManual<THandler, TMessage>(
            (handler, message, context, token) => InvocationAwaitables.FromTask(invoker((THandler)handler, (TMessage)message, context, token)),
            InvocationResultContract.NoResponse, InvocationAdapterKind.Task));
    }

    /// <summary>Registers a compiled handler returning a Task with a response.</summary>
    /// <remarks>For response actions TResult must exactly match one of the message's declared response types.</remarks>
    public static void RegisterInvoker<THandler, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] TMessage, TResult>(
        Func<THandler, TMessage, IMessageContext, CancellationToken, Task<TResult>> invoker)
        where THandler : class
        where TMessage : IDispatchMessage
    {
        ArgumentNullException.ThrowIfNull(invoker);
        ValidateDeclaredResponse<TMessage>(typeof(TResult));
        PublishManual(CreateManual<THandler, TMessage>(
            (handler, message, context, token) => InvocationAwaitables.FromTask(invoker((THandler)handler, (TMessage)message, context, token)),
            InvocationResultContract<TResult>.Instance, InvocationAdapterKind.TaskResponse));
    }

    /// <summary>Registers a compiled handler returning a ValueTask without a response.</summary>
    /// <remarks>A response action requires its exact declared response overload.</remarks>
    public static void RegisterInvoker<THandler, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] TMessage>(
        Func<THandler, TMessage, IMessageContext, CancellationToken, ValueTask> invoker)
        where THandler : class
        where TMessage : IDispatchMessage
    {
        ArgumentNullException.ThrowIfNull(invoker);
        ValidateDeclaredResponse<TMessage>(null);
        PublishManual(CreateManual<THandler, TMessage>(
            (handler, message, context, token) => InvocationAwaitables.FromValueTask(invoker((THandler)handler, (TMessage)message, context, token)),
            InvocationResultContract.NoResponse, InvocationAdapterKind.ValueTask));
    }

    /// <summary>Registers a compiled handler returning a ValueTask with a response.</summary>
    /// <remarks>For response actions TResult must exactly match one of the message's declared response types.</remarks>
    public static void RegisterInvoker<THandler, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] TMessage, TResult>(
        Func<THandler, TMessage, IMessageContext, CancellationToken, ValueTask<TResult>> invoker)
        where THandler : class
        where TMessage : IDispatchMessage
    {
        ArgumentNullException.ThrowIfNull(invoker);
        ValidateDeclaredResponse<TMessage>(typeof(TResult));
        PublishManual(CreateManual<THandler, TMessage>(
            (handler, message, context, token) => InvocationAwaitables.FromValueTask(invoker((THandler)handler, (TMessage)message, context, token)),
            InvocationResultContract<TResult>.Instance, InvocationAdapterKind.ValueTaskResponse));
    }

    internal static void ValidateDeclaredResponse<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] TMessage>(Type? responseType)
    {
        var messageType = typeof(TMessage);
        var declaredResponses = new List<Type>();
        ReadInterface(messageType);
        foreach (var contract in messageType.GetInterfaces())
        {
            ReadInterface(contract);
        }

        if (declaredResponses.Count > 0 && (responseType is null || !declaredResponses.Contains(responseType)))
        {
            throw new InvalidOperationException(
                $"Message '{messageType}' declares response contract(s) '{string.Join("', '", declaredResponses)}', but the invocation registration declares '{responseType?.ToString() ?? "no response"}'. Register one exact declared response type.");
        }

        void ReadInterface(Type contract)
        {
            if (contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IDispatchAction<>))
            {
                declaredResponses.Add(contract.GetGenericArguments()[0]);
            }
        }
    }

    internal static bool TryGetCell(InvocationKey key, [NotNullWhen(true)] out InvocationCell? cell)
    {
        var frozen = _frozenRegistrations;
        return (frozen is not null && frozen.TryGetValue(key, out cell)) || Registrations.TryGetValue(key, out cell);
    }

    internal static InvocationCell GetRequiredCell(InvocationKey key) =>
        TryGetCell(key, out var cell) ? cell : throw MissingRegistration(key);

    /// <summary>Validates composition metadata and prepares capability metadata without activating a handler.</summary>
    internal static InvocationCell GetRequiredCell(HandlerRegistryEntry entry)
    {
        var key = new InvocationKey(entry.HandlerType, entry.MessageType);
        lock (RegistrationLock)
        {
            if (Registrations.TryGetValue(key, out var cell))
            {
                ValidateEntryResponse(entry, cell.Read().Results.ResponseType);
                return cell;
            }

            if (entry.HandlerType.IsInterface || !typeof(IInvocableHandler).IsAssignableFrom(entry.HandlerType))
            {
                throw MissingRegistration(key);
            }

            if (entry.ExpectsResponse && entry.ResponseType is null)
            {
                throw new InvalidOperationException(
                    $"Handler '{entry.HandlerType}' for message '{entry.MessageType}' requires declared response metadata before activation. Register a complete generated or manual invocation plan.");
            }

            var results = (entry.ResponseType is null ? InvocationResultContract.NoResponse : FindResultContract(entry.ResponseType))
                ?? throw new InvalidOperationException(
                    $"Handler '{entry.HandlerType}' for message '{entry.MessageType}' requires a compiled result contract for '{entry.ResponseType}' before activation. Call ResultFactoryRegistry.RegisterFactory<{entry.ResponseType}>() or register generated invocation metadata.");

            var descriptor = new InvocationDescriptor(InvocationOrigin.Capability, key, typeof(IInvocableHandler), InvocationAdapterKind.Capability, results.ResponseType);
            return PublishUnderLock(new InvocationRecord(key, 0, descriptor,
                static (handler, message, context, token) => ((IInvocableHandler)handler).InvokeAsync(message, context, token), results));
        }
    }

    /// <summary>Captures an exact or uniquely most-specific assignable plan for an exact handler identity.</summary>
    internal static bool TrySelect(Type handlerType, Type messageType, [NotNullWhen(true)] out InvocationRecord? registration)
    {
        if (TryGetCell(new InvocationKey(handlerType, messageType), out var exact))
        {
            registration = exact.Read();
            return true;
        }

        // Selection and capture share the publication lock. Do not stamp a newer generation on
        // an older selection. Examine all candidates before rejecting incomparable broad keys:
        // a third, narrower candidate can be the unique winner over both.
        lock (RegistrationLock)
        {
            var applicable = Registrations
                .Where(pair => pair.Key.HandlerType == handlerType && pair.Key.MessageType.IsAssignableFrom(messageType))
                .ToArray();
            InvocationCell? selected = null;
            Type? selectedType = null;
            foreach (var candidate in applicable)
            {
                if (applicable.Any(other => other.Key.MessageType != candidate.Key.MessageType &&
                    candidate.Key.MessageType.IsAssignableFrom(other.Key.MessageType)))
                {
                    continue;
                }

                if (selected is not null)
                {
                    throw new InvalidOperationException(
                        $"Ambiguous invocation registrations for handler '{handlerType}' and message '{messageType}': '{selectedType}' and '{candidate.Key.MessageType}' are incomparable. Register an exact message plan.");
                }

                selected = candidate.Value;
                selectedType = candidate.Key.MessageType;
            }

            registration = selected?.Read();
            return registration is not null;
        }
    }

    internal static InvocationRecord SelectRequired(Type handlerType, Type messageType) =>
        TrySelect(handlerType, messageType, out var registration)
            ? registration
            : throw MissingRegistration(new InvocationKey(handlerType, messageType));

    internal static void PublishGenerated(InvocationRecord candidate)
    {
        ValidateCandidate(candidate, InvocationOrigin.Generated);
        lock (RegistrationLock)
        {
            _ = PublishUnderLock(candidate);
        }
    }

    internal static void PublishManual(InvocationRecord candidate)
    {
        ValidateCandidate(candidate, InvocationOrigin.Manual);
        lock (RegistrationLock)
        {
            _ = PublishUnderLock(candidate);
        }
    }

    private static InvocationCell PublishUnderLock(InvocationRecord candidate)
    {
        if (Registrations.TryGetValue(candidate.Key, out var existing))
        {
            var previous = existing.Read();
            if (previous.Results.ResponseType != candidate.Results.ResponseType)
            {
                throw new InvalidOperationException(
                    $"Conflicting response contracts for handler '{candidate.Key.HandlerType}' and message '{candidate.Key.MessageType}': expected '{previous.Results.ResponseType?.ToString() ?? "no response"}', received '{candidate.Results.ResponseType?.ToString() ?? "no response"}'.");
            }

            if (candidate.Descriptor.Origin == InvocationOrigin.Generated)
            {
                if (previous.Descriptor.Origin == InvocationOrigin.Manual)
                {
                    return existing;
                }

                if (previous.Descriptor.Origin == InvocationOrigin.Generated)
                {
                    if (previous.Descriptor == candidate.Descriptor)
                    {
                        return existing;
                    }

                    throw new InvalidOperationException(
                        $"Conflicting generated invocation contracts for handler '{candidate.Key.HandlerType}' and message '{candidate.Key.MessageType}': '{previous.Descriptor.HandlerInterface}' ({previous.Descriptor.AdapterKind}) and '{candidate.Descriptor.HandlerInterface}' ({candidate.Descriptor.AdapterKind}). Register an explicit manual invoker for this pair to select its behavior.");
                }
            }

            existing.Publish(candidate.WithVersion(++_nextVersion));
            _ = Interlocked.Increment(ref _registrationGeneration);
            return existing;
        }

        var cell = new InvocationCell(candidate.WithVersion(++_nextVersion), _resetEpoch);
        Registrations[candidate.Key] = cell;
        if (_frozenRegistrations is not null)
        {
            _frozenRegistrations = Registrations.ToFrozenDictionary();
        }

        _ = Interlocked.Increment(ref _registrationGeneration);
        return cell;
    }

    private static void ValidateCandidate(InvocationRecord candidate, InvocationOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.Descriptor.Origin != origin || candidate.Descriptor.Key != candidate.Key ||
            candidate.Descriptor.ResponseType != candidate.Results.ResponseType)
        {
            throw new InvalidOperationException("Invocation metadata must describe one complete, consistent registration.");
        }
    }

    private static void ValidateEntryResponse(HandlerRegistryEntry entry, Type? responseType)
    {
        if (entry.ResponseType is not null && entry.ResponseType != responseType)
        {
            throw new InvalidOperationException(
                $"Handler composition for '{entry.HandlerType}' and '{entry.MessageType}' declares '{entry.ResponseType}', but its invocation plan declares '{responseType?.ToString() ?? "no response"}'.");
        }
    }

    private static InvocationResultContract? FindResultContract(Type responseType)
    {
        var registered = ResultFactoryRegistry.GetContract(responseType);
        if (registered is not null)
        {
            return registered;
        }

        foreach (var cell in Registrations.Values)
        {
            var results = cell.Read().Results;
            if (results.ResponseType == responseType)
            {
                return results;
            }
        }

        return null;
    }

    private static InvocationRecord CreateManual<THandler, TMessage>(InvocationAdapter adapter, InvocationResultContract results, InvocationAdapterKind kind)
    {
        var key = new InvocationKey(typeof(THandler), typeof(TMessage));
        return new InvocationRecord(key, 0, new InvocationDescriptor(InvocationOrigin.Manual, key, null, kind, results.ResponseType), adapter, results);
    }

    private static InvalidOperationException MissingRegistration(InvocationKey key) => new(
        $"No compiled invoker registered for handler '{key.HandlerType}' and message '{key.MessageType}'. " +
        "The source generator bundled with Excalibur.Dispatch skips handler types it cannot name in generated " +
        "code, such as a private nested class. Resolve this by making the handler type accessible, by calling " +
        "HandlerInvokerRegistry.RegisterInvoker<THandler, TMessage>(...) from a scope where both types are " +
        "visible, or by implementing IInvocableHandler on the handler.");

    internal static bool TryGetRegisteredInvoker(Type handlerType, Type messageType,
        [NotNullWhen(true)] out Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>>? invoker)
    {
        var key = new InvocationKey(handlerType, messageType);
        if (TryGetCell(key, out _))
        {
            invoker = (handler, message, context, token) => GetRequiredCell(key).Read().Invoke(handler, message, context, token).AsTask();
            return true;
        }

        invoker = null;
        return false;
    }

    internal static Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>> GetInvoker(Type handlerType) =>
        TryGetRegisteredInvoker(handlerType, out var invoker)
            ? invoker
            : throw new InvalidOperationException(
                $"No compiled invoker registered for handler '{handlerType}'. The source generator bundled " +
                "with Excalibur.Dispatch skips handler types it cannot name in generated code, such as a " +
                "private nested class. Resolve this by making the handler type accessible, by calling " +
                "HandlerInvokerRegistry.RegisterInvoker<THandler, TMessage>(...) from a scope where both " +
                "types are visible, or by implementing IInvocableHandler on the handler.");

    internal static bool TryGetRegisteredInvoker(Type handlerType,
        [NotNullWhen(true)] out Func<object, IDispatchMessage, IMessageContext, CancellationToken, Task<object?>>? invoker)
    {
        lock (RegistrationLock)
        {
            if (Registrations.Keys.Any(key => key.HandlerType == handlerType))
            {
                invoker = CompatibilityInvokers.GetOrAdd(handlerType,
                    static type => (handler, message, context, token) =>
                        SelectRequired(type, message.GetType()).Invoke(handler, message, context, token).AsTask());
                return true;
            }
        }

        invoker = null;
        return false;
    }

    /// <summary>Prepares a frozen index of the registry's current stable cells.</summary>
    /// <remarks>Idempotent. Registrations after freeze remain supported.</remarks>
    public static void FreezeCache()
    {
        lock (RegistrationLock)
        {
            _frozenRegistrations ??= Registrations.ToFrozenDictionary();
        }
    }

    /// <summary>Resets the test registry; retained bus slots must check ResetEpoch before reuse.</summary>
    internal static void ClearCache()
    {
        lock (RegistrationLock)
        {
            Registrations.Clear();
            CompatibilityInvokers.Clear();
            _frozenRegistrations = null;
            _ = Interlocked.Increment(ref _registrationGeneration);
            _ = Interlocked.Increment(ref _resetEpoch);
        }
    }
}
