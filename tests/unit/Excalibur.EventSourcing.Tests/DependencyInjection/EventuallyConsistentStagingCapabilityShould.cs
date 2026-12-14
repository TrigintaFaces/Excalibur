// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Implementation;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.Tests.DependencyInjection;

/// <summary>
/// What start-up says about a host whose repositories would stage integration events through the outbox store:
/// it is refused unless the registered store can do what the repository will ask of it at the first save.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class EventuallyConsistentStagingCapabilityShould
{
	/// <summary>
	/// SAFETY. The repository stages through <see cref="IOutboxPreparer"/>, so a store that does not offer it is
	/// refused at start-up, naming the store and the capability. RED input: the guard asking only whether an
	/// outbox store is registered, which lets the host start and throw at the first save.
	/// </summary>
	[Fact]
	public void RefuseTheExplicitStrategyOverAStoreThatCannotPrepare()
	{
		var result = Validate(OutboxStagingStrategy.EventuallyConsistent, StoreWithoutPreparation());

		result.Failed.ShouldBeTrue();
		result.FailureMessage.ShouldContain(nameof(IOutboxPreparer));
	}

	/// <summary>LIVENESS: the same strategy over a store that offers the capability starts.</summary>
	[Fact]
	public void AdmitTheExplicitStrategyOverAStoreThatCanPrepare()
	{
		var store = A.Fake<IOutboxStore>();
		_ = A.CallTo(() => store.GetService(typeof(IOutboxPreparer))).Returns(A.Fake<IOutboxPreparer>());

		Validate(OutboxStagingStrategy.EventuallyConsistent, store).Failed.ShouldBeFalse();
	}

	/// <summary>
	/// SAFETY, on the default strategy. Beside an outbox store the default resolves to eventually-consistent
	/// staging, so over a store that cannot prepare the first save of an aggregate that raised an integration
	/// event would throw. The repository is refused at start-up instead, naming the aggregate, the store and the
	/// setting. RED input: the check returning early unless the strategy was chosen explicitly.
	/// </summary>
	[Fact]
	public void RefuseARepositoryOnTheDefaultStrategyOverAStoreThatCannotPrepare()
	{
		var result = Validate(OutboxStagingStrategy.Auto, StoreWithoutPreparation(), repository: static _ => { });

		result.Failed.ShouldBeTrue();
		result.FailureMessage.ShouldContain("Order");
		result.FailureMessage.ShouldContain(nameof(IOutboxPreparer));
		result.FailureMessage.ShouldContain(nameof(EventSourcedRepositoryOptions.OutboxStagingStrategy));
	}

	/// <summary>SAFETY: a per-aggregate explicit choice is checked, not only the host-wide one.</summary>
	[Fact]
	public void RefuseARepositoryThatChoseTheExplicitStrategyForItselfOverAStoreThatCannotPrepare() =>
		Validate(
			OutboxStagingStrategy.Deferred,
			StoreWithoutPreparation(),
			repository: static o => o.OutboxStagingStrategy = OutboxStagingStrategy.EventuallyConsistent).Failed.ShouldBeTrue();

	/// <summary>LIVENESS: the default strategy over a store that can prepare starts.</summary>
	[Fact]
	public void AdmitARepositoryOnTheDefaultStrategyOverAStoreThatCanPrepare()
	{
		var store = A.Fake<IOutboxStore>();
		_ = A.CallTo(() => store.GetService(typeof(IOutboxPreparer))).Returns(A.Fake<IOutboxPreparer>());

		Validate(OutboxStagingStrategy.Auto, store, repository: static _ => { }).Failed.ShouldBeFalse();
	}

	/// <summary>
	/// LIVENESS: a repository that states it publishes integration events itself starts over any store, whether
	/// it says so for itself or the host says so for every repository.
	/// </summary>
	[Theory]
	[InlineData(OutboxStagingStrategy.Auto, OutboxStagingStrategy.Deferred)]
	[InlineData(OutboxStagingStrategy.Deferred, OutboxStagingStrategy.Deferred)]
	public void AdmitARepositoryThatChoseDeferredPublication(OutboxStagingStrategy hostWide, OutboxStagingStrategy own) =>
		Validate(hostWide, StoreWithoutPreparation(), repository: o => o.OutboxStagingStrategy = own).Failed.ShouldBeFalse();

	/// <summary>
	/// SAFETY: staging frames the integration event with the registered payload serializer, and with none
	/// registered the first such save would throw, so a repository that would stage is refused. LIVENESS half:
	/// the same host starts once the repository states it does not stage.
	/// </summary>
	[Fact]
	public void RefuseARepositoryThatWouldStageWithNoPayloadSerializer()
	{
		var store = A.Fake<IOutboxStore>();
		_ = A.CallTo(() => store.GetService(typeof(IOutboxPreparer))).Returns(A.Fake<IOutboxPreparer>());

		var refused = Validate(OutboxStagingStrategy.Auto, store, repository: static _ => { }, payloadSerializer: false);
		refused.Failed.ShouldBeTrue();
		refused.FailureMessage.ShouldContain("IPayloadSerializer");

		Validate(
			OutboxStagingStrategy.Auto, store,
			repository: static o => o.OutboxStagingStrategy = OutboxStagingStrategy.Deferred,
			payloadSerializer: false).Failed.ShouldBeFalse();
	}

	/// <summary>
	/// LIVENESS: beside the transactional pair the default strategy stages in the event store's transaction and
	/// never asks the outbox store to prepare, so a store that cannot is not a reason to refuse the host.
	/// </summary>
	[Fact]
	public void AdmitTheDefaultStrategyBesideTheTransactionalPair()
	{
		var services = new ServiceCollection();
		_ = services.AddSingleton(RegistryOf([typeof(Shipped)]));
		_ = services.AddSingleton(A.Fake<Excalibur.Dispatch.Serialization.IPayloadSerializer>());
		_ = services.AddSingleton(A.Fake<ITransactionalOutboxWriter>());
		_ = services.AddSingleton(new TransactionalEventStoreMarker());
		_ = services.AddKeyedSingleton("default", StoreWithoutPreparation());
		_ = services.AddSingleton(new RepositoryStagingRegistration("Order", null));
		using var provider = services.BuildServiceProvider();

		new EventSourcedRepositoryStagingCapabilityValidator(provider)
			.Validate(name: null, new EventSourcedRepositoryOptions()).Failed.ShouldBeFalse();
	}

	/// <summary>LIVENESS: the default strategy with no outbox at all, and a host with no repository, start.</summary>
	[Fact]
	public void AdmitTheDefaultStrategyWhenNothingWouldAskTheStoreToPrepare()
	{
		Validate(OutboxStagingStrategy.Auto, store: null, repository: static _ => { }).Failed.ShouldBeFalse();
		Validate(OutboxStagingStrategy.Auto, StoreWithoutPreparation()).Failed.ShouldBeFalse();
	}

	[Fact]
	public void RefuseTheExplicitStrategyWithNoOutboxStore() =>
		Validate(OutboxStagingStrategy.EventuallyConsistent, store: null).Failed.ShouldBeTrue();

	/// <summary>
	/// LIVENESS, and the reason the check asks what the host stores: a host with no integration event type
	/// registered never asks the store to prepare anything, so it starts over a store that cannot. RED input:
	/// refusing on the store's capability alone.
	/// </summary>
	[Fact]
	public void AdmitAHostThatRegistersNoIntegrationEventType() =>
		Validate(OutboxStagingStrategy.Auto, StoreWithoutPreparation(), repository: static _ => { }, eventTypes: [typeof(Counted)])
			.Failed.ShouldBeFalse();

	/// <summary>SAFETY: the refusal names the integration event type that makes the host one that can break.</summary>
	[Fact]
	public void NameTheRegisteredIntegrationEventTypeInTheRefusal() =>
		Validate(OutboxStagingStrategy.Auto, StoreWithoutPreparation(), repository: static _ => { }, eventTypes: [typeof(Counted), typeof(Shipped)])
			.FailureMessage.ShouldContain(nameof(Shipped));

	/// <summary>
	/// A registry that cannot enumerate its types cannot answer, so the host is not refused on a guess: it
	/// starts, and exactly one warning names the store and what to do. The registry here implements the
	/// interface directly and inherits the member's default, which is what a consumer's existing registry does.
	/// RED input: reading "cannot enumerate" as "nothing registered", or as a reason to refuse.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void AdmitAHostWhoseRegistryCannotEnumerateItsTypesAndWarnOnce(bool registryRegistered)
	{
		var warnings = new List<string>();
		var services = new ServiceCollection();
		_ = services.AddLogging(logging => logging.AddProvider(new CapturingLoggerProvider(warnings)));
		if (registryRegistered)
		{
			_ = services.AddSingleton<IEventTypeRegistry>(new NamesOnlyRegistry());
		}

		_ = services.AddKeyedSingleton("default", StoreWithoutPreparation());
		_ = services.AddSingleton(new RepositoryStagingRegistration("Order", null));
		_ = services.AddSingleton(new RepositoryStagingRegistration("Invoice", null));
		using var provider = services.BuildServiceProvider();

		new EventSourcedRepositoryStagingCapabilityValidator(provider)
			.Validate(name: null, new EventSourcedRepositoryOptions()).Failed.ShouldBeFalse();

		warnings.Count.ShouldBe(1);
		warnings[0].ShouldContain(nameof(IOutboxPreparer));
		warnings[0].ShouldContain(nameof(EventSourcedRepositoryOptions.OutboxStagingStrategy));
	}

	/// <summary>LIVENESS of silence: a host known to store no integration event gets no warning either.</summary>
	[Fact]
	public void SayNothingToAHostThatRegistersNoIntegrationEventType()
	{
		var warnings = new List<string>();
		var services = new ServiceCollection();
		_ = services.AddLogging(logging => logging.AddProvider(new CapturingLoggerProvider(warnings)));
		_ = services.AddSingleton(RegistryOf([typeof(Counted)]));
		_ = services.AddKeyedSingleton("default", StoreWithoutPreparation());
		_ = services.AddSingleton(new RepositoryStagingRegistration("Order", null));
		using var provider = services.BuildServiceProvider();

		new EventSourcedRepositoryStagingCapabilityValidator(provider)
			.Validate(name: null, new EventSourcedRepositoryOptions()).Failed.ShouldBeFalse();

		warnings.ShouldBeEmpty();
	}

	private sealed class NamesOnlyRegistry : IEventTypeRegistry
	{
		public Type? ResolveType(string eventTypeName) => null;

		public string? GetTypeName(Type eventType) => null;
	}

	private sealed class CapturingLoggerProvider(List<string> warnings) : ILoggerProvider, ILogger
	{
		public ILogger CreateLogger(string categoryName) => this;

		public IDisposable? BeginScope<TState>(TState state)
			where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

		public void Log<TState>(
			LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			if (logLevel == LogLevel.Warning)
			{
				warnings.Add(formatter(state, exception));
			}
		}

		public void Dispose()
		{
		}
	}

	[MessageName("StagingCapability.Shipped")]
	private sealed record Shipped : DomainEvent, IIntegrationEvent;

	[MessageName("StagingCapability.Counted")]
	private sealed record Counted : DomainEvent;

	private static IEventTypeRegistry RegistryOf(Type[] eventTypes)
	{
		var registry = A.Fake<IEventTypeRegistry>();
		_ = A.CallTo(() => registry.RegisteredEventTypes).Returns(eventTypes);
		return registry;
	}

	/// <summary>
	/// The refusal names the DECORATOR that answered, not only the store underneath it.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The capability is resolved from the outermost object, and a decorator may deliberately withhold one
	/// its inner store has — capability resolution on a confidentiality decorator is deny-by-default, so
	/// withholding is designed behaviour rather than a fault. Unwrapping to the innermost store therefore
	/// attributed the refusal to the one component that DID have the capability, sending a consumer to a
	/// provider's source over a decorator they added one line to enable. The remedies attached to the
	/// message name neither, so the misattribution is the consumer's only lead.
	/// </para>
	/// <para>
	/// RED-detecting mutant: unwrap to the innermost store, as this did before — the decorator's name
	/// disappears from the message while the assertion on the inner store's name still passes, which is
	/// why both halves are asserted here.
	/// </para>
	/// </remarks>
	[Fact]
	public void NameTheDecoratorAndTheStoreItWrapsWhenTheCompositionCannotPrepare()
	{
		var inner = StoreWithoutPreparation();

		var result = Validate(OutboxStagingStrategy.EventuallyConsistent, WithholdingDecoratorOver(inner));

		result.Failed.ShouldBeTrue();
		result.FailureMessage.ShouldContain(
			nameof(CapabilityWithholdingDecorator),
			Case.Sensitive,
			"the object that answered null is the decorator, so a message that does not name it sends the "
			+ "consumer to the wrong component.");
		result.FailureMessage.ShouldContain(
			inner.GetType().Name,
			Case.Sensitive,
			"the underlying store must still be named: a consumer needs to know which composition it is.");
	}

	private static IOutboxStore StoreWithoutPreparation()
	{
		var store = A.Fake<IOutboxStore>();
		_ = A.CallTo(() => store.GetService(A<Type>._)).Returns(null);
		return store;
	}

	private static IOutboxStore WithholdingDecoratorOver(IOutboxStore inner) =>
		new CapabilityWithholdingDecorator(inner);

	/// <summary>
	/// A decorator that withholds every capability, standing in for any transforming decorator whose
	/// capability resolution is deny-by-default.
	/// </summary>
	private sealed class CapabilityWithholdingDecorator(IOutboxStore inner) : IOutboxStore, IStoreDecorator
	{
		public object InnerStore => inner;

		public object? GetService(Type serviceType) => null;

		public ValueTask StageMessageAsync(OutboundMessage message, CancellationToken cancellationToken) =>
			inner.StageMessageAsync(message, cancellationToken);

		public ValueTask EnqueueAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) =>
			inner.EnqueueAsync(message, context, cancellationToken);

		public ValueTask<IEnumerable<OutboundMessage>> GetUnsentMessagesAsync(int batchSize, CancellationToken cancellationToken) =>
			inner.GetUnsentMessagesAsync(batchSize, cancellationToken);

		public ValueTask MarkSentAsync(string messageId, CancellationToken cancellationToken) =>
			inner.MarkSentAsync(messageId, cancellationToken);

		public ValueTask MarkFailedAsync(string messageId, string errorMessage, int retryCount, CancellationToken cancellationToken) =>
			inner.MarkFailedAsync(messageId, errorMessage, retryCount, cancellationToken);
	}

	private static Microsoft.Extensions.Options.ValidateOptionsResult Validate(
		OutboxStagingStrategy strategy, IOutboxStore? store, Action<EventSourcedRepositoryOptions>? repository = null,
		bool payloadSerializer = true, Type[]? eventTypes = null)
	{
		var services = new ServiceCollection();
		_ = services.AddSingleton(RegistryOf(eventTypes ?? [typeof(Shipped)]));
		if (payloadSerializer)
		{
			_ = services.AddSingleton(A.Fake<Excalibur.Dispatch.Serialization.IPayloadSerializer>());
		}

		if (repository is not null)
		{
			_ = services.AddSingleton(new RepositoryStagingRegistration("Order", repository));
		}

		if (store is not null)
		{
			_ = services.AddKeyedSingleton("default", store);
		}

		using var provider = services.BuildServiceProvider();
		return new EventSourcedRepositoryStagingCapabilityValidator(provider)
			.Validate(name: null, new EventSourcedRepositoryOptions { OutboxStagingStrategy = strategy });
	}
}
