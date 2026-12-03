// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Inbox.SqlServer;

namespace Excalibur.Data.Tests.SqlServer.Inbox;

/// <summary>
/// SQL Server inbox entry metadata is written through the reflection serializer where reflection is available and through
/// generated metadata where it is not. Both branches must store the same bytes, and the generated branch
/// must refuse a value type nobody declared instead of guessing.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SqlServerInboxMetadataJsonShould
{
	// Captured from the reflection-based serializer before the generated branch existed.
	private const string Stored =
		"{\"String\":\"a\\u003Cb\\u003E\\u0026\\u0022\\u00E9\",\"Bool\":true,\"Byte\":7,\"Short\":-8,\"Int\":42," +
		"\"Long\":9000000000,\"Float\":1.5,\"Double\":2.25,\"Decimal\":12.34," +
		"\"Guid\":\"550e8400-e29b-41d4-a716-446655440000\",\"DateTime\":\"2026-01-02T03:04:05Z\"," +
		"\"DateTimeOffset\":\"2026-01-02T03:04:05+02:00\",\"Element\":{\"Nested\":[1,\"two\",null]},\"Null\":null}";

	[Fact]
	public void KeepTheStoredBytesOnAReflectionCapableHost() =>
		SqlServerInboxMetadataJson.Serialize(Metadata()).ShouldBe(Stored);

	[Fact]
	public void WriteEverySupportedValueTypeThroughGeneratedMetadata() =>
		SqlServerInboxMetadataJson.SerializeGenerated(Metadata()).ShouldBe(Stored);

	[Fact]
	public void RefuseAValueTypeNoGeneratedMetadataDescribes() =>
		Should.Throw<NotSupportedException>(() => SqlServerInboxMetadataJson.SerializeGenerated(new Dictionary<string, object> { ["probe"] = new Probe("a") }))
			.Message.ShouldContain(typeof(Probe).FullName!);

	private static Dictionary<string, object> Metadata()
	{
		using var document = JsonDocument.Parse("{\"Nested\":[1,\"two\",null]}");
		return new Dictionary<string, object>(StringComparer.Ordinal)
		{
			["String"] = "a<b>&\"\u00e9",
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

	private sealed record Probe(string Name);
}
