// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing.Implementation;

namespace Excalibur.EventSourcing.Tests.Implementation;

/// <summary>
/// The repository and aggregate contracts carry only members that do what they say: no always-throwing
/// delete, no public way to change aggregate state without raising an event, and an existence check that
/// does not load the stream when the store can answer cheaply.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class RepositoryContractHonestyShould
{
	[Fact]
	public void ExposeNoDelete()
	{
		typeof(IEventSourcedRepository<,>).GetMethods().ShouldNotContain(m => m.Name == "DeleteAsync");
	}

	[Fact]
	public void KeepApplyEventOffThePublicAggregateContract()
	{
		typeof(IAggregateRoot).GetMethod("ApplyEvent").ShouldBeNull();
		var method = typeof(AggregateRoot<string>).GetMethod("ApplyEvent", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		method.ShouldNotBeNull().IsPublic.ShouldBeFalse();
	}

	// SAFETY: a store that can report a stream's highest version is asked that, and the stream is not loaded.
	[Theory]
	[InlineData(-1L, false)]
	[InlineData(0L, true)]
	[InlineData(41L, true)]
	public async Task AnswerExistsFromTheVersionProbeWithoutLoadingTheStream(long maxVersion, bool expected)
	{
		var probe = A.Fake<IEventStoreVersionProbe>();
		A.CallTo(() => probe.GetMaxVersionAsync("a-1", nameof(ProbeAggregate), A<CancellationToken>._)).Returns(maxVersion);
		var store = A.Fake<IEventStore>();
		A.CallTo(() => store.GetService(typeof(IEventStoreVersionProbe))).Returns(probe);

		var exists = await Repository(store).ExistsAsync("a-1", CancellationToken.None);

		exists.ShouldBe(expected);
		A.CallTo(() => store.LoadAsync(A<string>._, A<string>._, A<long>._, A<CancellationToken>._)).MustNotHaveHappened();
		A.CallTo(() => store.LoadAsync(A<string>._, A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	// LIVENESS: a store without the capability is still answered, by reading the stream.
	[Fact]
	public async Task FallBackToLoadingWhenTheStoreHasNoVersionProbe()
	{
		var store = A.Fake<IEventStore>();
		A.CallTo(() => store.GetService(A<Type>._)).Returns(null);
		A.CallTo(() => store.LoadAsync("a-1", nameof(ProbeAggregate), A<CancellationToken>._))
			.Returns(new List<StoredEvent> { new("e", "a-1", nameof(ProbeAggregate), "T", [1], null, 0, DateTimeOffset.UtcNow) });

		(await Repository(store).ExistsAsync("a-1", CancellationToken.None)).ShouldBeTrue();
	}

	private static EventSourcedRepository<ProbeAggregate> Repository(IEventStore store) =>
		new(store, A.Fake<IEventSerializer>(), id => new ProbeAggregate(id),
			Microsoft.Extensions.Options.Options.Create(new EventSourcedRepositoryOptions()),
			tenantContext: TestTenantContext.SingleTenantDefault);

	[MessageName("ProbeAggregate")]
	internal sealed class ProbeAggregate : AggregateRoot<string>
	{
		public ProbeAggregate(string id) : base(id) { }
		protected override bool ApplyEventInternal(IDomainEvent @event) => true;
	}
}
