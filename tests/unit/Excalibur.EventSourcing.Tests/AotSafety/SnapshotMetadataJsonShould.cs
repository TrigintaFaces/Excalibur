// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using Excalibur.EventSourcing.Oracle;
using Excalibur.EventSourcing.Postgres;
using Excalibur.EventSourcing.SqlServer;

namespace Excalibur.EventSourcing.Tests.AotSafety;

/// <summary>
/// The relational snapshot stores write metadata through the reflection serializer where reflection is
/// available and through generated metadata where it is not. Both branches must store the same bytes,
/// and the generated branch must refuse a value type nobody declared instead of guessing.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class SnapshotMetadataJsonShould
{
	// Captured from the reflection-based serializer before the generated branch existed.
	internal const string StoredMetadata =
		"{\"String\":\"a\\u003Cb\\u003E\\u0026\\u0022\\u00E9\",\"Bool\":true,\"Byte\":7,\"Short\":-8,\"Int\":42," +
		"\"Long\":9000000000,\"Float\":1.5,\"Double\":2.25,\"Decimal\":12.34," +
		"\"Guid\":\"550e8400-e29b-41d4-a716-446655440000\",\"DateTime\":\"2026-01-02T03:04:05Z\"," +
		"\"DateTimeOffset\":\"2026-01-02T03:04:05+02:00\",\"Element\":{\"Nested\":[1,\"two\",null]},\"Null\":null}";

	public static TheoryData<string> Providers => ["SqlServer", "Postgres", "Oracle"];

	[Theory]
	[MemberData(nameof(Providers))]
	public void KeepTheStoredBytesOnAReflectionCapableHost(string provider) =>
		Encoding.UTF8.GetString(Guarded(provider)(Metadata())).ShouldBe(StoredMetadata);

	[Theory]
	[MemberData(nameof(Providers))]
	public void WriteEverySupportedValueTypeThroughGeneratedMetadataAndReadItBack(string provider)
	{
		var stored = Generated(provider)(Metadata(), null);

		Encoding.UTF8.GetString(stored).ShouldBe(StoredMetadata);

		var read = Read(provider)(stored).ShouldNotBeNull();
		read.Count.ShouldBe(14);
		read["Long"].GetInt64().ShouldBe(9_000_000_000L);
		read["Guid"].GetGuid().ShouldBe(Guid.Parse("550e8400-e29b-41d4-a716-446655440000"));
		read["Element"].GetProperty("Nested").GetArrayLength().ShouldBe(3);
		read["Null"].ValueKind.ShouldBe(JsonValueKind.Null);
	}

	[Theory]
	[MemberData(nameof(Providers))]
	public void RefuseAValueTypeNoGeneratedMetadataDescribes(string provider)
	{
		var metadata = new Dictionary<string, object> { ["probe"] = new SnapshotMetadataProbe("a") };

		Should.Throw<NotSupportedException>(() => Generated(provider)(metadata, null))
			.Message.ShouldContain(typeof(SnapshotMetadataProbe).FullName!);
	}

	[Fact]
	public void WriteAConsumerTypeWhenTheConsumerSuppliesItsGeneratedMetadata()
	{
		var metadata = new Dictionary<string, object> { ["probe"] = new SnapshotMetadataProbe("a"), ["count"] = 3 };

		Encoding.UTF8.GetString(SqlServerSnapshotMetadataJson.SerializeGenerated(metadata, SnapshotMetadataProbeJsonContext.Default))
			.ShouldBe("{\"probe\":{\"Name\":\"a\"},\"count\":3}");
	}

	private static Func<IDictionary<string, object>, byte[]> Guarded(string provider) => provider switch
	{
		"SqlServer" => static metadata => SqlServerSnapshotMetadataJson.Serialize(metadata, null),
		"Postgres" => PostgresSnapshotMetadataJson.Serialize,
		_ => OracleSnapshotMetadataJson.Serialize,
	};

	private static Func<IDictionary<string, object>, IJsonTypeInfoResolver?, byte[]> Generated(string provider) => provider switch
	{
		"SqlServer" => SqlServerSnapshotMetadataJson.SerializeGenerated,
		"Postgres" => static (metadata, _) => PostgresSnapshotMetadataJson.SerializeGenerated(metadata),
		_ => static (metadata, _) => OracleSnapshotMetadataJson.SerializeGenerated(metadata),
	};

	private static Func<byte[], Dictionary<string, JsonElement>?> Read(string provider) => provider switch
	{
		"SqlServer" => static stored => JsonSerializer.Deserialize(stored, SqlServerSnapshotJsonContext.Default.DictionaryStringJsonElement),
		"Postgres" => static stored => JsonSerializer.Deserialize(stored, PostgresSnapshotJsonContext.Default.DictionaryStringJsonElement),
		_ => static stored => JsonSerializer.Deserialize(stored, OracleSnapshotJsonContext.Default.DictionaryStringJsonElement),
	};

	internal static Dictionary<string, object> Metadata()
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

internal sealed record SnapshotMetadataProbe(string Name);

[JsonSerializable(typeof(SnapshotMetadataProbe))]
internal sealed partial class SnapshotMetadataProbeJsonContext : JsonSerializerContext;
