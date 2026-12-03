// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;

using Excalibur.Data.MongoDB.Snapshots;
using Excalibur.Domain.Model;

namespace Excalibur.Data.Tests.MongoDB.Snapshots;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Data)]
public sealed class MongoDbSnapshotMetadataJsonShould
{
	// Captured from the reflection-based serializer before the generated branch existed.
	private const string StoredMetadata =
		"{\"String\":\"a\\u003Cb\\u003E\\u0026\\u0022\\u00E9\",\"Bool\":true,\"Byte\":7,\"Short\":-8,\"Int\":42," +
		"\"Long\":9000000000,\"Float\":1.5,\"Double\":2.25,\"Decimal\":12.34," +
		"\"Guid\":\"550e8400-e29b-41d4-a716-446655440000\",\"DateTime\":\"2026-01-02T03:04:05Z\"," +
		"\"DateTimeOffset\":\"2026-01-02T03:04:05+02:00\",\"Element\":{\"Nested\":[1,\"two\",null]},\"Null\":null}";

	[Fact]
	public void KeepTheStoredMetadataBytesOnAReflectionCapableHost() =>
		Encoding.UTF8.GetString(MongoDbSnapshotDocument.FromSnapshot(SnapshotWith(Metadata()), "tenant-a").Metadata!)
			.ShouldBe(StoredMetadata);

	[Fact]
	public void WriteEverySupportedValueTypeThroughGeneratedMetadata() =>
		Encoding.UTF8.GetString(MongoDbSnapshotMetadataJson.SerializeGenerated(Metadata())).ShouldBe(StoredMetadata);

	[Fact]
	public void RefuseAValueTypeNoGeneratedMetadataDescribes() =>
		Should.Throw<NotSupportedException>(() => MongoDbSnapshotMetadataJson.SerializeGenerated(new Dictionary<string, object> { ["probe"] = new Probe("a") }))
			.Message.ShouldContain(typeof(Probe).FullName!);

	[Fact]
	public void ReadStoredMetadataBackAsPrimitivesWithoutReflection()
	{
		var read = MongoDbSnapshotMetadataJson.Deserialize(MongoDbSnapshotMetadataJson.SerializeGenerated(Metadata())).ShouldNotBeNull();

		read.Count.ShouldBe(14);
		read["String"].ShouldBe("a<b>&\"\u00e9");
		read["Bool"].ShouldBe(true);
		read["Byte"].ShouldBe(7);
		read["Short"].ShouldBe(-8);
		read["Int"].ShouldBe(42);
		read["Long"].ShouldBe(9_000_000_000L);
		read["Float"].ShouldBe(1.5d);
		read["Double"].ShouldBe(2.25d);
		read["Decimal"].ShouldBe(12.34d);
		read["Guid"].ShouldBe("550e8400-e29b-41d4-a716-446655440000");
		read["DateTime"].ShouldBe("2026-01-02T03:04:05Z");
		read["DateTimeOffset"].ShouldBe("2026-01-02T03:04:05+02:00");
		read["Element"].ShouldBeOfType<JsonElement>().GetProperty("Nested").GetArrayLength().ShouldBe(3);
		read["Null"].ShouldBeNull();
	}

	private static Snapshot SnapshotWith(IDictionary<string, object> metadata) => new()
	{
		SnapshotId = "snapshot-1",
		AggregateId = "aggregate-1",
		AggregateType = "Order",
		Version = 3,
		Data = new byte[] { 1, 2, 3 },
		Metadata = metadata,
		CreatedAt = DateTimeOffset.UnixEpoch,
	};

	private sealed record Probe(string Name);

	private static Dictionary<string, object> Metadata()
	{
		using var document = JsonDocument.Parse("{\"Nested\":[1,\"two\",null]}");
		return new Dictionary<string, object>(StringComparer.Ordinal)
		{
			["String"] = "a<b>&\"é",
			["Bool"] = true,
			["Byte"] = (byte)7,
			["Short"] = (short)-8,
			["Int"] = 42,
			["Long"] = 9_000_000_000L,
			["Float"] = 1.5f,
			["Double"] = 2.25d,
			["Decimal"] = 12.34m,
			["Guid"] = Guid.Parse("550e8400-e29b-41d4-a716-446655440000"),
			["DateTime"] = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
			["DateTimeOffset"] = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2)),
			["Element"] = document.RootElement.Clone(),
			["Null"] = null!,
		};
	}
}
