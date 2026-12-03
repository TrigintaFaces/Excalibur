// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Options.Delivery;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Tests.DependencyInjection;

/// <summary>
/// <c>AddExactlyOnceMessaging()</c> without type arguments composes exactly-once messaging over stores their
/// providers registered. It must register everything the generic overload registers except the stores, refuse
/// start-up when a store is absent, and apply the same guarantee-boundary check.
/// </summary>
/// <remarks>
/// Start-up is exercised through the container's own <see cref="IStartupValidator"/>, which is what a host runs
/// before it starts anything.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class ExactlyOnceMessagingOverProviderRegisteredStoresShould
{
	[Fact]
	public void RegisterEverythingTheGenericOverloadRegistersExceptTheStores()
	{
		var generic = new ServiceCollection();
		_ = generic.AddExactlyOnceMessaging<OutboxStore, InboxStore>();

		var composed = new ServiceCollection();
		_ = composed.AddExactlyOnceMessaging();

		Shape(composed).ShouldBe(Shape(generic.Where(static d => !IsStore(d))));
		composed.ShouldNotContain(static d => IsStore(d), "this overload registers no store");
		generic.Count(static d => IsStore(d)).ShouldBe(2);
	}

	[Fact]
	public void RefuseStartWhenNoOutboxStoreIsRegistered()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddKeyedSingleton<IInboxStore, InboxStore>("default");
		_ = services.AddExactlyOnceMessaging();

		var failures = StartUpFailures(services);

		failures.ShouldContain(static f => f.StartsWith("No outbox store is registered", StringComparison.Ordinal));
		failures.ShouldNotContain(static f => f.StartsWith("No inbox store is registered", StringComparison.Ordinal));
	}

	[Fact]
	public void RefuseStartWhenNoInboxStoreIsRegistered()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddKeyedSingleton<IOutboxStore, OutboxStore>("default");
		_ = services.AddExactlyOnceMessaging();

		var failures = StartUpFailures(services);

		failures.ShouldContain(static f => f.StartsWith("No inbox store is registered", StringComparison.Ordinal));
		failures.ShouldNotContain(static f => f.StartsWith("No outbox store is registered", StringComparison.Ordinal));
	}

	[Fact]
	public void StartWhenBothStoresAreRegisteredAndNoTransactionalGuaranteeIsRequired()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		RegisterStores(services);
		_ = services.AddExactlyOnceMessaging();

		StartUpFailures(services).ShouldBeEmpty();
	}

	// The stores may be registered after the call as well as before it.
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ReportTheSameStartUpFailuresAsTheGenericOverloadOverTheSameStores(bool storesFirst)
	{
		var generic = new ServiceCollection();
		_ = generic.AddLogging();
		_ = generic.AddExactlyOnceMessaging<OutboxStore, InboxStore>(static o => o.RequireTransactionalExactlyOnce = true);

		var composed = new ServiceCollection();
		_ = composed.AddLogging();
		if (storesFirst)
		{
			RegisterStores(composed);
		}

		_ = composed.AddExactlyOnceMessaging(static o => o.RequireTransactionalExactlyOnce = true);
		if (!storesFirst)
		{
			RegisterStores(composed);
		}

		var expected = StartUpFailures(generic);
		var actual = StartUpFailures(composed);

		// The stores pass every capability guard and offer no transactional seam, so the guarantee-boundary
		// check is the one that speaks, and it must say the same thing on both overloads.
		expected.ShouldHaveSingleItem().ShouldContain("RequireTransactionalExactlyOnce");
		actual.ShouldBe(expected);
	}

	[Fact]
	public void ApplyTheGenericOverloadsDeliveryDefaultsBeforeAnyOtherConfiguration()
	{
		var generic = new ServiceCollection();
		_ = generic.AddLogging();
		_ = generic.AddExactlyOnceMessaging<OutboxStore, InboxStore>();
		using var genericProvider = generic.BuildServiceProvider();
		var defaults = genericProvider.GetRequiredService<IOptions<OutboxDeliveryOptions>>().Value;

		// A provider configured its own batch size BEFORE exactly-once was added; a default must not overwrite it.
		var composed = new ServiceCollection();
		_ = composed.AddLogging();
		RegisterStores(composed);
		_ = composed.Configure<OutboxDeliveryOptions>(static o => o.ProducerBatchSize = 7);
		_ = composed.AddExactlyOnceMessaging();
		using var composedProvider = composed.BuildServiceProvider();
		var options = composedProvider.GetRequiredService<IOptions<OutboxDeliveryOptions>>().Value;

		options.ProducerBatchSize.ShouldBe(7);
		options.PerRunTotal.ShouldBe(defaults.PerRunTotal);
		options.QueueCapacity.ShouldBe(defaults.QueueCapacity);
		options.ConsumerBatchSize.ShouldBe(defaults.ConsumerBatchSize);
		options.MaxAttempts.ShouldBe(defaults.MaxAttempts);
	}

	/// <summary>
	/// The store start-up validates is the store the inbox middleware is given. The middleware takes the
	/// contract without a key and the validators read the "default" key, so the two must resolve to one
	/// instance on every registration path. RED input: inbox delivery registering no non-keyed forwarder, which
	/// leaves the middleware store-less (deduplicating in process memory) behind a host that validated a durable store.
	/// </summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ResolveTheValidatedInboxStoreAsTheStoreThePipelineIsGiven(bool genericOverload)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		if (genericOverload)
		{
			_ = services.AddExactlyOnceMessaging<OutboxStore, InboxStore>();
		}
		else
		{
			RegisterStores(services);
			_ = services.AddExactlyOnceMessaging();
		}

		using var provider = services.BuildServiceProvider();

		provider.GetService<IInboxStore>().ShouldBeSameAs(provider.GetRequiredKeyedService<IInboxStore>("default"));
	}

	/// <summary>
	/// A host that registered its own non-keyed inbox store as well as a "default" one is refused: the
	/// middleware would use the first while every guard inspected the second. RED input: no comparison.
	/// </summary>
	[Fact]
	public void RefuseStartWhenThePipelinesInboxStoreIsNotTheValidatedOne()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IInboxStore, OtherInboxStore>();
		RegisterStores(services);
		_ = services.AddExactlyOnceMessaging();

		// Inbox options are validated once per reader, so the refusal can be reported more than once.
		var failure = StartUpFailures(services).Distinct().ShouldHaveSingleItem();

		failure.ShouldContain(nameof(OtherInboxStore));
		failure.ShouldContain(nameof(InboxStore));
	}

	/// <summary>
	/// The transactional guarantee is refused for a store that declares only the seam the middleware does not
	/// take the atomic path on, and admitted for one that declares the seam it does. RED input: accepting either seam.
	/// </summary>
	[Theory]
	[InlineData(false, false)]
	[InlineData(true, true)]
	public void RequireTheTransactionalSeamTheMiddlewareBranchesOn(bool scoped, bool starts)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddKeyedSingleton<IOutboxStore, OutboxStore>("default");
		_ = scoped
			? services.AddKeyedSingleton<IInboxStore, ScopedTransactionalInboxStore>("default")
			: services.AddKeyedSingleton<IInboxStore, TransactionalOnlyInboxStore>("default");
		_ = services.AddDispatch(static d => _ = d.UseInbox());
		_ = services.AddExactlyOnceMessaging(static o => o.RequireTransactionalExactlyOnce = true);

		var failures = StartUpFailures(services);

		if (starts)
		{
			failures.ShouldBeEmpty();
		}
		else
		{
			failures.ShouldHaveSingleItem().ShouldContain("RequireTransactionalExactlyOnce");
		}
	}

	/// <summary>
	/// The transactional guarantee is delivered by the inbox middleware and by nothing else, so a host that
	/// requires it and has not placed the inbox in its pipeline is refused: it would otherwise start, report a
	/// transactional store, and deduplicate nothing. RED input: the flag checking the store alone.
	/// </summary>
	[Fact]
	public void RefuseTheTransactionalGuaranteeWhenTheInboxIsNotInThePipeline()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddKeyedSingleton<IOutboxStore, OutboxStore>("default");
		_ = services.AddKeyedSingleton<IInboxStore, ScopedTransactionalInboxStore>("default");
		_ = services.AddDispatch(static _ => { });
		_ = services.AddExactlyOnceMessaging(static o => o.RequireTransactionalExactlyOnce = true);

		StartUpFailures(services).ShouldHaveSingleItem().ShouldContain("UseInbox");
	}

	/// <summary>
	/// A default is a default on every registration path: delivery configuration a host made BEFORE adding
	/// exactly-once is kept, for the outbox and the inbox, on both overloads. RED input: the generic overload
	/// appending its defaults after the host's configuration, which overwrites it.
	/// </summary>
	[Theory]
	[InlineData(true, true)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	[InlineData(false, false)]
	public void KeepDeliveryConfigurationMadeBeforeExactlyOnceWasAdded(bool genericOverload, bool inbox)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = inbox
			? services.Configure<InboxOptions>(static o => o.Capacity.ProducerBatchSize = 7)
			: services.Configure<OutboxDeliveryOptions>(static o => o.ProducerBatchSize = 7);
		if (genericOverload)
		{
			_ = services.AddExactlyOnceMessaging<OutboxStore, InboxStore>();
		}
		else
		{
			RegisterStores(services);
			_ = services.AddExactlyOnceMessaging();
		}

		using var provider = services.BuildServiceProvider();

		var kept = inbox
			? provider.GetRequiredService<IOptions<InboxOptions>>().Value.Capacity.ProducerBatchSize
			: provider.GetRequiredService<IOptions<OutboxDeliveryOptions>>().Value.ProducerBatchSize;
		kept.ShouldBe(7);
	}

	private static void RegisterStores(IServiceCollection services)
	{
		_ = services.AddKeyedSingleton<IOutboxStore, OutboxStore>("default");
		_ = services.AddKeyedSingleton<IInboxStore, InboxStore>("default");
	}

	private static string[] StartUpFailures(IServiceCollection services)
	{
		using var provider = services.BuildServiceProvider();
		var validator = provider.GetRequiredService<IStartupValidator>();
		try
		{
			validator.Validate();
			return [];
		}
		catch (OptionsValidationException single)
		{
			return [.. single.Failures.Order(StringComparer.Ordinal)];
		}
		catch (AggregateException many)
		{
			return [.. many.InnerExceptions.OfType<OptionsValidationException>().SelectMany(static e => e.Failures)
				.Order(StringComparer.Ordinal)];
		}
	}

	private static bool IsStore(ServiceDescriptor descriptor) =>
		descriptor.IsKeyedService && (descriptor.ServiceType == typeof(IOutboxStore) || descriptor.ServiceType == typeof(IInboxStore));

	// Service type, lifetime and how it is supplied, as a sorted multiset: the order of registration is not
	// part of the comparison because this overload deliberately places its defaults first.
	private static string[] Shape(IEnumerable<ServiceDescriptor> descriptors) =>
		[.. descriptors
			.Select(static d =>
				$"{d.ServiceType.FullName}|{d.Lifetime}|{(d.IsKeyedService ? d.ServiceKey : null)}|" +
				$"{(d.IsKeyedService ? d.KeyedImplementationType : d.ImplementationType)?.FullName ?? (d.IsKeyedService ? d.KeyedImplementationInstance : d.ImplementationInstance)?.GetType().FullName ?? "factory"}")
			.Order(StringComparer.Ordinal)];

	private sealed class OutboxStore : IOutboxStore, IDeadLetterableOutboxStore
	{
		public ValueTask<OutboxCompletionOutcome> MarkDeadLetteredAsync(
			string messageId, string reason, int attemptCount, CancellationToken cancellationToken) => default;

		public ValueTask StageMessageAsync(OutboundMessage message, CancellationToken cancellationToken) => default;

		public ValueTask EnqueueAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) => default;

		public ValueTask<IEnumerable<OutboundMessage>> GetUnsentMessagesAsync(int batchSize, CancellationToken cancellationToken) =>
			new([]);

		public ValueTask MarkSentAsync(string messageId, CancellationToken cancellationToken) => default;

		public ValueTask MarkFailedAsync(string messageId, string errorMessage, int retryCount, CancellationToken cancellationToken) =>
			default;
	}

	private class InboxStore : IInboxStore, IInboxStoreCapabilities
	{
		public bool SupportsClaim => true;

		public bool SupportsLeasedClaim => false;

		public bool SupportsProcessingTracking => true;

		public virtual bool SupportsTransactional => false;

		public virtual bool SupportsScopedTransactional => false;

		public bool SupportsBackoffScheduling => false;

		public ValueTask<InboxEntry> CreateEntryAsync(
			string messageId, string handlerType, string messageType, byte[] payload, IDictionary<string, object> metadata,
			CancellationToken cancellationToken) => throw new NotSupportedException();

		public ValueTask MarkProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) => default;

		public ValueTask<bool> TryMarkAsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			new(true);

		public ValueTask<bool> IsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			new(false);

		public ValueTask<InboxEntry?> GetEntryAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			new((InboxEntry?)null);

		public ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(
			string messageId, string handlerType, string errorMessage, CancellationToken cancellationToken) => default;
	}

	// Declares the transactional seam the middleware does NOT branch on.
	private sealed class TransactionalOnlyInboxStore : InboxStore
	{
		public override bool SupportsTransactional => true;
	}

	private sealed class ScopedTransactionalInboxStore : InboxStore
	{
		public override bool SupportsTransactional => true;

		public override bool SupportsScopedTransactional => true;
	}

	private sealed class OtherInboxStore : InboxStore;
}
