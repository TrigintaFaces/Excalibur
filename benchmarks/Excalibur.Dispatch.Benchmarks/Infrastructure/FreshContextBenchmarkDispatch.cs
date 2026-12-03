// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;

namespace Excalibur.Dispatch.Benchmarks.Infrastructure;

/// <summary>Returns benchmark rentals while preserving each fixture's completion shape.</summary>
internal static class FreshContextBenchmarkDispatch
{
    internal static ValueTask<IMessageResult> DispatchAsync<TMessage>(
        IDispatcher? dispatcher, IMessageContextFactory? contextFactory, TMessage message)
        where TMessage : IDispatchMessage
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(contextFactory);

        var context = contextFactory.CreateContext();
        ValueTask<IMessageResult> task;
        try
        {
            task = dispatcher.DispatchAsync(message, context, CancellationToken.None);
        }
        catch
        {
            contextFactory.Return(context);
            throw;
        }

        if (task.IsCompletedSuccessfully)
        {
            contextFactory.Return(context);
            return task;
        }

        return AwaitAndReturnAsync(task, contextFactory, context);
    }

    internal static ValueTask<MessageResult<TResponse>> DispatchAsync<TMessage, TResponse>(
        IDispatcher? dispatcher, IMessageContextFactory? contextFactory, TMessage message)
        where TMessage : IDispatchAction<TResponse>
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(contextFactory);

        var context = contextFactory.CreateContext();
        ValueTask<MessageResult<TResponse>> task;
        try
        {
            task = dispatcher.DispatchAsync<TMessage, TResponse>(message, context, CancellationToken.None);
        }
        catch
        {
            contextFactory.Return(context);
            throw;
        }

        if (task.IsCompletedSuccessfully)
        {
            contextFactory.Return(context);
            return task;
        }

        return AwaitAndReturnAsync(task, contextFactory, context);
    }

    internal static async ValueTask<IMessageResult> DispatchAwaitedAsync<TMessage>(
        IDispatcher? dispatcher, IMessageContextFactory? contextFactory, TMessage message)
        where TMessage : IDispatchMessage
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(contextFactory);

        var context = contextFactory.CreateContext();
        try
        {
            var task = dispatcher.DispatchAsync(message, context, CancellationToken.None);
            return task.IsCompletedSuccessfully ? task.Result : await task.ConfigureAwait(false);
        }
        finally
        {
            contextFactory.Return(context);
        }
    }

    internal static async ValueTask<MessageResult<TResponse>> DispatchAwaitedAsync<TMessage, TResponse>(
        IDispatcher? dispatcher, IMessageContextFactory? contextFactory, TMessage message)
        where TMessage : IDispatchAction<TResponse>
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(contextFactory);

        var context = contextFactory.CreateContext();
        try
        {
            var task = dispatcher.DispatchAsync<TMessage, TResponse>(message, context, CancellationToken.None);
            return task.IsCompletedSuccessfully ? task.Result : await task.ConfigureAwait(false);
        }
        finally
        {
            contextFactory.Return(context);
        }
    }

    private static async ValueTask<IMessageResult> AwaitAndReturnAsync(
        ValueTask<IMessageResult> task, IMessageContextFactory contextFactory, IMessageContext context)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            contextFactory.Return(context);
        }
    }

    private static async ValueTask<MessageResult<TResponse>> AwaitAndReturnAsync<TResponse>(
        ValueTask<MessageResult<TResponse>> task, IMessageContextFactory contextFactory, IMessageContext context)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            contextFactory.Return(context);
        }
    }
}
