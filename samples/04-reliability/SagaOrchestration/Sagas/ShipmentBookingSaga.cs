// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Attributes;
using Excalibur.Saga.Orchestration;

using Microsoft.Extensions.Logging;

namespace SagaOrchestration.Sagas;

/// <summary>
/// Starts a shipment booking. <see cref="CarrierAvailable"/> decides whether the last step succeeds.
/// </summary>
public sealed record BookShipment(string SagaId, string OrderId, bool CarrierAvailable) : ISagaEvent
{
    public string? StepId => null;
}

/// <summary>
/// The stored state of <see cref="ShipmentBookingSaga"/>. The framework records which steps completed
/// and which compensations are still owed in the base class.
/// </summary>
public sealed class ShipmentBookingState : SagaState
{
    public string OrderId { get; set; } = string.Empty;
    public bool CarrierAvailable { get; set; }
    public string Outcome { get; set; } = string.Empty;
}

/// <summary>
/// A saga whose steps and compensations are declared by attribute. The class is partial: the source
/// generator adds the code that hands these methods to the framework, so nothing is looked up by name
/// at run time.
/// </summary>
public sealed partial class ShipmentBookingSaga(
    ShipmentBookingState initialState,
    IDispatcher dispatcher,
    ILogger<ShipmentBookingSaga> logger)
    : SagaBase<ShipmentBookingState>(initialState, dispatcher, logger)
{
    public override bool HandlesEvent(object eventMessage) => eventMessage is BookShipment;

    public override async Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken)
    {
        if (eventMessage is not BookShipment book)
        {
            return SagaEventOutcome.Declined;
        }

        State.OrderId = book.OrderId;
        State.CarrierAvailable = book.CarrierAvailable;

        // Runs the declared steps in order. If one fails, the steps that completed are compensated in
        // reverse order and the outcome is Compensated.
        var outcome = await RunStepsAsync(cancellationToken).ConfigureAwait(false);

        State.Outcome = outcome.ToString();
        Console.WriteLine($"    => {outcome}");

        // Unresumable is NOT a finish. A run stopped with a step in flight that owes no undo, so whether
        // that step did its work is not known and nothing could be rolled back. Ask whether the saga may
        // be completed rather than catching the refusal: an operator who has established what the step did
        // records it with RecordStepEffectEstablished, and only then is completing the saga honest.
        if (outcome == SagaStepsOutcome.Unresumable && !CanMarkCompleted)
        {
            Console.WriteLine("    => needs an operator: a step can be neither resumed nor undone");
            return SagaEventOutcome.Declined;
        }

        MarkCompleted();
        return SagaEventOutcome.Handled;
    }

    [SagaStep(Order = 1)]
    private Task ReserveStockAsync(CancellationToken cancellationToken)
    {
        Console.WriteLine($"    step 1  reserve stock for {State.OrderId}");
        return Task.CompletedTask;
    }

    // Compensations run at least once, so each one must be safe to repeat.
    [SagaCompensation("ReserveStock")]
    private Task ReleaseStockAsync(CancellationToken cancellationToken)
    {
        Console.WriteLine($"    undo 1  release stock for {State.OrderId}");
        return Task.CompletedTask;
    }

    [SagaStep(Order = 2)]
    private Task PrintLabelAsync(CancellationToken cancellationToken)
    {
        Console.WriteLine($"    step 2  print label for {State.OrderId}");
        return Task.CompletedTask;
    }

    [SagaCompensation("PrintLabel")]
    private Task VoidLabelAsync(CancellationToken cancellationToken)
    {
        Console.WriteLine($"    undo 2  void label for {State.OrderId}");
        return Task.CompletedTask;
    }

    [SagaStep(Order = 3, TimeoutSeconds = 30)]
    private Task BookCarrierAsync(CancellationToken cancellationToken)
    {
        if (!State.CarrierAvailable)
        {
            Console.WriteLine($"    step 3  book carrier for {State.OrderId}: FAILED");
            throw new InvalidOperationException("No carrier is available.");
        }

        Console.WriteLine($"    step 3  book carrier for {State.OrderId}");
        return Task.CompletedTask;
    }
}
