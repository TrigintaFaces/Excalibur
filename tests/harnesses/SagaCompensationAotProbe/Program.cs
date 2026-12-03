// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

using Excalibur.Data;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Attributes;
using Excalibur.Saga.Orchestration;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace SagaCompensationAotProbe;

/// <summary>
/// Runs as a published Native AOT executable. A saga declares three steps and two compensations by
/// attribute only. The probe dispatches the message that starts it through the dispatcher, so the saga
/// is activated and driven by the saga coordinator, and reads what the saga store holds afterwards.
/// </summary>
internal static class Probe
{
	private static int _checks;

	public static async Task<int> Main()
	{
		// A managed run could reach the methods by reflection and prove nothing.
		if (RuntimeFeature.IsDynamicCodeSupported)
		{
			Console.WriteLine("FAIL: dynamic code is supported; run the published native executable");
			return 2;
		}

		try
		{
			Check(!JsonSerializer.IsReflectionEnabledByDefault, "reflection-based JSON is disabled");

			var script = new ProbeScript();
			var store = new ProbeSagaStore();
			var services = new ServiceCollection();
			services.AddLogging();
			services.AddSingleton(script);
			services.AddAotEventSerializer(ProbeJsonContext.Default);
			services.AddDispatch(static _ => { });
			services.AddExcaliburOrchestration();
			services.AddKeyedSingleton<ISagaStore>("default", store);
			services.AddSaga<OrderSaga, OrderState>();
			SagaRegistry.Register<OrderSaga, OrderState>(static info => info.StartsWith<PlaceOrder>());
			await using var provider = services.BuildServiceProvider();
			var dispatcher = provider.GetRequiredService<IDispatcher>();

			// Every step succeeds: nothing is undone, and the store saw one save per step plus the last.
			var completed = Guid.NewGuid();
			_ = await dispatcher.DispatchAsync(new PlaceOrder(completed.ToString(), FailShip: false), CancellationToken.None).ConfigureAwait(false);
			Check(script.Log.SequenceEqual(["Reserve", "Charge", "Ship"]), "the coordinator ran the steps in ascending order: " + string.Join(",", script.Log));
			var state = store.Read(completed);
			Check(state is { CompensationStarted: false } && state.DeclaredStepsCompleted.SequenceEqual(["Reserve", "Charge", "Ship"]),
				"the store records each completed step and no compensation");
			Check(state!.Version == 4, "three saves before the steps and one after the handler: version " + state.Version);

			// The third step fails: step two is undone, then step one.
			script.Log.Clear();
			var compensated = Guid.NewGuid();
			_ = await dispatcher.DispatchAsync(new PlaceOrder(compensated.ToString(), FailShip: true), CancellationToken.None).ConfigureAwait(false);
			Check(script.Log.SequenceEqual(["Reserve", "Charge", "Ship!", "Refund", "Release"]),
				"the third step's failure undoes step two then step one: " + string.Join(",", script.Log));
			state = store.Read(compensated);
			Check(state is { CompensationStarted: true, PendingCompensations.Count: 0, Outcome: "Compensated" },
				"the store records that compensation started and that nothing is owed");

			Console.WriteLine($"PASS: {_checks} checks");
			return 0;
		}
		catch (Exception ex)
		{
			Console.WriteLine($"FAIL after {_checks} checks: {ex.GetType().FullName}: {ex.Message}");
			Console.WriteLine(ex.ToString());
			return 1;
		}
	}

	private static void Check(bool passed, string name)
	{
		if (!passed)
		{
			throw new InvalidOperationException("check failed: " + name);
		}

		Console.WriteLine("ok: " + name);
		_checks++;
	}
}

internal sealed record PlaceOrder(string SagaId, bool FailShip) : ISagaEvent
{
	public string? StepId => null;
}

internal sealed class ProbeScript
{
	public List<string> Log { get; } = [];
}

internal sealed class OrderState : SagaState
{
	public bool FailShip { get; set; }

	public string Outcome { get; set; } = string.Empty;
}

/// <summary> Steps and compensations are declared by attribute only; the constructor registers nothing. </summary>
internal sealed partial class OrderSaga(OrderState state, IDispatcher dispatcher, ProbeScript script)
	: SagaBase<OrderState>(state, dispatcher, NullLogger.Instance)
{
	public override bool HandlesEvent(object eventMessage) => eventMessage is PlaceOrder;

	public override async Task<SagaEventOutcome> HandleAsync(object eventMessage, CancellationToken cancellationToken)
	{
		State.FailShip = ((PlaceOrder)eventMessage).FailShip;
		State.Outcome = (await RunStepsAsync(cancellationToken).ConfigureAwait(false)).ToString();
		MarkCompleted();
		return SagaEventOutcome.Handled;
	}

	[SagaStep(Order = 3)]
	private Task ShipAsync(CancellationToken cancellationToken)
	{
		if (State.FailShip)
		{
			script.Log.Add("Ship!");
			throw new InvalidOperationException("the carrier refused the parcel");
		}

		script.Log.Add("Ship");
		return Task.CompletedTask;
	}

	[SagaStep(Order = 1)]
	private Task ReserveAsync(CancellationToken cancellationToken)
	{
		script.Log.Add("Reserve");
		return Task.CompletedTask;
	}

	[SagaCompensation("Reserve")]
	private Task ReleaseAsync(CancellationToken cancellationToken)
	{
		script.Log.Add("Release");
		return Task.CompletedTask;
	}

	[SagaStep(Order = 2)]
	private Task ChargeAsync(CancellationToken cancellationToken)
	{
		script.Log.Add("Charge");
		return Task.CompletedTask;
	}

	[SagaCompensation("Charge")]
	private Task RefundAsync(CancellationToken cancellationToken)
	{
		script.Log.Add("Refund");
		return Task.CompletedTask;
	}
}

/// <summary>
/// A saga store over source-generated JSON: what is saved is a serialized copy, the version is the
/// store's to advance, and a stale save is refused.
/// </summary>
internal sealed class ProbeSagaStore : ISagaStore
{
	private readonly ConcurrentDictionary<Guid, string> _rows = new();

	public OrderState? Read(Guid sagaId) =>
		_rows.TryGetValue(sagaId, out var json) ? JsonSerializer.Deserialize(json, ProbeJsonContext.Default.OrderState) : null;

	public Task<TSagaState?> LoadAsync<TSagaState>(Guid sagaId, CancellationToken cancellationToken)
		where TSagaState : SagaState =>
		Task.FromResult((TSagaState?)(object?)Read(sagaId));

	public Task SaveAsync<TSagaState>(TSagaState sagaState, CancellationToken cancellationToken)
		where TSagaState : SagaState
	{
		cancellationToken.ThrowIfCancellationRequested();
		var state = (OrderState)(object)sagaState;
		var stored = Read(state.SagaId)?.Version ?? 0;
		if (stored != state.Version)
		{
			throw new ConcurrencyException(nameof(OrderState), state.SagaId.ToString(), state.Version, stored);
		}

		state.Version++;
		_rows[state.SagaId] = JsonSerializer.Serialize(state, ProbeJsonContext.Default.OrderState);
		return Task.CompletedTask;
	}
}

[JsonSerializable(typeof(OrderState))]
[JsonSerializable(typeof(PlaceOrder))]
internal partial class ProbeJsonContext : JsonSerializerContext;
