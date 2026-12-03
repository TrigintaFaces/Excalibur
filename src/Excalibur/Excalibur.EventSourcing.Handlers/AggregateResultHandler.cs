// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Domain.Model;

namespace Excalibur.EventSourcing.Handlers;

/// <summary>Returns the repository's exact commit result through typed dispatch.</summary>
internal sealed class AggregateResultHandler<TAggregate, TKey, TMessage> : IActionHandler<TMessage, SaveResult>, IInvocableHandler
    where TAggregate : class, IAggregateRoot<TKey>, IAggregateSnapshotSupport
    where TKey : notnull
    where TMessage : IDispatchAction<SaveResult>
{
    private readonly IEventSourcedRepository<TAggregate, TKey> _repository;
    private readonly AggregateHandlerDefinition<TAggregate, TKey, TMessage> _definition;

    public AggregateResultHandler(IEventSourcedRepository<TAggregate, TKey> repository,
        AggregateHandlerDefinition<TAggregate, TKey, TMessage> definition)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
    }

    public ValueTask<SaveResult> HandleAsync(TMessage action, IMessageContext context, CancellationToken cancellationToken) =>
        new ValueTask<Excalibur.EventSourcing.SaveResult>(_definition.ExecuteAsync(_repository, action, cancellationToken));

    async ValueTask<object?> IInvocableHandler.InvokeAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message is not TMessage action)
        {
            throw new InvalidOperationException($"This aggregate handler accepts only '{typeof(TMessage).FullName}'.");
        }
        return await HandleAsync(action, context, cancellationToken).ConfigureAwait(false);
    }
}
