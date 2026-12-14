// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A handler that receives the message context per dispatch holds that context as instance state. Registered
/// Singleton, every concurrent dispatch writes its context into the one instance and reads back whichever was
/// written last, so dispatch A runs with dispatch B's tenant and correlation id and nothing reports it. The
/// composition is refused instead, the first time the handler index is built.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class SingletonContextAwareHandlerShould
{
	private sealed record ContextProbeAction : IDispatchAction;

	/// <summary>Receives the context through <see cref="IMessageContextAware"/>.</summary>
	private sealed class ContextAwareHandler : IActionHandler<ContextProbeAction>, IMessageContextAware
	{
		private IMessageContext? _context;

		public void SetContext(IMessageContext context) => _context = context;

		public async ValueTask HandleAsync(ContextProbeAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			await Rendezvous.ArriveAsync().ConfigureAwait(false);
			Probe.Record(this, _context?.CorrelationId);
		}
	}

	/// <summary>Receives the context through a settable property, the reflection-bound shape.</summary>
	private sealed class ContextPropertyHandler : IActionHandler<ContextProbeAction>
	{
		public IMessageContext? Context { get; set; }

		public ValueTask HandleAsync(ContextProbeAction action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
	}

	/// <summary>Reads the ambient context through the accessor, which flows per call and is safe to share.</summary>
	private sealed class AccessorHandler(IMessageContextAccessor accessor) : IActionHandler<ContextProbeAction>
	{
		public ValueTask HandleAsync(ContextProbeAction action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = accessor;
			return ValueTask.CompletedTask;
		}
	}

	// ---- SAFETY ----

	[Theory]
	[InlineData(typeof(ContextAwareHandler))]
	[InlineData(typeof(ContextPropertyHandler))]
	public void RefuseASingletonHandlerThatReceivesTheContextPerDispatch(Type handlerType)
	{
		using var provider = Build(handlerType, ServiceLifetime.Singleton);

		var refusal = Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<IHandlerRegistry>());

		refusal.Message.ShouldContain(handlerType.Name);
		refusal.Message.ShouldContain("Singleton");
	}

	[Fact]
	public async Task NeverRunTwoConcurrentDispatchesOnOneSharedContext()
	{
		// The consumer-visible form of the arm above: two concurrent dispatches on a Singleton context-aware
		// handler. Before the refusal, both succeeded and the first read the second's correlation id.
		Probe.Reset();
		Rendezvous.Reset(participants: 2);

		await using var provider = Build(typeof(ContextAwareHandler), ServiceLifetime.Singleton);

		// Refused before either dispatch runs: the dispatcher cannot be composed over this registration.
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => DispatchTwoConcurrentlyAsync(provider),
			"a Singleton handler that receives the context per dispatch was allowed to run two concurrent "
			+ "dispatches; each SetContext overwrites the one instance, so a dispatch reads another's context");
		Probe.Captured.ShouldBeEmpty();
	}

	// ---- LIVENESS: the refusal must not catch the shapes that are correct. ----

	[Fact]
	public async Task GiveEachConcurrentDispatchItsOwnContextWhenRegisteredTransient()
	{
		Probe.Reset();
		Rendezvous.Reset(participants: 2);

		await using var provider = Build(typeof(ContextAwareHandler), ServiceLifetime.Transient);

		var outcomes = await DispatchTwoConcurrentlyAsync(provider);

		outcomes.ShouldAllBe(o => o.Refusal == null && o.Result!.Succeeded);
		var seen = Probe.Captured;
		seen.Count.ShouldBe(2);
		seen.Select(static s => s.CorrelationId).ShouldBe(["tenant-a", "tenant-b"], ignoreOrder: true);
		seen[1].Handler.ShouldNotBeSameAs(seen[0].Handler);
	}

	[Fact]
	public void AdmitASingletonHandlerThatReadsTheContextThroughTheAccessor()
	{
		using var provider = Build(typeof(AccessorHandler), ServiceLifetime.Singleton);

		provider.GetRequiredService<IHandlerRegistry>().GetAll().ShouldContain(e => e.HandlerType == typeof(AccessorHandler));
	}

	// ---- Helpers ----

	private static ServiceProvider Build(Type handlerType, ServiceLifetime lifetime)
	{
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<ContextProbeAction, ContextAwareHandler>();
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<ContextProbeAction, ContextPropertyHandler>();
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<ContextProbeAction, AccessorHandler>();
		IServiceCollection services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(static _ => { });
		services.Add(new ServiceDescriptor(handlerType, handlerType, lifetime));
		services.Add(new ServiceDescriptor(typeof(IActionHandler<ContextProbeAction>), handlerType, lifetime));
		return services.BuildServiceProvider();
	}

	private static async Task<IReadOnlyList<(IMessageResult? Result, Exception? Refusal)>> DispatchTwoConcurrentlyAsync(
		IServiceProvider provider)
	{
		var dispatcher = provider.GetRequiredService<IDispatcher>();
		var contexts = provider.GetRequiredService<IMessageContextFactory>();

		async Task<(IMessageResult?, Exception?)> RunAsync(string correlationId)
		{
			try
			{
				var context = contexts.CreateContext();
				context.CorrelationId = correlationId;
				return (await dispatcher.DispatchAsync(new ContextProbeAction(), context, CancellationToken.None), null);
			}
			catch (InvalidOperationException ex)
			{
				return (null, ex);
			}
		}

		return await Task.WhenAll(RunAsync("tenant-a"), RunAsync("tenant-b"));
	}

	private static class Rendezvous
	{
		private static TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private static int _participants;
		private static int _arrived;

		public static void Reset(int participants)
		{
			_released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			_participants = participants;
			_arrived = 0;
		}

		public static Task ArriveAsync()
		{
			if (Interlocked.Increment(ref _arrived) >= _participants)
			{
				_ = _released.TrySetResult();
			}

			return _released.Task.WaitAsync(TimeSpan.FromSeconds(10));
		}
	}

	private static class Probe
	{
		private static readonly List<(object Handler, string? CorrelationId)> Seen = [];

		public static void Reset()
		{
			lock (Seen)
			{
				Seen.Clear();
			}
		}

		public static void Record(object handler, string? correlationId)
		{
			lock (Seen)
			{
				Seen.Add((handler, correlationId));
			}
		}

		public static IReadOnlyList<(object Handler, string? CorrelationId)> Captured
		{
			get
			{
				lock (Seen)
				{
					return [.. Seen];
				}
			}
		}
	}
}
