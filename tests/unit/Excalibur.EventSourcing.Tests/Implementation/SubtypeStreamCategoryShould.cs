// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

// A repository is registered for one aggregate type and validates THAT type. Every read of the category
// at run time resolves the instance's own type instead. Those are the same type only while the instance
// is exactly the registered one, so a subclass diverges: the write addresses one category and the read
// addresses another, for one key, with no error and no log. The aggregate comes back at version 0,
// business logic re-runs against nothing, and the next save lands in a third place.
//
// Subclassing a public abstract aggregate base is ordinary C#, and declaring a category on the subclass
// looks deliberate and reasonable. The attribute is not inherited, which is right -- two aggregates
// sharing a base must not share one category -- and that is precisely what makes the ATTRIBUTED subclass
// the silent case while the unattributed one is loud.

using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Implementation;
using Excalibur.EventSourcing.InMemory;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.Implementation;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class SubtypeStreamCategoryShould
{
	[Fact]
	public async Task RefuseToSaveAnInstanceWhoseCategoryIsNotTheRegisteredOne()
	{
		// SAFETY. The repository was registered for Order, so it addresses "order". A PriorityOrder
		// declares its own category and must not be written through this repository: the write would go to
		// "priority-order" while every read through the same repository addresses "order".
		await using var provider = Compose(es => es.AddRepository<Order, string>(id => new Order(id)));
		var priority = new PriorityOrder("o-1");
		priority.Touch();

		var repository = provider.GetRequiredService<IEventSourcedRepository<Order, string>>();
		var thrown = await Should.ThrowAsync<InvalidOperationException>(
			async () => await repository.SaveAsync(priority, CancellationToken.None));

		thrown.Message.ShouldContain("priority-order");
		thrown.Message.ShouldContain("order");
	}

	[Fact]
	public async Task NotWriteToACategoryTheRepositoryCannotRead()
	{
		// The same defect stated as the consequence rather than the refusal, because the refusal is one
		// implementation of it. Whatever the repository does with the instance, it must never leave events
		// under a category its own reads do not address -- that is the unrecoverable half: the key looks
		// empty forever while the events exist.
		await using var provider = Compose(es => es.AddRepository<Order, string>(id => new Order(id)));
		var priority = new PriorityOrder("o-1");
		priority.Touch();

		var repository = provider.GetRequiredService<IEventSourcedRepository<Order, string>>();
		try
		{
			_ = await repository.SaveAsync(priority, CancellationToken.None);
		}
		catch (InvalidOperationException)
		{
			// Refusing is the intended behaviour. The assertion below holds either way.
		}

		var store = provider.GetRequiredKeyedService<IEventStore>("default");
		var orphaned = await store.LoadAsync("o-1", "priority-order", CancellationToken.None);
		orphaned.ShouldBeEmpty("a save must not leave events under a category this repository never reads");
	}

	[Fact]
	public async Task StillRoundTripTheRegisteredTypeItself()
	{
		// LIVENESS, and it is the arm that makes the two above discriminating: a repository that refused
		// every save, or wrote nothing at all, would satisfy both of them.
		await using var provider = Compose(es => es.AddRepository<Order, string>(id => new Order(id)));
		var order = new Order("o-2");
		order.Touch();

		var repository = provider.GetRequiredService<IEventSourcedRepository<Order, string>>();
		_ = await repository.SaveAsync(order, CancellationToken.None);

		var store = provider.GetRequiredKeyedService<IEventStore>("default");
		(await store.LoadAsync("o-2", "order", CancellationToken.None)).Count.ShouldBe(1);
		(await repository.GetByIdAsync("o-2", CancellationToken.None)).ShouldNotBeNull().Version.ShouldBe(1);
	}

	[Fact]
	public async Task RefuseAFactoryThatReturnsASubtype()
	{
		// The quieter entry to the same divergence, which needs no subclass declaration at the call site:
		// a factory returning a subtype makes the READ side diverge too, so a repository registered for
		// Order would construct a PriorityOrder and read "priority-order" while its writes addressed
		// "order". Refusing at the first construction is loud; discovering it from an empty history is not.
		await using var provider = Compose(es => es.AddRepository<Order, string>(id => new PriorityOrder(id)));
		var repository = provider.GetRequiredService<IEventSourcedRepository<Order, string>>();

		var thrown = await Should.ThrowAsync<InvalidOperationException>(
			async () => await repository.GetByIdAsync("o-3", CancellationToken.None));

		thrown.Message.ShouldContain("priority-order");
	}

	[Fact]
	public void AdmitATypeThatSuppliesItsOwnCategoryWithNoAttribute()
	{
		// LIVENESS, and it binds an exemption the registration gate makes DELIBERATELY: a type implementing
		// the aggregate contracts directly supplies its category per instance and is never asked for an
		// attribute. The gate returns early for those. A repository that demanded one would refuse a
		// registration the gate admits -- which is the same contradiction as a gate asking for an attribute
		// while the documentation advertises another source, arriving one layer down.
		//
		// RED against resolving the category unconditionally from the attribute: the constructor throws.
		var repository = ConstructDirectly();

		repository.ShouldNotBeNull();
	}

	[Fact]
	public async Task HoldADirectImplementorToTheCategoryItsFirstInstanceReported()
	{
		// SAFETY for the exemption above. The category is not knowable from the type, so it is latched from
		// the first instance; a later instance reporting another one is still refused. Without this, the
		// exemption would be a hole exactly the size of the defect the guard exists to close.
		var repository = ConstructDirectly();
		_ = await repository.SaveAsync(new SelfNaming("s-1", "self-named"), CancellationToken.None);

		var thrown = await Should.ThrowAsync<InvalidOperationException>(
			async () => await repository.SaveAsync(new SelfNaming("s-2", "something-else"), CancellationToken.None));

		thrown.Message.ShouldContain("something-else");
		thrown.Message.ShouldContain("first instance");
	}

	[Fact]
	public async Task RefuseToSaveWhenTheReportedCategoryChangesDuringTheSave()
	{
		// A VARYING CATEGORY IS REFUSED, NOT MIS-ADDRESSED, and this arm records which check does it. The
		// save captures the category and EnsureSaveUnchanged compares the live property against that
		// capture before appending; a value that moved means the identity the save was planned against no
		// longer holds, so it refuses rather than writing somewhere the plan never named.
		//
		// WRITTEN FIRST TO ASSERT THE WRONG THING. I expected the save to SUCCEED under the validated
		// category, on the reasoning that the guard captures one value and the rest of the save uses it.
		// That is true of the capture and it is not the whole behaviour: the equality check is a stronger
		// response than addressing-by-the-capture, because it refuses the operation instead of completing
		// one whose premise changed. Keeping the arm pointed at the refusal records the real contract.
		//
		// It still earns its place against a capture-less save path. Capturing the category once is what
		// gives EnsureSaveUnchanged something stable to compare to; a save that re-read the property at
		// every use would have no single planned identity for this check to defend.
		await using var provider = Compose(_ => { });
		var varying = new VaryingCategory("v-1");
		var repository = new EventSourcedRepository<VaryingCategory, string>(
			provider.GetRequiredKeyedService<IEventStore>("default"),
			provider.GetRequiredService<IEventSerializer>(),
			_ => varying,
			provider.GetRequiredService<IOptions<EventSourcedRepositoryOptions>>(),
			provider.GetRequiredService<ITenantContext>());

		var thrown = await Should.ThrowAsync<InvalidOperationException>(
			async () => await repository.SaveAsync(varying, CancellationToken.None));

		thrown.Message.ShouldContain("save identity changed");

		// AND NOTHING WAS WRITTEN under any of the categories the property reported. The refusal is worth
		// little if the events landed somewhere first: this is the half that distinguishes "refused" from
		// "refused after writing".
		var store = provider.GetRequiredKeyedService<IEventStore>("default");
		for (var read = 1; read <= 20; read++)
		{
			(await store.LoadAsync("v-1", $"varying-{read}", CancellationToken.None)).ShouldBeEmpty(
				$"no events may exist under 'varying-{read}': the save was refused, so it must have "
				+ "written nothing anywhere");
		}
	}

	[Theory]
	// A category the attribute refuses must not reach the latch either, because the latch writes it into
	// every stream key and snapshot row for the life of the repository.
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("orders/2024")]
	[InlineData("-leading")]
	[InlineData("trailing-")]
	[InlineData("two words")]
	public async Task RefuseACategoryTheAttributeWouldNotAccept(string category)
	{
		// The only other guard on this value refuses a whitespace-SURROUNDED string and passes "" and
		// "   " by documented design, so before the latch validated, each of these was written verbatim
		// into storage.
		var repository = ConstructDirectly(category);

		var thrown = await Should.ThrowAsync<ArgumentException>(
			async () => await repository.SaveAsync(new SelfNaming("s-1", category), CancellationToken.None));

		ShouldComeFromTheLatch(thrown);
	}

	[Fact]
	public async Task RefuseANullCategoryRatherThanLatchIt()
	{
		// The silent case, and the reason this arm is separate. The category is declared non-nullable, so
		// a null is one WARNING away rather than an error. A latched null would then pass the divergence
		// check for every later instance, because that check is a string comparison and
		// string.Equals(null, null, Ordinal) is TRUE -- two instances both reporting null would compare as
		// AGREEING and share a stream with no error.
		var repository = ConstructDirectly(null!);

		var thrown = await Should.ThrowAsync<ArgumentException>(
			async () => await repository.SaveAsync(new SelfNaming("s-1", null!), CancellationToken.None));

		ShouldComeFromTheLatch(thrown);
	}

	[Fact]
	public async Task RefuseACategoryLongerThanTheAttributeAdmits()
	{
		// Its own refusal message says why: the name must fit every provider's key without being
		// shortened. A latched 300-character category can exceed a provider's key column, and nothing
		// between the latch and storage would notice.
		var category = new string('a', 300);
		var repository = ConstructDirectly(category);

		var thrown = await Should.ThrowAsync<ArgumentException>(
			async () => await repository.SaveAsync(new SelfNaming("s-1", category), CancellationToken.None));

		ShouldComeFromTheLatch(thrown);
	}

	[Fact]
	public async Task DiagnoseAPerKeyCategoryAsVaryingRatherThanAsASubtype()
	{
		// A category derived from the aggregate's own key -- "each order gets its own stream" -- is the
		// most likely wrong implementation, reads as good practice, and is WELL-FORMED: "order-s-1" passes
		// the addressability validator, so finding 3's check cannot see it. The divergence check does
		// catch it, but only at the SECOND distinct key, and its message was subtype-shaped: it told the
		// caller to register a repository for the other type, which is impossible advice here because
		// there is no other type. The caller would have debugged the wrong thing.
		var repository = ConstructDirectly();
		_ = await repository.SaveAsync(new SelfNaming("s-1", "order-s-1"), CancellationToken.None);

		var thrown = await Should.ThrowAsync<InvalidOperationException>(
			async () => await repository.SaveAsync(new SelfNaming("s-2", "order-s-2"), CancellationToken.None));

		thrown.Message.ShouldContain(
			"varying between instances of one type",
			Case.Sensitive,
			"the same type reporting two categories cannot be a subtype or registration mistake, so the "
			+ "message must name the cause it actually is");
		thrown.Message.ShouldNotContain(
			"Register a repository for",
			Case.Sensitive,
			"that remedy is impossible here and would send the caller to debug a registration that is "
			+ "correct");
	}

	/// <summary>
	/// Asserts the refusal came from the latch rather than from a guard further down.
	/// </summary>
	/// <param name="thrown">The exception the save produced.</param>
	/// <remarks>
	/// WITHOUT THIS, THREE OF THESE ARMS WERE VACUOUS, and they were measured so. An empty, whitespace or
	/// null category is also refused with no latch validation at all -- later, by the event store's own
	/// ArgumentException.ThrowIfNullOrWhiteSpace on its aggregateType parameter. Both paths raise
	/// ArgumentException, so an arm asserting only the exception TYPE passed against the unvalidated
	/// latch: right outcome, wrong reason, and blind to the defect it was written for.
	/// <para>
	/// ParamName is the discriminator because the two guards name different parameters: the store's is its
	/// own lowercase parameter, and the latch's is nameof the interface MEMBER. The difference is only in
	/// case, which makes it exactly the kind of thing a later reader normalises -- so it is load-bearing
	/// and said so here. Changing either name without changing the other turns three arms vacuous again
	/// and nothing else in the suite will notice.
	/// </para>
	/// </remarks>
	private static void ShouldComeFromTheLatch(ArgumentException thrown) =>
		thrown.ParamName.ShouldBe(
			nameof(IAggregateSnapshotSupport.AggregateType),
			"the refusal must come from the latch validating the reported category, not from a guard "
			+ "further down that happens to reject the same value for its own reasons");

	private static EventSourcedRepository<SelfNaming, string> ConstructDirectly(string category = "self-named")
	{
		var provider = Compose(_ => { });
		return new EventSourcedRepository<SelfNaming, string>(
			provider.GetRequiredKeyedService<IEventStore>("default"),
			provider.GetRequiredService<IEventSerializer>(),
			id => new SelfNaming(id, category),
			provider.GetRequiredService<IOptions<EventSourcedRepositoryOptions>>(),
			provider.GetRequiredService<ITenantContext>());
	}

	private static ServiceProvider Compose(Action<IEventSourcingBuilder> configure)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			_ = es.UseInMemory();
			_ = es.RegisterEventTypes(typeof(Touched));
			configure(es);
		}));
		return services.BuildServiceProvider();
	}

	[MessageName("Tests.SubtypeStreamCategory.Touched")]
	internal sealed record Touched : DomainEvent;

	[StreamName("order")]
	internal class Order(string id) : AggregateRoot<string>(id)
	{
		public void Touch() => RaiseEvent(new Touched());

		protected override bool ApplyEventInternal(IDomainEvent @event) => @event is Touched;
	}

	// Declares its own category, which is the reasonable thing to write and the thing that diverges.
	[StreamName("priority-order")]
	internal sealed class PriorityOrder(string id) : Order(id);

	// Violates the contract on purpose: its category changes on EVERY READ. A real consumer would not write
	// this deliberately, but the specification can only ASK a direct implementor for a constant -- nothing
	// enforces it -- so this is the shape that distinguishes a captured category from a re-read one. Every
	// other fixture in this suite reports a fixed value and therefore cannot.
	private sealed class VaryingCategory(string id) : IAggregateRoot<string>, IAggregateSnapshotSupport
	{
		private readonly List<IDomainEvent> _uncommitted = [new Touched()];
		private int _reads;

		public string Id { get; } = id;

		string IAggregateRoot.Id => Id;

		public long Version => 0;

		/// <summary>Gets the next category, which differs from the one before it.</summary>
		public string NextCategory => $"varying-{_reads + 1}";

		public string AggregateType => $"varying-{++_reads}";

		public string? ETag { get; set; }

		public IReadOnlyList<IDomainEvent> GetUncommittedEvents() => _uncommitted;

		public void MarkEventsAsCommitted() => _uncommitted.Clear();

		public void ApplyEvent(IDomainEvent eventData) { }

		public object? GetService(Type serviceType) => null;

		public void LoadFromHistory(IEnumerable<HistoricEvent> history) { }

		public void LoadFromSnapshot(ISnapshot snapshot) { }

		public ISnapshot CreateSnapshot() => throw new NotSupportedException();
	}

	// Implements the aggregate contracts DIRECTLY instead of deriving the framework base, which the
	// registration gate exempts from declaring an attribute: such a type supplies its category itself. The
	// category is a constructor argument here only so one arm can produce two instances that disagree.
	internal sealed class SelfNaming(string id, string category) : IAggregateRoot<string>, IAggregateSnapshotSupport
	{
		private readonly List<IDomainEvent> _uncommitted = [new Touched()];

		public string Id { get; } = id;

		string IAggregateRoot.Id => Id;

		public long Version => 0;

		public string AggregateType { get; } = category;

		public string? ETag { get; set; }

		public IReadOnlyList<IDomainEvent> GetUncommittedEvents() => _uncommitted;

		public void MarkEventsAsCommitted() => _uncommitted.Clear();

		public void ApplyEvent(IDomainEvent eventData) { }

		public object? GetService(Type serviceType) => null;

		public void LoadFromHistory(IEnumerable<HistoricEvent> history) { }

		public void LoadFromSnapshot(ISnapshot snapshot) { }

		public ISnapshot CreateSnapshot() => throw new NotSupportedException();
	}
}
