// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Projections;
using Excalibur.EventSourcing.Subscriptions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.Core.Upcasting;

/// <summary>
/// One stored V1 event, one registered V1-to-V2 upcaster, and every reader of the event store: each must
/// hand its consumer the V2 shape. A reader that folds the stored shape while the aggregate folds the
/// upcast one builds a read model that silently disagrees with the write model, so each arm reads through
/// a different reader resolved from a real container composed the documented way.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class EveryReaderUpcastsShould
{
	private const string AggregateType = "UpcastItem";

	[Fact]
	public async Task HandTheRepositoryTheUpcastShape()
	{
		await using var provider = await ComposeWithOneV1EventAsync();
		var repository = provider.GetRequiredService<IEventSourcedRepository<UpcastItem, string>>();

		var loaded = await repository.GetByIdAsync("item-1", CancellationToken.None);

		loaded.ShouldNotBeNull().Label.ShouldBe("WIDGET");
	}

	[Fact]
	public async Task HandTheAsyncProjectionHostTheUpcastShape()
	{
		await using var provider = await ComposeWithOneV1EventAsync();

		var result = await provider.GetRequiredService<IProjectionProcessor>().ProcessPendingAsync(CancellationToken.None);

		result.Outcome.ShouldBe(ProjectionProcessingOutcome.CaughtUp);
		await ShouldHoldUpcastViewAsync(provider);
	}

	[Fact]
	public async Task HandTheRebuildServiceTheUpcastShape()
	{
		await using var provider = await ComposeWithOneV1EventAsync();

		await provider.GetRequiredService<IProjectionRebuildService>().RebuildAsync<ItemView>(CancellationToken.None);

		await ShouldHoldUpcastViewAsync(provider);
	}

	[Fact]
	public async Task HandRecoveryTheUpcastShape()
	{
		await using var provider = await ComposeWithOneV1EventAsync();

		await provider.GetRequiredService<IProjectionRecovery>()
			.ReapplyAsync<ItemView>("item-1", AggregateType, CancellationToken.None);

		await ShouldHoldUpcastViewAsync(provider);
	}

	[Fact]
	public async Task HandTheEphemeralEngineTheUpcastShape()
	{
		await using var provider = await ComposeWithOneV1EventAsync();

		var view = await provider.GetRequiredService<IEphemeralProjectionEngine>()
			.BuildAsync<EphemeralItemView>("item-1", AggregateType, CancellationToken.None);

		view.Label.ShouldBe("WIDGET");
	}

	[Fact]
	public async Task HandTheMaterializedViewProcessorTheUpcastShape()
	{
		var viewStore = new RecordingViewStore();
		await using var provider = await ComposeWithOneV1EventAsync(services => services.AddMaterializedViews(views =>
		{
			_ = views.AddBuilder<ItemView, ItemViewBuilder>();
			_ = views.UseStore(_ => viewStore);
		}));

		await provider.GetRequiredService<IMaterializedViewProcessor>().CatchUpAsync(ItemViewBuilder.Name, CancellationToken.None);

		viewStore.Saved.ShouldHaveSingleItem().Label.ShouldBe("WIDGET");
	}

	[Fact]
	public async Task HandTheGlobalStreamHostTheUpcastShape()
	{
		var projection = new RecordingGlobalProjection();
		await using var provider = await ComposeWithOneV1EventAsync(
			services => services.AddSingleton<IGlobalStreamProjection<GlobalState>>(projection));
		var host = new GlobalStreamProjectionHost<GlobalState>(
			provider.GetRequiredService<IServiceScopeFactory>(),
			provider.GetRequiredService<IEventSerializer>(),
			Options.Create(new GlobalStreamProjectionOptions { IdlePollingInterval = TimeSpan.FromMilliseconds(10) }),
			NullLogger<GlobalStreamProjectionHost<GlobalState>>.Instance,
			provider);

		await host.StartAsync(CancellationToken.None);
		var received = await projection.First.Task.WaitAsync(TimeSpan.FromSeconds(10));
		await host.StopAsync(CancellationToken.None);

		received.ShouldBeOfType<ItemNamedV2>().Label.ShouldBe("WIDGET");
	}

	[Fact]
	public async Task HandALiveSubscriptionTheUpcastShape()
	{
		await using var provider = await ComposeWithOneV1EventAsync();
		await using var scope = provider.CreateAsyncScope();
		var subscription = scope.ServiceProvider.GetRequiredService<IEventSubscriptionManager>().CreateSubscription(
			"upcast", new EventSubscriptionOptions
			{
				StartPosition = SubscriptionStartPosition.Beginning,
				PollingInterval = TimeSpan.FromMilliseconds(10),
			});
		var first = new TaskCompletionSource<IDomainEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

		await subscription.SubscribeAsync("item-1", AggregateType, events =>
		{
			_ = first.TrySetResult(events[0]);
			return Task.CompletedTask;
		}, CancellationToken.None);
		var received = await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
		await subscription.UnsubscribeAsync(CancellationToken.None);

		received.ShouldBeOfType<ItemNamedV2>().Label.ShouldBe("WIDGET");
	}

	// LIVENESS of the single switch: with upcasting on replay left off, every reader keeps the stored shape,
	// so the arms above are measuring the switch and not a reader that always transforms.
	[Fact]
	public async Task LeaveTheStoredShapeWhenUpcastingOnReplayIsOff()
	{
		await using var provider = await ComposeWithOneV1EventAsync(enableOnReplay: false);

		var view = await provider.GetRequiredService<IEphemeralProjectionEngine>()
			.BuildAsync<EphemeralItemView>("item-1", AggregateType, CancellationToken.None);

		view.Label.ShouldBe("widget-v1");
	}

	// An upcaster that hands back something that is not an event must stop the read, not fold the old shape.
	[Fact]
	public void RefuseAnUpcasterThatProducesANonEvent()
	{
		var pipeline = A.Fake<IUpcastingPipeline>();
		A.CallTo(() => pipeline.Upcast(A<IDispatchMessage>._)).Returns(A.Fake<IDispatchMessage>());
		var resolver = new StoredEventResolver(A.Fake<IEventSerializer>(), pipeline);

		var thrown = Should.Throw<InvalidOperationException>(() => resolver.Upcast(new ItemNamedV1("widget")));

		thrown.Message.ShouldContain("not an IDomainEvent");
	}

	private static async Task ShouldHoldUpcastViewAsync(IServiceProvider provider)
	{
		var view = await provider.GetRequiredService<IProjectionStore<ItemView>>().GetByIdAsync("item-1", CancellationToken.None);
		view.ShouldNotBeNull().Label.ShouldBe("WIDGET");
	}

	private static async Task<ServiceProvider> ComposeWithOneV1EventAsync(
		Action<IServiceCollection>? extra = null, bool enableOnReplay = true)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddInMemoryProjectionStore<ItemView>();
		_ = services.AddProjectionRebuild();
		_ = services.Configure<ProjectionRebuildOptions>(o => { o.OfflineRebuildAcknowledged = true; o.SingleHost = true; });
		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			_ = es.UseInMemory();
			_ = es.RegisterEventTypes(typeof(ItemNamedV1), typeof(ItemNamedV2));
			_ = es.AddUpcastingPipeline(u => u
				.RegisterUpcaster<ItemNamedV1, ItemNamedV2>(new V1ToV2())
				.EnableAutoUpcastOnReplay(enableOnReplay));
			_ = es.AddProjection<ItemView>(p => p.Async()
				.When<ItemNamedV1>((view, e) => view.Label = e.Label + "-v1")
				.When<ItemNamedV2>((view, e) => view.Label = e.Label));
			_ = es.AddProjection<EphemeralItemView>(p => p.Ephemeral()
				.When<ItemNamedV1>((view, e) => view.Label = e.Label + "-v1")
				.When<ItemNamedV2>((view, e) => view.Label = e.Label));
			_ = es.AddProjectionProcessor(o => o.SubscriptionScope = "upcast/events/views");
			_ = es.AddRepository<UpcastItem, string>(id => new UpcastItem(id));
			_ = es.AddSubscriptions();
		}));
		extra?.Invoke(services);
		var provider = services.BuildServiceProvider();

		// What a host does at start: run the startup gates, which also complete deferred projection registration.
		_ = provider.ValidateStartupGates();

		var store = provider.GetRequiredKeyedService<IEventStore>("default");
		var appended = await store.AppendAsync("item-1", AggregateType, [new ItemNamedV1("widget")], -1, CancellationToken.None);
		appended.Success.ShouldBeTrue();
		return provider;
	}

	[MessageName("Tests.Upcasting.ItemNamed")]
	internal sealed record ItemNamedV1(string Label) : DomainEvent, IVersionedMessage
	{
		int IVersionedMessage.Version => 1;
		string IVersionedMessage.MessageType => "ItemNamed";
	}

	[MessageName("Tests.Upcasting.ItemNamedCurrent")]
	internal sealed record ItemNamedV2(string Label) : DomainEvent, IVersionedMessage
	{
		int IVersionedMessage.Version => 2;
		string IVersionedMessage.MessageType => "ItemNamed";
	}

	private sealed class V1ToV2 : IMessageUpcaster<ItemNamedV1, ItemNamedV2>
	{
		public int FromVersion => 1;
		public int ToVersion => 2;
		public ItemNamedV2 Upcast(ItemNamedV1 oldMessage) => new(oldMessage.Label.ToUpperInvariant());
	}

	internal sealed class ItemView
	{
		public string Label { get; set; } = string.Empty;
	}

	internal sealed class EphemeralItemView
	{
		public string Label { get; set; } = string.Empty;
	}

	internal sealed class GlobalState;

	private sealed class RecordingGlobalProjection : IGlobalStreamProjection<GlobalState>
	{
		public TaskCompletionSource<IDomainEvent> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public Task ApplyAsync(IDomainEvent domainEvent, GlobalState state, CancellationToken cancellationToken)
		{
			_ = First.TrySetResult(domainEvent);
			return Task.CompletedTask;
		}
	}

	internal sealed class ItemViewBuilder : IMaterializedViewBuilder<ItemView>
	{
		public const string Name = "upcast-item-view";
		public string ViewName => Name;
		public IReadOnlyList<Type> HandledEventTypes => [typeof(ItemNamedV1), typeof(ItemNamedV2)];
		public ViewDeliverySemantics DeliverySemantics => ViewDeliverySemantics.AtLeastOnceIdempotent;
		public string GetViewId(IDomainEvent @event) => "item-1";

		public ItemView Apply(ItemView view, IDomainEvent @event)
		{
			view.Label = @event switch
			{
				ItemNamedV2 v2 => v2.Label,
				ItemNamedV1 v1 => v1.Label + "-v1",
				_ => view.Label,
			};
			return view;
		}
	}

	private sealed class RecordingViewStore : IMaterializedViewStore
	{
		public List<ItemView> Saved { get; } = [];
		public ValueTask<TView?> GetAsync<TView>(string viewName, string viewId, CancellationToken cancellationToken) where TView : class => default;

		public ValueTask SaveAsync<TView>(string viewName, string viewId, TView view, CancellationToken cancellationToken) where TView : class
		{
			Saved.Add((view as ItemView)!);
			return default;
		}

		public ValueTask DeleteAsync(string viewName, string viewId, CancellationToken cancellationToken) => default;
		public ValueTask<long?> GetPositionAsync(string viewName, CancellationToken cancellationToken) => default;
		public ValueTask<ViewPositionSaveOutcome> SavePositionAsync(string viewName, long position, CancellationToken cancellationToken) =>
			ValueTask.FromResult(ViewPositionSaveOutcome.Advanced);
		public ValueTask ResetPositionAsync(string viewName, CancellationToken cancellationToken) => default;
	}

	[MessageName("UpcastItem")]
	internal sealed class UpcastItem : AggregateRoot<string>
	{
		public UpcastItem() { }
		public UpcastItem(string id) : base(id) { }
		public string Label { get; private set; } = string.Empty;

		protected override bool ApplyEventInternal(IDomainEvent @event)
		{
			if (@event is not ItemNamedV2 named) { return false; }
			Label = named.Label;
			return true;
		}
	}
}
