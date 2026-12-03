// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;
using Excalibur.EventSourcing.Sqlite;

namespace Excalibur.EventSourcing.Tests.Core;

/// <summary>
/// Every reader decodes a stored payload with the host's <see cref="IEventSerializer"/>, so every store must
/// encode it with that same serializer. A store that encodes with its own JSON settings writes events its
/// own readers cannot decode as soon as the host configures any other serializer.
/// </summary>
/// <remarks>
/// Each arm builds a real container through the consumer's registration path, appends through the
/// resolved <see cref="IEventStore"/>, and reads the stored bytes back from the real store. The marker
/// serializer prefixes a byte that no JSON encoding produces, so the assertion fails for any store that
/// does not route through it.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class EventStoresWriteWithTheConfiguredEventSerializerShould : IDisposable
{
	private readonly string _sqlitePath = Path.Combine(Path.GetTempPath(), $"es-serializer-{Guid.NewGuid():N}.db");

	public static TheoryData<string> Providers => new() { "inmemory", "sqlite" };

	public void Dispose()
	{
		Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
		try { File.Delete(_sqlitePath); } catch (IOException) { }
	}

	// SAFETY: the bytes the store wrote are the configured serializer's, so the configured reader decodes them.
	[Theory]
	[MemberData(nameof(Providers))]
	public async Task EncodeThePayloadWithTheHostSerializer(string provider)
	{
		var serializer = new MarkerEventSerializer();
		using var services = Build(provider, serializer);
		var store = services.GetRequiredService<IEventStore>();
		var evt = new SeamEvent { Payload = "hello" };

		var encoder = services.GetRequiredService<EventDataEncoder>();
		var result = await store.AppendAsync("agg-1", "SeamAggregate", new IDomainEvent[] { evt }, -1, encoder, CancellationToken.None);
		result.Success.ShouldBeTrue();

		var stored = (await store.LoadAsync("agg-1", "SeamAggregate", CancellationToken.None)).ShouldHaveSingleItem();
		stored.EventData.ShouldNotBeNull()[0].ShouldBe(MarkerEventSerializer.Marker);
		var decoded = serializer.DeserializeEvent(stored.EventData, typeof(SeamEvent)).ShouldBeOfType<SeamEvent>();
		decoded.Payload.ShouldBe("hello");
	}

	// LIVENESS: with no consumer serializer (none, or the framework's default JSON one) the store still writes JSON.
	[Theory]
	[MemberData(nameof(Providers))]
	public async Task StillEncodeJsonWhenNoSerializerIsRegistered(string provider)
	{
		using var services = Build(provider, serializer: null);
		var store = services.GetRequiredService<IEventStore>();

		_ = await store.AppendAsync("agg-2", "SeamAggregate", new IDomainEvent[] { new SeamEvent { Payload = "plain" } }, -1,
			services.GetRequiredService<EventDataEncoder>(), CancellationToken.None);

		var stored = (await store.LoadAsync("agg-2", "SeamAggregate", CancellationToken.None)).ShouldHaveSingleItem();
		stored.EventData.ShouldNotBeNull()[0].ShouldBe((byte)'{');
	}

	private ServiceProvider Build(string provider, IEventSerializer? serializer)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		if (serializer is not null)
		{
			_ = services.AddSingleton(serializer);
		}

		_ = services.AddExcalibur(x => x.AddEventSourcing(es =>
		{
			if (provider == "inmemory")
			{
				_ = es.UseInMemory();
			}
			else
			{
				_ = es.UseSqlite(o => o.ConnectionString = $"Data Source={_sqlitePath}");
			}
		}));

		return services.BuildServiceProvider(validateScopes: false);
	}

	[MessageName("Test.SerializerSeam.SeamEvent")]
	private sealed record SeamEvent : DomainEvent
	{
		public string Payload { get; init; } = string.Empty;
	}

	private sealed class MarkerEventSerializer : IEventSerializer
	{
		internal const byte Marker = 0xEE;
		private readonly JsonEventSerializer _json = new(registry: null);

		public byte[] SerializeEvent(IDomainEvent domainEvent) => [Marker, .. _json.SerializeEvent(domainEvent)];

		public IDomainEvent DeserializeEvent(byte[] data, Type eventType)
		{
			data[0].ShouldBe(Marker);
			return _json.DeserializeEvent(data[1..], eventType);
		}

		public string GetTypeName(Type type) => _json.GetTypeName(type);

		public Type ResolveType(string typeName) => _json.ResolveType(typeName);
	}
}
