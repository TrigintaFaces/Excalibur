// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Redis;

namespace Excalibur.Integration.Tests.Data.EventStore;

/// <summary>
/// Every reader decodes a stored payload with the host's <see cref="IEventSerializer"/>, so the Redis store
/// must encode with that same serializer. Against a real Redis, through <c>UseRedis</c>, never skip-gated.
/// </summary>
[Collection(RedisEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Database", "Redis")]
public sealed class RedisEventStoreWritesWithTheConfiguredEventSerializerShould
	: IClassFixture<RedisEventStoreContainerFixture>, IAsyncLifetime
{
	private const string AggregateType = "RedisSerializerSeamAggregate";
	private readonly RedisEventStoreContainerFixture _fixture;

	public RedisEventStoreWritesWithTheConfiguredEventSerializerShould(RedisEventStoreContainerFixture fixture) =>
		_fixture = fixture;

	public ValueTask InitializeAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue("The serializer seam is verified against a real Redis. This suite must never be skipped.");
		return ValueTask.CompletedTask;
	}

	public ValueTask DisposeAsync() => ValueTask.CompletedTask;

	// SAFETY: the stored bytes are the configured serializer's, so the configured reader decodes them.
	[Fact]
	public async Task EncodeThePayloadWithTheHostSerializer()
	{
		var serializer = new MarkerEventSerializer();
		var stored = await AppendAndLoadAsync(serializer).ConfigureAwait(false);

		stored.EventData[0].ShouldBe(MarkerEventSerializer.Marker);
		serializer.DeserializeEvent(stored.EventData, typeof(RedisSerializerSeamEvent))
			.ShouldBeOfType<RedisSerializerSeamEvent>().Payload.ShouldBe("hello");
	}

	// LIVENESS: with the framework's default serializer the store still writes JSON.
	[Fact]
	public async Task StillEncodeJsonWithTheDefaultSerializer()
	{
		var stored = await AppendAndLoadAsync(serializer: null).ConfigureAwait(false);

		stored.EventData[0].ShouldBe((byte)'{');
	}

	private async Task<StoredEvent> AppendAndLoadAsync(IEventSerializer? serializer)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		if (serializer is not null)
		{
			_ = services.AddSingleton(serializer);
		}

		_ = services.AddExcalibur(x => x.AddEventSourcing(es => es.UseRedis(redis =>
			_ = redis.ConnectionString(_fixture.ConnectionString))));
		await using var provider = services.BuildServiceProvider();
		var store = provider.GetRequiredKeyedService<IEventStore>("default");
		var aggregateId = Guid.NewGuid().ToString();

		var appended = await store.AppendAsync(aggregateId, AggregateType,
			new IDomainEvent[] { new RedisSerializerSeamEvent { AggregateId = aggregateId, Payload = "hello" } }, -1,
			provider.GetRequiredService<EventDataEncoder>(), CancellationToken.None)
			.ConfigureAwait(false);
		appended.Success.ShouldBeTrue(appended.ErrorMessage);

		return (await store.LoadAsync(aggregateId, AggregateType, CancellationToken.None).ConfigureAwait(false))
			.ShouldHaveSingleItem();
	}

	private sealed class MarkerEventSerializer : IEventSerializer
	{
		internal const byte Marker = 0xEE;
		private readonly JsonEventSerializer _json = new(registry: null);

		public byte[] SerializeEvent(IDomainEvent domainEvent) => [Marker, .. _json.SerializeEvent(domainEvent)];

		public IDomainEvent DeserializeEvent(byte[] data, Type eventType) => _json.DeserializeEvent(data[1..], eventType);

		public string GetTypeName(Type type) => _json.GetTypeName(type);

		public Type ResolveType(string typeName) => _json.ResolveType(typeName);
	}
}

[MessageName("Test.RedisSerializerSeamEvent")]
internal sealed class RedisSerializerSeamEvent : IDomainEvent
{
	public string EventId { get; set; } = Guid.NewGuid().ToString();

	public string AggregateId { get; set; } = string.Empty;

	public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;

	public string Payload { get; set; } = string.Empty;

	public IDictionary<string, object>? Metadata { get; set; }
}
