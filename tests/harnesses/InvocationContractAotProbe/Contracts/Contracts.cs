// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace InvocationContracts;

public sealed record CrossAssemblyAction : IDispatchAction;
public sealed record InheritedQuery : IDispatchAction<string>;
public sealed record NullableQuery(bool HasValue) : IDispatchAction<int?>;
public sealed record GeneratedEvent : IDispatchEvent;
public sealed record GeneratedDocument : IDispatchDocument;

public sealed record CrossAssemblyHandler : IActionHandler<CrossAssemblyAction>
{
    public static int Calls { get; private set; }
    public ValueTask HandleAsync(CrossAssemblyAction message, IMessageContext context, CancellationToken cancellationToken)
    {
        Calls++;
        return ValueTask.CompletedTask;
    }
}

public abstract record InheritedHandler : IActionHandler<InheritedQuery, string>
{
    public ValueTask<string> HandleAsync(InheritedQuery message, IMessageContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult("inherited");
}

// No handler for these contracts: the native probe exercises erased message metadata directly.
public interface IErasedResult;
public abstract class ErasedQueryBase : IDispatchAction<IErasedResult>;
public abstract class ErasedResultBase : IErasedResult;
