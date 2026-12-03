// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Dispatch;

using Shouldly;

namespace Excalibur.Outbox.Tests;

[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed class OutboxMessageHeaderJsonShould
{
	// Captured from the reflection-based conversion before the generated branch existed.
	private const string StoredHeaders =
		"{\"String\":\"a\\u003Cb\\u003E\\u0026\\u0022\\u00E9\",\"Bool\":true,\"Byte\":7,\"Short\":-8,\"Int\":42," +
		"\"Long\":9000000000,\"Float\":1.5,\"Double\":2.25,\"Decimal\":12.34," +
		"\"Guid\":\"550e8400-e29b-41d4-a716-446655440000\",\"DateTime\":\"2026-01-02T03:04:05Z\"," +
		"\"DateTimeOffset\":\"2026-01-02T03:04:05+02:00\",\"Element\":{\"Nested\":[1,\"two\",null]},\"Null\":null}";

	[Fact]
	public void KeepTheStoredHeaderBytesOnAReflectionCapableHost() =>
		OutboxMessage.FromOutboundMessage(new OutboundMessage("type", [1], "destination", Headers())).MessageMetadata
			.ShouldBe(StoredHeaders);

	[Fact]
	public void WriteEverySupportedValueTypeThroughGeneratedMetadata() =>
		OutboxHeaderJsonWriter.SerializeGenerated(Headers()).ShouldBe(StoredHeaders);

	[Fact]
	public void RefuseAValueTypeNoGeneratedMetadataDescribes() =>
		Should.Throw<NotSupportedException>(() => OutboxHeaderJsonWriter.SerializeGenerated(new Dictionary<string, object> { ["probe"] = new Probe("a") }))
			.Message.ShouldContain(typeof(Probe).FullName!);

	private sealed record Probe(string Name);

	private static Dictionary<string, object> Headers()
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
