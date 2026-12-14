// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch.Messaging;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>Cross-assembly bridges used by source generators to publish complete compiled invocation plans.</summary>
/// <remarks>
/// These methods are public because generated callers reside in consumer assemblies. Equivalent registrations
/// are idempotent. Explicit manual registrations take precedence without changing the selected handler service.
/// </remarks>
public static class PrecompiledDirectDispatchRegistry
{
    /// <summary>Registers a compiled action handler that has no response.</summary>
    /// <remarks>The action must not declare a typed response contract.</remarks>
    /// <typeparam name="TAction">The action type.</typeparam>
    /// <typeparam name="THandler">The concrete handler or closed handler service type.</typeparam>
    public static void RegisterActionHandler<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] TAction,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>()
        where TAction : IDispatchAction
        where THandler : IActionHandler<TAction>
    {
        HandlerInvokerRegistry.ValidateDeclaredResponse<TAction>(null);
        Publish<TAction, THandler>(typeof(IActionHandler<TAction>), InvocationAdapterKind.Action,
            static (handler, message, context, token) => InvocationAwaitables.FromValueTask(((THandler)handler).HandleAsync((TAction)message, context, token)),
            InvocationResultContract.NoResponse,
            LocalMessageBus.CreateTypedNoResponseAsyncInvokerCore<TAction, THandler>());
    }

    /// <summary>Registers a compiled action handler and its declared response contract.</summary>
    /// <remarks>TResponse must exactly match one of the action's declared response types.</remarks>
    /// <typeparam name="TAction">The action type.</typeparam>
    /// <typeparam name="THandler">The concrete handler or closed handler service type.</typeparam>
    /// <typeparam name="TResponse">The declared response type.</typeparam>
    public static void RegisterActionHandler<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] TAction,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] THandler,
        TResponse>()
        where TAction : IDispatchAction<TResponse>
        where THandler : IActionHandler<TAction, TResponse>
    {
        HandlerInvokerRegistry.ValidateDeclaredResponse<TAction>(typeof(TResponse));
        Publish<TAction, THandler>(typeof(IActionHandler<TAction, TResponse>), InvocationAdapterKind.ActionResponse,
            static (handler, message, context, token) => InvocationAwaitables.FromValueTask(((THandler)handler).HandleAsync((TAction)message, context, token)),
            InvocationResultContract<TResponse>.Instance,
            LocalMessageBus.CreateTypedActionInvokerCore<TAction, THandler, TResponse>());
    }

    /// <summary>Registers a compiled event handler.</summary>
    /// <typeparam name="TEvent">The event type.</typeparam>
    /// <typeparam name="THandler">The concrete handler or closed handler service type.</typeparam>
    public static void RegisterEventHandler<
        TEvent,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>()
        where TEvent : IDispatchEvent
        where THandler : IEventHandler<TEvent>
    {
        Publish<TEvent, THandler>(typeof(IEventHandler<TEvent>), InvocationAdapterKind.Event,
            static (handler, message, context, token) => InvocationAwaitables.FromValueTask(((THandler)handler).HandleAsync((TEvent)message, context, token)),
            InvocationResultContract.NoResponse,
            LocalMessageBus.CreateTypedEventAsyncInvokerCore<TEvent, THandler>());
    }

    /// <summary>Registers a compiled document handler.</summary>
    /// <typeparam name="TDocument">The document type.</typeparam>
    /// <typeparam name="THandler">The concrete handler or closed handler service type.</typeparam>
    public static void RegisterDocumentHandler<
        TDocument,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>()
        where TDocument : IDispatchDocument
        where THandler : IDocumentHandler<TDocument>
    {
        Publish<TDocument, THandler>(typeof(IDocumentHandler<TDocument>), InvocationAdapterKind.Document,
            static (handler, message, context, token) => InvocationAwaitables.FromTask(((THandler)handler).HandleAsync((TDocument)message, context, token)),
            InvocationResultContract.NoResponse, typedPlan: null);
    }

    private static void Publish<TMessage, THandler>(Type handlerInterface, InvocationAdapterKind kind,
        InvocationAdapter adapter, InvocationResultContract results, object? typedPlan)
    {
        var key = new InvocationKey(typeof(THandler), typeof(TMessage));
        HandlerInvokerRegistry.PublishGenerated(new InvocationRecord(key, 0,
            new InvocationDescriptor(InvocationOrigin.Generated, key, handlerInterface, kind, results.ResponseType),
            adapter, results, typedPlan));
    }
}
