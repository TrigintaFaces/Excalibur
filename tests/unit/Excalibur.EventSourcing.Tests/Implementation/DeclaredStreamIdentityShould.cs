// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.InMemory;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.EventSourcing.Tests.Implementation;

/// <summary>
/// A stream is addressed by a name the aggregate declares and a key formatted with the invariant culture,
/// never by the CLR type name or a key's default ToString. Composed through the production registration path.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class DeclaredStreamIdentityShould
{
	// SAFETY: an aggregate that declares no name is refused when the repository is registered.
	[Fact]
	public void RefuseToRegisterAnAggregateWithNoDeclaredName()
	{
		var thrown = Should.Throw<InvalidOperationException>(() => Compose(es => es.AddRepository<Undeclared, string>(id => new Undeclared(id))));

		thrown.Message.ShouldContain(nameof(Undeclared));

		// [StreamName], not [MessageName]. The old assertion named the latter and would STILL PASS against
		// the current message, because its explanatory half mentions [MessageName] to say that it no longer
		// names a stream. An assertion that passes on a sentence telling the reader the opposite of what the
		// assertion means is satisfied for the wrong reason, so it names the attribute a caller must add.
		thrown.Message.ShouldContain(
			"[StreamName(",
			Case.Sensitive,
			"the refusal must name the attribute the caller has to add, not the one they must stop using");
	}

	// SAFETY: a key type with no invariant formatting is refused when the repository is registered.
	[Fact]
	public void RefuseToRegisterAKeyWithNoInvariantFormatting()
	{
		var thrown = Should.Throw<InvalidOperationException>(() => Compose(es => es.AddRepository<RecordKeyed, PlainKey>(id => new RecordKeyed(id))));

		thrown.Message.ShouldContain(nameof(PlainKey));
		thrown.Message.ShouldContain("IFormattable");
	}

	// LIVENESS: the declared name is the stream's aggregate type, so two aggregates with one simple class name
	// in different namespaces keep separate streams, and a save is read back.
	[Fact]
	public async Task AddressTheStreamByTheDeclaredName()
	{
		await using var provider = Compose(es =>
		{
			_ = es.AddRepository<Sales.Ledger, string>(id => new Sales.Ledger(id));
			_ = es.AddRepository<Billing.Ledger, string>(id => new Billing.Ledger(id));
		});
		var sales = new Sales.Ledger("l-1");
		sales.Touch();
		_ = await provider.GetRequiredService<IEventSourcedRepository<Sales.Ledger, string>>().SaveAsync(sales, CancellationToken.None);

		var store = provider.GetRequiredKeyedService<IEventStore>("default");
		(await store.LoadAsync("l-1", "Tests.Sales.Ledger", CancellationToken.None)).Count.ShouldBe(1);
		(await store.LoadAsync("l-1", "Tests.Billing.Ledger", CancellationToken.None)).ShouldBeEmpty();
		(await provider.GetRequiredService<IEventSourcedRepository<Billing.Ledger, string>>().GetByIdAsync("l-1", CancellationToken.None))
			.ShouldBeNull();
		(await provider.GetRequiredService<IEventSourcedRepository<Sales.Ledger, string>>().GetByIdAsync("l-1", CancellationToken.None))
			.ShouldNotBeNull().Version.ShouldBe(1);
	}

	// LIVENESS: a strongly typed key that formats itself is addressed by that formatting, not by the record's
	// generated ToString, and round-trips.
	[Fact]
	public async Task AddressTheStreamByTheKeysInvariantFormatting()
	{
		await using var provider = Compose(es => es.AddRepository<FormattedKeyed, OrderId>(id => new FormattedKeyed(id)));
		var id = new OrderId(42);
		var aggregate = new FormattedKeyed(id);
		aggregate.Touch();
		var repository = provider.GetRequiredService<IEventSourcedRepository<FormattedKeyed, OrderId>>();

		_ = await repository.SaveAsync(aggregate, CancellationToken.None);

		var store = provider.GetRequiredKeyedService<IEventStore>("default");
		(await store.LoadAsync("order-42", "Tests.FormattedKeyed", CancellationToken.None)).Count.ShouldBe(1);
		(await repository.GetByIdAsync(id, CancellationToken.None)).ShouldNotBeNull().Version.ShouldBe(1);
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

	[MessageName("Tests.DeclaredStreamIdentity.Touched")]
	internal sealed record Touched : DomainEvent;

	internal sealed class Undeclared(string id) : AggregateRoot<string>(id)
	{
		protected override bool ApplyEventInternal(IDomainEvent @event) => true;
	}

	internal readonly record struct PlainKey(int Value);

	[StreamName("Tests.RecordKeyed")]
	internal sealed class RecordKeyed(PlainKey id) : AggregateRoot<PlainKey>(id)
	{
		protected override bool ApplyEventInternal(IDomainEvent @event) => true;
	}

	internal readonly record struct OrderId(int Value) : IFormattable
	{
		public string ToString(string? format, IFormatProvider? formatProvider) =>
			"order-" + Value.ToString(CultureInfo.InvariantCulture);
	}

	[StreamName("Tests.FormattedKeyed")]
	internal sealed class FormattedKeyed(OrderId id) : AggregateRoot<OrderId>(id)
	{
		public void Touch() => RaiseEvent(new Touched());
		protected override bool ApplyEventInternal(IDomainEvent @event) => @event is Touched;
	}

	internal static class Sales
	{
		[StreamName("Tests.Sales.Ledger")]
		internal sealed class Ledger(string id) : AggregateRoot<string>(id)
		{
			public void Touch() => RaiseEvent(new Touched());
			protected override bool ApplyEventInternal(IDomainEvent @event) => @event is Touched;
		}
	}

	internal static class Billing
	{
		[StreamName("Tests.Billing.Ledger")]
		internal sealed class Ledger(string id) : AggregateRoot<string>(id)
		{
			protected override bool ApplyEventInternal(IDomainEvent @event) => @event is Touched;
		}
	}
}
