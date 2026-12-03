// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Domain.Model;
using Excalibur.EventSourcing.Implementation;
using Excalibur.EventSourcing.InMemory;
using Excalibur.EventSourcing.Migration;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

using Xunit;

namespace Excalibur.EventSourcing.Tests.Core.EventDataContract;

/// <summary>
/// The event store receives serialized event data: the repository encodes each event with the host's
/// serializer, and a component that copies stored events copies their bytes, type and metadata verbatim.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class EventSerializationAboveTheStoreShould
{
	private const string AggregateTypeName = "EventDataContractAggregate";

	[Fact]
	public async Task RoundTripAnAggregateThroughAStoreBuiltWithoutASerializer()
	{
		// The store is constructed with no serializer of its own. The repository's serializer is the one
		// every reader decodes with, so it must also be the one that encodes what the store persists.
		var store = new InMemoryEventStore(UntenantedContext.Instance);
		var serializer = new PrefixedSerializer();
		var repository = new EventSourcedRepository<CounterAggregate>(
			store, serializer, id => new CounterAggregate(id),
			Options.Create(new EventSourcedRepositoryOptions()), tenantContext: UntenantedContext.Instance);

		var aggregate = new CounterAggregate("counter-1");
		aggregate.Add(5);
		aggregate.Add(7);
		_ = await repository.SaveAsync(aggregate, CancellationToken.None);

		var stored = await store.LoadAsync("counter-1", AggregateTypeName, CancellationToken.None);
		stored.Count.ShouldBe(2);
		foreach (var e in stored)
		{
			e.EventData.ShouldNotBeNull();
			e.EventData[0].ShouldBe(PrefixedSerializer.Marker, "the stored payload must be the host serializer's encoding");
			e.EventType.ShouldBe("Test.EventData.Added");
		}

		var reloaded = await repository.GetByIdAsync("counter-1", CancellationToken.None);
		reloaded.ShouldNotBeNull().Total.ShouldBe(12);
	}

	[Fact]
	public async Task MigrateEachStoredEventsTypePayloadAndMetadataVerbatim()
	{
		var store = new InMemoryEventStore(UntenantedContext.Instance);
		var source = new AddedEvent
		{
			EventId = Guid.NewGuid().ToString(),
			Amount = 42,
			Metadata = new Dictionary<string, object> { ["origin"] = "unit" },
		};
		var appended = await store.AppendAsync("source", AggregateTypeName, new IDomainEvent[] { source }, -1, CancellationToken.None);
		appended.Success.ShouldBeTrue();
		var original = (await store.LoadAsync("source", AggregateTypeName, CancellationToken.None)).ShouldHaveSingleItem();

		var migrator = new EventBatchMigrator(store, NullLogger<EventBatchMigrator>.Instance);
		var result = await migrator.MigrateAsync(
			new MigrationPlan(AggregateTypeName, "source", "target"), new MigrationOptions { BatchSize = 10 }, CancellationToken.None);
		result.Outcome.ShouldBe(MigrationPlanOutcome.Completed);
		result.EventsAppended.ShouldBe(1);

		var migrated = (await store.LoadAsync("target", AggregateTypeName, CancellationToken.None)).ShouldHaveSingleItem();
		migrated.EventType.ShouldBe(original.EventType);
		migrated.EventData.ShouldBe(original.EventData);
		migrated.Metadata.ShouldBe(original.Metadata);
		migrated.Timestamp.ShouldBe(original.Timestamp);
		migrated.EventId.ShouldNotBe(original.EventId);
	}


	[Fact]
	public void EncodeThePayloadWithTheHostSerializerAndTheDeclaredName()
	{
		var serializer = new PrefixedSerializer();
		var occurredAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
		var withMetadata = new AddedEvent { EventId = "e-1", OccurredAt = occurredAt, Amount = 3, Metadata = new Dictionary<string, object> { ["k"] = "v" } };
		var withoutMetadata = new AddedEvent { EventId = "e-2", OccurredAt = occurredAt, Amount = 4 };

		var encoded = new EventDataEncoder(serializer).Encode([withMetadata, withoutMetadata], "agg", AggregateTypeName);

		encoded.Count.ShouldBe(2);
		encoded[0].EventId.ShouldBe("e-1");
		encoded[0].EventType.ShouldBe("Test.EventData.Added");
		encoded[0].OccurredAt.ShouldBe(occurredAt);
		encoded[0].Data.ToArray().ShouldBe(serializer.SerializeEvent(withMetadata));
		Encoding.UTF8.GetString(encoded[0].Metadata.ShouldNotBeNull().Span).ShouldBe("{\"k\":\"v\"}");
		encoded[1].Metadata.ShouldBeNull();
	}

	[Fact]
	public void TreatANullMetadataArrayAsNoMetadata()
	{
		// A null byte[] converts implicitly to an EMPTY ReadOnlyMemory, so without normalisation a caller
		// copying a stored row with no metadata would write an empty blob where the row held none.
		byte[]? none = null;
		new EventData("e-1", "Test.EventData.Added", DateTimeOffset.UnixEpoch, Array.Empty<byte>(), none).Metadata.ShouldBeNull();

		// Liveness: real metadata is kept.
		new EventData("e-2", "Test.EventData.Added", DateTimeOffset.UnixEpoch, Array.Empty<byte>(), "{}"u8.ToArray())
			.Metadata.ShouldNotBeNull().Length.ShouldBe(2);
	}

	[Fact]
	public void RefuseAnEventTypeTheResolverDoesNotDeclare()
	{
		var encoder = new EventDataEncoder(new PrefixedSerializer(), EventDataContractJson.Default);

		var refused = Should.Throw<EventTypeNotDeclaredException>(
			() => encoder.Encode(new UndeclaredEvent(), "agg-9", AggregateTypeName));

		refused.EventType.ShouldBe(typeof(UndeclaredEvent));
		refused.InnerException.ShouldBeOfType<NotSupportedException>();
	}

	[Fact]
	public void RefuseAMetadataValueTypeTheResolverDoesNotDeclare()
	{
		// Metadata values are written as their runtime type, so each must itself be declared. Guid is not.
		var encoder = new EventDataEncoder(new PrefixedSerializer(), EventDataContractJson.Default);
		var evt = new AddedEvent { Metadata = new Dictionary<string, object> { ["trace"] = Guid.NewGuid() } };

		_ = Should.Throw<NotSupportedException>(() => encoder.Encode(evt, "agg", AggregateTypeName));
	}

	[Fact]
	public void WriteMetadataByteIdenticalWithAndWithoutAResolver()
	{
		var evt = new AddedEvent
		{
			Amount = 1,
			Metadata = new Dictionary<string, object> { ["user"] = "u-1", ["attempt"] = 2, ["replayed"] = true },
		};

		var reflection = new EventDataEncoder(new PrefixedSerializer()).Encode(evt, "agg", AggregateTypeName);
		var resolved = new EventDataEncoder(new PrefixedSerializer(), EventDataContractJson.Default).Encode(evt, "agg", AggregateTypeName);

		resolved.Metadata.ShouldNotBeNull().ToArray().ShouldBe(reflection.Metadata.ShouldNotBeNull().ToArray());
		resolved.Data.ToArray().ShouldBe(reflection.Data.ToArray());
	}

	[Fact]
	public async Task RefuseAnUndeclaredEventAtSaveThroughTheRegisteredRepositoryAndWriteNothing()
	{
		await using var services = BuildAotHost();
		var repository = services.GetRequiredService<IEventSourcedRepository<CounterAggregate>>();
		var aggregate = new CounterAggregate("undeclared-1");
		aggregate.Add(1);
		aggregate.RaiseUndeclared();

		_ = await Should.ThrowAsync<EventTypeNotDeclaredException>(() => repository.SaveAsync(aggregate, CancellationToken.None));

		var store = services.GetRequiredService<IEventStore>();
		(await store.LoadAsync("undeclared-1", AggregateTypeName, CancellationToken.None)).ShouldBeEmpty();
	}

	[Fact]
	public async Task SaveADeclaredEventThroughTheRegisteredRepository()
	{
		await using var services = BuildAotHost();
		var repository = services.GetRequiredService<IEventSourcedRepository<CounterAggregate>>();
		var aggregate = new CounterAggregate("declared-1");
		aggregate.Add(9);

		_ = await repository.SaveAsync(aggregate, CancellationToken.None);

		(await repository.GetByIdAsync("declared-1", CancellationToken.None)).ShouldNotBeNull().Total.ShouldBe(9);
	}

	private static ServiceProvider BuildAotHost()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddAotEventSerializer(EventDataContractJson.Default);
		_ = services.AddEventTypes(typeof(AddedEvent));
		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			_ = es.UseInMemory();
			_ = es.AddRepository<CounterAggregate>(id => new CounterAggregate(id));
		}));
		return services.BuildServiceProvider();
	}

	[MessageName("Test.EventData.Undeclared")]
	internal sealed class UndeclaredEvent : IDomainEvent
	{
		public string EventId { get; init; } = Guid.NewGuid().ToString();
		public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
		public IDictionary<string, object>? Metadata { get; init; }
	}

	[MessageName("Test.EventData.Added")]
	internal sealed class AddedEvent : IDomainEvent
	{
		public string EventId { get; init; } = Guid.NewGuid().ToString();
		public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
		public IDictionary<string, object>? Metadata { get; init; }
		public int Amount { get; init; }
	}

	[MessageName(AggregateTypeName)]
	internal sealed class CounterAggregate : AggregateRoot
	{
		public CounterAggregate() { }
		public CounterAggregate(string id) : base(id) { }

		public int Total { get; private set; }

		public void Add(int amount) => RaiseEvent(new AddedEvent { Amount = amount });

		public void RaiseUndeclared() => RaiseEvent(new UndeclaredEvent());

		protected override bool ApplyEventInternal(IDomainEvent @event)
		{
			if (@event is AddedEvent added)
			{
				Total += added.Amount;
				return true;
			}

			return @event is UndeclaredEvent;
		}
	}

	/// <summary>A serializer whose encoding no store could produce on its own: a marker byte before JSON.</summary>
	private sealed class PrefixedSerializer : IEventSerializer
	{
		internal const byte Marker = 0xEE;

		public byte[] SerializeEvent(IDomainEvent domainEvent)
		{
			var json = JsonSerializer.SerializeToUtf8Bytes((AddedEvent)domainEvent);
			return [Marker, .. json];
		}

		public IDomainEvent DeserializeEvent(byte[] data, Type eventType)
		{
			if (data.Length == 0 || data[0] != Marker)
			{
				throw new InvalidOperationException("Payload was not written by this serializer: " + Encoding.UTF8.GetString(data));
			}

			return JsonSerializer.Deserialize<AddedEvent>(data.AsSpan(1))!;
		}

		public string GetTypeName(Type type) => "Test.EventData.Added";

		public Type ResolveType(string typeName) => typeName == "Test.EventData.Added"
			? typeof(AddedEvent)
			: throw new InvalidOperationException("Unknown event type " + typeName);
	}
}

/// <summary>Generated metadata declaring the added event and the metadata values these arms use.</summary>
[System.Text.Json.Serialization.JsonSerializable(typeof(EventSerializationAboveTheStoreShould.AddedEvent))]
[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
[System.Text.Json.Serialization.JsonSerializable(typeof(int))]
[System.Text.Json.Serialization.JsonSerializable(typeof(bool))]
[System.Text.Json.Serialization.JsonSourceGenerationOptions(
	PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase,
	UseStringEnumConverter = true,
	DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class EventDataContractJson : System.Text.Json.Serialization.JsonSerializerContext;
