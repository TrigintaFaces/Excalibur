// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable CA2012 // Use ValueTasks correctly -- fakes store ValueTask in setup
#pragma warning disable CA1506 // Avoid excessive class coupling -- host tests require many DI types

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Queries;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.EventSourcing.Tests.Core.Projections;

// A category subscription: a global-stream projection that declares the aggregate types it reads. The
// host delivers only those, and still checkpoints through the events it passed over, so a category
// subscription resumes from the all-stream position like any other.
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class GlobalStreamCategoryProjectionShould
{
	// SAFETY: an event of an undeclared aggregate type is never resolved or applied.
	[Fact]
	public async Task DeliverOnlyTheDeclaredAggregateTypes()
	{
		var run = await RunAsync(new OrdersOnly()).ConfigureAwait(false);

		run.AppliedTypes.ShouldBe(["Order", "Order"]);
		run.Resolved.ShouldBe(2);
	}

	// LIVENESS: the checkpoint still advances through the passed-over events.
	[Fact]
	public async Task CheckpointThroughEventsOfOtherCategories()
	{
		var run = await RunAsync(new OrdersOnly()).ConfigureAwait(false);

		run.Written.ShouldContain(4);
	}

	// LIVENESS: a projection that declares no category still receives every event.
	[Fact]
	public async Task DeliverEveryEventToAnUnfilteredProjection()
	{
		var run = await RunAsync(new Everything()).ConfigureAwait(false);

		run.AppliedTypes.Count.ShouldBe(4);
	}

	private static async Task<(IReadOnlyList<long> Written, List<string> AppliedTypes, int Resolved)> RunAsync(
		IGlobalStreamProjection<GlobalStreamTestState> projection)
	{
		string[] types = ["Order", "Customer", "Order", "Customer"];
		var page = types.Select((t, i) => new StoredEvent(
			$"evt-{i + 1}", $"{t}-1", t, $"{t}Event", System.Text.Encoding.UTF8.GetBytes(t), null, i, DateTimeOffset.UtcNow)
		{
			GlobalPosition = i + 1,
		}).ToArray();

		var query = A.Fake<IGlobalStreamQuery>();
		var reads = 0;
		var secondRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		A.CallTo(() => query.ReadAllAsync(A<GlobalStreamPosition>._, A<int>._, A<CancellationToken>._))
			.ReturnsLazily(call =>
			{
				var from = ((GlobalStreamPosition)call.Arguments[0]!).Position;
				if (Interlocked.Increment(ref reads) >= 2)
				{
					secondRead.TrySetResult();
				}

				return new ValueTask<IReadOnlyList<PositionedEvent>>((page.Where(e => e.GlobalPosition > from).ToArray()).AtTheirPositions());
			});

		var resolved = 0;
		var serializer = A.Fake<IEventSerializer>();
		A.CallTo(() => serializer.ResolveType(A<string>._)).Returns(typeof(TypedEvent));
		A.CallTo(() => serializer.DeserializeEvent(A<byte[]>._, A<Type>._))
			.ReturnsLazily(call =>
			{
				Interlocked.Increment(ref resolved);
				return new TypedEvent(System.Text.Encoding.UTF8.GetString((byte[])call.Arguments[0]!));
			});

		var written = new List<long>();
		var checkpoints = SubscriptionCheckpointTestSetup.CreateFake();
		A.CallTo(() => checkpoints.AdvanceCheckpointAsync(
				A<string>._, A<string>._, A<Guid>._, A<long?>._, A<long>._, A<CancellationToken>._))
			.ReturnsLazily(call =>
			{
				lock (written)
				{
					written.Add((long)call.Arguments[4]!);
				}

				return Task.FromResult(CheckpointAdvanceOutcome.Advanced);
			});

		var services = new ServiceCollection()
			.AddSingleton(query)
			.AddSingleton(projection)
			.AddSingleton(checkpoints);
		await using var provider = services.BuildServiceProvider();

		var host = new GlobalStreamProjectionHost<GlobalStreamTestState>(
			provider.GetRequiredService<IServiceScopeFactory>(),
			serializer,
			Microsoft.Extensions.Options.Options.Create(new GlobalStreamProjectionOptions
			{
				IdlePollingInterval = TimeSpan.FromMilliseconds(10),
				CheckpointInterval = 1,
			}),
			NullLogger<GlobalStreamProjectionHost<GlobalStreamTestState>>.Instance,
			provider);

		using var cts = new CancellationTokenSource();
		await host.StartAsync(cts.Token).ConfigureAwait(false);
		try
		{
			await secondRead.Task.WaitAsync(
				global::Tests.Shared.Infrastructure.TestTimeouts.Scale(TimeSpan.FromSeconds(30))).ConfigureAwait(false);
		}
		finally
		{
			await cts.CancelAsync().ConfigureAwait(false);
			await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
		}

		var applied = projection switch
		{
			OrdersOnly o => o.Applied,
			Everything e => e.Applied,
			_ => [],
		};

		lock (written)
		{
			return ([.. written], applied, Volatile.Read(ref resolved));
		}
	}

	[MessageName("Tests.GlobalStreamCategory.TypedEvent")]
	private sealed record TypedEvent(string Kind) : IDomainEvent
	{
		public string EventId { get; } = Guid.NewGuid().ToString();

		public DateTimeOffset OccurredAt { get; } = DateTimeOffset.UtcNow;

		public IDictionary<string, object>? Metadata => null;
	}

	private sealed class OrdersOnly : IGlobalStreamCategoryProjection<GlobalStreamTestState>
	{
		public List<string> Applied { get; } = [];

		public IReadOnlySet<string> AggregateTypes { get; } = new HashSet<string>(StringComparer.Ordinal) { "Order" };

		public Task ApplyAsync(IDomainEvent domainEvent, GlobalStreamTestState state, CancellationToken cancellationToken)
		{
			lock (Applied)
			{
				Applied.Add(((TypedEvent)domainEvent).Kind);
			}

			return Task.CompletedTask;
		}
	}

	private sealed class Everything : IGlobalStreamProjection<GlobalStreamTestState>
	{
		public List<string> Applied { get; } = [];

		public Task ApplyAsync(IDomainEvent domainEvent, GlobalStreamTestState state, CancellationToken cancellationToken)
		{
			lock (Applied)
			{
				Applied.Add(((TypedEvent)domainEvent).Kind);
			}

			return Task.CompletedTask;
		}
	}
}
