// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

using Excalibur.Data.DynamoDb.Projections;

namespace Excalibur.Data.Tests.DynamoDb.Projections;

/// <summary>
/// A fenced clear deletes items in transactions; a cancelled transaction means the clear succeeded only when the
/// cancellation was the item's own retirement condition.
/// </summary>
[Trait("Category", TestCategories.Unit)]
[Trait("Component", "Projections")]
public sealed class DynamoDbFencedClearShould
{
	[Fact]
	public async Task PropagateAThrottledDeleteInsteadOfReportingTheClearDone()
	{
		var client = ClientDeletingOneItemWith("ThrottlingError");

		await Should.ThrowAsync<TransactionCanceledException>(() => ClearAsync(client));
	}

	[Fact]
	public async Task ReportTheClearDoneWhenTheOnlyItemWasRetiredAfterTheScan()
	{
		var client = ClientDeletingOneItemWith("ConditionalCheckFailed");

		(await ClearAsync(client)).ShouldBeTrue();
	}

	private static Task<bool> ClearAsync(IAmazonDynamoDB client) =>
		DynamoDbLiveItemClearer.ClearAsync(static _ => Task.CompletedTask, client, "projections", "pk",
			new AttributeValue { S = "Item#_excalibur_rebuild_fence" }, "Item", "#t = :t",
			new Dictionary<string, string> { ["#t"] = "type" },
			new Dictionary<string, AttributeValue> { [":t"] = new() { S = "Item" } },
			"meta", "id", "type", "pos", new AttributeValue { N = "-2" }, fencingToken: 7, CancellationToken.None);

	private static IAmazonDynamoDB ClientDeletingOneItemWith(string itemReason)
	{
		var client = A.Fake<IAmazonDynamoDB>();
		A.CallTo(() => client.PutItemAsync(A<PutItemRequest>._, A<CancellationToken>._)).Returns(new PutItemResponse());
		A.CallTo(() => client.ScanAsync(A<ScanRequest>._, A<CancellationToken>._)).Returns(new ScanResponse
		{
			Items = [new Dictionary<string, AttributeValue> { ["pk"] = new() { S = "Item#a" } }],
		});
		A.CallTo(() => client.TransactWriteItemsAsync(A<TransactWriteItemsRequest>._, A<CancellationToken>._))
			.Throws(new TransactionCanceledException("cancelled")
			{
				CancellationReasons = [new CancellationReason { Code = "None" }, new CancellationReason { Code = itemReason }],
			});
		return client;
	}
}
