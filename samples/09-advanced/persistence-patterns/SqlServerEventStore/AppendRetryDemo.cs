// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using SqlServerEventStore.Domain;

namespace SqlServerEventStore;

internal static class AppendRetryDemo
{
    public static async Task RunAsync(IEventStore store, EventDataEncoder encoder, CancellationToken cancellationToken)
    {
        var account = Guid.NewGuid();
        var stream = account.ToString();
        const string Aggregate = nameof(BankAccountAggregate);
        // Serialize the batch once and keep it: a retry must resend the same identities, order and bytes.
        var batch = encoder.Encode(
            [new AccountOpened(account, "Retry demo", 10m), new MoneyDeposited(account, 5m, 15m, "original")], stream, Aggregate);
        var original = await store.AppendAsync(stream, Aggregate, batch, -1, cancellationToken);
        Require(original.Outcome == AppendOutcome.Committed && original.NextExpectedVersion == 1, "Original two-event append failed.");
        var later = new MoneyDeposited(account, 1m, 16m, "intervening");
        var intervening = await store.AppendAsync(stream, Aggregate, encoder.Encode([later], stream, Aggregate), 1, cancellationToken);
        Require(intervening.Outcome == AppendOutcome.Committed, "Intervening append failed.");

        // Retain the original event identities, order and precondition for reconciliation.
        var retry = await store.AppendAsync(stream, Aggregate, batch, -1, cancellationToken);
        Require(retry.Outcome == AppendOutcome.AlreadyCommitted
            && retry.NextExpectedVersion == original.NextExpectedVersion
            && retry.FirstEventPosition == original.FirstEventPosition
            && retry.LastEventPosition == original.LastEventPosition, "Exact retry lost its original append receipt.");
        var partial = await store.AppendAsync(stream, Aggregate,
            [encoder.Encode(new AccountOpened(account, "Different operation", 100m), stream, Aggregate), batch[1]], -1, cancellationToken);
        Require(partial.Outcome is AppendOutcome.Failed or AppendOutcome.ConcurrencyConflict,
            "A batch sharing only its final event was not definitely refused.");
        var events = await store.LoadAsync(stream, Aggregate, cancellationToken);
        Require(events.Select(e => e.EventId).SequenceEqual(new[] { batch[0].EventId, batch[1].EventId, later.EventId }),
            "Retry controls changed the committed event identities or order.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
