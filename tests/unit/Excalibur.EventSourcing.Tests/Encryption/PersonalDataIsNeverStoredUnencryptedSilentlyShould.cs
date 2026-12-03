// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;
using Excalibur.Data.InMemory.Snapshots;
using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Projections;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Shouldly;

using Xunit;

namespace Excalibur.EventSourcing.Tests.Encryption;

/// <summary>
/// With crypto-shredding requested, a <c>[PersonalData]</c> member written through the event store or the
/// snapshot store is encrypted, or the write and the host are refused by name, or the host declared that
/// type as stored unencrypted. It is never stored in the clear without one of those.
/// </summary>
/// <remarks>
/// Every arm reads what the store beneath the decorators holds. Each "not in the clear" arm is paired with
/// one that shows the same probe finding the marker when nothing asked for encryption, and with one that
/// shows the permitted thing still happening.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class PersonalDataIsNeverStoredUnencryptedSilentlyShould
{
	private const string Marker = "MARKER-pii-7f3a";

	// ---- event store: encrypted ------------------------------------------------------------------------

	[Fact]
	public async Task EncryptAPersonalMember_OfAnEventThatNamesItsDataSubject()
	{
		await using var provider = Host(requested: true, typeof(WithSubject)).BuildServiceProvider();

		var atRest = await AppendAndReadBeneathAsync(provider, new WithSubject { SubjectId = "s-1", FullName = Marker });

		atRest.ShouldNotContain(Marker);

		// LIVENESS: read through the store a repository reads through, the member comes back.
		var loaded = await provider.GetRequiredKeyedService<IEventStore>("default").LoadAsync("agg-1", "Subject", CancellationToken.None);
		var serializer = provider.GetRequiredService<IEventSerializer>();
		((WithSubject)serializer.DeserializeEvent(loaded[0].EventData, typeof(WithSubject))).FullName.ShouldBe(Marker);
	}

	[Fact]
	public async Task StoreThePersonalMemberInTheClear_WhenNoEncryptionWasAskedFor()
	{
		// The control: the probe can see plaintext.
		await using var provider = Host(requested: false, typeof(WithSubject)).BuildServiceProvider();

		var atRest = await AppendAndReadBeneathAsync(provider, new WithSubject { SubjectId = "s-1", FullName = Marker });

		atRest.ShouldContain(Marker);
	}

	[Fact]
	public async Task EncryptThroughAStoreOfTheHostsOwn_RegisteredBeforeEventSourcing()
	{
		InMemoryEventStore? own = null;
		var services = Host(
			requested: true,
			stores: s => s.AddKeyedSingleton<IEventStore>("default", (sp, _) => own = new InMemoryEventStore(sp.GetRequiredService<ITenantContext>())),
			typeof(WithSubject));
		await using var provider = services.BuildServiceProvider();
		Prime(provider);

		_ = await provider.GetRequiredKeyedService<IEventStore>("default").AppendAsync(
			"agg-1", "Subject", [new WithSubject { SubjectId = "s-1", FullName = Marker }], -1, CancellationToken.None);

		var stored = await own!.LoadAsync("agg-1", "Subject", CancellationToken.None);
		Encoding.UTF8.GetString(stored[0].EventData).ShouldNotContain(Marker);
	}

	// ---- event store: refused at the write -------------------------------------------------------------

	[Fact]
	public async Task RefuseTheWrite_OfAPersonalMemberOnATypeThatNamesNoDataSubject()
	{
		await using var provider = Host(requested: true, typeof(WithoutSubject)).BuildServiceProvider();
		Prime(provider);

		var refusal = await Should.ThrowAsync<EncryptionException>(() => AppendAsync(provider, new WithoutSubject { FullName = Marker }));

		refusal.Message.ShouldContain(nameof(WithoutSubject));
		refusal.Message.ShouldContain(nameof(WithoutSubject.FullName));
		refusal.Message.ShouldContain("[DataSubjectId]");
		refusal.Message.ShouldContain("StorePersonalDataUnencrypted<WithoutSubject>()");
		(await BeneathAsync(provider)).ShouldBeEmpty("a refused write stores nothing");
	}

	[Fact]
	public async Task RefuseTheWrite_OfAPersonalMemberThatCannotHoldCiphertext()
	{
		await using var provider = Host(requested: true, typeof(WithNested)).BuildServiceProvider();
		Prime(provider);

		var refusal = await Should.ThrowAsync<EncryptionException>(() => AppendAsync(
			provider, new WithNested { SubjectId = "s-1", FullName = "x", Address = new Address { Street = Marker } }));

		refusal.Message.ShouldContain(nameof(WithNested));
		refusal.Message.ShouldContain(nameof(WithNested.Address));
		refusal.Message.ShouldContain("StorePersonalDataUnencrypted<WithNested>()");
		(await BeneathAsync(provider)).ShouldBeEmpty("a refused write stores nothing");
	}

	[Fact]
	public async Task RefuseTheWrite_WhenTheOnlyPersonalMemberIsOneThatCannotHoldCiphertext()
	{
		// Nothing on this type can be encrypted, so a writer that asks only "is there a field to encrypt"
		// would pass it straight through.
		await using var provider = Host(requested: true, typeof(OnlyNested)).BuildServiceProvider();
		Prime(provider);

		var refusal = await Should.ThrowAsync<EncryptionException>(() => AppendAsync(
			provider, new OnlyNested { Address = new Address { Street = Marker } }));

		refusal.Message.ShouldContain(nameof(OnlyNested.Address));
		(await BeneathAsync(provider)).ShouldBeEmpty("a refused write stores nothing");
	}

	// ---- event store: accepted by an explicit declaration ----------------------------------------------

	[Fact]
	public async Task StoreItInTheClear_WhenTheHostDeclaredThatTypeAsStoredUnencrypted()
	{
		var services = Host(requested: true, typeof(WithoutSubject), typeof(WithNested));
		_ = services.StorePersonalDataUnencrypted<WithoutSubject>();
		_ = services.StorePersonalDataUnencrypted<WithNested>();
		await using var provider = services.BuildServiceProvider();

		(await AppendAndReadBeneathAsync(provider, new WithoutSubject { FullName = Marker })).ShouldContain(Marker);

		// A declared type keeps encrypting the members that can be encrypted.
		var mixed = await AppendAndReadBeneathAsync(
			provider, new WithNested { SubjectId = "s-1", FullName = Marker, Address = new Address { Street = "plain-street" } }, "agg-2");
		mixed.ShouldNotContain(Marker);
		mixed.ShouldContain("plain-street");

		await Validator(provider).StartAsync(CancellationToken.None);
	}

	[Fact]
	public async Task KeepRefusingAnotherType_ThanTheOneTheHostDeclared()
	{
		var services = Host(requested: true, typeof(WithoutSubject), typeof(WithNested));
		_ = services.StorePersonalDataUnencrypted<WithoutSubject>();
		await using var provider = services.BuildServiceProvider();
		Prime(provider);

		_ = await Should.ThrowAsync<EncryptionException>(() => AppendAsync(
			provider, new WithNested { SubjectId = "s-1", FullName = "x", Address = new Address { Street = Marker } }));
	}

	[Fact]
	public async Task StoreAnEventWithNoPersonalDataExactlyAsItWasGiven()
	{
		// The type that pays nothing: what is at rest is byte-for-byte what the caller serialized.
		await using var provider = Host(requested: true, typeof(NoPersonalData)).BuildServiceProvider();
		Prime(provider);
		var serializer = provider.GetRequiredService<IEventSerializer>();
		var given = serializer.SerializeEvent(new NoPersonalData { Note = "plain" });

		_ = await provider.GetRequiredKeyedService<IEventStore>("default").AppendAsync(
			"agg-1", "Subject", [new EventData("e-1", serializer.GetTypeName(typeof(NoPersonalData)), DateTimeOffset.UtcNow, given, null)], -1, CancellationToken.None);

		(await BeneathAsync(provider))[0].EventData.ShouldBe(given);
	}

	// ---- event store: refused at start-up ---------------------------------------------------------------

	[Theory]
	[InlineData(typeof(WithoutSubject), nameof(WithoutSubject.FullName))]
	[InlineData(typeof(WithNested), nameof(WithNested.Address))]
	[InlineData(typeof(WithList), nameof(WithList.Phones))]
	public async Task RefuseTheHostAtStartUp_NamingARegisteredEventTypeAndItsMember(Type eventType, string member)
	{
		await using var provider = Host(requested: true, typeof(WithSubject), eventType).BuildServiceProvider();

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => Validator(provider).StartAsync(CancellationToken.None));

		refusal.Message.ShouldContain(eventType.Name);
		refusal.Message.ShouldContain(member);
		refusal.Message.ShouldContain("event store");
		refusal.Message.ShouldContain($"StorePersonalDataUnencrypted<{eventType.Name}>()");
	}

	[Fact]
	public async Task StartAHost_WhoseRegisteredEventTypesCanAllBeEncrypted()
	{
		await using var provider = Host(requested: true, typeof(WithSubject), typeof(NoPersonalData)).BuildServiceProvider();

		await Validator(provider).StartAsync(CancellationToken.None);
	}

	[Fact]
	public async Task StartAHost_ThatNeverAskedForEncryption_WhateverItsEventTypesCarry()
	{
		await using var provider = Host(requested: false, typeof(WithoutSubject), typeof(WithNested)).BuildServiceProvider();

		await Validator(provider).StartAsync(CancellationToken.None);
	}

	// ---- snapshots --------------------------------------------------------------------------------------

	[Fact]
	public async Task EncryptASnapshot_AndReadItBack()
	{
		var services = Host(requested: true, stores: static s => s.AddInMemoryEventStore().AddInMemorySnapshotStore(), typeof(WithSubject));
		await using var provider = services.BuildServiceProvider();
		Prime(provider);
		var state = Encoding.UTF8.GetBytes($"{{\"FullName\":\"{Marker}\"}}");

		var written = provider.GetRequiredKeyedService<ISnapshotStore>("default");
		await written.SaveSnapshotAsync(Snapshot.Create("agg-1", 1, state, "Subject"), CancellationToken.None);

		var beneath = await provider.GetRequiredService<InMemorySnapshotStore>().GetLatestSnapshotAsync("agg-1", "Subject", CancellationToken.None);
		Encoding.UTF8.GetString(beneath!.Data.Span).ShouldNotContain(Marker);

		// LIVENESS: the snapshot a repository reads is the state that was saved.
		var read = await written.GetLatestSnapshotAsync("agg-1", "Subject", CancellationToken.None);
		read!.Data.ToArray().ShouldBe(state);
		await Validator(provider).StartAsync(CancellationToken.None);
	}

	[Fact]
	public async Task StoreASnapshotInTheClear_WhenNoEncryptionWasAskedFor()
	{
		var services = Host(requested: false, stores: static s => s.AddInMemoryEventStore().AddInMemorySnapshotStore(), typeof(WithSubject));
		await using var provider = services.BuildServiceProvider();
		var state = Encoding.UTF8.GetBytes($"{{\"FullName\":\"{Marker}\"}}");

		await provider.GetRequiredKeyedService<ISnapshotStore>("default")
			.SaveSnapshotAsync(Snapshot.Create("agg-1", 1, state, "Subject"), CancellationToken.None);

		var beneath = await provider.GetRequiredService<InMemorySnapshotStore>().GetLatestSnapshotAsync("agg-1", "Subject", CancellationToken.None);
		beneath!.Data.ToArray().ShouldBe(state);
	}

	[Fact]
	public async Task ReadASnapshotStoredBeforeEncryptionWasRequested()
	{
		var services = Host(requested: true, stores: static s => s.AddInMemoryEventStore().AddInMemorySnapshotStore(), typeof(WithSubject));
		await using var provider = services.BuildServiceProvider();
		Prime(provider);
		var state = Encoding.UTF8.GetBytes("{\"FullName\":\"stored-earlier\"}");
		await provider.GetRequiredService<InMemorySnapshotStore>()
			.SaveSnapshotAsync(Snapshot.Create("agg-1", 1, state, "Subject"), CancellationToken.None);

		var read = await provider.GetRequiredKeyedService<ISnapshotStore>("default").GetLatestSnapshotAsync("agg-1", "Subject", CancellationToken.None);

		read!.Data.ToArray().ShouldBe(state);
	}

	[Fact]
	public async Task RefuseTheHostAtStartUp_WhenTheSnapshotStoreWasRegisteredAfterEncryptionWasRequested()
	{
		var services = Host(requested: true, typeof(WithSubject));
		_ = services.AddInMemorySnapshotStore();
		await using var provider = services.BuildServiceProvider();

		var refusal = await Should.ThrowAsync<InvalidOperationException>(() => Validator(provider).StartAsync(CancellationToken.None));

		refusal.Message.ShouldContain("snapshot store is not wired for at-rest encryption");
		refusal.Message.ShouldContain("AddSnapshotEncryption()");
	}

	// ---- projections: the limit, pinned -----------------------------------------------------------------

	[Fact]
	public async Task LeaveAPersonalDataOnlyProjectionMemberInTheClear_BecauseProjectionEncryptionSelectsEncryptedField()
	{
		// What the projection store does today, pinned so the documentation's sentence is a tested one:
		// projection encryption selects [EncryptedField] and [Sensitive], never [PersonalData] alone.
		var services = Host(requested: true, typeof(WithSubject));
		_ = services.AddInMemoryProjectionStore<PersonalView>();
		_ = services.AddProjectionEncryption<PersonalView>();
		await using var provider = services.BuildServiceProvider();
		Prime(provider);

		await provider.GetRequiredService<IProjectionStore<PersonalView>>()
			.UpsertAsync("p-1", new PersonalView { FullName = Marker, Secret = Marker + "-secret" }, CancellationToken.None);

		var beneath = await provider.GetRequiredService<InMemoryProjectionStore<PersonalView>>().GetByIdAsync("p-1", CancellationToken.None);
		beneath!.FullName.ShouldBe(Marker);
		beneath.Secret.ShouldNotContain(Marker);
	}

	// ---- plumbing -----------------------------------------------------------------------------------------

	private static ServiceCollection Host(bool requested, params Type[] eventTypes) =>
		Host(requested, static s => s.AddInMemoryEventStore(), eventTypes);

	private static ServiceCollection Host(bool requested, Action<IServiceCollection> stores, params Type[] eventTypes)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDataSubjectHashing();
		_ = services.Configure<DataSubjectHashingOptions>(static o => o.Pepper = "test-pepper-0123456789abcdef0123456789ab");
		_ = services.AddEncryption(static b => b.UseInMemoryKeyManagement("test").SetAsPrimary("test"));
		_ = services.AddSingleton<IKeyManagementAdmin>(static sp => (IKeyManagementAdmin)sp.GetRequiredService<IKeyManagementProvider>());
		_ = services.AddInMemoryErasureStore();
		_ = services.AddNoLegalHolds();
		_ = services.AddGdprErasure(static o => o.KeyShredOnlyErasure = true);
		stores(services);
		_ = services.AddExcaliburEventSourcing(events => _ = events.RegisterEventTypes(eventTypes));
		if (requested)
		{
			_ = services.AddEventSourcingCryptoShredding();
		}

		return services;
	}

	private static void Prime(IServiceProvider provider)
	{
		_ = provider.GetServices<IEncryptionProvider>().ToList();
		provider.GetRequiredService<IEncryptionProviderRegistry>().SetPrimary("test");
	}

	private static IHostedService Validator(IServiceProvider provider)
	{
		Prime(provider);
		return provider.GetServices<IHostedService>().Single(static h => h.GetType().Name == "CryptoShreddingWiringValidator");
	}

	private static Task AppendAsync(IServiceProvider provider, IDomainEvent @event, string aggregateId = "agg-1") =>
		provider.GetRequiredKeyedService<IEventStore>("default")
			.AppendAsync(aggregateId, "Subject", [@event], -1, CancellationToken.None).AsTask();

	private static async Task<IReadOnlyList<StoredEvent>> BeneathAsync(IServiceProvider provider, string aggregateId = "agg-1") =>
		await provider.GetRequiredService<InMemoryEventStore>().LoadAsync(aggregateId, "Subject", CancellationToken.None);

	private static async Task<string> AppendAndReadBeneathAsync(IServiceProvider provider, IDomainEvent @event, string aggregateId = "agg-1")
	{
		Prime(provider);
		await AppendAsync(provider, @event, aggregateId);
		var stored = await BeneathAsync(provider, aggregateId);
		stored.Count.ShouldBe(1);
		return Encoding.UTF8.GetString(stored[0].EventData);
	}

	private abstract record EventBase : IDomainEvent
	{
		public string EventId { get; init; } = Guid.NewGuid().ToString();

		public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;

		public IDictionary<string, object>? Metadata { get; init; }
	}

	[MessageName("Test.NeverUnencryptedSilently.WithSubject")]
	private sealed record WithSubject : EventBase
	{
		[DataSubjectId]
		public string SubjectId { get; init; } = string.Empty;

		[PersonalData]
		public string? FullName { get; init; }
	}

	[MessageName("Test.NeverUnencryptedSilently.WithoutSubject")]
	private sealed record WithoutSubject : EventBase
	{
		[PersonalData]
		public string? FullName { get; init; }
	}

	[MessageName("Test.NeverUnencryptedSilently.WithNested")]
	private sealed record WithNested : EventBase
	{
		[DataSubjectId]
		public string SubjectId { get; init; } = string.Empty;

		[PersonalData]
		public string? FullName { get; init; }

		[PersonalData]
		public Address? Address { get; init; }
	}

	[MessageName("Test.NeverUnencryptedSilently.OnlyNested")]
	private sealed record OnlyNested : EventBase
	{
		[PersonalData]
		public Address? Address { get; init; }
	}

	[MessageName("Test.NeverUnencryptedSilently.WithList")]
	private sealed record WithList : EventBase
	{
		[DataSubjectId]
		public string SubjectId { get; init; } = string.Empty;

		[PersonalData]
		public string? FullName { get; init; }

		[PersonalData]
		public List<string>? Phones { get; init; }
	}

	[MessageName("Test.NeverUnencryptedSilently.NoPersonalData")]
	private sealed record NoPersonalData : EventBase
	{
		public string? Note { get; init; }
	}

	private sealed record Address
	{
		public string? Street { get; init; }
	}

	private sealed class PersonalView
	{
		[PersonalData]
		public string? FullName { get; set; }

		[EncryptedField]
		public string? Secret { get; set; }
	}
}
