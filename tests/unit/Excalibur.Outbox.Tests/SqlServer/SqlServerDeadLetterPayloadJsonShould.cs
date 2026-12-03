// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.Outbox.SqlServer;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Outbox.Tests.SqlServer;

/// <summary>
/// The SQL Server dead-letter queue can write a dead-lettered message, and read one back for replay, on a host
/// where reflection-based JSON is unavailable.
/// </summary>
/// <remarks>
/// The message type is the consumer's, so the framework cannot generate its JSON metadata; the consumer
/// supplies it through the queue's options. With it, the generated path writes the same bytes the reflection
/// serializer writes; without it, the write fails naming the type instead of falling back to reflection.
/// The generated branches are called directly: nothing here runs a trimmed host.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Outbox")]
public sealed partial class SqlServerDeadLetterPayloadJsonShould
{
	private static readonly JsonSerializerOptions ReflectionOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

	[Fact]
	public void WriteTheSameBytesAsTheReflectionSerializerWhenTheConsumerSuppliesMetadata()
	{
		var message = new OrderFailed("o-1", 3, 12.50m);
		var queue = Queue(new SqlServerDeadLetterQueueOptions { PayloadTypeInfoResolver = TestJson.Default });

		var generated = queue.SerializePayloadGenerated(message);

		Encoding.UTF8.GetString(generated).ShouldBe(JsonSerializer.Serialize(message, ReflectionOptions));
		Encoding.UTF8.GetString(generated).ShouldContain("\"orderId\":\"o-1\"");
	}

	[Fact]
	public void RefuseATypeNoSuppliedMetadataCoversAndNameIt()
	{
		var queue = Queue(new SqlServerDeadLetterQueueOptions());

		var refusal = Should.Throw<NotSupportedException>(() => queue.SerializePayloadGenerated(new OrderFailed("o-1", 3, 12.50m)));

		refusal.Message.ShouldContain(nameof(OrderFailed));
	}

	[Fact]
	public void SerializeAnObjectTypedMessageByItsRuntimeType()
	{
		object message = new OrderFailed("o-2", 1, 1m);
		var queue = Queue(new SqlServerDeadLetterQueueOptions { PayloadTypeInfoResolver = TestJson.Default });

		Encoding.UTF8.GetString(queue.SerializePayloadGenerated(message)).ShouldBe(JsonSerializer.Serialize(message, ReflectionOptions));
	}

	[Fact]
	public void WriteMetadataExactlyAsTheReflectionSerializerDid()
	{
		IDictionary<string, string> metadata = new SortedDictionary<string, string>(StringComparer.Ordinal)
		{
			["Source"] = "billing",
			["attempt"] = "3",
			["note"] = "caf\u00e9 <b>",
		};

		SqlServerDeadLetterQueue.SerializeMetadata(metadata).ShouldBe(JsonSerializer.Serialize(metadata, ReflectionOptions));
	}

	[Fact]
	public void ReadAStoredPayloadForReplayAsTheSameValueTheReflectionSerializerProduced()
	{
		var payload = JsonSerializer.SerializeToUtf8Bytes(new OrderFailed("o-3", 2, 5m), ReflectionOptions);

		var generated = SqlServerDeadLetterQueue.DeserializeForReplay(payload);
		var reflection = JsonSerializer.Deserialize<object>(payload, ReflectionOptions);

		generated.ShouldBeOfType<JsonElement>().GetRawText().ShouldBe(reflection.ShouldBeOfType<JsonElement>().GetRawText());
	}

	[Fact]
	public void RefuseANullPayloadForReplayAsBefore() =>
		Should.Throw<InvalidOperationException>(() => SqlServerDeadLetterQueue.DeserializeForReplay("null"u8.ToArray()));

	private static SqlServerDeadLetterQueue Queue(SqlServerDeadLetterQueueOptions options) =>
		new(
			static () => new SqlConnection(),
			options,
			NullLogger<SqlServerDeadLetterQueue>.Instance,
			A.Fake<ITenantContext>());

	internal sealed record OrderFailed(string OrderId, int Attempt, decimal Amount);

	[JsonSerializable(typeof(OrderFailed))]
	private sealed partial class TestJson : JsonSerializerContext;
}
