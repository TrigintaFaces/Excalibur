// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

using Excalibur.Data.DynamoDb.Diagnostics;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Cdc.DynamoDb;

/// <summary>
/// DynamoDB-backed state store for CDC position tracking.
/// </summary>
/// <remarks>
/// Uses a DynamoDB table to store CDC positions. The table should have
/// a primary key 'pk' (string) for the processor name.
/// </remarks>
public sealed partial class DynamoDbCdcStateStore : IDynamoDbCdcStateStore
{
	private const string PkAttribute = "pk";
	private const string PositionDataAttribute = "positionData";
	private const string UpdatedAtAttribute = "updatedAt";
	private const string EventCountAttribute = "eventCount";

	// Bounds the compare-and-set loop. Each lost condition means another writer advanced the item in between,
	// so the next read sees its position; the bound is margin over that race, not a backoff schedule.
	private const int SaveConflictRetryAttempts = 3;

	private readonly IAmazonDynamoDB _dynamoClient;
	private readonly string _tableName;
	private readonly ILogger<DynamoDbCdcStateStore> _logger;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="DynamoDbCdcStateStore"/> class.
	/// </summary>
	/// <param name="dynamoClient">The DynamoDB client.</param>
	/// <param name="tableName">The table name for storing CDC state.</param>
	/// <param name="logger">The logger.</param>
	public DynamoDbCdcStateStore(
			IAmazonDynamoDB dynamoClient,
			string tableName,
			ILogger<DynamoDbCdcStateStore> logger)
			: this(dynamoClient, new DynamoDbCdcStateStoreOptions { TableName = tableName }, logger)
	{
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="DynamoDbCdcStateStore"/> class with options.
	/// </summary>
	/// <param name="dynamoClient">The DynamoDB client.</param>
	/// <param name="options">The CDC state store options.</param>
	/// <param name="logger">The logger.</param>
	public DynamoDbCdcStateStore(
			IAmazonDynamoDB dynamoClient,
			IOptions<DynamoDbCdcStateStoreOptions> options,
			ILogger<DynamoDbCdcStateStore> logger)
			: this(dynamoClient, options?.Value ?? throw new ArgumentNullException(nameof(options)), logger)
	{
	}

	private DynamoDbCdcStateStore(
			IAmazonDynamoDB dynamoClient,
			DynamoDbCdcStateStoreOptions options,
			ILogger<DynamoDbCdcStateStore> logger)
	{
		_dynamoClient = dynamoClient ?? throw new ArgumentNullException(nameof(dynamoClient));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		ArgumentNullException.ThrowIfNull(options);
		options.Validate();
		_tableName = options.TableName;
	}

	/// <inheritdoc/>
	public async Task<DynamoDbCdcPosition?> GetPositionAsync(
		string processorName,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(processorName);

		var request = new GetItemRequest
		{
			TableName = _tableName,
			Key = new Dictionary<string, AttributeValue>
			{
				[PkAttribute] = new AttributeValue { S = processorName },
			},
			ConsistentRead = true,
		};

		GetItemResponse response;
		try
		{
			response = await _dynamoClient.GetItemAsync(request, cancellationToken)
				.ConfigureAwait(false);
		}
		catch (AmazonDynamoDBException ex)
		{
			LogDynamoDbError(nameof(GetPositionAsync), processorName, _tableName, ex);
			throw;
		}

		if (!response.IsItemSet || response.Item.Count == 0)
		{
			LogPositionNotFound(processorName);
			return null;
		}

		if (!response.Item.TryGetValue(PositionDataAttribute, out var positionData) ||
			string.IsNullOrEmpty(positionData.S))
		{
			LogPositionDataMissing(processorName);
			return null;
		}

		if (!DynamoDbCdcPosition.TryFromBase64(positionData.S, out var position))
		{
			LogPositionParseFailed(processorName);
			return null;
		}

		LogPositionLoaded(processorName, position!.ShardPositions.Count);
		return position;
	}

	/// <inheritdoc/>
	/// <remarks>
	/// The checkpoint never moves backwards on any shard. A position that is behind the stored one on a shard,
	/// or that omits a shard the stored one holds, is not written, and this overload returns normally because
	/// the stored position is already at or beyond it; the <see cref="ICdcStateStore"/> overload reports that
	/// case as <see cref="CdcPositionSaveOutcome.RefusedAsStale"/>.
	/// </remarks>
	public async Task SavePositionAsync(
		string processorName,
		DynamoDbCdcPosition position,
		CancellationToken cancellationToken) =>
		_ = await SaveMonotonicAsync(processorName, position, cancellationToken).ConfigureAwait(false);

	/// <summary>
	/// Compare-and-set: read the stored position, refuse a save it does not dominate, and write conditionally on
	/// the stored item being exactly the one that was read.
	/// </summary>
	/// <remarks>
	/// A shard map is only partially ordered, so "at or beyond" means at or beyond the stored sequence number on
	/// EVERY shard the stored position names (a new shard is progress; a missing one would be re-read from the
	/// trim horizon). Two positions that each lead on a different shard are incomparable and the incoming one is
	/// refused, which keeps whichever writer holds the checkpoint advancing. A position on a different stream
	/// ARN shares no shard with the stored one and is admitted. The condition expression makes the
	/// read-compare-write atomic; losing it to a concurrent writer re-reads, and a budget spent that way is
	/// <see cref="CdcPositionSaveOutcome.Contended"/>.
	/// </remarks>
	private async Task<CdcPositionSaveOutcome> SaveMonotonicAsync(
		string processorName,
		DynamoDbCdcPosition position,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(processorName);
		ArgumentNullException.ThrowIfNull(position);

		var positionData = position.ToBase64();

		try
		{
			for (var attempt = 1; attempt <= SaveConflictRetryAttempts; attempt++)
			{
				var current = await _dynamoClient.GetItemAsync(
					new GetItemRequest
					{
						TableName = _tableName,
						Key = new Dictionary<string, AttributeValue> { [PkAttribute] = new AttributeValue { S = processorName } },
						ConsistentRead = true,
					},
					cancellationToken).ConfigureAwait(false);

				string? storedData = null;
				if (current.IsItemSet && current.Item.TryGetValue(PositionDataAttribute, out var storedAttribute))
				{
					storedData = storedAttribute.S;
					if (DynamoDbCdcPosition.TryFromBase64(storedData, out var stored) && !IsAtOrBeyond(position, stored!))
					{
						return CdcPositionSaveOutcome.RefusedAsStale;
					}
				}

				var request = new PutItemRequest
				{
					TableName = _tableName,
					Item = new Dictionary<string, AttributeValue>
					{
						[PkAttribute] = new AttributeValue { S = processorName },
						[PositionDataAttribute] = new AttributeValue { S = positionData },
						[UpdatedAtAttribute] = new AttributeValue { S = DateTimeOffset.UtcNow.ToString("O") },
						[EventCountAttribute] = new AttributeValue { N = position.ShardPositions.Count.ToString() },
					},
				};

				if (storedData is null)
				{
					request.ConditionExpression = "attribute_not_exists(#pd)";
					request.ExpressionAttributeNames = new Dictionary<string, string> { ["#pd"] = PositionDataAttribute };
				}
				else
				{
					request.ConditionExpression = "#pd = :expected";
					request.ExpressionAttributeNames = new Dictionary<string, string> { ["#pd"] = PositionDataAttribute };
					request.ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":expected"] = new AttributeValue { S = storedData } };
				}

				try
				{
					_ = await _dynamoClient.PutItemAsync(request, cancellationToken).ConfigureAwait(false);
					LogPositionSaved(processorName, position.ShardPositions.Count);
					return CdcPositionSaveOutcome.Advanced;
				}
				catch (ConditionalCheckFailedException)
				{
					// Another writer moved the item between the read and the write; re-read and decide again.
				}
			}
		}
		catch (AmazonDynamoDBException ex) when (ex is not ProvisionedThroughputExceededException)
		{
			LogDynamoDbError(nameof(SavePositionAsync), processorName, _tableName, ex);
			throw;
		}

		return CdcPositionSaveOutcome.Contended;
	}

	/// <summary>
	/// Whether <paramref name="incoming"/> is at or beyond <paramref name="stored"/> on every shard the stored
	/// position names. Positions on different streams are not comparable, so the incoming one is admitted.
	/// </summary>
	internal static bool IsAtOrBeyond(DynamoDbCdcPosition incoming, DynamoDbCdcPosition stored)
	{
		if (!string.Equals(incoming.StreamArn, stored.StreamArn, StringComparison.Ordinal))
		{
			return true;
		}

		foreach (var (shardId, storedSequence) in stored.ShardPositions)
		{
			if (!incoming.ShardPositions.TryGetValue(shardId, out var incomingSequence)
				|| CompareSequenceNumbers(incomingSequence, storedSequence) < 0)
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Orders two DynamoDB Streams sequence numbers. They are decimal strings of varying length, so between two
	/// all-digit values the longer (ignoring leading zeros) is the larger; anything else compares ordinally.
	/// </summary>
	internal static int CompareSequenceNumbers(string left, string right)
	{
		if (IsDigits(left) && IsDigits(right))
		{
			var l = left.TrimStart('0');
			var r = right.TrimStart('0');
			return l.Length != r.Length ? l.Length.CompareTo(r.Length) : string.CompareOrdinal(l, r);
		}

		return string.CompareOrdinal(left, right);

		static bool IsDigits(string value) => value.Length > 0 && value.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0;
	}

	/// <inheritdoc/>
	public async Task DeletePositionAsync(
		string processorName,
		CancellationToken cancellationToken) =>
		_ = await DeleteAndReportAsync(processorName, cancellationToken).ConfigureAwait(false);

	/// <summary>
	/// Deletes the checkpoint and reports whether one was actually there.
	/// </summary>
	/// <param name="processorName">The consumer whose checkpoint is being removed.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <returns><see langword="true"/> if a checkpoint existed and was deleted; otherwise <see langword="false"/>.</returns>
	/// <remarks>
	/// The contract defines the return value as an observation -- whether a checkpoint existed -- so it has
	/// to be obtained rather than assumed. DynamoDB's delete is idempotent and reports nothing by default,
	/// which is exactly why ALL_OLD must be requested: it returns the attributes of the item as it was
	/// before the call, and an empty set means there was no item. This costs no extra round-trip; the answer
	/// comes back from the delete itself.
	/// </remarks>
	private async Task<bool> DeleteAndReportAsync(
		string processorName,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(processorName);

		var request = new DeleteItemRequest
		{
			TableName = _tableName,
			Key = new Dictionary<string, AttributeValue>
			{
				[PkAttribute] = new AttributeValue { S = processorName },
			},
			ReturnValues = ReturnValue.ALL_OLD,
		};

		DeleteItemResponse response;

		try
		{
			response = await _dynamoClient.DeleteItemAsync(request, cancellationToken).ConfigureAwait(false);
		}
		catch (AmazonDynamoDBException ex)
		{
			LogDynamoDbError(nameof(DeletePositionAsync), processorName, _tableName, ex);
			throw;
		}

		LogPositionDeleted(processorName);

		return response.Attributes is { Count: > 0 };
	}

	/// <inheritdoc/>
	async Task<ChangePosition?> ICdcStateStore.GetPositionAsync(string consumerId, CancellationToken cancellationToken) =>
		await GetPositionAsync(consumerId, cancellationToken).ConfigureAwait(false);

	/// <inheritdoc/>
	async Task<CdcPositionSaveOutcome> ICdcStateStore.SavePositionAsync(string consumerId, ChangePosition position, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(position);

		if (position is not DynamoDbCdcPosition dynamoPosition)
		{
			dynamoPosition = DynamoDbCdcPosition.FromBase64(position.ToToken());
		}

		try
		{
			return await SaveMonotonicAsync(consumerId, dynamoPosition, cancellationToken).ConfigureAwait(false);
		}
		catch (ProvisionedThroughputExceededException)
		{
			// CONTENTION FOR CAPACITY, surfaced only after the SDK has spent its own retry budget -- so by
			// the time it reaches here, retrying inside this method would just re-spend a budget that is
			// already exhausted. The write did not apply and the position did not move: Contended.
			//
			// Returning it rather than letting the driver type escape is the contract: a consumer who had
			// to catch an Amazon exception to handle a declined checkpoint would need the AWS SDK to use
			// this interface at all, and no two providers threw the same type.
			//
			// ConditionalCheckFailedException is handled inside the compare-and-set loop, and an exhausted loop
			// already returns Contended. TransactionConflictException cannot arise: no transaction is used.
			return CdcPositionSaveOutcome.Contended;
		}
	}

	/// <inheritdoc/>
	async Task<bool> ICdcStateStore.DeletePositionAsync(string consumerId, CancellationToken cancellationToken) =>
		await DeleteAndReportAsync(consumerId, cancellationToken).ConfigureAwait(false);

	/// <inheritdoc/>
	/// <remarks>
	/// <para>
	/// A single <c>Scan</c> reads a bounded amount of the table and reports the rest with
	/// <c>LastEvaluatedKey</c>, which the next request echoes as <c>ExclusiveStartKey</c>. Returning only
	/// the first response therefore returns only the consumers that happened to fall in it -- silently,
	/// with no exception and nothing to distinguish "these are all the consumers" from "these are the
	/// first few". Every page is followed here, because this method's whole contract is completeness.
	/// </para>
	/// <para>
	/// A page with no usable items still carries a continuation and is followed like any other; only the
	/// absence of a continuation ends the enumeration.
	/// </para>
	/// </remarks>
	async IAsyncEnumerable<(string ConsumerId, ChangePosition Position)> ICdcStateStore.GetAllPositionsAsync(
		[EnumeratorCancellation] CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		Dictionary<string, AttributeValue>? exclusiveStartKey = null;

		do
		{
			var request = new ScanRequest { TableName = _tableName, ExclusiveStartKey = exclusiveStartKey };
			ScanResponse response;
			try
			{
				response = await _dynamoClient.ScanAsync(request, cancellationToken).ConfigureAwait(false);
			}
			catch (AmazonDynamoDBException ex)
			{
				LogDynamoDbError(nameof(ICdcStateStore.GetAllPositionsAsync), "*", _tableName, ex);
				throw;
			}

			foreach (var item in response.Items)
			{
				if (item.TryGetValue(PkAttribute, out var pk) &&
					item.TryGetValue(PositionDataAttribute, out var posData) &&
					DynamoDbCdcPosition.TryFromBase64(posData.S, out var position) &&
					position is not null)
				{
					yield return (pk.S, position);
				}
			}

			exclusiveStartKey = response.LastEvaluatedKey is { Count: > 0 } lastEvaluatedKey
				? lastEvaluatedKey
				: null;
		}
		while (exclusiveStartKey is not null);
	}

	/// <inheritdoc/>
	public ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return ValueTask.CompletedTask;
		}

		_disposed = true;
		return ValueTask.CompletedTask;
	}

	/// <inheritdoc/>
	public void Dispose()
	{
		_disposed = true;
	}

	[LoggerMessage(DataDynamoDbEventId.CdcPositionNotFound, LogLevel.Debug, "No saved position found for processor '{ProcessorName}'")]
	private partial void LogPositionNotFound(string processorName);

	[LoggerMessage(DataDynamoDbEventId.CdcPositionDataMissing, LogLevel.Warning, "Position data attribute missing for processor '{ProcessorName}'")]
	private partial void LogPositionDataMissing(string processorName);

	[LoggerMessage(DataDynamoDbEventId.CdcPositionParseFailed, LogLevel.Warning, "Failed to parse position data for processor '{ProcessorName}'")]
	private partial void LogPositionParseFailed(string processorName);

	[LoggerMessage(DataDynamoDbEventId.CdcPositionLoaded, LogLevel.Debug, "Loaded position for processor '{ProcessorName}' with {ShardCount} shards")]
	private partial void LogPositionLoaded(string processorName, int shardCount);

	[LoggerMessage(DataDynamoDbEventId.CdcPositionSaved, LogLevel.Debug, "Saved position for processor '{ProcessorName}' with {ShardCount} shards")]
	private partial void LogPositionSaved(string processorName, int shardCount);

	[LoggerMessage(DataDynamoDbEventId.CdcPositionDeleted, LogLevel.Information, "Deleted position for processor '{ProcessorName}'")]
	private partial void LogPositionDeleted(string processorName);

	[LoggerMessage(DataDynamoDbEventId.CdcStateStoreError, LogLevel.Error,
		"DynamoDB error in {Operation} for processor '{ProcessorName}' on table '{TableName}'")]
	private partial void LogDynamoDbError(string operation, string processorName, string tableName, Exception exception);
}
