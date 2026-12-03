// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace Excalibur.Data.DynamoDb.Projections;

/// <summary>
/// Removes every live item one projection type holds in its table, keeping retirement markers, behind a
/// rebuild fence held in a retired item of the same type.
/// </summary>
/// <remarks>
/// <para>
/// DynamoDB has no conditional bulk delete. Without a fencing token, items are scanned and each is removed on
/// the condition that it is still not retired.
/// </para>
/// <para>
/// With a token, the fence item is first written on the condition that it records no higher token; a higher
/// one refuses the clear before anything is deleted. Items are then deleted in transactions that each also
/// check that the fence still records this token, so a transaction commits only while the fence is this
/// clear's. A newer clear that advanced the fence makes every later transaction fail its check, and the clear
/// reports the refusal.
/// </para>
/// </remarks>
internal static class DynamoDbLiveItemClearer
{
	/// <summary>The reserved projection id of the fence item.</summary>
	internal const string FenceKey = "_excalibur_rebuild_fence";

	private const string FenceField = "rebuildFence";

	// One fence check plus 99 deletes: the transaction item limit is 100.
	private const int DeletesPerTransaction = 99;

	// Flat parameters keep the store's class coupling within its analyzer limit; the call has one site.
	internal static async Task<bool> ClearAsync(Func<CancellationToken, Task> ensureTable, IAmazonDynamoDB client, string tableName,
		string partitionKeyName, AttributeValue fenceKey, string projectionType, string liveFilter, Dictionary<string, string> names,
		Dictionary<string, AttributeValue> values, string metadataKey, string metaFieldId, string metaFieldType, string positionField,
		AttributeValue retired, long? fencingToken, CancellationToken cancellationToken)
	{
		await ensureTable(cancellationToken).ConfigureAwait(false);
		return await ClearAsync(new DynamoDbClearTarget(client, tableName, partitionKeyName, fenceKey, projectionType, liveFilter,
			names, values, metadataKey, metaFieldId, metaFieldType, positionField, retired), fencingToken, cancellationToken)
			.ConfigureAwait(false);
	}

	private static async Task<bool> ClearAsync(DynamoDbClearTarget target, long? fencingToken, CancellationToken cancellationToken)
	{
		var (client, tableName, partitionKeyName, metadataKey, positionField) =
			(target.Client, target.TableName, target.PartitionKeyName, target.MetadataKey, target.PositionField);
		var token = fencingToken is { } t ? new AttributeValue { N = t.ToString(CultureInfo.InvariantCulture) } : null;
		if (token is not null && !await AdvanceFenceAsync(target, token, cancellationToken).ConfigureAwait(false))
		{
			return false;
		}

		var names = new Dictionary<string, string>(target.Names) { ["#pk"] = partitionKeyName };
		Dictionary<string, AttributeValue>? startKey = null;
		do
		{
			var page = await client.ScanAsync(new ScanRequest
			{
				TableName = tableName,
				FilterExpression = target.LiveFilter,
				ExpressionAttributeNames = names,
				ExpressionAttributeValues = target.Values,
				ProjectionExpression = "#pk",
				ExclusiveStartKey = startKey,
				// A row written just before this clear must be listed, or it survives a clear that reports success.
				ConsistentRead = true,
			}, cancellationToken).ConfigureAwait(false);

			if (token is null)
			{
				foreach (var item in page.Items)
				{
					try
					{
						_ = await client.DeleteItemAsync(new DeleteItemRequest
						{
							TableName = tableName,
							Key = new() { [partitionKeyName] = item[partitionKeyName] },
							ConditionExpression = "attribute_not_exists(#meta.#pos) OR #meta.#pos <> :retired",
							ExpressionAttributeNames = new() { ["#meta"] = metadataKey, ["#pos"] = positionField },
							ExpressionAttributeValues = new() { [":retired"] = target.Retired },
						}, cancellationToken).ConfigureAwait(false);
					}
					catch (ConditionalCheckFailedException)
					{
						// Retired after the scan listed it: the marker stays.
					}
				}
			}
			else
			{
				foreach (var chunk in page.Items.Chunk(DeletesPerTransaction))
				{
					if (!await DeleteFencedAsync(target, token, chunk, cancellationToken).ConfigureAwait(false))
					{
						return false;
					}
				}
			}

			startKey = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
		}
		while (startKey is not null);

		return true;
	}

	/// <summary>
	/// Puts one projection item in a transaction with a condition check that the fence records no token higher than
	/// <paramref name="fencingToken"/>.
	/// </summary>
	/// <returns>
	/// <see langword="null"/> when the put committed; otherwise <c>Fenced</c> when the fence refused it, or the item the
	/// put's own condition rejected (empty when absent).
	/// </returns>
	/// <remarks>
	/// A clear advances the fence before it deletes, and a transaction conflicts with any concurrent write to an item
	/// it checks, so a committed put either precedes the advance (and the clear deletes it) or is refused.
	/// </remarks>
	internal static async Task<(bool Fenced, Dictionary<string, AttributeValue>? Rejected)?> PutFencedAsync(IAmazonDynamoDB client,
		string tableName, string partitionKeyName, AttributeValue fenceKey, string metadataKey, Dictionary<string, AttributeValue> item,
		string condition, Dictionary<string, string> names, Dictionary<string, AttributeValue>? values, long fencingToken,
		CancellationToken cancellationToken)
	{
		var token = new AttributeValue { N = fencingToken.ToString(CultureInfo.InvariantCulture) };
		var put = new Put
		{
			TableName = tableName,
			Item = item,
			ConditionExpression = condition,
			ExpressionAttributeNames = names,
			ExpressionAttributeValues = values,
			ReturnValuesOnConditionCheckFailure = Amazon.DynamoDBv2.ReturnValuesOnConditionCheckFailure.ALL_OLD,
		};
		try
		{
			_ = await client.TransactWriteItemsAsync(new TransactWriteItemsRequest
			{
				TransactItems =
				[
					new()
					{
						ConditionCheck = new ConditionCheck
						{
							TableName = tableName,
							Key = new() { [partitionKeyName] = fenceKey },
							// An absent fence record is the epoch-0 fence: every rebuild write presents the epoch of a clear
							// that recorded one, so a missing item or attribute fails this check and the write is Fenced.
							ConditionExpression = "#meta.#fence <= :token",
							ExpressionAttributeNames = new() { ["#meta"] = metadataKey, ["#fence"] = FenceField },
							ExpressionAttributeValues = new() { [":token"] = token },
						},
					},
					new() { Put = put },
				],
			}, cancellationToken).ConfigureAwait(false);
			return null;
		}
		catch (TransactionCanceledException ex) when (ex.CancellationReasons is { Count: > 1 } reasons
			&& (reasons[0].Code == "ConditionalCheckFailed" || reasons[1].Code == "ConditionalCheckFailed"))
		{
			return reasons[0].Code == "ConditionalCheckFailed" ? (true, null) : (false, reasons[1].Item ?? []);
		}
	}

	private static async Task<bool> AdvanceFenceAsync(DynamoDbClearTarget target, AttributeValue token,
		CancellationToken cancellationToken)
	{
		try
		{
			_ = await target.Client.PutItemAsync(new PutItemRequest
			{
				TableName = target.TableName,
				Item = new()
				{
					[target.PartitionKeyName] = target.FenceKey,
					[target.MetadataKey] = new AttributeValue
					{
						M = new()
						{
							[target.MetaFieldId] = new AttributeValue { S = FenceKey },
							[target.MetaFieldType] = new AttributeValue { S = target.ProjectionType },
							[target.PositionField] = target.Retired,
							[FenceField] = token,
						},
					},
				},
				ConditionExpression = "attribute_not_exists(#pk) OR attribute_not_exists(#meta.#fence) OR #meta.#fence <= :token",
				ExpressionAttributeNames = new() { ["#pk"] = target.PartitionKeyName, ["#meta"] = target.MetadataKey, ["#fence"] = FenceField },
				ExpressionAttributeValues = new() { [":token"] = token },
			}, cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (ConditionalCheckFailedException)
		{
			return false;
		}
	}

	private static async Task<bool> DeleteFencedAsync(DynamoDbClearTarget target, AttributeValue token,
		Dictionary<string, AttributeValue>[] chunk, CancellationToken cancellationToken)
	{
		var items = new List<TransactWriteItem>
		{
			new()
			{
				ConditionCheck = new ConditionCheck
				{
					TableName = target.TableName,
					Key = new() { [target.PartitionKeyName] = target.FenceKey },
					ConditionExpression = "#meta.#fence = :token",
					ExpressionAttributeNames = new() { ["#meta"] = target.MetadataKey, ["#fence"] = FenceField },
					ExpressionAttributeValues = new() { [":token"] = token },
				},
			},
		};
		items.AddRange(chunk.Select(item => new TransactWriteItem
		{
			Delete = new Delete
			{
				TableName = target.TableName,
				Key = new() { [target.PartitionKeyName] = item[target.PartitionKeyName] },
				ConditionExpression = "attribute_not_exists(#meta.#pos) OR #meta.#pos <> :retired",
				ExpressionAttributeNames = new() { ["#meta"] = target.MetadataKey, ["#pos"] = target.PositionField },
				ExpressionAttributeValues = new() { [":retired"] = target.Retired },
			},
		}));

		try
		{
			_ = await target.Client.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = items }, cancellationToken)
				.ConfigureAwait(false);
			return true;
		}
		catch (TransactionCanceledException ex)
			when (ex.CancellationReasons is { Count: > 0 } reasons && reasons[0].Code == "ConditionalCheckFailed")
		{
			// The fence moved: a newer clear owns this destination.
			return false;
		}
		catch (TransactionCanceledException ex) when (chunk.Length == 1 && ItemConditionFailed(ex))
		{
			// The one item was retired after the scan listed it: its marker stays.
			return true;
		}
		catch (TransactionCanceledException ex) when (ItemConditionFailed(ex))
		{
			// An item was retired after the scan listed it; delete the chunk one item at a time under the fence.
			foreach (var item in chunk)
			{
				if (!await DeleteFencedAsync(target, token, [item], cancellationToken).ConfigureAwait(false)
					&& !await FenceIsAsync(target, token, cancellationToken).ConfigureAwait(false))
				{
					return false;
				}
			}

			return true;
		}
	}

	/// <summary>
	/// Whether the cancellation was an item's own retirement condition, and nothing else. Throttling, a conflicting
	/// transaction or a validation failure leaves the item live, so treating it as retired would report a clear that
	/// did not happen; those propagate instead.
	/// </summary>
	private static bool ItemConditionFailed(TransactionCanceledException ex) =>
		ex.CancellationReasons is { Count: > 1 } reasons
		&& reasons.Skip(1).Any(static r => r.Code == "ConditionalCheckFailed")
		&& reasons.Skip(1).All(static r => r.Code is "ConditionalCheckFailed" or "None" or null);

	/// <summary>Reads the token the fence item records, consistently, or <see langword="null"/> when there is none.</summary>
	internal static async Task<long?> ReadFenceAsync(IAmazonDynamoDB client, string tableName, string partitionKeyName,
		AttributeValue fenceKey, string metadataKey, CancellationToken cancellationToken)
	{
		var fence = await client.GetItemAsync(new GetItemRequest
		{
			TableName = tableName,
			Key = new() { [partitionKeyName] = fenceKey },
			ConsistentRead = true,
		}, cancellationToken).ConfigureAwait(false);
		return fence.Item is { } item && item.TryGetValue(metadataKey, out var meta) && meta.M is { } map
			&& map.TryGetValue(FenceField, out var recorded) && recorded.N is { } n
			? long.Parse(n, CultureInfo.InvariantCulture)
			: null;
	}

	private static async Task<bool> FenceIsAsync(DynamoDbClearTarget target, AttributeValue token, CancellationToken cancellationToken)
	{
		var fence = await target.Client.GetItemAsync(new GetItemRequest
		{
			TableName = target.TableName,
			Key = new() { [target.PartitionKeyName] = target.FenceKey },
			ConsistentRead = true,
		}, cancellationToken).ConfigureAwait(false);
		return fence.Item is { } item && item.TryGetValue(target.MetadataKey, out var meta) && meta.M is { } map
			&& map.TryGetValue(FenceField, out var recorded) && recorded.N == token.N;
	}
}

/// <summary>Everything <see cref="DynamoDbLiveItemClearer"/> needs to address one projection type's items.</summary>
internal sealed record DynamoDbClearTarget(
	IAmazonDynamoDB Client,
	string TableName,
	string PartitionKeyName,
	AttributeValue FenceKey,
	string ProjectionType,
	string LiveFilter,
	Dictionary<string, string> Names,
	Dictionary<string, AttributeValue> Values,
	string MetadataKey,
	string MetaFieldId,
	string MetaFieldType,
	string PositionField,
	AttributeValue Retired);
