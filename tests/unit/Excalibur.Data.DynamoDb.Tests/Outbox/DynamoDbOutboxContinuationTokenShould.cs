// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;
using System.Text.Json;

using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

using Excalibur.Data.CloudNative;
using Excalibur.Outbox.DynamoDb;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.DynamoDb.Tests.Outbox;

/// <summary>Checks the closed cursor shape and the real outbox query caller without contacting AWS.</summary>
[Trait("Category", "Unit")]
[Trait("Component", "DynamoDb")]
[Trait("Pattern", "OUTBOX")]
public sealed class DynamoDbOutboxContinuationTokenShould
{
	[Fact]
	public void PreserveStringNumberAndTheEntireBinaryStreamWithoutChangingItsPosition()
	{
		using var binary = new MemoryStream([0, 1, 2, 254, 255]);
		binary.Position = 3;
		const string number = "12345678901234567890123456789012345678E-12";
		var key = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
		{
			["pk"] = new() { S = "tenant-\"雪\\key" },
			["createdAt"] = new() { N = number },
			["sk"] = new() { B = binary },
		};
		using var parsed = JsonDocument.Parse(DynamoDbContinuationTokenWriter.Serialize(key)!);
		parsed.RootElement.EnumerateObject().Count().ShouldBe(3);
		parsed.RootElement.GetProperty("pk").GetProperty("S").GetString().ShouldBe(key["pk"].S);
		parsed.RootElement.GetProperty("createdAt").GetProperty("N").GetString().ShouldBe(number);
		parsed.RootElement.GetProperty("sk").GetProperty("B").GetBytesFromBase64().ShouldBe(binary.ToArray());
		parsed.RootElement.EnumerateObject().ShouldAllBe(p => p.Value.EnumerateObject().Count() == 1);
		binary.Position.ShouldBe(3);
	}

	[Fact]
	public void ReturnNoCursorForANullOrEmptyKey()
	{
		DynamoDbContinuationTokenWriter.Serialize(null).ShouldBeNull();
		DynamoDbContinuationTokenWriter.Serialize(new Dictionary<string, AttributeValue>()).ShouldBeNull();
	}

	[Fact]
	public void PreserveTheSameKeyValuesRegardlessOfDictionaryOrder()
	{
		var first = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
		{
			["pk"] = new() { S = "partition" }, ["sk"] = new() { N = "1.2300E+4" },
		};
		var reversed = first.Reverse().ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
		using var firstDocument = JsonDocument.Parse(DynamoDbContinuationTokenWriter.Serialize(first)!);
		using var secondDocument = JsonDocument.Parse(DynamoDbContinuationTokenWriter.Serialize(reversed)!);
		foreach (var property in firstDocument.RootElement.EnumerateObject())
		{
			secondDocument.RootElement.GetProperty(property.Name).GetRawText().ShouldBe(property.Value.GetRawText());
		}
	}

	[Theory]
	[InlineData("missing")]
	[InlineData("null")]
	[InlineData("mixed")]
	[InlineData("bool-false")]
	[InlineData("null-false")]
	[InlineData("string-set")]
	[InlineData("number-set")]
	[InlineData("binary-set")]
	[InlineData("list")]
	[InlineData("map")]
	public void RefuseMissingAmbiguousOrUnsupportedKeyValues(string kind)
	{
		var value = kind switch
		{
			"missing" => new AttributeValue(),
			"null" => null,
			"mixed" => new AttributeValue { S = "string", N = "42" },
			"bool-false" => new AttributeValue { S = "string", BOOL = false },
			"null-false" => new AttributeValue { S = "string", NULL = false },
			"string-set" => new AttributeValue { S = "string", SS = [] },
			"number-set" => new AttributeValue { S = "string", NS = [] },
			"binary-set" => new AttributeValue { S = "string", BS = [] },
			"list" => new AttributeValue { S = "string", L = [] },
			"map" => new AttributeValue { S = "string", M = new Dictionary<string, AttributeValue>() },
			_ => throw new ArgumentException("Unknown test case.", nameof(kind)),
		};
		Should.Throw<InvalidOperationException>(() => DynamoDbContinuationTokenWriter.Serialize(
			new Dictionary<string, AttributeValue> { ["bad-key"] = value! })).Message.ShouldContain("bad-key");
	}

	/// <summary>
	/// A page that matched nothing is not the end. This arm used to require the opposite: an empty page handed
	/// its cursor back to a caller that had no way to pass it in again, which is how a partition whose oldest
	/// entries were all filtered out read as empty forever. The read now follows the cursor itself.
	/// </summary>
	[Fact]
	public async Task FollowTheCursorPastAnEmptyFilteredPageUntilTheIndexIsExhausted()
	{
		var client = A.Fake<IAmazonDynamoDB>();
		var cursor = new Dictionary<string, AttributeValue>
		{
			["pk"] = new() { S = "partition" }, ["createdAt"] = new() { N = "123.000" },
		};
		var starts = new List<Dictionary<string, AttributeValue>?>();
		A.CallTo(() => client.QueryAsync(A<QueryRequest>._, A<CancellationToken>._)).ReturnsLazily(call =>
		{
			var request = (QueryRequest)call.Arguments[0]!;
			starts.Add(request.ExclusiveStartKey);
			return Task.FromResult(new QueryResponse
			{
				// First page: nothing matched, more to read. Second page: nothing matched, the end.
				Items = [], LastEvaluatedKey = starts.Count == 1 ? cursor : null,
				ConsumedCapacity = new ConsumedCapacity { ReadCapacityUnits = 2.5 },
			});
		});
		var options = new DynamoDbOutboxOptions { CreateTableIfNotExists = false };
		options.Connection.Region = "us-east-1";
		await using var store = new DynamoDbOutboxStore(Options.Create(options), NullLogger<DynamoDbOutboxStore>.Instance);
		SetField(store, "_client", client);
		SetField(store, "_initialized", true);

		var result = await store.GetPendingAsync(new PartitionKey("partition"), 5, TestContext.Current.CancellationToken)
			.ConfigureAwait(false);

		result.Documents.ShouldBeEmpty();
		result.RequestCharge.ShouldBe(5.0);
		result.HasMoreResults.ShouldBeFalse();
		result.ContinuationToken.ShouldBeNull();
		starts.Count.ShouldBe(2);
		starts[0].ShouldBeNull();
		starts[1].ShouldBeSameAs(cursor);
		A.CallTo(() => client.QueryAsync(A<QueryRequest>.That.Matches(request =>
			request.FilterExpression == "isPublished = :false"
			&& request.ExpressionAttributeValues[":pk"].S == "partition"), TestContext.Current.CancellationToken))
			.MustHaveHappenedTwiceExactly();
	}

	private static void SetField(object store, string name, object value) =>
		(typeof(DynamoDbOutboxStore).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
			?? throw new MissingFieldException(typeof(DynamoDbOutboxStore).FullName, name)).SetValue(store, value);
}
