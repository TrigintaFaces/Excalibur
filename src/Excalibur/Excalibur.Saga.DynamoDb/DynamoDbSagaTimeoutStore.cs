// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;

using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

using Excalibur.Dispatch;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.Storage.Durable;

namespace Excalibur.Saga.DynamoDb;

/// <summary>
/// Durable <see cref="ISagaTimeoutStore"/> for Amazon DynamoDB: one item per saga scope, every write a
/// conditional put on the version it read, discovery through sparse global secondary indexes.
/// </summary>
/// <remarks>
/// <para>
/// <b>DynamoDB exposes no server clock</b> — not in a condition expression, an update expression or a read —
/// so this is the one durable store whose leases are judged on the HOST clock (<see cref="TimeProvider"/>).
/// A lease is stamped as the claiming host's now plus the lease, and another host treats it as expired when
/// its own now passes that stamp. A host whose clock runs AHEAD of the claimer's by <c>d</c> therefore sees the
/// lease end <c>d</c> early, and can deliver the same timeout a second time if the first delivery is still
/// running after <c>lease − d</c>. Keep host clock skew well below the lease (NTP keeps it to milliseconds);
/// with skew at or above the lease, a claim gives no exclusion at all.
/// </para>
/// <para>
/// The indexes are eventually consistent, so a timeout scheduled a moment ago can be discovered a moment
/// late. That affects latency only: every claim, retirement and hold is decided by a conditional write on
/// the base table, never by what an index returned.
/// </para>
/// </remarks>
internal sealed class DynamoDbSagaTimeoutStore : DurableSagaTimeoutStore
{
	private const string ClaimableIndex = "claimable-due";
	private const string LeaseIndex = "lease-expiry";
	private const string DueIndex = "min-due";
	private const string HeldIndex = "held-tenant";
	private const string Shard = "timeouts";

	private readonly IAmazonDynamoDB _client;
	private readonly DynamoDbSagaOptions _options;
	private readonly TimeProvider _clock;
	private volatile bool _tableReady;

	public DynamoDbSagaTimeoutStore(IAmazonDynamoDB client, DynamoDbSagaOptions options, ITenantContext tenantContext, TimeProvider clock)
		: base(tenantContext, Target(options), TimeSpan.FromSeconds(options?.TimeoutLeaseSeconds ?? 0))
	{
		_client = client ?? throw new ArgumentNullException(nameof(client));
		_options = options!;
		_clock = clock ?? throw new ArgumentNullException(nameof(clock));
	}

	private static string Target(DynamoDbSagaOptions? options)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentException.ThrowIfNullOrWhiteSpace(options.TimeoutTableName);
		ArgumentOutOfRangeException.ThrowIfLessThan(options.TimeoutLeaseSeconds, 1);
		return "dynamodb:" + options.TimeoutTableName;
	}

	/// <inheritdoc />
	protected override async Task<ScopeRead> ReadScopeAsync(string tenantId, string sagaKey, CancellationToken cancellationToken)
	{
		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);
		var response = await _client.GetItemAsync(new GetItemRequest
		{
			TableName = _options.TimeoutTableName,
			Key = new Dictionary<string, AttributeValue> { ["id"] = S(Id(tenantId, sagaKey)) },
			ConsistentRead = true,
		}, cancellationToken).ConfigureAwait(false);
		var now = _clock.GetUtcNow();
		return response.Item is { Count: > 0 } item
			? new ScopeRead(SagaTimeoutScopeJsonContext.Deserialize(item["doc"].S), item["version"].N, now)
			: new ScopeRead(null, null, now);
	}

	/// <inheritdoc />
	protected override async Task<bool> TryWriteScopeAsync(SagaTimeoutScopeDocument document, SagaTimeoutScopeIndex index,
		object? expectedVersion, CancellationToken cancellationToken)
	{
		var version = expectedVersion is string read ? long.Parse(read, CultureInfo.InvariantCulture) : 0;
		var request = new PutItemRequest { TableName = _options.TimeoutTableName, Item = Item(document, index, version + 1) };
		if (expectedVersion is null)
		{
			request.ConditionExpression = "attribute_not_exists(id)";
		}
		else
		{
			request.ConditionExpression = "#v = :v";
			request.ExpressionAttributeNames = new Dictionary<string, string> { ["#v"] = "version" };
			request.ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":v"] = N(version) };
		}

		try
		{
			_ = await _client.PutItemAsync(request, cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (ConditionalCheckFailedException)
		{
			return false;
		}
	}

	/// <inheritdoc />
	protected override async Task<IReadOnlyList<(string TenantId, string SagaKey)>> FindClaimableAsync(DateTimeOffset asOf, int limit,
		CancellationToken cancellationToken)
	{
		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);
		var keys = new List<(string, string)>();
		var seen = new HashSet<string>(StringComparer.Ordinal);
		foreach (var (indexName, attribute, bound) in new[]
		{
			(ClaimableIndex, "claimableDue", asOf),
			(LeaseIndex, "leaseExpiry", _clock.GetUtcNow()),
		})
		{
			foreach (var item in await QueryAsync(indexName, "#k = :s AND #a <= :b", attribute, bound, limit, cancellationToken)
				.ConfigureAwait(false))
			{
				if (seen.Add(item["id"].S)) { keys.Add((item["tenantId"].S, item["sagaKey"].S)); }
			}
		}

		return keys;
	}

	/// <inheritdoc />
	protected override async Task<IReadOnlyList<SagaTimeoutScopeDocument>> FindDueAsync(DateTimeOffset asOf, CancellationToken cancellationToken)
	{
		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);
		var due = await QueryAsync(DueIndex, "#k = :s AND #a <= :b", "minDue", asOf, null, cancellationToken).ConfigureAwait(false);
		return await LoadAsync(due, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	protected override async Task<IReadOnlyList<SagaTimeoutScopeDocument>> FindHeldAsync(string tenantId, string? sagaKey,
		CancellationToken cancellationToken)
	{
		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);
		var items = new List<Dictionary<string, AttributeValue>>();
		Dictionary<string, AttributeValue>? start = null;
		do
		{
			var page = await _client.QueryAsync(new QueryRequest
			{
				TableName = _options.TimeoutTableName,
				IndexName = HeldIndex,
				KeyConditionExpression = "heldTenant = :t",
				ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":t"] = S(tenantId) },
				ExclusiveStartKey = start,
			}, cancellationToken).ConfigureAwait(false);
			items.AddRange((page.Items ?? []).Where(item => sagaKey is null || item["sagaKey"].S == sagaKey));
			start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
		}
		while (start is not null);

		return await LoadAsync(items, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	protected override async ValueTask ValidateStorageAsync(CancellationToken cancellationToken)
	{
		try
		{
			await EnsureTableAsync(cancellationToken).ConfigureAwait(false);
			_ = await _client.DescribeTableAsync(_options.TimeoutTableName, cancellationToken).ConfigureAwait(false);
		}
		catch (ResourceNotFoundException error)
		{
			throw new InvalidOperationException(
				$"The saga timeout table '{_options.TimeoutTableName}' does not exist. Create it with hash key 'id' and the four " +
				"indexes this store uses, or set CreateTableIfNotExists.", error);
		}
	}

	// Index rows are projections and may lag; the document is always re-read from the base table.
	private async Task<IReadOnlyList<SagaTimeoutScopeDocument>> LoadAsync(IEnumerable<Dictionary<string, AttributeValue>> rows,
		CancellationToken cancellationToken)
	{
		var documents = new List<SagaTimeoutScopeDocument>();
		foreach (var row in rows)
		{
			var read = await ReadScopeAsync(row["tenantId"].S, row["sagaKey"].S, cancellationToken).ConfigureAwait(false);
			if (read.Document is not null) { documents.Add(read.Document); }
		}

		return documents;
	}

	private async Task<List<Dictionary<string, AttributeValue>>> QueryAsync(string indexName, string condition, string attribute,
		DateTimeOffset bound, int? limit, CancellationToken cancellationToken)
	{
		var items = new List<Dictionary<string, AttributeValue>>();
		Dictionary<string, AttributeValue>? start = null;
		do
		{
			var page = await _client.QueryAsync(new QueryRequest
			{
				TableName = _options.TimeoutTableName,
				IndexName = indexName,
				KeyConditionExpression = condition,
				ExpressionAttributeNames = new Dictionary<string, string> { ["#k"] = "shard", ["#a"] = attribute },
				ExpressionAttributeValues = new Dictionary<string, AttributeValue>
				{
					[":s"] = S(Shard),
					[":b"] = N(bound.ToUnixTimeMilliseconds()),
				},
				Limit = limit,
				ExclusiveStartKey = start,
			}, cancellationToken).ConfigureAwait(false);
			items.AddRange(page.Items ?? []);
			start = page.LastEvaluatedKey is { Count: > 0 } next && (limit is null || items.Count < limit) ? next : null;
		}
		while (start is not null);

		return items;
	}

	private async Task EnsureTableAsync(CancellationToken cancellationToken)
	{
		if (_tableReady) { return; }
		try
		{
			_ = await _client.DescribeTableAsync(_options.TimeoutTableName, cancellationToken).ConfigureAwait(false);
		}
		catch (ResourceNotFoundException) when (_options.CreateTableIfNotExists)
		{
			try
			{
				_ = await _client.CreateTableAsync(new CreateTableRequest
				{
					TableName = _options.TimeoutTableName,
					KeySchema = [new KeySchemaElement { AttributeName = "id", KeyType = KeyType.HASH }],
					AttributeDefinitions =
					[
						new AttributeDefinition { AttributeName = "id", AttributeType = ScalarAttributeType.S },
						new AttributeDefinition { AttributeName = "shard", AttributeType = ScalarAttributeType.S },
						new AttributeDefinition { AttributeName = "claimableDue", AttributeType = ScalarAttributeType.N },
						new AttributeDefinition { AttributeName = "leaseExpiry", AttributeType = ScalarAttributeType.N },
						new AttributeDefinition { AttributeName = "minDue", AttributeType = ScalarAttributeType.N },
						new AttributeDefinition { AttributeName = "heldTenant", AttributeType = ScalarAttributeType.S },
					],
					GlobalSecondaryIndexes =
					[
						Index(ClaimableIndex, "shard", "claimableDue"),
						Index(LeaseIndex, "shard", "leaseExpiry"),
						Index(DueIndex, "shard", "minDue"),
						Index(HeldIndex, "heldTenant", null),
					],
					BillingMode = BillingMode.PAY_PER_REQUEST,
				}, cancellationToken).ConfigureAwait(false);
			}
			catch (ResourceInUseException)
			{
				// Another instance is creating it; fall through to wait for it.
			}

			while ((await _client.DescribeTableAsync(_options.TimeoutTableName, cancellationToken).ConfigureAwait(false)).Table.TableStatus
				!= TableStatus.ACTIVE)
			{
				await Task.Delay(TimeSpan.FromMilliseconds(250), _clock, cancellationToken).ConfigureAwait(false);
			}
		}

		_tableReady = true;
	}

	private static GlobalSecondaryIndex Index(string name, string hash, string? range)
	{
		var keys = new List<KeySchemaElement> { new() { AttributeName = hash, KeyType = KeyType.HASH } };
		if (range is not null) { keys.Add(new KeySchemaElement { AttributeName = range, KeyType = KeyType.RANGE }); }
		return new GlobalSecondaryIndex
		{
			IndexName = name,
			KeySchema = keys,
			Projection = new Projection
			{
				ProjectionType = ProjectionType.INCLUDE,
				NonKeyAttributes = ["tenantId", "sagaKey"],
			},
		};
	}

	private static Dictionary<string, AttributeValue> Item(SagaTimeoutScopeDocument document, SagaTimeoutScopeIndex index, long version)
	{
		var item = new Dictionary<string, AttributeValue>
		{
			["id"] = S(Id(document.TenantId, document.SagaKey)),
			["tenantId"] = S(document.TenantId),
			["sagaKey"] = S(document.SagaKey),
			["version"] = N(version),
			["shard"] = S(Shard),
			["doc"] = S(SagaTimeoutScopeJsonContext.SerializeToString(document)),
		};

		// Sparse indexes: an absent attribute keeps the scope out of that index entirely.
		if (index.MinDue is { } minDue) { item["minDue"] = N(minDue.ToUnixTimeMilliseconds()); }
		if (index.ClaimableDue is { } claimable) { item["claimableDue"] = N(claimable.ToUnixTimeMilliseconds()); }
		if (index.LeaseExpiry is { } lease) { item["leaseExpiry"] = N(lease.ToUnixTimeMilliseconds()); }
		if (index.HeldCount > 0) { item["heldTenant"] = S(document.TenantId); }
		return item;
	}

	private static string Id(string tenantId, string sagaKey) =>
		Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(tenantId)) + "|" + sagaKey;

	private static AttributeValue S(string value) => new() { S = value };

	private static AttributeValue N(long value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };
}
