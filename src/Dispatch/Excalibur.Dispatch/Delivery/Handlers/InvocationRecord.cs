// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Routing;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>The service identity selected by handler composition.</summary>
internal readonly record struct InvocationKey(Type HandlerType, Type MessageType);

internal enum InvocationOrigin
{
    Custom,
    Capability,
    Generated,
    Manual,
}

internal enum InvocationAdapterKind
{
    Custom,
    Capability,
    Action,
    ActionResponse,
    Event,
    Document,
    Task,
    TaskResponse,
    ValueTask,
    ValueTaskResponse,
}

/// <summary>Structural provenance; neither delegate identity nor a discovering contributor is part of it.</summary>
internal sealed record InvocationDescriptor(
    InvocationOrigin Origin,
    InvocationKey Key,
    Type? HandlerInterface,
    InvocationAdapterKind AdapterKind,
    Type? ResponseType);

internal delegate ValueTask<object?> InvocationAdapter(
    object handler,
    IDispatchMessage message,
    IMessageContext context,
    CancellationToken cancellationToken);

/// <summary>A complete immutable invocation plan. Dispatch retains this object until result construction.</summary>
internal sealed class InvocationRecord
{
    private readonly InvocationAdapter _adapter;

    internal InvocationRecord(
        InvocationKey key,
        long version,
        InvocationDescriptor descriptor,
        InvocationAdapter invoke,
        InvocationResultContract results,
        object? typedPlan = null)
    {
        Key = key;
        Version = version;
        Descriptor = descriptor;
        _adapter = invoke;
        Invoke = InvokeCore;
        Results = results;
        TypedPlan = typedPlan;
    }

    internal InvocationKey Key { get; }
    internal long Version { get; }
    internal InvocationDescriptor Descriptor { get; }
    internal InvocationAdapter Invoke { get; }
    internal InvocationResultContract Results { get; }
    internal object? TypedPlan { get; }

    internal InvocationRecord WithVersion(long version) =>
        new(Key, version, Descriptor, _adapter, Results, TypedPlan);

    private ValueTask<object?> InvokeCore(
        object handler, IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) =>
        handler is IInvocableHandler invocable
            ? invocable.InvokeAsync(message, context, cancellationToken)
            : _adapter(handler, message, context, cancellationToken);
}

/// <summary>A stable publication address. Replacement changes the complete record in one write.</summary>
internal sealed class InvocationCell(InvocationRecord registration, long epoch)
{
    private InvocationRecord _registration = registration;

    internal long Epoch { get; } = epoch;

    internal InvocationRecord Read() => Volatile.Read(ref _registration);

    internal void Publish(InvocationRecord registration) => Volatile.Write(ref _registration, registration);
}

internal readonly record struct InvocationExecution(InvocationRecord Registration, ValueTask<object?> Pending);
internal readonly record struct InvocationExecution<TResponse>(InvocationRecord Registration, ValueTask<TResponse> Pending);

/// <summary>Prebound result validation and construction. Creating a contract has no registry side effects.</summary>
internal abstract class InvocationResultContract
{
    internal static InvocationResultContract NoResponse { get; } = new UntypedResultContract();

    internal abstract Type? ResponseType { get; }

    internal abstract IMessageResult CreateResult(
        object? value, RoutingDecision? routing, object? validation,
        IAuthorizationResult? authorization, MessageDisposition disposition);

    internal abstract IMessageResult CreateLeanResult(object? value, MessageDisposition disposition);

    internal abstract HandlerSlot CreateResponseSlot(
        InvocationCell cell,
        HandlerRegistryEntry entry,
        IReadOnlyList<DispatchBehaviorRegistration> behaviors,
        LocalMessageBus bus,
        IServiceProvider services);

    private sealed class UntypedResultContract : InvocationResultContract
    {
        internal override Type? ResponseType => null;

        internal override IMessageResult CreateResult(
            object? value, RoutingDecision? routing, object? validation,
            IAuthorizationResult? authorization, MessageDisposition disposition) =>
            value is null
                ? MessageResult.Success(routing, validation, authorization, disposition)
                : MessageResult.Success<object?>(value, routing, validation, authorization, disposition);

        internal override IMessageResult CreateLeanResult(object? value, MessageDisposition disposition) =>
            value is null
                ? MessageResult.Success(null, null, null, disposition)
                : new SimpleSuccessMessageResultOfT<object?>(value, disposition);

        internal override HandlerSlot CreateResponseSlot(
            InvocationCell cell, HandlerRegistryEntry entry,
            IReadOnlyList<DispatchBehaviorRegistration> behaviors, LocalMessageBus bus, IServiceProvider services) =>
            throw new InvalidOperationException("A response slot requires a declared response contract.");
    }
}

/// <summary>A compiled closed response contract, including the closed slot constructor used by the bus.</summary>
internal sealed class InvocationResultContract<TResponse> : InvocationResultContract
{
    internal static InvocationResultContract<TResponse> Instance { get; } = new();

    private InvocationResultContract()
    {
    }

    internal override Type ResponseType => typeof(TResponse);

    internal static TResponse Convert(object? value)
    {
        if (value is TResponse typed)
        {
            return typed;
        }

        if (value is null && default(TResponse) is null)
        {
            return default!;
        }

        throw new InvalidOperationException(
            $"The handler response must be '{typeof(TResponse)}'; received '{value?.GetType().ToString() ?? "null"}'.");
    }

    internal override IMessageResult CreateResult(
        object? value, RoutingDecision? routing, object? validation,
        IAuthorizationResult? authorization, MessageDisposition disposition) =>
        MessageResult.Success(Convert(value), routing, validation, authorization, disposition);

    internal override IMessageResult CreateLeanResult(object? value, MessageDisposition disposition) =>
        new SimpleSuccessMessageResultOfT<TResponse>(Convert(value), disposition);

    internal override HandlerSlot CreateResponseSlot(
        InvocationCell cell, HandlerRegistryEntry entry,
        IReadOnlyList<DispatchBehaviorRegistration> behaviors, LocalMessageBus bus, IServiceProvider services) =>
        bus.CreateResponseSlot<TResponse>(cell, entry, behaviors, services);
}

/// <summary>Compiled adapters consume each awaitable once, including successful source-backed ValueTasks.</summary>
internal static class InvocationAwaitables
{
    private static readonly object CachedTrue = true;
    private static readonly object CachedFalse = false;

    internal static ValueTask<object?> FromTask(Task task) =>
        task.IsCompletedSuccessfully ? default : AwaitTask(task);

    internal static ValueTask<object?> FromTask<T>(Task<T> task)
    {
        if (task.IsCompletedSuccessfully)
        {
#pragma warning disable CA1849, RS0030 // Completion was observed; this consumes a completed result without blocking.
            return new ValueTask<object?>(Box(task.GetAwaiter().GetResult()));
#pragma warning restore CA1849, RS0030
        }

        return AwaitTask(task);
    }

    internal static ValueTask<object?> FromValueTask(ValueTask task)
    {
        if (task.IsCompletedSuccessfully)
        {
#pragma warning disable CA1849, RS0030 // A successful source must still be consumed exactly once.
            task.GetAwaiter().GetResult();
#pragma warning restore CA1849, RS0030
            return default;
        }

        return AwaitValueTask(task);
    }

    internal static ValueTask<object?> FromValueTask<T>(ValueTask<T> task)
    {
        if (task.IsCompletedSuccessfully)
        {
#pragma warning disable CA1849, RS0030 // Completion was observed; consume the source exactly once.
            return new ValueTask<object?>(Box(task.GetAwaiter().GetResult()));
#pragma warning restore CA1849, RS0030
        }

        return AwaitValueTask(task);
    }

    private static object? Box<T>(T value) =>
        typeof(T) == typeof(bool) ? (value is true ? CachedTrue : CachedFalse) : value;

    private static async ValueTask<object?> AwaitTask(Task task)
    {
        await task.ConfigureAwait(false);
        return null;
    }

    private static async ValueTask<object?> AwaitTask<T>(Task<T> task) => Box(await task.ConfigureAwait(false));

    private static async ValueTask<object?> AwaitValueTask(ValueTask task)
    {
        await task.ConfigureAwait(false);
        return null;
    }

    private static async ValueTask<object?> AwaitValueTask<T>(ValueTask<T> task) => Box(await task.ConfigureAwait(false));
}
