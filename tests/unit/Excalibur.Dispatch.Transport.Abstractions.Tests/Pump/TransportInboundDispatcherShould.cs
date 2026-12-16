// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Serialization;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Pump;

/// <summary>
/// The serverless inbound dispatcher, resolved through <c>AddTransportInboundDispatcher</c> from a real
/// container with the real dispatcher, runs messages a trigger already received through the pump's
/// per-message steps and returns one settlement per message, in batch order.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Transport")]
public sealed class TransportInboundDispatcherShould
{
	private const string Endpoint = "orders-trigger";

	[Fact]
	public async Task Acknowledge_a_message_its_handler_completed()
	{
		await using var host = Host.Build();

		var actions = await host.Dispatcher.DispatchBatchAsync([host.Message("s-1")], CancellationToken.None);

		actions.ShouldBe([MessageAction.Acknowledge]);
		host.Handled.ShouldBe(["s-1"]);
	}

	[Fact]
	public async Task Reject_a_message_whose_type_is_unknown_without_invoking_a_handler()
	{
		await using var host = Host.Build();
		var unknown = host.Message("s-2");
		unknown.MessageType = "no.such.type";

		var actions = await host.Dispatcher.DispatchBatchAsync([unknown], CancellationToken.None);

		actions.ShouldBe([MessageAction.Reject]);
		host.Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Requeue_a_failing_message_below_the_attempt_limit_and_reject_it_at_the_limit()
	{
		await using var host = Host.Build(maxAttempts: 3);
		var early = host.Message("fail-1", deliveryCount: 2);
		var last = host.Message("fail-2", deliveryCount: 3);

		var actions = await host.Dispatcher.DispatchBatchAsync([early, last], CancellationToken.None);

		actions.ShouldBe([MessageAction.Requeue, MessageAction.Reject]);
	}

	[Fact]
	public async Task Requeue_without_dispatching_every_later_message_of_a_group_after_one_fails()
	{
		await using var host = Host.Build();
		var batch = new[]
		{
			host.Message("fail-a1", group: "a"),
			host.Message("s-a2", group: "a"),
			host.Message("s-b1", group: "b"),
		};

		var actions = await host.Dispatcher.DispatchBatchAsync(batch, CancellationToken.None);

		// Liveness: the other group still runs.
		actions.ShouldBe([MessageAction.Requeue, MessageAction.Requeue, MessageAction.Acknowledge]);
		host.Handled.ShouldNotContain("s-a2");
		host.Handled.ShouldContain("s-b1");
	}

	[Fact]
	public async Task Dispatch_a_group_in_batch_order()
	{
		await using var host = Host.Build(maxConcurrent: 8);
		var batch = Enumerable.Range(1, 6).Select(i => host.Message($"s-{i}", group: "g")).ToArray();

		var actions = await host.Dispatcher.DispatchBatchAsync(batch, CancellationToken.None);

		actions.ShouldAllBe(a => a == MessageAction.Acknowledge);
		host.Handled.ShouldBe(["s-1", "s-2", "s-3", "s-4", "s-5", "s-6"]);
	}

	/// <summary>
	/// SAFETY: with a batch larger than the limit and every handler held on a gate, the handlers running at
	/// once never exceed <c>MaxConcurrentMessages</c>. LIVENESS: once the gate opens every message of the
	/// batch is handled once and acknowledged. A limit of one is the boundary.
	/// </summary>
	[Theory]
	[InlineData(1)]
	[InlineData(2)]
	public async Task Never_run_more_handlers_at_once_than_the_concurrency_limit_and_still_handle_the_whole_batch(int limit)
	{
		await using var host = Host.Build(maxConcurrent: limit);
		var ids = Enumerable.Range(0, limit + 4).Select(static i => $"hold-{i}").ToArray();

		var dispatch = host.Dispatcher.DispatchBatchAsync([.. ids.Select(id => host.Message(id))], CancellationToken.None).AsTask();

		await host.Probe.WaitForRunningAsync(limit);
		(await host.Probe.ObservedMoreRunningThanAsync(limit)).ShouldBeFalse(
			$"SAFETY: more than {limit} handler(s) ran at once while the handlers were held");

		host.Probe.Gate.SetResult();
		var actions = await dispatch.WaitAsync(TimeSpan.FromSeconds(10));

		host.Probe.MostRunning.ShouldBeLessThanOrEqualTo(limit, "SAFETY: the limit also holds while the batch drains");
		actions.ShouldAllBe(a => a == MessageAction.Acknowledge, "LIVENESS: every message of the batch is handled");
		host.Handled.OrderBy(static x => x, StringComparer.Ordinal).ToArray().ShouldBe(ids);
	}

	[MessageName("tests.dispatcher.ship")]
	internal sealed record Ship(string Id) : IDispatchAction;

	internal sealed class ShipHandler(Probe probe) : IActionHandler<Ship>
	{
		public ValueTask HandleAsync(Ship action, IMessageContext context, CancellationToken cancellationToken)
		{
			if (action.Id.StartsWith("fail", StringComparison.Ordinal))
			{
				throw new TimeoutException("dependency down");
			}

			if (action.Id.StartsWith("hold", StringComparison.Ordinal))
			{
				return HoldAsync(action.Id, cancellationToken);
			}

			probe.Handled.Enqueue(action.Id);
			return ValueTask.CompletedTask;
		}

		private async ValueTask HoldAsync(string id, CancellationToken cancellationToken)
		{
			probe.Enter();
			try
			{
				await probe.Gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
				probe.Handled.Enqueue(id);
			}
			finally
			{
				probe.Exit();
			}
		}
	}

	private sealed class JsonPayloadSerializer : IPayloadSerializer
	{
		public byte[] Serialize<T>(T value) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value);

		public T Deserialize<T>(byte[] data) => System.Text.Json.JsonSerializer.Deserialize<T>(data)!;

		public byte GetCurrentSerializerId() => 1;

		public string GetCurrentSerializerName() => "json";

		public byte[] SerializeObject(object value, Type type) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value, type);

		public object DeserializeObject(byte[] data, Type type) => System.Text.Json.JsonSerializer.Deserialize(data, type)!;
	}

	internal sealed class Probe
	{
		private int _running;
		private int _mostRunning;

		public ConcurrentQueue<string> Handled { get; } = new();

		public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		/// <summary>The most handler invocations that were ever running at the same moment.</summary>
		public int MostRunning => Volatile.Read(ref _mostRunning);

		public void Enter()
		{
			var now = Interlocked.Increment(ref _running);
			int seen;
			while (now > (seen = Volatile.Read(ref _mostRunning)) && Interlocked.CompareExchange(ref _mostRunning, now, seen) != seen)
			{
			}
		}

		public void Exit() => Interlocked.Decrement(ref _running);

		public async Task WaitForRunningAsync(int count)
		{
			var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
			while (MostRunning < count)
			{
				DateTime.UtcNow.ShouldBeLessThan(deadline, $"expected {count} handler(s) to be running");
				await Task.Delay(10);
			}
		}

		// Polls for a state that must never appear and returns as soon as it does. The window only bounds how
		// long a broken dispatcher is given to show itself; the mark is read again after the batch drains.
		public async Task<bool> ObservedMoreRunningThanAsync(int limit)
		{
			var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(500);
			while (DateTime.UtcNow < deadline && MostRunning <= limit)
			{
				await Task.Delay(10);
			}

			return MostRunning > limit;
		}
	}

	private sealed class Host : IAsyncDisposable
	{
		private readonly ServiceProvider _provider;
		private readonly Probe _probe = new();

		private Host(int maxAttempts, int maxConcurrent)
		{
			MessageTypeRegistry.RegisterType<Ship>();
			var services = new ServiceCollection();
			_ = services.AddLogging();
			_ = services.AddSingleton(_probe);
			PrecompiledDirectDispatchRegistry.RegisterActionHandler<Ship, ShipHandler>();
			_ = services.AddScoped<IActionHandler<Ship>, ShipHandler>();
			_ = services.AddDispatch(_ => { });
			_ = services.AddSingleton<IPayloadSerializer>(new JsonPayloadSerializer());
			_ = services.AddTransportInboundDispatcher(Endpoint, o =>
			{
				o.MaxDeliveryAttempts = maxAttempts;
				o.MaxConcurrentMessages = maxConcurrent;
			});
			_provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
			Dispatcher = _provider.GetRequiredKeyedService<ITransportInboundDispatcher>(Endpoint);
		}

		public ITransportInboundDispatcher Dispatcher { get; }

		public IReadOnlyCollection<string> Handled => _probe.Handled;

		public Probe Probe => _probe;

		public static Host Build(int maxAttempts = 5, int maxConcurrent = 1) => new(maxAttempts, maxConcurrent);

		public TransportReceivedMessage Message(string id, string? group = null, int deliveryCount = 1)
		{
			var serializer = _provider.GetRequiredService<IPayloadSerializer>();
			return new TransportReceivedMessage
			{
				DeliveryId = id,
				MessageId = id,
				MessageType = "tests.dispatcher.ship",
				Body = serializer.SerializeObject(new Ship(id), typeof(Ship)),
				MessageGroupId = group,
				DeliveryCount = deliveryCount,
			};
		}

		public ValueTask DisposeAsync() => _provider.DisposeAsync();
	}
}
