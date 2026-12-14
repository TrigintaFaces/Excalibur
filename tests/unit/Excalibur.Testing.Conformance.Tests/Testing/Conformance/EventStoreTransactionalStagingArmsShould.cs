// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;

using Excalibur.EventSourcing;
using Excalibur.Testing;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace Excalibur.Tests.Testing.Conformance;

/// <summary>
/// Proves the transactional-staging arms of <see cref="EventStoreConformanceTestKit"/> are non-vacuous.
/// </summary>
/// <remarks>
/// <para>
/// These are tests of the INSTRUMENT, not evidence about any provider's atomicity. Each mutant below
/// leaves every type present and both contract members intact, and differs only in the ORDER the store
/// commits relative to invoking the staging callback — which is exactly the difference an arm asserting
/// "the events arrived and a message was staged" cannot see, because both orders succeed identically on
/// the happy path.
/// </para>
/// <para>
/// The decisive arm is <see cref="SequentialAppendFirst"/>: a store that appends, commits, then stages.
/// If the kit's atomicity arm stays green under it, the arm is a presence check.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "Regression")]
public sealed class EventStoreTransactionalStagingArmsShould
{
	[Fact]
	public async Task PassEveryArmOnAnAtomicStore()
	{
		var probe = Atomic();

		await probe.AppendWithOutboxStagingAsync_ShouldPersistEvents_WhenStagingSucceeds().ConfigureAwait(false);
		await probe.AppendWithOutboxStagingAsync_ShouldPersistNoEvents_WhenStagingFails().ConfigureAwait(false);
		await probe.AppendWithOutboxStagingAsync_ShouldNotStage_WhenTheVersionCheckFails().ConfigureAwait(false);
	}

	// THE DECISIVE MUTANT. Append and commit, then stage and commit — every type present, both members
	// intact, and the happy path indistinguishable from the atomic store above.
	[Fact]
	public async Task FailTheAtomicityArmOnASequentialStore()
	{
		var error = await Should.ThrowAsync<TestFixtureAssertionException>(
			Probe(FakeStoreMode.SequentialAppendFirst)
				.AppendWithOutboxStagingAsync_ShouldPersistNoEvents_WhenStagingFails).ConfigureAwait(false);

		error.Message.ShouldContain(
			"persisted after outbox staging failed",
			Case.Sensitive,
			"the failure must name the events that survived a staging fault, which is the whole difference "
			+ "between an atomic store and a sequential one");
	}

	// The same sequential store passes the SUCCESS arm, which is why the failure direction is the one that
	// carries the property. Asserting the success direction twice would certify this store as atomic.
	[Fact]
	public async Task PassTheSuccessArmOnTheSameSequentialStore() =>
		await Probe(FakeStoreMode.SequentialAppendFirst)
			.AppendWithOutboxStagingAsync_ShouldPersistEvents_WhenStagingSucceeds().ConfigureAwait(false);

	[Fact]
	public async Task FailTheAtomicityArmWhenStagingIsNeverInvoked()
	{
		var error = await Should.ThrowAsync<TestFixtureAssertionException>(
			Probe(FakeStoreMode.NeverStages)
				.AppendWithOutboxStagingAsync_ShouldPersistNoEvents_WhenStagingFails).ConfigureAwait(false);

		error.Message.ShouldContain(
			"never ran",
			Case.Sensitive,
			"a store that never invokes staging leaves an empty stream for the opposite reason, and the arm "
			+ "must refuse that rather than read it as a successful rollback");
	}

	[Fact]
	public async Task FailTheSuccessArmWhenTheStoreReportsSuccessWithoutAppending()
	{
		var error = await Should.ThrowAsync<TestFixtureAssertionException>(
			Probe(FakeStoreMode.SuccessWithoutAppending)
				.AppendWithOutboxStagingAsync_ShouldPersistEvents_WhenStagingSucceeds).ConfigureAwait(false);

		error.Message.ShouldContain("must persist its events", Case.Sensitive);
	}

	[Fact]
	public async Task FailTheConflictArmWhenStagingPrecedesTheVersionCheck()
	{
		var error = await Should.ThrowAsync<TestFixtureAssertionException>(
			Probe(FakeStoreMode.StagesBeforeVersionCheck)
				.AppendWithOutboxStagingAsync_ShouldNotStage_WhenTheVersionCheckFails).ConfigureAwait(false);

		error.Message.ShouldContain(
			"ran for an append the store then refused",
			Case.Sensitive,
			"staging before the version check leaves the consumer's outbox announcing events the store "
			+ "never wrote");
	}

	// THE CONTROL FOR THE GATE ITSELF, and the reason the arms probe the capability instead of testing the
	// type. A decorator is not assignable to ITransactionalEventStore — none of the shipping ones are — yet
	// it answers for the transactional store it wraps. Under a type test every arm here would DECLINE and
	// report that silence as conformance; under the capability probe they run and hold the decorated store
	// to the contract.
	[Fact]
	public async Task ExecuteEveryArmThroughADecoratorThatIsNotItselfTransactional()
	{
		var decorated = new CapabilityForwardingDecorator(new FakeTransactionalStore(FakeStoreMode.Atomic));

		// Asserted by reflection because `decorated is ITransactionalEventStore` does not compile: the
		// compiler itself reports CS0184, "the given expression is never of the provided type". That is the
		// premise of this control stated as strongly as it can be — a type-test gate on a decorator is
		// statically incapable of ever seeing the capability.
		typeof(ITransactionalEventStore).IsAssignableFrom(decorated.GetType()).ShouldBeFalse(
			"a type test on the decorator sees nothing, so an arm gated on one would skip every decorated "
			+ "transactional store");
		decorated.GetService(typeof(ITransactionalEventStore)).ShouldBeAssignableTo<ITransactionalEventStore>(
			"while the capability probe reaches the store beneath it");

		var probe = new StagingProbe(decorated);

		await probe.AppendWithOutboxStagingAsync_ShouldPersistEvents_WhenStagingSucceeds().ConfigureAwait(false);
		await probe.AppendWithOutboxStagingAsync_ShouldPersistNoEvents_WhenStagingFails().ConfigureAwait(false);
		await probe.AppendWithOutboxStagingAsync_ShouldNotStage_WhenTheVersionCheckFails().ConfigureAwait(false);
	}

	// A decorated SEQUENTIAL store still reddens the atomicity arm, so the control above is not passing
	// merely because decoration makes the arms inert.
	[Fact]
	public async Task StillFailTheAtomicityArmThroughADecoratorOverASequentialStore()
	{
		var decorated = new CapabilityForwardingDecorator(
			new FakeTransactionalStore(FakeStoreMode.SequentialAppendFirst));

		var error = await Should.ThrowAsync<TestFixtureAssertionException>(
			new StagingProbe(decorated).AppendWithOutboxStagingAsync_ShouldPersistNoEvents_WhenStagingFails)
			.ConfigureAwait(false);

		error.Message.ShouldContain("persisted after outbox staging failed", Case.Sensitive);
	}

	// A store without the capability is fully conforming: every arm declines rather than failing, and the
	// decline is recorded in the ledger rather than returning silently.
	[Fact]
	public async Task DeclineEveryArmOnAStoreWithoutTheCapability()
	{
		var probe = new StagingProbe(new NonTransactionalStore());

		await probe.AppendWithOutboxStagingAsync_ShouldPersistEvents_WhenStagingSucceeds().ConfigureAwait(false);
		await probe.AppendWithOutboxStagingAsync_ShouldPersistNoEvents_WhenStagingFails().ConfigureAwait(false);
		await probe.AppendWithOutboxStagingAsync_ShouldNotStage_WhenTheVersionCheckFails().ConfigureAwait(false);
	}

	private static StagingProbe Atomic() => Probe(FakeStoreMode.Atomic);

	private static StagingProbe Probe(FakeStoreMode mode) => new(new FakeTransactionalStore(mode));

	private enum FakeStoreMode
	{
		/// <summary>Nothing is committed until staging has returned, so a staging fault discards the batch.</summary>
		Atomic,

		/// <summary>Appends and commits, then stages — the mutant the atomicity arm exists to catch.</summary>
		SequentialAppendFirst,

		/// <summary>Reports a committed append without writing the events.</summary>
		SuccessWithoutAppending,

		/// <summary>Stages before the optimistic-concurrency check, so a refused append stages anyway.</summary>
		StagesBeforeVersionCheck,

		/// <summary>Never invokes the staging callback at all.</summary>
		NeverStages,
	}

	private sealed class StagingProbe(IEventStore store) : EventStoreConformanceTestKit
	{
		protected override void ConfigureProvider(IServiceCollection services) =>
			services.AddSingleton(store);
	}

	private sealed class FakeTransactionalStore(FakeStoreMode mode) : IEventStore, ITransactionalEventStore
	{
		private readonly List<StoredEvent> _committed = [];

		public ValueTask<AppendResult> AppendAsync(string aggregateId, string aggregateType,
			IEnumerable<EventData> events, long expectedVersion, CancellationToken cancellationToken) =>
			ValueTask.FromResult(Commit(aggregateId, aggregateType, events));

		public async ValueTask<AppendResult> AppendWithOutboxStagingAsync(string aggregateId,
			string aggregateType, IEnumerable<EventData> events, long expectedVersion,
			Func<IDbTransaction, CancellationToken, ValueTask> stageOutbox,
			CancellationToken cancellationToken)
		{
			var batch = events.ToList();
			var current = CurrentVersion(aggregateId, aggregateType);
			var staged = false;

			if (mode == FakeStoreMode.StagesBeforeVersionCheck)
			{
				await stageOutbox(new FakeTransaction(), cancellationToken).ConfigureAwait(false);
				staged = true;
			}

			if (current != expectedVersion)
			{
				return AppendResult.CreateConcurrencyConflict(expectedVersion, current);
			}

			if (mode == FakeStoreMode.SequentialAppendFirst)
			{
				// The events are committed on their own unit of work BEFORE staging is attempted, so a
				// staging fault cannot take them back.
				var sequential = Commit(aggregateId, aggregateType, batch);
				await stageOutbox(new FakeTransaction(), cancellationToken).ConfigureAwait(false);
				return sequential;
			}

			if (!staged && mode != FakeStoreMode.NeverStages)
			{
				// Atomic: a fault here returns before anything is committed, which is how this fake models
				// a rollback.
				await stageOutbox(new FakeTransaction(), cancellationToken).ConfigureAwait(false);
			}

			return mode == FakeStoreMode.SuccessWithoutAppending
				? AppendResult.CreateSuccess(current + batch.Count, null, null)
				: Commit(aggregateId, aggregateType, batch);
		}

		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string aggregateId, string aggregateType,
			CancellationToken cancellationToken) => LoadAsync(aggregateId, aggregateType, -1, cancellationToken);

		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string aggregateId, string aggregateType,
			long fromVersion, CancellationToken cancellationToken) =>
			ValueTask.FromResult<IReadOnlyList<StoredEvent>>(_committed
				.Where(e => e.AggregateId == aggregateId && e.AggregateType == aggregateType
					&& e.Version > fromVersion)
				.ToArray());

		private long CurrentVersion(string aggregateId, string aggregateType) => _committed
			.Where(e => e.AggregateId == aggregateId && e.AggregateType == aggregateType)
			.Select(static e => e.Version)
			.DefaultIfEmpty(-1)
			.Max();

		private AppendResult Commit(string aggregateId, string aggregateType, IEnumerable<EventData> events)
		{
			var version = CurrentVersion(aggregateId, aggregateType);
			foreach (var e in events)
			{
				version++;
				_committed.Add(new StoredEvent(e.EventId, aggregateId, aggregateType, e.EventType,
					e.Data.ToArray(), null, version, e.OccurredAt));
			}

			return AppendResult.CreateSuccess(version, null, null);
		}
	}

	/// <summary>
	/// A decorator in the shape every shipping one takes: NOT assignable to the capability interface,
	/// answering for the store it wraps through the capability probe.
	/// </summary>
	/// <remarks>
	/// Hand-implemented rather than derived from a shipping decorator base, so the arms bind the
	/// <see cref="IEventStore"/> contract itself rather than re-testing a first-party base that already
	/// supplies the forwarding.
	/// </remarks>
	private sealed class CapabilityForwardingDecorator(IEventStore inner) : IEventStore
	{
		public object? GetService(Type serviceType)
		{
			ArgumentNullException.ThrowIfNull(serviceType);

			return serviceType.IsInstanceOfType(this) ? this : inner.GetService(serviceType);
		}

		public ValueTask<AppendResult> AppendAsync(string aggregateId, string aggregateType,
			IEnumerable<EventData> events, long expectedVersion, CancellationToken cancellationToken) =>
			inner.AppendAsync(aggregateId, aggregateType, events, expectedVersion, cancellationToken);

		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string aggregateId, string aggregateType,
			CancellationToken cancellationToken) =>
			inner.LoadAsync(aggregateId, aggregateType, cancellationToken);

		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string aggregateId, string aggregateType,
			long fromVersion, CancellationToken cancellationToken) =>
			inner.LoadAsync(aggregateId, aggregateType, fromVersion, cancellationToken);
	}

	private sealed class NonTransactionalStore : IEventStore
	{
		private readonly List<StoredEvent> _events = [];

		public ValueTask<AppendResult> AppendAsync(string aggregateId, string aggregateType,
			IEnumerable<EventData> events, long expectedVersion, CancellationToken cancellationToken)
		{
			var version = expectedVersion;
			foreach (var e in events)
			{
				version++;
				_events.Add(new StoredEvent(e.EventId, aggregateId, aggregateType, e.EventType,
					e.Data.ToArray(), null, version, e.OccurredAt));
			}

			return ValueTask.FromResult(AppendResult.CreateSuccess(version, null, null));
		}

		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string aggregateId, string aggregateType,
			CancellationToken cancellationToken) => LoadAsync(aggregateId, aggregateType, -1, cancellationToken);

		public ValueTask<IReadOnlyList<StoredEvent>> LoadAsync(string aggregateId, string aggregateType,
			long fromVersion, CancellationToken cancellationToken) =>
			ValueTask.FromResult<IReadOnlyList<StoredEvent>>(_events
				.Where(e => e.AggregateId == aggregateId && e.AggregateType == aggregateType
					&& e.Version > fromVersion)
				.ToArray());
	}

	private sealed class FakeTransaction : IDbTransaction
	{
		public IDbConnection? Connection => null;

		public IsolationLevel IsolationLevel => IsolationLevel.Serializable;

		public void Commit()
		{
		}

		public void Rollback()
		{
		}

		public void Dispose()
		{
		}
	}
}
