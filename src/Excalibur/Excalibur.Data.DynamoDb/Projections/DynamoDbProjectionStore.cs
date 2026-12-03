// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text.Json;

using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.DocumentModel;
using Amazon.DynamoDBv2.Model;

using Excalibur.EventSourcing;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;


namespace Excalibur.Data.DynamoDb.Projections;

/// <summary>
/// DynamoDB implementation of <see cref="IProjectionStore{TProjection}"/>.
/// </summary>
/// <remarks>
/// <para>
/// Stores projections as JSON-serialized items in a DynamoDB table.
/// Uses a single-table design with the projection's fully-qualified type name as a key prefix, so two
/// projection classes sharing a simple name in different namespaces remain separate in one table.
/// Supports auto-table creation and dictionary-based filter queries via scan.
/// </para>
/// </remarks>
/// <typeparam name="TProjection">The projection type to store.</typeparam>
public sealed partial class DynamoDbProjectionStore<
	[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] TProjection>
	: IProjectionStore<TProjection>, ICursorProjectionStore<TProjection>,
		IPositionedProjectionStore<TProjection>
	where TProjection : class
{
	/// <summary>
	/// Root-level key for the framework metadata object. All framework-managed fields
	/// (id, type, updatedAt) are nested under this key to prevent collisions with
	/// consumer projection properties. MongoDB and CosmosDB stores use the same key.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Nesting metadata as a DynamoDB Map attribute adds a small per-item storage overhead
	/// compared to flat root-level attributes. This is an intentional trade-off: the
	/// collision-safety guarantee outweighs the marginal increase in write cost units
	/// (typically &lt;1 WCU for the metadata map).
	/// </para>
	/// </remarks>
	private const string MetadataKey = "_projection";

	/// <summary>Metadata field: the original projection ID passed to UpsertAsync.</summary>
	private const string MetaFieldId = "id";

	/// <summary>Metadata field: the projection type discriminator for scan filtering.</summary>
	private const string MetaFieldType = "type";

	/// <summary>Metadata field: UTC timestamp of the last upsert.</summary>
	private const string MetaFieldUpdatedAt = "updatedAt";

	/// <summary>
	/// Metadata field: preserves the projection's original partition key value if the
	/// consumer projection type has a property whose camelCase name matches the configured
	/// <see cref="DynamoDbProjectionStoreOptions.PartitionKeyName"/>. Without this, the
	/// compound PK (<c>{discriminator}#{id}</c>) would overwrite the projection's own value.
	/// Restored during deserialization by <see cref="DeserializeItem"/>.
	/// </summary>
	private const string MetaFieldOrigPk = "origPk";

	/// <summary>
	/// The last global-stream position folded into this projection.
	/// </summary>
	/// <remarks>
	/// Kept under the projection metadata document rather than at the item root, so it cannot collide
	/// with a consumer property of the same name.
	/// </remarks>
	private const string MetaFieldPosition = "lastAppliedPosition";

	/// <summary>The options name this store's settings are registered under.</summary>
	internal static readonly string OptionsName = DynamoDbProjectionTableConvention.GetOptionsName<TProjection>();

	private readonly IAmazonDynamoDB _client;
	private readonly DynamoDbProjectionStoreOptions _options;
	private readonly ILogger<DynamoDbProjectionStore<TProjection>> _logger;
	private readonly string _projectionType;
	private readonly JsonSerializerOptions _jsonOptions;
	private volatile bool _tableVerified;

	/// <summary>
	/// Initializes a new instance of the <see cref="DynamoDbProjectionStore{TProjection}"/> class.
	/// </summary>
	/// <param name="client">The DynamoDB client.</param>
	/// <param name="optionsMonitor">
	/// The options monitor. Settings are resolved by the name
	/// <see cref="DynamoDbProjectionTableConvention.GetOptionsName{TProjection}"/>, so projections
	/// registered in one container each read their own table.
	/// </param>
	/// <param name="logger">The logger instance.</param>
	public DynamoDbProjectionStore(
		IAmazonDynamoDB client,
		IOptionsMonitor<DynamoDbProjectionStoreOptions> optionsMonitor,
		ILogger<DynamoDbProjectionStore<TProjection>> logger)
	{
		ArgumentNullException.ThrowIfNull(client);
		ArgumentNullException.ThrowIfNull(optionsMonitor);
		ArgumentNullException.ThrowIfNull(logger);

		_client = client;

		// Snapshotted once: the table name and the discriminator are hashed into a durable destination
		// fingerprint, so this store's destination identity must not move under it mid-life.
		_options = optionsMonitor.Get(OptionsName);
		_logger = logger;
		_projectionType = DynamoDbProjectionTableConvention.GetProjectionDiscriminator<TProjection>();
		_jsonOptions = _options.JsonSerializerOptions ?? ProjectionSerializationDefaults.CreateReadModelOptions();
		_scopeCache = new DynamoDbProjectionScopeCache();
		_destination = new DynamoDbProjectionDestination(_client, _options, EnsureTableAsync, _scopeCache);
	}

	/// <inheritdoc/>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public async Task<TProjection?> GetByIdAsync(string id, CancellationToken cancellationToken)
	{
		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);

		var response = await _client.GetItemAsync(new GetItemRequest
		{
			TableName = RequestTableName,
			Key = CreateKey(id),
		}, cancellationToken).ConfigureAwait(false);

		if (response.HttpStatusCode != HttpStatusCode.OK || !response.IsItemSet)
		{
			return null;
		}

		return DeserializeItem(response.Item);
	}

	/// <summary>
	/// Deserializes a DynamoDB item (flat attributes) back to a projection instance.
	/// Metadata (PK, _projection) is removed before deserialization so framework
	/// fields don't interfere with the projection type's properties. If the partition
	/// key name collided with a projection property, the original value is restored
	/// from <c>_projection.origPk</c>.
	/// </summary>
	[RequiresDynamicCode("Deserializes the projection type with the reflection-based System.Text.Json serializer, which generates converters at run time.")]
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	private TProjection? DeserializeItem(Dictionary<string, AttributeValue> item)
	{
		if (ReadPosition(item).Kind == ProjectionPositionKind.Retired) { return null; }

		// Convert low-level attributes to Document model
		var doc = Document.FromAttributeMap(item);

		// Restore original PK value if it was preserved during write (collision case)
		if (doc.TryGetValue(MetadataKey, out var metaEntry) && metaEntry is Document metaDoc)
		{
			if (metaDoc.TryGetValue(MetaFieldOrigPk, out var origPk))
			{
				// Replace compound PK with the projection's original property value
				doc[_options.PartitionKeyName] = origPk;
			}
			else
			{
				// No collision — remove the compound PK entirely
				doc.Remove(_options.PartitionKeyName);
			}
		}
		else
		{
			doc.Remove(_options.PartitionKeyName);
		}

		doc.Remove(MetadataKey);

		var json = doc.ToJson();

		return JsonSerializer.Deserialize<TProjection>(json, _jsonOptions);
	}

	/// <inheritdoc/>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public async Task UpsertAsync(string id, TProjection projection, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(projection);
		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);

		// THE FIELD IS WRITTEN, NOT OMITTED, AND THAT IS THE CHANGE.
		//
		// A PutItem replaces the whole item, so a position the row used to carry vanishes with it.
		// Omitting the field left the row reading back exactly like a row that never had a position --
		// and those two must stay DISTINGUISHABLE: a never-positioned row IS a complete fold
		// whose coordinate is merely unknown, whereas a row whose state was just replaced holds a fold over
		// no known prefix at all. A positioned write refuses BOTH -- neither carries a number it can advance
		// from -- so what the distinction decides is not the next write but what the row can honestly be
		// said to hold while it waits to be rebuilt, which is what an operator reads it for.
		//
		// The sentinel rides the same single PutItem as the state, so there is no window in which a
		// destroyed position is recorded as a never-established one.
		var item = BuildItem(id, projection, ProjectionPosition.Unplaceable);

		await PutLiveAsync(item, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	/// <remarks>
	/// The same single <c>PutItem</c> as <see cref="UpsertAsync"/>, differing only in what it asserts:
	/// this state IS a complete fold, only its coordinate unknown. Unconditional on
	/// purpose -- the caller is claiming completeness, not a place in the stream, so there is no
	/// position for a condition to be written against.
	/// <para>
	/// <b>The row is still REFUSED by a positioned write</b>, which has no number to advance from. What
	/// this buys over the blind surface is that the row reads back as a complete answer awaiting a
	/// coordinate rather than as a state related to no prefix at all; a rebuild is what numbers it.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public async Task UpsertUnnumberedAsync(
		string id,
		TProjection projection,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(id);
		ArgumentNullException.ThrowIfNull(projection);
		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);

		await PutLiveAsync(BuildItem(id, projection, ProjectionPosition.Unnumbered), cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	/// <remarks>
	/// <para>
	/// The same single <c>PutItem</c> as <see cref="UpsertUnnumberedAsync"/>, differing in two things: the
	/// position the item carries is a real number rather than the unnumbered sentinel, and the write
	/// carries a condition. The condition is <c>attribute_exists</c> on the partition key ALONE -- no
	/// position conjunct -- so the write is unconditional on POSITION, which is what a state folded from
	/// an empty seed requires, while remaining conditional on the item EXISTING.
	/// </para>
	/// <para>
	/// There is no <c>attribute_not_exists</c> arm. An absent item means the projection was DELETED,
	/// deletion is how erasure removes personal data, and a whole-stream replay is precisely the write
	/// that could reconstruct it. The <c>ConditionalCheckFailedException</c> DynamoDB raises is what
	/// reports the absence, and it comes from the write itself rather than from a read the item could be
	/// deleted after.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public async Task<ProjectionRebuildResult> RebuildAtPositionAsync(
		string id,
		TProjection projection,
		long newPosition,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(id);
		ArgumentNullException.ThrowIfNull(projection);
		ArgumentOutOfRangeException.ThrowIfNegative(newPosition);
		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);

		try
		{
			_ = await _client.PutItemAsync(new PutItemRequest
			{
				TableName = RequestTableName,
				Item = BuildItem(id, projection, ProjectionPosition.At(newPosition)),
				ConditionExpression = "attribute_exists(#pk) AND (attribute_not_exists(#meta.#pos) OR #meta.#pos <> :retired)",
				ExpressionAttributeValues = new() { [":retired"] = RetiredAttribute() },
				ExpressionAttributeNames = new Dictionary<string, string>(StringComparer.Ordinal)
				{
					["#pk"] = _options.PartitionKeyName,
					["#meta"] = MetadataKey,
					["#pos"] = MetaFieldPosition,
				},
			}, cancellationToken).ConfigureAwait(false);

			return new ProjectionRebuildResult(ProjectionRebuildOutcome.Applied);
		}
		catch (ConditionalCheckFailedException)
		{
			// The only conjunct is existence, so the only way to fail it is for the item to be gone.
			return new ProjectionRebuildResult(ProjectionRebuildOutcome.Vanished);
		}
	}

	/// <inheritdoc/>
	public async Task DeleteAsync(string id, CancellationToken cancellationToken)
	{
		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);

		var marker = CreateKey(id);
        marker[MetadataKey] = new AttributeValue
        {
            M = new Dictionary<string, AttributeValue>
            {
                [MetaFieldId] = new() { S = id },
                [MetaFieldType] = new() { S = _projectionType },
                [MetaFieldPosition] = RetiredAttribute(),
            },
        };
        await _client.PutItemAsync(new PutItemRequest
        {
            TableName = RequestTableName,
            Item = marker,
        }, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	/// <remarks>
	/// <para>
	/// <b>Supplying <see cref="QueryOptions.OrderBy"/> makes this a FULL READ of every matched projection.</b>
	/// DynamoDB's <c>Scan</c> has no server-side sort, so the rows must all be retrieved before any of them
	/// can be known to be first. The store therefore reads every match before applying
	/// <see cref="QueryOptions.Skip"/> and <see cref="QueryOptions.Take"/>.
	/// </para>
	/// <para>
	/// The consequence is that <b><see cref="QueryOptions.Take"/> does not bound the cost of an ordered
	/// query</b> — it bounds only the rows returned. Bound the cost with the <c>filters</c> argument
	/// instead, so that fewer rows match. An ordered query over an unfiltered table reads the table.
	/// </para>
	/// <para>
	/// Ordering is not refused, because refusing it would make this the one projection store where a
	/// portable query stops working. It is not applied per page either: sorting a page bounded by
	/// <see cref="QueryOptions.Take"/> would order an arbitrary subset and return rows that are not the
	/// first by the requested key, and nothing in the result would distinguish that from a correct answer.
	/// </para>
	/// <para>
	/// For bounded paging that does not read the whole match set, use the cursor API this store also
	/// implements (<see cref="ICursorProjectionStore{TProjection}"/>); it pages without ordering.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public async Task<IReadOnlyList<TProjection>> QueryAsync(
		IDictionary<string, object>? filters,
		QueryOptions? options,
		CancellationToken cancellationToken)
	{
		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);

		// Scan with the projection-type discriminator AND every supplied filter as a predicate
		//. A null/empty filter leaves only the discriminator.
		var (filterExpression, names, values) = BuildScanFilter(filters);

		// Follow LastEvaluatedKey to exhaustion. A single Scan reads a bounded amount of the table, so one
		// request returns only the projections that happened to fall in it -- and nothing in the returned
		// list distinguishes that from the complete set. Take caps MATCHED projections; Scan's own Limit
		// caps items SCANNED (it is applied before the filter), so it can only bound the work per request
		// and never fill the result. The loop is what fills it -- the same shape QueryPagedAsync uses.
		var take = options?.Take > 0 ? options.Take.Value : (int?)null;
		var skip = options?.Skip > 0 ? options.Skip.Value : 0;
		var orderBy = string.IsNullOrWhiteSpace(options?.OrderBy) ? null : options.OrderBy;

		// ORDERING FORCES A FULL DRAIN, and that is a correctness requirement rather than a tuning choice.
		// DynamoDB Scan has no server-side sort -- it yields items in whatever order the partitions produce
		// them -- so a page truncated by Take BEFORE sorting would order the wrong subset and return rows
		// that are not the first by the requested key, with nothing to distinguish the result from a correct
		// one. When OrderBy is set the scan therefore sees every match before Skip and Take are applied, and
		// the cost is bounded by the number of MATCHED projections rather than by Take: narrow the filter if
		// that set is large. Without OrderBy the per-request bound below still applies.
		var mustDrain = orderBy is not null;

		var results = new List<TProjection>();
		var ordered = mustDrain ? new List<Dictionary<string, AttributeValue>>() : null;
		var skipped = 0;
		Dictionary<string, AttributeValue>? startKey = null;

		do
		{
			var request = new ScanRequest
			{
				TableName = RequestTableName,
				FilterExpression = filterExpression,
				ExpressionAttributeNames = names,
				ExpressionAttributeValues = values,
				ExclusiveStartKey = startKey,
			};

			// Bounding the request is only sound when nothing is pending that could reorder the result, and
			// the bound must cover the skipped prefix as well as the page itself.
			if (!mustDrain && take is { } remaining)
			{
				request.Limit = skip + remaining - results.Count;
			}

			var response = await _client.ScanAsync(request, cancellationToken).ConfigureAwait(false);

			foreach (var item in response.Items)
			{
				if (ordered is not null)
				{
					ordered.Add(item);
					continue;
				}

				var projection = DeserializeItem(item);
				if (projection is null)
				{
					continue;
				}

				// Skip counts MATCHED projections, not scanned items, so an item the filter admitted but the
				// deserializer rejected must not consume a place in the skipped prefix.
				if (skipped < skip)
				{
					skipped++;
					continue;
				}

				results.Add(projection);

				if (take is { } cap && results.Count >= cap)
				{
					return results;
				}
			}

			startKey = response.LastEvaluatedKey is { Count: > 0 } lastEvaluatedKey ? lastEvaluatedKey : null;
		}
		while (startKey is not null);

		if (ordered is null)
		{
			return results;
		}

		// Resolve the caller's property name to the attribute actually stored, ONCE. Projections are
		// written through a camelCase naming policy, so a caller ordering by the documented CLR property
		// name ("Rank") is asking for an attribute stored as "rank". Matching only exactly would find
		// nothing and return the set unordered -- silently, which is the defect this method is fixing.
		var sortKey = ResolveAttributeName(ordered, orderBy!);

		ordered.Sort((left, right) => CompareByAttribute(left, right, sortKey, options!.Descending));

		for (var index = skip; index < ordered.Count; index++)
		{
			var projection = DeserializeItem(ordered[index]);
			if (projection is null)
			{
				continue;
			}

			results.Add(projection);

			if (take is { } cap && results.Count >= cap)
			{
				break;
			}
		}

		return results;
	}

	/// <summary>
	/// Maps the caller's order-by name onto the attribute key the items actually carry.
	/// </summary>
	/// <remarks>
	/// An exact match always wins. Only when nothing matches exactly is a case-insensitive match used,
	/// which is what lets a caller order by the CLR property name against the camelCased attribute the
	/// serializer wrote. If neither matches, the caller's name is returned unchanged and the comparison
	/// treats every item as missing the attribute, so the order is left alone rather than scrambled.
	/// </remarks>
	/// <param name="items">The scanned items to inspect.</param>
	/// <param name="requestedName">The attribute name the caller asked to order by.</param>
	/// <returns>The stored attribute key to order on.</returns>
	private static string ResolveAttributeName(List<Dictionary<string, AttributeValue>> items, string requestedName)
	{
		foreach (var item in items)
		{
			if (item.ContainsKey(requestedName))
			{
				return requestedName;
			}

			foreach (var key in item.Keys)
			{
				if (string.Equals(key, requestedName, StringComparison.OrdinalIgnoreCase))
				{
					return key;
				}
			}
		}

		return requestedName;
	}

	/// <summary>
	/// Orders two scanned items by one stored attribute, without materializing either projection.
	/// </summary>
	/// <remarks>
	/// Comparing the stored <see cref="AttributeValue"/> rather than a property of the deserialized
	/// projection keeps this free of reflection, which is required here: this package is trimming- and
	/// AOT-clean, and a name-based property lookup would be neither. Numbers compare numerically so that
	/// 10 sorts after 9 rather than before it, and strings compare ordinally. An item that does not carry
	/// the attribute sorts last in BOTH directions, so a partially populated projection set still has a
	/// total order and reversing the sort never promotes an absent value to the first page.
	/// </remarks>
	/// <param name="left">The first scanned item.</param>
	/// <param name="right">The second scanned item.</param>
	/// <param name="attributeName">The stored attribute to order by.</param>
	/// <param name="descending">Whether the caller asked for descending order.</param>
	/// <returns>A signed value describing the relative order of the two items.</returns>
	private static int CompareByAttribute(
		Dictionary<string, AttributeValue> left,
		Dictionary<string, AttributeValue> right,
		string attributeName,
		bool descending)
	{
		var hasLeft = left.TryGetValue(attributeName, out var leftValue);
		var hasRight = right.TryGetValue(attributeName, out var rightValue);

		if (!hasLeft || !hasRight)
		{
			// Deliberately NOT negated for descending: a missing attribute is not a value that can be
			// "greatest", and letting it lead the descending page would hide the rows the caller asked for.
			return hasLeft == hasRight ? 0 : hasLeft ? -1 : 1;
		}

		var comparison = CompareAttributeValues(leftValue!, rightValue!);
		return descending ? -comparison : comparison;
	}

	/// <summary>
	/// Compares two stored attribute values by their DynamoDB type.
	/// </summary>
	/// <param name="left">The first value.</param>
	/// <param name="right">The second value.</param>
	/// <returns>A signed value describing the relative order, or zero when the types are not comparable.</returns>
	private static int CompareAttributeValues(AttributeValue left, AttributeValue right)
	{
		if (left.N is not null
			&& right.N is not null
			&& decimal.TryParse(left.N, NumberStyles.Number, CultureInfo.InvariantCulture, out var leftNumber)
			&& decimal.TryParse(right.N, NumberStyles.Number, CultureInfo.InvariantCulture, out var rightNumber))
		{
			return leftNumber.CompareTo(rightNumber);
		}

		if (left.S is not null && right.S is not null)
		{
			return string.CompareOrdinal(left.S, right.S);
		}

		return 0;
	}

	/// <inheritdoc/>
	public async Task<long> CountAsync(
		IDictionary<string, object>? filters,
		CancellationToken cancellationToken)
	{
		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);

		// Count only the projections matching the supplied filter.
		var (filterExpression, names, values) = BuildScanFilter(filters);
		return await ComputeTotalAsync(filterExpression, names, values, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc/>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public async Task<CursorPagedResult<TProjection>> QueryCursorAsync(
		IDictionary<string, object>? filters,
		string? cursor,
		int pageSize,
		CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);

		// Apply the type discriminator AND any supplied filters as the scan predicate (same translation
		// as QueryAsync/CountAsync).
		var (filterExpression, names, values) = BuildScanFilter(filters);

		// The cursor carries both the partition-key continuation point AND the total record count. The
		// total is computed ONCE (on the first page) and carried forward, so continuation pages never
		// re-issue a COUNT scan — the per-page full COUNT scan the previous implementation ran is gone
		//, and the count is never the 1 MB-truncated partial.
		var (startKey, carriedTotal) = DecodeCursor(cursor);

		// DynamoDB Scan `Limit` caps the number of items SCANNED, not MATCHED — it is applied BEFORE the
		// FilterExpression. A single scan with Limit=pageSize can therefore return fewer than pageSize
		// matched items while a continuation key is still set. To return a full page of MATCHED items
		// we scan repeatedly following LastEvaluatedKey, with Limit set to exactly the
		// number still needed — so each call consumes everything it scans up to its LastEvaluatedKey (no
		// skip/duplicate across pages) and never matches more than the page needs (no overshoot).
		var results = new List<TProjection>(pageSize);
		Dictionary<string, AttributeValue>? lastEvaluatedKey = null;

		while (results.Count < pageSize)
		{
			var request = new ScanRequest
			{
				TableName = RequestTableName,
				FilterExpression = filterExpression,
				ExpressionAttributeNames = names,
				ExpressionAttributeValues = values,
				Limit = pageSize - results.Count,
				ExclusiveStartKey = startKey,
			};

			var response = await _client.ScanAsync(request, cancellationToken).ConfigureAwait(false);

			foreach (var item in response.Items)
			{
				var projection = DeserializeItem(item);
				if (projection is not null)
				{
					results.Add(projection);
				}
			}

			lastEvaluatedKey = response.LastEvaluatedKey is { Count: > 0 } lek ? lek : null;
			startKey = lastEvaluatedKey;

			if (lastEvaluatedKey is null)
			{
				// Table exhausted before the page filled — this is the final page.
				break;
			}
		}

		// Reuse the carried total on continuation pages; compute it once on the first page by following
		// the COUNT continuation to exhaustion so it is the true total, never a 1 MB-truncated partial.
		var totalRecords = carriedTotal
			?? await ComputeTotalAsync(filterExpression, names, values, cancellationToken).ConfigureAwait(false);

		// Surface a continuation cursor only when the page filled AND DynamoDB signalled more to scan.
		// When the table is exhausted (lastEvaluatedKey is null) the cursor is null, so the walk ends
		// cleanly with no phantom next page.
		string? nextCursor = null;
		if (results.Count >= pageSize
			&& lastEvaluatedKey is { Count: > 0 } finalKey
			&& finalKey.TryGetValue(_options.PartitionKeyName, out var lastPk))
		{
			nextCursor = CursorEncoder.Encode(lastPk.S, totalRecords);
		}

		return new CursorPagedResult<TProjection>(results, pageSize, totalRecords, nextCursor);
	}

	/// <summary>
	/// Counts the projections matching the predicate, following the COUNT scan's <c>LastEvaluatedKey</c>
	/// to exhaustion so the result is the true total rather than a 1 MB-truncated partial.
	/// </summary>
	private async Task<long> ComputeTotalAsync(
		string filterExpression,
		Dictionary<string, string> names,
		Dictionary<string, AttributeValue> values,
		CancellationToken cancellationToken)
	{
		long total = 0;
		Dictionary<string, AttributeValue>? startKey = null;

		do
		{
			var request = new ScanRequest
			{
				TableName = RequestTableName,
				FilterExpression = filterExpression,
				ExpressionAttributeNames = names,
				ExpressionAttributeValues = values,
				Select = Select.COUNT,
				ExclusiveStartKey = startKey,
			};

			var response = await _client.ScanAsync(request, cancellationToken).ConfigureAwait(false);
			total += response.Count ?? 0;
			startKey = response.LastEvaluatedKey is { Count: > 0 } lastKey ? lastKey : null;
		}
		while (startKey is not null);

		return total;
	}

	private (Dictionary<string, AttributeValue>? StartKey, long? Total) DecodeCursor(string? cursor)
	{
		if (string.IsNullOrEmpty(cursor))
		{
			return (null, null);
		}

		// Cursor encodes [partition-key value, total]. The projection table uses a single HASH key, so
		// the partition-key value fully reconstructs the ExclusiveStartKey; the total is carried forward
		// from the first page to avoid recomputing it per page.
		var cursorValues = CursorEncoder.Decode(cursor);
		if (cursorValues is not { Length: > 0 } || cursorValues[0] is not string pkValue)
		{
			return (null, null);
		}

		var startKey = new Dictionary<string, AttributeValue>
		{
			[_options.PartitionKeyName] = new() { S = pkValue },
		};

		var total = cursorValues.Length > 1 && cursorValues[1] is long carried ? carried : (long?)null;
		return (startKey, total);
	}

	/// <summary>
	/// Builds the DynamoDB <c>FilterExpression</c> combining the projection-type discriminator
	/// (<c>#proj.#type = :projType</c>) with every supplied filter, AND-combined.
	/// Filter attribute names use a dedicated <c>#f{n}</c> prefix and values a <c>:v{n}</c> prefix, so
	/// they never collide with the discriminator placeholders even when a filter key matches the
	/// metadata field name. A null/empty filter yields the discriminator alone.
	/// </summary>
	private (string FilterExpression, Dictionary<string, string> Names, Dictionary<string, AttributeValue> Values) BuildScanFilter(
		IDictionary<string, object>? filters)
	{
		var names = new Dictionary<string, string>
		{
			["#proj"] = MetadataKey,
			["#type"] = MetaFieldType,
			["#retiredPosition"] = MetaFieldPosition,
		};

		var values = new Dictionary<string, AttributeValue>
		{
			[":projType"] = new() { S = _projectionType },
			[":retired"] = RetiredAttribute(),
		};

		if (filters is null || filters.Count == 0)
		{
			return ("#proj.#type = :projType AND (attribute_not_exists(#proj.#retiredPosition) OR #proj.#retiredPosition <> :retired)", names, values);
		}

		var conditions = new List<string>(filters.Count);
		var nameIndex = 0;
		var valueIndex = 0;

		foreach (var (key, value) in filters)
		{
			var parsed = FilterParser.Parse(key);

			// Projection properties are stored as flat root attributes using the camelCase JSON naming
			// policy, so map the filter property name to its stored (camelCase) attribute name.
			var attributeName = ToCamelCase(parsed.PropertyName);
			var namePlaceholder = $"#f{nameIndex++}";
			names[namePlaceholder] = attributeName;

			conditions.Add(BuildFilterCondition(parsed.Operator, namePlaceholder, value, values, ref valueIndex));
		}

		var filterExpression = $"#proj.#type = :projType AND (attribute_not_exists(#proj.#retiredPosition) OR #proj.#retiredPosition <> :retired) AND {string.Join(" AND ", conditions)}";
		return (filterExpression, names, values);
	}

	private static string BuildFilterCondition(
		FilterOperator op,
		string namePlaceholder,
		object? value,
		Dictionary<string, AttributeValue> values,
		ref int valueIndex)
	{
		return op switch
		{
			FilterOperator.Equals => $"{namePlaceholder} = {AddFilterValue(value, values, ref valueIndex)}",
			FilterOperator.NotEquals => $"{namePlaceholder} <> {AddFilterValue(value, values, ref valueIndex)}",
			FilterOperator.GreaterThan => $"{namePlaceholder} > {AddFilterValue(value, values, ref valueIndex)}",
			FilterOperator.GreaterThanOrEqual => $"{namePlaceholder} >= {AddFilterValue(value, values, ref valueIndex)}",
			FilterOperator.LessThan => $"{namePlaceholder} < {AddFilterValue(value, values, ref valueIndex)}",
			FilterOperator.LessThanOrEqual => $"{namePlaceholder} <= {AddFilterValue(value, values, ref valueIndex)}",
			FilterOperator.Contains => $"contains({namePlaceholder}, {AddFilterValue(value, values, ref valueIndex)})",
			FilterOperator.In => BuildInCondition(namePlaceholder, value, values, ref valueIndex),
			_ => $"{namePlaceholder} = {AddFilterValue(value, values, ref valueIndex)}",
		};
	}

	private static string BuildInCondition(
		string namePlaceholder,
		object? value,
		Dictionary<string, AttributeValue> values,
		ref int valueIndex)
	{
		// A non-enumerable (or string) value degrades to an equality check.
		if (value is not IEnumerable enumerable || value is string)
		{
			return $"{namePlaceholder} = {AddFilterValue(value, values, ref valueIndex)}";
		}

		var placeholders = new List<string>();
		foreach (var item in enumerable)
		{
			placeholders.Add(AddFilterValue(item, values, ref valueIndex));
		}

		// An empty IN list matches nothing. Emit an always-false predicate (the discriminator can never
		// be both equal and not-equal to the projection type) rather than invalid empty-IN syntax.
		return placeholders.Count == 0
			? "#proj.#type <> :projType"
			: $"{namePlaceholder} IN ({string.Join(", ", placeholders)})";
	}

	private static string AddFilterValue(object? value, Dictionary<string, AttributeValue> values, ref int valueIndex)
	{
		var placeholder = $":v{valueIndex++}";
		values[placeholder] = ToAttributeValue(value);
		return placeholder;
	}

	/// <summary>
	/// Converts a filter value to the DynamoDB <see cref="AttributeValue"/> type matching how the
	/// projection property was stored (string → S, bool → BOOL, number → N). An untranslatable
	/// value type throws <see cref="NotSupportedException"/> rather than silently dropping the predicate.
	/// </summary>
	private static AttributeValue ToAttributeValue(object? value)
	{
		return value switch
		{
			// A null filter value is ambiguous (NULL-typed attribute vs. absent attribute) and cannot be
			// translated to an unambiguous equality predicate — signal "can't honor the contract"
			// rather than silently issuing an unfiltered or mis-filtered scan.
			null => throw new NotSupportedException(
				"DynamoDB projection filter cannot translate a null filter value. Provide a concrete value, "
				+ "or omit the key to leave the attribute unfiltered."),
			string s => new AttributeValue { S = s },
			bool b => new AttributeValue { BOOL = b },
			byte or sbyte or short or ushort or int or uint or long or ulong
				=> new AttributeValue { N = Convert.ToString(value, CultureInfo.InvariantCulture)! },
			float f => new AttributeValue { N = f.ToString(CultureInfo.InvariantCulture) },
			double d => new AttributeValue { N = d.ToString(CultureInfo.InvariantCulture) },
			decimal m => new AttributeValue { N = m.ToString(CultureInfo.InvariantCulture) },
			Guid g => new AttributeValue { S = g.ToString() },
			DateTimeOffset dto => new AttributeValue { S = dto.ToString("O", CultureInfo.InvariantCulture) },
			DateTime dt => new AttributeValue { S = dt.ToString("O", CultureInfo.InvariantCulture) },
			_ => throw new NotSupportedException(
				$"DynamoDB projection filter cannot translate a filter value of type '{value.GetType()}'. " +
				"Supported types: string, bool, integral and floating-point numbers, Guid, DateTime, DateTimeOffset."),
		};
	}

	private static string ToCamelCase(string propertyName)
	{
		if (string.IsNullOrEmpty(propertyName) || char.IsLower(propertyName[0]))
		{
			return propertyName;
		}

		return $"{char.ToLowerInvariant(propertyName[0])}{propertyName[1..]}";
	}

	/// <inheritdoc/>
	public async Task<long?> GetRebuildFenceAsync(CancellationToken cancellationToken)
	{
		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);
		return await DynamoDbLiveItemClearer.ReadFenceAsync(_client, RequestTableName, _options.PartitionKeyName,
			CreateKey(DynamoDbLiveItemClearer.FenceKey)[_options.PartitionKeyName], MetadataKey, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	/// <remarks>
	/// Scans this projection type's live items and removes each one on the condition that it is still not
	/// retired, so a retirement marker written after the scan is never removed.
	/// </remarks>
	public Task<bool> ClearAsync(long? fencingToken, CancellationToken cancellationToken)
	{
		var (filterExpression, names, values) = BuildScanFilter(null);
		return DynamoDbLiveItemClearer.ClearAsync(EnsureTableAsync, _client, RequestTableName, _options.PartitionKeyName,
			CreateKey(DynamoDbLiveItemClearer.FenceKey)[_options.PartitionKeyName], _projectionType, filterExpression, names, values,
			MetadataKey, MetaFieldId, MetaFieldType, MetaFieldPosition, RetiredAttribute(), fencingToken, cancellationToken);
	}

	private Dictionary<string, AttributeValue> CreateKey(string id)
	{
		return new Dictionary<string, AttributeValue>
		{
			[_options.PartitionKeyName] = new() { S = $"{_projectionType}#{id}" },
		};
	}

	private async Task EnsureTableAsync(CancellationToken cancellationToken)
	{
		if (_tableVerified || !_options.AutoCreateTable)
		{
			return;
		}

		try
		{
			await _client.DescribeTableAsync(_options.TableName, cancellationToken).ConfigureAwait(false);
		}
		catch (Amazon.DynamoDBv2.Model.ResourceNotFoundException)
		{
			try
			{
				await _client.CreateTableAsync(new CreateTableRequest
				{
					TableName = RequestTableName,
					KeySchema =
					[
						new KeySchemaElement(_options.PartitionKeyName, KeyType.HASH),
					],
					AttributeDefinitions =
					[
						new AttributeDefinition(_options.PartitionKeyName, ScalarAttributeType.S),
					],
					BillingMode = BillingMode.PAY_PER_REQUEST,
				}, cancellationToken).ConfigureAwait(false);

				_logger.LogInformation("Created DynamoDB projection table {TableName}", _options.TableName);
			}
			catch (ResourceInUseException)
			{
				// Multi-instance cold-start race: another instance created (or is creating) the table
				// between our DescribeTable and CreateTable. Benign — the table now exists.
			}
		}

		_tableVerified = true;
	}

	/// <inheritdoc />
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public async Task<(TProjection? Projection, ProjectionPosition Position)> GetWithPositionAsync(
		string id,
		CancellationToken cancellationToken)
	{
		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);

		// ONE read returns both. Reading the state and the position separately would let a writer
		// interleave, after which the position the caller holds certifies a prefix its state does not
		// contain -- and the conditional write below would ACCEPT, losing every event in the gap.
		var response = await _client.GetItemAsync(
			new GetItemRequest { TableName = RequestTableName, Key = CreateKey(id) },
			cancellationToken).ConfigureAwait(false);

		if (response.HttpStatusCode != HttpStatusCode.OK || !response.IsItemSet)
		{
			// An absent item is not a fold over any prefix. Unnumbered would assert a complete fold over
			// state that does not exist.
			return (null, ProjectionPosition.Unplaceable);
		}

		return (DeserializeItem(response.Item), ReadPosition(response.Item));
	}

	/// <inheritdoc />
	/// <remarks>
	/// <para>
	/// A single <c>PutItem</c> with a <c>ConditionExpression</c>. The state and the position are one
	/// item, so they are written atomically by construction — there is no window in which the position
	/// is ahead of the state it describes.
	/// </para>
	/// <para>
	/// The condition carries BOTH conjuncts of the contract: the stored position must equal what the
	/// caller read, AND the new position must exceed it. The second is not redundant — a caller obtains
	/// its expected position by reading it, so on a redelivery the first is satisfied by construction
	/// and only the forward-only rule refuses the re-application.
	/// </para>
	/// <para>
	/// <c>ReturnValuesOnConditionCheckFailure</c> hands back the item the condition rejected, so the
	/// current position comes for free on the losing path rather than costing a second read on exactly
	/// the path that is already contended.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public Task<ProjectionAdvanceResult> UpsertAtPositionAsync(
		string id,
		TProjection projection,
		long? expectedPosition,
		long newPosition,
		CancellationToken cancellationToken) =>
		AdvanceAsync(id, projection, expectedPosition, newPosition, null, cancellationToken);

	/// <inheritdoc />
	/// <remarks>
	/// The put goes in a transaction with a condition check on the fence item, so it is refused if a clear has recorded a
	/// higher token, and it conflicts with a clear advancing the fence concurrently.
	/// </remarks>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public Task<ProjectionAdvanceResult> UpsertAtPositionAsync(
		string id,
		TProjection projection,
		long? expectedPosition,
		long newPosition,
		long fencingToken,
		CancellationToken cancellationToken) =>
		AdvanceAsync(id, projection, expectedPosition, newPosition, fencingToken, cancellationToken);

	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	private async Task<ProjectionAdvanceResult> AdvanceAsync(
		string id,
		TProjection projection,
		long? expectedPosition,
		long newPosition,
		long? fencingToken,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(id);
		ArgumentOutOfRangeException.ThrowIfNegative(newPosition);
		ArgumentNullException.ThrowIfNull(projection);

		// A NEGATIVE EXPECTATION IS THE ADOPT LICENCE THROUGH A DIFFERENT DOOR. The negatives are the
		// sentinel space for the two states that carry no number, so a caller naming one as "the position I
		// read" would be matching a row this store refuses by design. ExpectedPositionOrNull is the only
		// legal source for this argument and never yields a negative.
		if (expectedPosition is { } claimed)
		{
			ArgumentOutOfRangeException.ThrowIfNegative(claimed, nameof(expectedPosition));
		}

		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);

		var item = BuildItem(id, projection, ProjectionPosition.At(newPosition));

		// Built per branch, NOT up front, and sent as null rather than empty when the branch uses
		// none. DynamoDB refuses BOTH shapes -- a value no expression references ("unused in
		// expressions") and an empty map ("must not be empty") -- and both arrive as
		// ValidationException, which is not the ConditionalCheckFailedException caught below. Either
		// one therefore escapes the catch, faults the apply delegate, and halts the whole subscription
		// at the first projection it touches. Measured against a real service, in both directions.
		//
		// THE NAMES ARE PER BRANCH FOR THE SAME REASON. DynamoDB rejects an unreferenced entry in
		// ExpressionAttributeNames exactly as it rejects one in ExpressionAttributeValues, so the
		// create-if-absent branch -- whose condition names only the partition key -- must not declare the
		// metadata names it no longer mentions.
		var values = new Dictionary<string, AttributeValue>(StringComparer.Ordinal);
		var names = new Dictionary<string, string>(StringComparer.Ordinal)
		{
			["#pk"] = _options.PartitionKeyName,
		};

		string condition;
		if (expectedPosition is { } expected)
		{
			// The row must exist AND hold exactly the position the caller read AND be behind the new
			// one. An absent row must NOT be created here: that would resurrect a projection deleted by
			// erasure, reported as success.
			condition =
				$"attribute_exists(#pk) AND #meta.#pos = :expected AND :new > #meta.#pos";
			names["#meta"] = MetadataKey;
			names["#pos"] = MetaFieldPosition;
			values[":expected"] = new AttributeValue { N = expected.ToString(CultureInfo.InvariantCulture) };
			values[":new"] = new AttributeValue { N = newPosition.ToString(CultureInfo.InvariantCulture) };
		}
		else
		{
			// The caller read no position, so this is CREATE-IF-ABSENT and NOTHING ELSE:
			//
			//   absent                   -> condition holds  -> put         -> Applied
			//   present, real position   -> refused                         -> Superseded
			//   present, no number       -> refused                         -> Unplaceable
			//
			// THE TWO no-number DISJUNCTS ARE GONE, and their removal is the point. They matched an item
			// whose position attribute was absent or held the unnumbered sentinel and PUT over it, stamping
			// this batch's position onto a state whose prefix nobody established -- so every event below
			// that position was absent from the read model while the position said it was present. A caller
			// that read nothing knows nothing about the prefix an existing item covers, so it may only
			// create.
			//
			// Still never an unconditional put, which would let a late starter reset a projection a
			// positioned writer is already advancing.
			condition = "attribute_not_exists(#pk)";
		}

		if (fencingToken is { } token)
		{
			var refused = await DynamoDbLiveItemClearer.PutFencedAsync(_client, RequestTableName, _options.PartitionKeyName,
				CreateKey(DynamoDbLiveItemClearer.FenceKey)[_options.PartitionKeyName], MetadataKey, item, condition, names,
				values.Count == 0 ? null : values, token, cancellationToken).ConfigureAwait(false);
			return refused switch
			{
				null => new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Applied, newPosition),
				{ Fenced: true } => new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Fenced, null),
				{ Rejected: var old } => ClassifyRejected(old),
			};
		}

		try
		{
			_ = await _client.PutItemAsync(new PutItemRequest
			{
				TableName = RequestTableName,
				Item = item,
				ConditionExpression = condition,
				ExpressionAttributeNames = names,
				// OMITTED, not empty, when the condition references no values. DynamoDB rejects a
				// request carrying a value no expression uses ("unused in expressions") AND a request
				// carrying an empty map ("must not be empty"), so the create-if-absent branch -- whose
				// condition is purely attribute_not_exists -- must send neither.
				ExpressionAttributeValues = values.Count == 0 ? null : values,
				ReturnValuesOnConditionCheckFailure =
					Amazon.DynamoDBv2.ReturnValuesOnConditionCheckFailure.ALL_OLD,
			}, cancellationToken).ConfigureAwait(false);

			return new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Applied, newPosition);
		}
		catch (ConditionalCheckFailedException ex)
		{
			// Caught rather than allowed to escape: a new exception type is something no existing client
			// of this interface learned to handle, and the contract says a refusal is an ORDINARY
			// outcome reported as a value.
			return ClassifyRejected(ex.Item);
		}
	}

	/// <summary>Classifies an advance refused by its own condition from the item the condition rejected.</summary>
	private static ProjectionAdvanceResult ClassifyRejected(Dictionary<string, AttributeValue>? rejected)
	{
		if (rejected is null || rejected.Count == 0)
		{
			// The row is gone -- deleted, which is how erasure removes personal data. It must NOT be
			// recreated from the event stream.
			return new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Vanished, null);
		}

		// Terminal, not a supersede: there is no number to advance from, and re-reading yields the
		// same value and the same refusal, so Superseded here is an unbounded redelivery loop. That is the
		// arm a careless edit reintroduces, and a numberless row landing in it retries forever.
		//
		// BOTH no-number states report the SAME outcome, deliberately. This result describes what the WRITE
		// did; it carries no state, and the position was read at a different instant from the one the write
		// was refused at, so an outcome characterising the stored STATE would attribute a property of the
		// row-at-read-time to a write refused earlier. A caller that needs to know what the row holds reads
		// its position, where ProjectionPositionKind reports it as a measured fact.
		var held = ReadPosition(rejected);
		if (held.Kind == ProjectionPositionKind.Retired)
		{
			return new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Vanished, null);
		}
		return held.Kind == ProjectionPositionKind.Positioned
			? new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Superseded, held.Value)
			: new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Unplaceable, null);
	}

	/// <inheritdoc />
	/// <remarks>
	/// <para>
	/// The condition requires the item to EXIST and to carry exactly <c>atPosition</c>. There is no
	/// <c>attribute_not_exists</c> arm, so a deleted item cannot be recreated -- deletion is how
	/// erasure removes personal data and a re-fold that recreated it would reinstate what was erased.
	/// </para>
	/// <para>
	/// The ALL_OLD item that DynamoDB returns on a condition failure carries the stored position, so
	/// the four cases are classified without an extra read.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public async Task<ProjectionRefoldResult> RefoldAtPositionAsync(
		string id,
		TProjection projection,
		long atPosition,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(id);
		ArgumentOutOfRangeException.ThrowIfNegative(atPosition);
		ArgumentNullException.ThrowIfNull(projection);

		await EnsureTableAsync(cancellationToken).ConfigureAwait(false);

		// Carries atPosition, so the position is written back unchanged.
		var item = BuildItem(id, projection, ProjectionPosition.At(atPosition));

		try
		{
			_ = await _client.PutItemAsync(new PutItemRequest
			{
				TableName = RequestTableName,
				Item = item,
				ConditionExpression = "attribute_exists(#pk) AND #meta.#pos = :at",
				ExpressionAttributeNames = new Dictionary<string, string>(StringComparer.Ordinal)
				{
					["#pk"] = _options.PartitionKeyName,
					["#meta"] = MetadataKey,
					["#pos"] = MetaFieldPosition,
				},
				ExpressionAttributeValues = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
				{
					[":at"] = new() { N = atPosition.ToString(CultureInfo.InvariantCulture) },
				},
				ReturnValuesOnConditionCheckFailure =
					Amazon.DynamoDBv2.ReturnValuesOnConditionCheckFailure.ALL_OLD,
			}, cancellationToken).ConfigureAwait(false);

			return new ProjectionRefoldResult(ProjectionRefoldOutcome.Applied, atPosition);
		}
		catch (ConditionalCheckFailedException ex)
		{
			if (ex.Item is null || ex.Item.Count == 0)
			{
				return new ProjectionRefoldResult(ProjectionRefoldOutcome.Vanished, null);
			}

			// An item with no established position -- unnumbered or unplaceable, and neither can be
			// matched -- has nothing a re-fold can be placed against, and re-reading cannot change
			// that.
			var held = ReadPosition(ex.Item);
			if (held.Kind == ProjectionPositionKind.Retired)
			{
				return new ProjectionRefoldResult(ProjectionRefoldOutcome.Vanished, null);
			}
			return held.Kind == ProjectionPositionKind.Positioned
				? new ProjectionRefoldResult(ProjectionRefoldOutcome.Superseded, held.Value)
				: new ProjectionRefoldResult(ProjectionRefoldOutcome.RequiresRebuild, null);
		}
	}

	/// <summary>
	/// Builds the DynamoDB item for a projection, always stamping what it asserts about its prefix.
	/// </summary>
	/// <remarks>
	/// Shared by the unconditional and the positioned writes so the two cannot drift: a builder used by
	/// only one of them would eventually differ in how it lays out metadata, and the two writes would
	/// produce items the other could not read back.
	/// </remarks>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	private Dictionary<string, AttributeValue> BuildItem(
		string id,
		TProjection projection,
		ProjectionPosition position)
	{
		// Projection properties live at the item root; framework metadata is isolated under a nested
		// map to prevent field-name collisions.
		var json = JsonSerializer.Serialize(projection, _jsonOptions);
		var doc = Document.FromJson(json);

		var metadata = new Document();
		metadata[MetaFieldId] = id;
		metadata[MetaFieldType] = _projectionType;
		metadata[MetaFieldUpdatedAt] = DateTimeOffset.UtcNow.ToString("O");

		// Unconditionally, including for the two states that carry no number. An absent attribute is
		// indistinguishable from an attribute nobody wrote, so leaving it out is how "this state cannot
		// be placed" became "this state was never placed" -- the one distinction a positioned writer
		// has to act on. The encoding is the shared one, never this provider's own sentinel.
		metadata[MetaFieldPosition] = position.ToStored();

		// Preserve the projection's original PK-named property if one exists (collision case): the
		// partition key name is configurable, so a consumer property can share it.
		if (doc.TryGetValue(_options.PartitionKeyName, out var origPk))
		{
			metadata[MetaFieldOrigPk] = origPk;
		}

		// Partition key must be at root level (a DynamoDB requirement); DeserializeItem restores any
		// consumer property it overwrote.
		doc[_options.PartitionKeyName] = $"{_projectionType}#{id}";
		doc[MetadataKey] = metadata;

		return doc.ToAttributeMap();
	}

	/// <summary>Decodes the stored attribute into one of the three states.</summary>
	/// <remarks>
	/// <para>
	/// An ABSENT attribute, and a numeric attribute whose text does not parse, BOTH read as
	/// <see cref="ProjectionPositionKind.Unplaceable"/> -- because both go through
	/// <see cref="ProjectionPosition.FromStored"/> with a null, and that is what it does with one. Neither
	/// is evidence of a fold: an absent attribute is absence of evidence, and one that will not parse is a
	/// value this provider has no reading of at all.
	/// </para>
	/// <para>
	/// <b>Every failure case routes through FromStored rather than constructing a value here</b>, which is
	/// what makes "the eight providers cannot drift" true rather than merely intended. This method used to
	/// return <c>Unnumbered</c> directly on both of those paths, so it was one of the two providers the
	/// sentence excluded while carrying it.
	/// </para>
	/// </remarks>
    private static AttributeValue RetiredAttribute() =>
        new() { N = ProjectionPosition.RetiredSentinel.ToString(CultureInfo.InvariantCulture) };

    private async Task PutLiveAsync(Dictionary<string, AttributeValue> item, CancellationToken cancellationToken)
    {
        try
        {
            await _client.PutItemAsync(new PutItemRequest
            {
                TableName = RequestTableName,
                Item = item,
                ConditionExpression = "attribute_not_exists(#meta.#pos) OR #meta.#pos <> :retired",
                ExpressionAttributeNames = new() { ["#meta"] = MetadataKey, ["#pos"] = MetaFieldPosition },
                ExpressionAttributeValues = new() { [":retired"] = RetiredAttribute() },
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (ConditionalCheckFailedException ex)
        {
            throw new InvalidOperationException("This projection key is retired. Use a new projection generation to rebuild it.", ex);
        }
    }

	private static ProjectionPosition ReadPosition(Dictionary<string, AttributeValue> item)
	{
		if (!item.TryGetValue(MetadataKey, out var meta) || meta.M is null
			|| !meta.M.TryGetValue(MetaFieldPosition, out var pos) || pos.N is null)
		{
			return ProjectionPosition.FromStored(null);
		}

		return ProjectionPosition.FromStored(
			long.TryParse(pos.N, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
				? parsed
				: null);
	}

	object? IServiceProvider.GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);
		if (serviceType == typeof(IAsyncProjectionDestinationScope)) { return Destination; }
		if (serviceType == typeof(IProjectionGenerationReaderFactory<TProjection>)) { return new DynamoDbGenerationReaderFactory<TProjection>(this); }
		if (serviceType == typeof(IProjectionTenantBoundary)) { return ProjectionTenantBoundary.EstateWide; }
		if (serviceType == typeof(IProjectionDestinationIdentity))
		{
			// The table alone does not identify the destination: the single-table design puts every
			// projection type in one table and separates them by the type prefix on the partition key,
			// so two projections sharing a table are two destinations. Both parts are the values the
			// writes use -- the request's TableName and the prefix BuildItem stamps on the key.
			return new DynamoDbProjectionDestinationIdentity(_options.TableName, _projectionType);
		}

		return serviceType.IsInstanceOfType(this) ? this : null;
	}

}
