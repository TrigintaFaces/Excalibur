// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json;

using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.IndexManagement;
using Elastic.Clients.Elasticsearch.Mapping;
using Elastic.Clients.Elasticsearch.QueryDsl;
using Elastic.Transport;
using Elastic.Transport.Extensions;

using Excalibur.Data.ElasticSearch.Diagnostics;
using Excalibur.Data.ElasticSearch.Exceptions;
using Excalibur.Data.ElasticSearch.Internal;
using Excalibur.EventSourcing;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Data.ElasticSearch.Projections;

#pragma warning disable CS8604 // Possible null reference argument -- Elastic client API nullability annotations are overly strict for query builder lambdas

/// <summary>
/// ElasticSearch implementation of <see cref="IProjectionStore{TProjection}"/>.
/// </summary>
/// <remarks>
/// <para>
/// Provides projection storage using ElasticSearch indices with JSON documents.
/// Each projection type gets a dedicated index (via <see cref="ElasticSearchProjectionIndexConvention"/>)
/// for optimal query performance. The projection is stored flat as the document root —
/// no envelope wrapper — so custom repositories using <see cref="ElasticRepositoryBase{TDocument}"/>
/// can query the same index with natural field names.
/// </para>
/// <para>
/// Supports dictionary-based filters translated to ElasticSearch Query DSL.
/// </para>
/// <para>
/// Each projection type resolves its own named options instance keyed by
/// <c>typeof(TProjection).FullName</c>, allowing multiple projection stores to
/// coexist with independent configurations.
/// </para>
/// </remarks>
/// <typeparam name="TProjection">The projection type to store.</typeparam>
public sealed partial class ElasticSearchProjectionStore<
	[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.Interfaces)] TProjection> : IProjectionStore<TProjection>,
	IPositionedProjectionStore<TProjection>, IProjectionGenerationReaderFactory<TProjection>, IAotProjectionGenerationReaderFactory<TProjection>,
	IAsyncDisposable
	where TProjection : class
{
	// The index mapping and the query-side field table are ONE object, built once in the constructor.
	// They used to be two calls to the same builder, and only the index's call had the mapping convention
	// applied to it -- the field table was static and so could not read the instance options at all. Exact
	// match and sort then addressed pre-convention field names against a post-convention index and matched
	// nothing. Deriving both from one field makes that divergence inexpressible.
	private readonly Properties _declaredMapping;

	private readonly IReadOnlyDictionary<string, ProjectionFieldDefinition> _fieldDefinitions;

	/// <summary>
	/// The named options key used for this projection type.
	/// </summary>
	internal static readonly string OptionsName = ElasticSearchProjectionIndexConvention.GetOptionsName<TProjection>();

	/// <summary>The index this store actually writes to, as resolved in its constructor.</summary>
	/// <remarks>
	/// Internal, and here so a test can assert the start-up index-identity check keys on the SAME string
	/// this store will use. Without it a test can only compare the check against its own arithmetic,
	/// which stays green if the two ever diverge -- and a divergence makes the check certify a
	/// composition that does collide.
	/// </remarks>
	internal string ResolvedIndexName => _indexName;

	private readonly ElasticSearchProjectionStoreOptions _options;
	private readonly bool _readOnly;
	private readonly ILogger<ElasticSearchProjectionStore<TProjection>> _logger;
	private readonly string _projectionType;
	private readonly string _indexName;
	private ElasticsearchClient? _client;
	private readonly string? _destinationScope;
    private readonly JsonSerializerContext? _sourceContext;
	private readonly ElasticsearchClientSettings? _configuredClientSettings;
	// Serialises first-time initialisation. Without it concurrent first callers each run the
	// provisioning below, and where more than one field is assigned a second caller can observe
	// a partly-built state and dereference null. Same defect class as the MongoDB stores.
	private readonly SemaphoreSlim _initLock = new(1, 1);

	// volatile: read on the fast path outside the lock.
	private volatile bool _initialized;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="ElasticSearchProjectionStore{TProjection}"/> class
	/// using named options resolved via <see cref="IOptionsMonitor{TOptions}"/>.
	/// </summary>
	/// <param name="optionsMonitor">The options monitor for named options resolution.</param>
	/// <param name="logger">The logger instance.</param>
	public ElasticSearchProjectionStore(
		IOptionsMonitor<ElasticSearchProjectionStoreOptions> optionsMonitor,
		ILogger<ElasticSearchProjectionStore<TProjection>> logger)
	{
		ArgumentNullException.ThrowIfNull(optionsMonitor);
		ArgumentNullException.ThrowIfNull(logger);

		_options = optionsMonitor.Get(OptionsName);
		_readOnly = _options.ReadOnly;
		_options.Validate();
		// Capture the actual connection settings and identity together; mutable options must not
		// later identify one cluster while the cached client still writes to another.
		_configuredClientSettings = ElasticSearchProjectionClientSettings.Create(_options, out _destinationScope, out _sourceContext);
		_logger = logger;
		_projectionType = typeof(TProjection).Name;
		_indexName = ElasticSearchProjectionIndexConvention.GetIndexName<TProjection>(_options);
		_declaredMapping = BuildDeclaredIndexMapping();
		_fieldDefinitions = BuildFieldDefinitions(_declaredMapping);
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="ElasticSearchProjectionStore{TProjection}"/> class with an existing client
	/// using named options resolved via <see cref="IOptionsMonitor{TOptions}"/>.
	/// </summary>
	/// <param name="client">An existing ElasticSearch client.</param>
	/// <param name="optionsMonitor">The options monitor for named options resolution.</param>
	/// <param name="logger">The logger instance.</param>
	public ElasticSearchProjectionStore(
		ElasticsearchClient client,
		IOptionsMonitor<ElasticSearchProjectionStoreOptions> optionsMonitor,
		ILogger<ElasticSearchProjectionStore<TProjection>> logger)
	{
		ArgumentNullException.ThrowIfNull(client);
		ArgumentNullException.ThrowIfNull(optionsMonitor);
		ArgumentNullException.ThrowIfNull(logger);

		_client = client;
		_options = optionsMonitor.Get(OptionsName);
		_readOnly = _options.ReadOnly;
		_options.Validate();
		_logger = logger;
		_projectionType = typeof(TProjection).Name;
		_indexName = ElasticSearchProjectionIndexConvention.GetIndexName<TProjection>(_options);
		_declaredMapping = BuildDeclaredIndexMapping();
		_fieldDefinitions = BuildFieldDefinitions(_declaredMapping);
	}

	internal ElasticSearchProjectionStore(ElasticsearchClient client,
		IOptionsMonitor<ElasticSearchProjectionStoreOptions> optionsMonitor,
		ILogger<ElasticSearchProjectionStore<TProjection>> logger, string? destinationScope, JsonSerializerContext? sourceContext = null)
        : this(client, optionsMonitor, logger)
    {
        _destinationScope = destinationScope;
        _sourceContext = sourceContext;
    }

	private enum ProjectionFieldType
	{
		String,
		Numeric,
		Date,
		Bool,
		Unknown
	}

	private enum RangeOperator
	{
		GreaterThan,
		GreaterThanOrEqual,
		LessThan,
		LessThanOrEqual
	}

	/// <inheritdoc/>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public Task<TProjection?> GetByIdAsync(
		string id,
		CancellationToken cancellationToken) =>
        GetByIdAsyncCore(id, cancellationToken);

	private async Task<TProjection?> GetByIdAsyncCore(
		string id,
		CancellationToken cancellationToken, JsonTypeInfo<TProjection>? typeInfo = null)
    {
        return (await GetWithPositionAsyncCore(id, cancellationToken, typeInfo).ConfigureAwait(false)).Projection;
    }

	/// <inheritdoc/>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public async Task UpsertAsync(
		string id,
		TProjection projection,
		CancellationToken cancellationToken)
	{
		EnsureWritable();
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(id);
		ArgumentNullException.ThrowIfNull(projection);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// IndexAsync with the same id performs an upsert (insert or replace).
		//
		// THE FIELD IS WRITTEN, NOT OMITTED, AND THAT IS THE CHANGE. Indexing replaces the whole
		// document, so a position the row used to carry vanishes with it -- and indexing the projection
		// DIRECTLY, as this call used to, could not carry one at all. The row then read back exactly
		// like a row that never had a position, and those two must stay DISTINGUISHABLE: a
		// never-positioned row IS a complete fold whose coordinate is merely unknown, whereas a row whose
		// state was just replaced holds a fold over no known prefix at all. A positioned write refuses
		// BOTH -- neither carries a number it can advance from -- so what the distinction decides is not
		// the next write but what the row can honestly be said to hold while it waits to be rebuilt.
		//
		// The sentinel rides the same single index operation as the state, so there is no window in
		// which a destroyed position is recorded as a never-established one.
        await WriteLiveAsync(id, BuildDocument(projection, ProjectionPosition.Unplaceable),
            cancellationToken).ConfigureAwait(false);

		LogUpserted(_projectionType, id);
	}

	/// <inheritdoc />
	/// <remarks>
	/// The same single index operation as <see cref="UpsertAsync"/>, differing only in what it asserts:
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
	public Task UpsertUnnumberedAsync(
		string id,
		TProjection projection,
		CancellationToken cancellationToken) =>
        UpsertUnnumberedAsyncCore(id, projection, cancellationToken);

	private async Task UpsertUnnumberedAsyncCore(
		string id,
		TProjection projection,
		CancellationToken cancellationToken, JsonTypeInfo<TProjection>? typeInfo = null)
	{
		EnsureWritable();
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(id);
		ArgumentNullException.ThrowIfNull(projection);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await WriteLiveAsync(id, BuildDocument(projection, ProjectionPosition.Unnumbered, typeInfo),
            cancellationToken, typeInfo).ConfigureAwait(false);

		LogUpserted(_projectionType, id);
	}

	/// <inheritdoc />
	/// <remarks>
	/// <para>
	/// <b>Two round trips, and the engine leaves no alternative.</b> The index API overwrites or creates —
	/// its <c>op_type</c> offers <c>index</c> and <c>create</c> and nothing meaning "only if it already
	/// exists" — so a plain index cannot be conditional on existence. What CAN be is a write carrying the
	/// document's sequence number and primary term: the engine refuses such a write against a document
	/// that is not there, because a missing document has no sequence number to match. So the store reads
	/// the pair and writes under it, and the write's own refusal is the existence answer.
	/// </para>
	/// <para>
	/// The read is NOT the authority here, which is the distinction that matters: a document deleted
	/// between the read and the write makes the write fail rather than recreate. An absent document means
	/// the projection was DELETED, deletion is how erasure removes personal data, and a whole-stream
	/// replay is precisely the write that could reconstruct it.
	/// </para>
	/// <para>
	/// <b>A refusal is re-read rather than reported, and that is sound because this write is unconditional
	/// on position.</b> The pair moves for any reason at all, so a refusal says only "something changed" —
	/// the following read then separates the two cases that matter: gone, or still there and worth another
	/// attempt. The attempt count is bounded: a document that keeps moving means the caller's processor is
	/// still running, which this operation's contract forbids, and neither outcome would be honest to
	/// report.
	/// </para>
	/// </remarks>
	/// <exception cref="InvalidOperationException">
	/// Thrown when the document is changed by another writer on every attempt, which means the
	/// projection's processor was not stopped as the contract requires.
	/// </exception>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	// The result type is qualified because THIS namespace already contains an unrelated public
	// ProjectionRebuildResult -- the job handle IProjectionRebuildManager.StartRebuildAsync returns --
	// and a same-namespace type wins over an imported one. Unqualified, the signature binds to that
	// handle and silently fails to implement the interface.
	public async Task<EventSourcing.ProjectionRebuildResult> RebuildAtPositionAsync(
		string id,
		TProjection projection,
		long newPosition,
		CancellationToken cancellationToken)
	{
		EnsureWritable();
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(id);
		ArgumentNullException.ThrowIfNull(projection);
		ArgumentOutOfRangeException.ThrowIfNegative(newPosition);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var document = BuildDocument(projection, ProjectionPosition.At(newPosition));

		for (var attempt = 0; attempt < ConditionalWriteAttempts; attempt++)
		{
			var read = await ReadForUpdateAsync(id, cancellationToken).ConfigureAwait(false);

			if (read.Position.Kind == ProjectionPositionKind.Retired || read.SequenceNumber is not { } sequenceNumber || read.PrimaryTerm is not { } primaryTerm)
			{
				return new EventSourcing.ProjectionRebuildResult(ProjectionRebuildOutcome.Vanished);
			}

			// No position is compared: the stored number is irrelevant to a state folded from an empty
			// seed, and may be one this rebuild exists to replace.
			var written = await WriteAtSequenceAsync(
				id, document, sequenceNumber, primaryTerm, newPosition, cancellationToken)
				.ConfigureAwait(false);

			if (written.Outcome == ProjectionAdvanceOutcome.Applied)
			{
				return new EventSourcing.ProjectionRebuildResult(ProjectionRebuildOutcome.Applied);
			}

			if (written.Outcome == ProjectionAdvanceOutcome.Vanished)
			{
				return new EventSourcing.ProjectionRebuildResult(ProjectionRebuildOutcome.Vanished);
			}
		}

		throw new InvalidOperationException(
			$"Rebuild of projection '{typeof(TProjection).Name}' with id '{id}' in index '{_indexName}' was "
			+ $"refused on {ConditionalWriteAttempts} consecutive attempts because the document kept "
			+ "changing. A rebuild requires the projection's processor to be stopped.");
	}

	/// <inheritdoc/>
	public async Task DeleteAsync(
		string id,
		CancellationToken cancellationToken)
	{
		EnsureWritable();
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(id);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var response = await _client!.IndexAsync(
            new JsonObject { [PositionField] = ProjectionPosition.RetiredSentinel },
            r => r.Index(_indexName).Id(id).Refresh(WriteRefresh), cancellationToken).ConfigureAwait(false);
        if (!response.IsValidResponse) { throw IndexingFailure(response); }

		LogDeleted(_projectionType, id);
	}

	/// <inheritdoc/>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public Task<IReadOnlyList<TProjection>> QueryAsync(
		IDictionary<string, object>? filters,
		QueryOptions? options,
		CancellationToken cancellationToken) => QueryCoreAsync(filters, options, cancellationToken);

	private async Task<IReadOnlyList<TProjection>> QueryCoreAsync(
		IDictionary<string, object>? filters, QueryOptions? options, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		var searchRequest = BuildSearchRequest(filters, options);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var response = await _client!
			.SearchAsync<TProjection>(searchRequest, cancellationToken)
			.ConfigureAwait(false);

		if (!response.IsValidResponse)
		{
			var errorMessage = response.ApiCallDetails?.ToString() ?? "Unknown error";
			_logger.LogError(
				"Failed to query projections {ProjectionType} in index {IndexName}: {Error}",
				_projectionType,
				_indexName,
				errorMessage);
			throw new ElasticsearchSearchException(
				_indexName,
				typeof(TProjection),
				errorMessage,
				response.ApiCallDetails?.OriginalException);
		}

		return response.Hits
			.Where(h => h.Source is not null)
			.Select(h => h.Source!)
			.ToList();
	}

	/// <inheritdoc/>
	public async Task<long> CountAsync(
		IDictionary<string, object>? filters,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		var query = BuildQuery(filters);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var response = await _client!
			.CountAsync<TProjection>(c => c
				.Indices(_indexName)
				.Query(query), cancellationToken)
			.ConfigureAwait(false);

		if (!response.IsValidResponse)
		{
			var errorMessage = response.ApiCallDetails?.ToString() ?? "Unknown error";
			_logger.LogError(
				"Failed to count projections {ProjectionType} in index {IndexName}: {Error}",
				_projectionType,
				_indexName,
				errorMessage);
			throw new ElasticsearchSearchException(
				_indexName,
				typeof(TProjection),
				errorMessage,
				response.ApiCallDetails?.OriginalException);
		}

		return response.Count;
	}

	/// <inheritdoc/>
	/// <remarks>
	/// One delete-by-query over this projection's index that spares retirement markers. A version conflict
	/// (a document written while the delete ran) fails the call rather than being skipped. With a fencing
	/// token, the fence document is advanced by compare-and-set first and a higher recorded token refuses the
	/// clear. Elasticsearch has no transaction spanning two documents, so the delete-by-query itself is not
	/// conditional on the fence: a clear that advanced the fence and then stalled before its delete is not
	/// stopped by a newer clear.
	/// </remarks>
	public async Task<bool> ClearAsync(long? fencingToken, CancellationToken cancellationToken)
	{
		EnsureWritable();
		ObjectDisposedException.ThrowIf(_disposed, this);
		var query = BuildQuery(null);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
		if (fencingToken is { } token && !await AdvanceRebuildFenceAsync(token, cancellationToken).ConfigureAwait(false))
		{
			return false;
		}

		var response = await _client!
			.DeleteByQueryAsync<TProjection>(d => d.Indices(_indexName).Query(query).Refresh(true), cancellationToken)
			.ConfigureAwait(false);
		if (!response.IsValidResponse || response.Failures is { Count: > 0 })
		{
			throw new ElasticsearchSearchException(
				_indexName,
				typeof(TProjection),
				response.ApiCallDetails?.ToString() ?? "Clearing the projection index failed.",
				response.ApiCallDetails?.OriginalException);
		}

		return true;
	}

	private async Task<bool> AdvanceRebuildFenceAsync(long token, CancellationToken cancellationToken)
	{
		for (var attempt = 0; attempt < ConditionalWriteAttempts; attempt++)
		{
			var current = await _client!.GetAsync<JsonNode>(new GetRequest(_indexName, RebuildFenceId), cancellationToken)
				.ConfigureAwait(false);
			if (current.Found && current.Source is JsonObject source && source[RebuildFenceField] is { } recorded
				&& token < recorded.GetValue<long>())
			{
				return false;
			}

			var fence = new JsonObject { [PositionField] = ProjectionPosition.RetiredSentinel, [RebuildFenceField] = token };
			var written = await _client.IndexAsync(fence, r =>
			{
				r.Index(_indexName).Id(RebuildFenceId).Refresh(WriteRefresh);
				if (current.Found && current.SeqNo is { } sequence && current.PrimaryTerm is { } term)
				{
					r.IfSeqNo(sequence).IfPrimaryTerm(term);
				}
				else
				{
					r.OpType(OpType.Create);
				}
			}, cancellationToken).ConfigureAwait(false);
			if (written.IsValidResponse) { return true; }
			if (!IsVersionConflict(written)) { throw IndexingFailure(written); }
		}

		throw new InvalidOperationException("The rebuild fence kept changing while this clear tried to advance it.");
	}

	/// <summary>Whether a write presenting <paramref name="token"/> is refused: the index records a higher token, or records none. Read in real time.</summary>
	private async Task<bool> IsFencedAsync(long token, CancellationToken cancellationToken)
	{
		EnsureWritable();
		// An absent fence record is the epoch-0 fence: every rebuild write presents the epoch of a clear that recorded one.
		return await GetRebuildFenceAsync(cancellationToken).ConfigureAwait(false) is not { } recorded || token < recorded;
	}

	/// <inheritdoc />
	public async Task<long?> GetRebuildFenceAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
		var current = await _client!.GetAsync<JsonNode>(new GetRequest(_indexName, RebuildFenceId), cancellationToken)
			.ConfigureAwait(false);
		return current.Found && current.Source is JsonObject source && source[RebuildFenceField] is { } recorded
			? recorded.GetValue<long>()
			: null;
	}

	private const string RebuildFenceId = "_excalibur_rebuild_fence";
	private const string RebuildFenceField = "excaliburRebuildFence";

	/// <inheritdoc/>
	public ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return ValueTask.CompletedTask;
		}

		_disposed = true;

		// Disposed AFTER _disposed is set, and the ordering is the whole point. _disposed is what
		// stops a caller reaching WaitAsync/Release, so destroying the semaphore first creates an
		// interval where the guard is gone but callers are still admitted. In that interval an
		// in-flight initialiser's Release() throws ObjectDisposedException from its finally --
		// replacing whatever the try produced, including the real diagnostic -- and any caller
		// already blocked in WaitAsync is never signalled at all.
		//
		// The earlier comment here claimed disposing first meant "a throw later still frees the
		// handle". That was backwards: it does not protect against a later throw, it maximises the
		// window in which the initialiser's Release is guaranteed to throw. try/finally is what
		// frees a handle on a throw.
		_initLock?.Dispose();
		// ElasticsearchClient doesn't implement IDisposable - it manages connections internally
		return ValueTask.CompletedTask;
	}

	private static Action<QueryDescriptor<TProjection>> BuildFilterCondition(
		string fieldName,
		ProjectionFieldType fieldType,
		bool requiresKeywordSuffix,
		FilterOperator op,
		object value)
	{
		return op switch
		{
			FilterOperator.Equals => q => q.Term(t => t
				.Field(GetExactMatchFieldName(fieldName, requiresKeywordSuffix))
				.Value(ConvertToFieldValue(value))),
			FilterOperator.NotEquals => q => q.Bool(b => b.MustNot(mn => mn.Term(t => t
				.Field(GetExactMatchFieldName(fieldName, requiresKeywordSuffix))
				.Value(ConvertToFieldValue(value))))),
			FilterOperator.GreaterThan => BuildRangeCondition(
				fieldName,
				fieldType,
				value,
				RangeOperator.GreaterThan),
			FilterOperator.GreaterThanOrEqual => BuildRangeCondition(
				fieldName,
				fieldType,
				value,
				RangeOperator.GreaterThanOrEqual),
			FilterOperator.LessThan => BuildRangeCondition(
				fieldName,
				fieldType,
				value,
				RangeOperator.LessThan),
			FilterOperator.LessThanOrEqual => BuildRangeCondition(
				fieldName,
				fieldType,
				value,
				RangeOperator.LessThanOrEqual),
			FilterOperator.In => BuildInCondition(fieldName, fieldType, requiresKeywordSuffix, value),
			FilterOperator.Contains => q => q.Wildcard(w => w
				.Field(GetExactMatchFieldName(fieldName, requiresKeywordSuffix))
				.Value($"*{EscapeWildcardLiteral(value.ToString() ?? string.Empty)}*")
				.CaseInsensitive(true)),
			_ => q => q.Term(t => t
				.Field(GetExactMatchFieldName(fieldName, requiresKeywordSuffix))
				.Value(ConvertToFieldValue(value)))
		};
	}

	private static string EscapeWildcardLiteral(string value) => value
		.Replace("\\", "\\\\", StringComparison.Ordinal)
		.Replace("*", "\\*", StringComparison.Ordinal)
		.Replace("?", "\\?", StringComparison.Ordinal);

	private static Action<QueryDescriptor<TProjection>> BuildInCondition(
		string fieldName,
		ProjectionFieldType fieldType,
		bool requiresKeywordSuffix,
		object value)
	{
		if (value is not IEnumerable enumerable || value is string)
		{
			// Single value, treat as equals
			return q => q.Term(t => t
				.Field(GetExactMatchFieldName(fieldName, requiresKeywordSuffix))
				.Value(ConvertToFieldValue(value)));
		}

		var values = new List<FieldValue>();
		foreach (var item in enumerable)
		{
			values.Add(ConvertToFieldValue(item));
		}

		if (values.Count == 0)
		{
			// Empty IN clause - return filter that matches nothing
			return MatchNoneCondition();
		}

		return q => q.Terms(t => t
			.Field(GetExactMatchFieldName(fieldName, requiresKeywordSuffix))
			.Terms(new TermsQueryField(values)));
	}

	private static FieldValue ConvertToFieldValue(object? value)
	{
		return value switch
		{
			null => FieldValue.Null,
			string s => s,
			int i => i,
			long l => l,
			double d => d,
			decimal dec => (double)dec,
			float f => f,
			bool b => b,
			DateTime dt => dt.ToString("O"),
			DateTimeOffset dto => dto.ToString("O"),
			_ => value.ToString() ?? string.Empty
		};
	}

	private static double? ConvertToDouble(object? value)
	{
		return value switch
		{
			null => null,
			int i => i,
			long l => l,
			double d => d,
			decimal dec => (double)dec,
			float f => f,
			string s when double.TryParse(s, out var result) => result,
			_ => null
		};
	}

	private static DateMath? ConvertToDateMath(object? value)
	{
		return value switch
		{
			DateTime dateTime => DateMath.Anchored(dateTime),
			DateTimeOffset dateTimeOffset => DateMath.Anchored(dateTimeOffset.UtcDateTime),
			string text => DateMath.Anchored(text),
			_ => null
		};
	}

	private static Action<QueryDescriptor<TProjection>> BuildRangeCondition(
		string fieldName,
		ProjectionFieldType fieldType,
		object value,
		RangeOperator rangeOperator)
	{
		if (fieldType == ProjectionFieldType.Date)
		{
			var dateMath = ConvertToDateMath(value);
			if (dateMath is null)
			{
				return MatchNoneCondition();
			}

			return rangeOperator switch
			{
				RangeOperator.GreaterThan => q => q.Range(r => r.DateRange(dr => dr
					.Field(fieldName)
					.Gt(dateMath))),
				RangeOperator.GreaterThanOrEqual => q => q.Range(r => r.DateRange(dr => dr
					.Field(fieldName)
					.Gte(dateMath))),
				RangeOperator.LessThan => q => q.Range(r => r.DateRange(dr => dr
					.Field(fieldName)
					.Lt(dateMath))),
				RangeOperator.LessThanOrEqual => q => q.Range(r => r.DateRange(dr => dr
					.Field(fieldName)
					.Lte(dateMath))),
				_ => MatchNoneCondition()
			};
		}

		var numberValue = ConvertToDouble(value);
		if (numberValue is null)
		{
			return MatchNoneCondition();
		}

		return rangeOperator switch
		{
			RangeOperator.GreaterThan => q => q.Range(r => r.NumberRange(nr => nr
				.Field(fieldName)
				.Gt(numberValue))),
			RangeOperator.GreaterThanOrEqual => q => q.Range(r => r.NumberRange(nr => nr
				.Field(fieldName)
				.Gte(numberValue))),
			RangeOperator.LessThan => q => q.Range(r => r.NumberRange(nr => nr
				.Field(fieldName)
				.Lt(numberValue))),
			RangeOperator.LessThanOrEqual => q => q.Range(r => r.NumberRange(nr => nr
				.Field(fieldName)
				.Lte(numberValue))),
			_ => MatchNoneCondition()
		};
	}

	private static Action<QueryDescriptor<TProjection>> MatchNoneCondition()
	{
		return q => q.Term(t => t.Field("_nonexistent_field_").Value("impossible_value"));
	}

	private ProjectionFieldDefinition ResolveFieldDefinition(string propertyName)
	{
		if (!string.IsNullOrWhiteSpace(propertyName) &&
			_fieldDefinitions.TryGetValue(propertyName, out var definition))
		{
			return definition;
		}

		// Unknown/undeclared field → treated as ES-dynamic (`text` + `.keyword`), so exact-match needs the suffix.
		return new ProjectionFieldDefinition(ToCamelCase(propertyName), ProjectionFieldType.Unknown, RequiresKeywordSuffix: true);
	}

	private static string GetFieldPath(ProjectionFieldDefinition fieldDefinition)
	{
		return fieldDefinition.JsonName;
	}

	// the exact-match (`.keyword`) decision comes from the DECLARED ES mapping (see
	// BuildFieldDefinitions), NOT a re-inference from the runtime property type. A `keyword`-mapped field is
	// already exact-match → queried as-is; a `text`-mapped field is exact-matched via its `.keyword`
	// sub-field. This keeps query field naming consistent-by-construction with ElasticIndexMappingBuilder
	// (which maps string/Guid/enum to `keyword` by default) — previously the query always appended
	// `.keyword`, so exact-match/sort on the default keyword mappings queried a non-existent sub-field and
	// silently matched nothing.
	private static string GetExactMatchFieldName(string fieldName, bool requiresKeywordSuffix)
	{
		return requiresKeywordSuffix ? $"{fieldName}.keyword" : fieldName;
	}

	private static string GetSortFieldName(string fieldName, bool requiresKeywordSuffix)
	{
		return GetExactMatchFieldName(fieldName, requiresKeywordSuffix);
	}

	// The ONE place an index mapping for this projection is composed. Both the index and the query-side
	// field table come from its result, so a transform added here reaches both by construction.
	private Properties BuildDeclaredIndexMapping()
	{
		var properties = ElasticIndexMappingBuilder.BuildMappingProperties<TProjection>();

		// Mapped EXPLICITLY, not left to dynamic mapping. The position is a field the projection type
		// does not declare, so the mapping built from its public properties cannot contain it. Under the
		// default dynamic mapping the engine would infer `long` and the write would work -- but a
		// consumer who sets `dynamic: strict` through the index convention would have every positioned
		// write REJECTED for an undeclared field, and nothing in this store would explain why. Declaring
		// it removes the dependence on a setting we do not control.
		// Convention-based customization can override projection fields. This allows
		// consumers to globally override mapping defaults (e.g. text + keyword multi-fields for strings)
		// without implementing IElasticIndexConfiguration<T> per type.
		var convention = _options.Index.IndexMappingConvention;

		var mapping = convention is not null
			? convention.ConfigureMappings(typeof(TProjection), properties)
			: properties;
		// Framework metadata is reserved: a convention cannot remove or retype its position.
		mapping[PositionField] = new LongNumberProperty();
		return mapping;
	}

	private static IReadOnlyDictionary<string, ProjectionFieldDefinition> BuildFieldDefinitions(
		Properties declaredMapping)
	{
		var definitions = new Dictionary<string, ProjectionFieldDefinition>(
			StringComparer.OrdinalIgnoreCase);

		// derive each field's type AND exact-match treatment from the SAME declared ES mapping the
		// index is built from (ElasticIndexMappingBuilder) — explicit (IElasticIndexConfiguration) or inferred.
		// This makes query-side field naming consistent-by-construction with the index mapping instead of a
		// second source of truth (the runtime PropertyType) that re-diverged on every field-type addition.
		var declaredByName = new Dictionary<string, IProperty>(StringComparer.OrdinalIgnoreCase);
		foreach (var mapping in declaredMapping)
		{
			declaredByName[mapping.Key.ToString()] = mapping.Value;
		}

		foreach (var property in typeof(TProjection).GetProperties(BindingFlags.Public | BindingFlags.Instance))
		{
			if (!property.CanRead)
			{
				continue;
			}

			var jsonName =
				property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ??
				ToCamelCase(property.Name);
			var (fieldType, requiresKeywordSuffix) = ClassifyDeclaredField(declaredByName, jsonName);
			var definition = new ProjectionFieldDefinition(jsonName, fieldType, requiresKeywordSuffix,
				SupportsLiteralContains: HasLiteralContainsField(declaredByName, jsonName));

			_ = definitions.TryAdd(property.Name, definition);
			_ = definitions.TryAdd(jsonName, definition);
		}

		// Conventions may declare fields beyond CLR properties. Their actual text mapping must
		// participate in Contains validation instead of being mistaken for an undeclared dynamic field.
		foreach (var jsonName in declaredByName.Keys)
		{
			var (fieldType, requiresKeywordSuffix) = ClassifyDeclaredField(declaredByName, jsonName);
			_ = definitions.TryAdd(jsonName, new ProjectionFieldDefinition(jsonName, fieldType, requiresKeywordSuffix,
				SupportsLiteralContains: HasLiteralContainsField(declaredByName, jsonName)));
		}

		return definitions;
	}

	// Classifies a field by its DECLARED Elasticsearch property type, returning both the value-
	// semantics type (for range/term conversion) and whether exact-match/sort needs the `.keyword` sub-field:
	//   - `keyword`  → exact-match as-is (NO suffix)            — the default for string/Guid/enum mappings
	//   - `text`     → exact-match via the `.keyword` sub-field — the standard explicit analyzed-text pattern
	//   - date/bool/number → exact-match on the field directly (no suffix)
	//   - absent (complex/dynamic) → ES dynamically maps strings as `text` + `.keyword`, so suffix is needed
	private static (ProjectionFieldType FieldType, bool RequiresKeywordSuffix) ClassifyDeclaredField(
		IReadOnlyDictionary<string, IProperty> declaredByName,
		string jsonName)
	{
		if (declaredByName.TryGetValue(jsonName, out var declared))
		{
			return declared switch
			{
				KeywordProperty => (ProjectionFieldType.String, false),
				TextProperty => (ProjectionFieldType.String, true),
				DateProperty => (ProjectionFieldType.Date, false),
				BooleanProperty => (ProjectionFieldType.Bool, false),
				IntegerNumberProperty or LongNumberProperty or DoubleNumberProperty => (ProjectionFieldType.Numeric, false),
				_ => (ProjectionFieldType.Unknown, true),
			};
		}

		// Not in the declared mapping (complex/nested type) → ES dynamic mapping maps a string as `text` with
		// a `.keyword` sub-field, so exact-match/sort still needs the suffix (unchanged for dynamic fields).
		return (ProjectionFieldType.Unknown, true);
	}

	private static bool HasLiteralContainsField(IReadOnlyDictionary<string, IProperty> declaredByName, string jsonName)
	{
		// An analyzed text field stores terms, so wildcard queries cannot preserve literal whole-value
		// substring semantics. Only an actual declared keyword sub-field makes Contains supported.
		return !declaredByName.TryGetValue(jsonName, out var declared) || declared is not TextProperty text
			|| (text.Fields is not null && text.Fields.Any(field => field.Key.ToString() == "keyword" && field.Value is KeywordProperty));
	}

	private static string ToCamelCase(string value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return value;
		}

		if (value.Length == 1)
		{
			return value.ToLowerInvariant();
		}

		return string.Concat(char.ToLowerInvariant(value[0]).ToString(), value.AsSpan(1).ToString());
	}

	private SearchRequestDescriptor<TProjection> BuildSearchRequest(
		IDictionary<string, object>? filters,
		QueryOptions? options)
	{
		var descriptor = new SearchRequestDescriptor<TProjection>()
			.Index(_indexName)
			.Query(BuildQuery(filters));

		// Pagination with From/Size
		if (options?.Skip is not null)
		{
			descriptor = descriptor.From(options.Skip.Value);
		}

		if (options?.Take is not null)
		{
			descriptor = descriptor.Size(options.Take.Value);
		}
		else
		{
			// Default size to prevent unbounded queries
			descriptor = descriptor.Size(100);
		}

		// Sorting
		if (options?.OrderBy is not null)
		{
			var fieldDefinition = ResolveFieldDefinition(options.OrderBy);
			var fieldName = GetFieldPath(fieldDefinition);
			var sortField = GetSortFieldName(fieldName, fieldDefinition.RequiresKeywordSuffix);
			descriptor = options.Descending
				? descriptor.Sort(s => s.Field(sortField, f => f.Order(SortOrder.Desc)))
				: descriptor.Sort(s => s.Field(sortField, f => f.Order(SortOrder.Asc)));
		}
		// No default sort - projections do not require deterministic ordering
		// without an explicit OrderBy. Sorting on _id is disallowed in ES 8.x.

		return descriptor;
	}

	private Action<QueryDescriptor<TProjection>> BuildQuery(IDictionary<string, object>? filters)
	{
		// Validate before descriptor serialization or I/O rather than silently querying analyzed terms.
		if (filters is not null)
		{
			foreach (var key in filters.Keys)
			{
				var parsed = FilterParser.Parse(key);
				var field = ResolveFieldDefinition(parsed.PropertyName);
				if (parsed.Operator == FilterOperator.Contains && !field.SupportsLiteralContains)
				{
					throw new NotSupportedException(
						$"Contains requires a keyword field or a declared keyword sub-field; '{field.JsonName}' is analyzed text without one. Use a full-text query for analyzed text.");
				}
			}
		}

		return q =>
		{
			// Each projection type gets its own index (via ElasticSearchProjectionIndexConvention),
			// so no projectionType discriminator is needed — unlike shared-container stores
			// (CosmosDB, MongoDB) which use a type field for multi-type indices.
			if (filters is null || filters.Count == 0)
			{
				_ = q.Bool(b => b.MustNot(n => n.Term(t => t.Field(PositionField).Value(ProjectionPosition.RetiredSentinel))));
				return;
			}

			var conditions = new List<Action<QueryDescriptor<TProjection>>>();

			foreach (var (key, value) in filters)
			{
				var parsed = FilterParser.Parse(key);
				var fieldDefinition = ResolveFieldDefinition(parsed.PropertyName);
				var fieldName = GetFieldPath(fieldDefinition);

				conditions.Add(BuildFilterCondition(
					fieldName,
					fieldDefinition.FieldType,
					fieldDefinition.RequiresKeywordSuffix,
					parsed.Operator,
					value));
			}

			_ = q.Bool(b => b.Must(conditions.ToArray()).MustNot(n => n.Term(t => t.Field(PositionField).Value(ProjectionPosition.RetiredSentinel))));
		};
	}

	private void EnsureWritable()
	{
		if (_readOnly)
		{
			throw new InvalidOperationException($"Projection store for index '{_indexName}' is read-only.");
		}
	}

	private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
	{
		if (_initialized)
		{
			return;
		}


		await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			// Re-check inside the lock: the winner finished while this caller waited.
			if (_initialized)
			{
				return;
			}
			if (_client is null)
			{
				_client = new ElasticsearchClient(_configuredClientSettings!);
			}

			await CreateIndexIfNotExistsAsync(cancellationToken).ConfigureAwait(false);
			await ValidateIndexMappingAsync(cancellationToken).ConfigureAwait(false);

			_initialized = true;
		}
		finally
		{
			_ = _initLock.Release();
		}
		LogInitialized(_indexName, _projectionType);
	}

	object? IServiceProvider.GetService(Type serviceType)
	{
        if (serviceType == typeof(IAotProjectionStore<TProjection>))
        {
            return _sourceContext?.GetTypeInfo(typeof(TProjection)) is JsonTypeInfo<TProjection> typeInfo
                && (_client?.SourceSerializer ?? ((IElasticsearchClientSettings)_configuredClientSettings!).SourceSerializer).TryGetJsonSerializerOptions(out var sourceOptions)
                && sourceOptions.GetTypeInfo(typeof(TProjection)) is JsonTypeInfo<TProjection> effectiveTypeInfo
                ? new GeneratedStoreView(this, typeInfo, effectiveTypeInfo) : null;
        }

		ArgumentNullException.ThrowIfNull(serviceType);
		if (serviceType == typeof(IAsyncProjectionDestinationScope)) { return new ConcreteDestinationScope(this); }
		if (serviceType == typeof(IProjectionDestinationScope))
		{
			// A supplied client can address a different cluster from the options: no guessed scope.
			return _destinationScope is { } value ? new ConfiguredDestinationScope(value) : null;
		}
		if (serviceType == typeof(IProjectionTenantBoundary)) { return ProjectionTenantBoundary.EstateWide; }
		if (serviceType == typeof(IProjectionDestinationIdentity))
		{
			return new ConfiguredDestinationIdentity("elasticsearch/" + _indexName);
		}

		if (!_readOnly && serviceType == typeof(IProjectionVisibilityBarrier))
		{
			return _options.Index.WaitForSearchVisibilityOnWrite || _options.Index.EnsureSearchVisibilityOnProjectionCheckpoint
				? new SearchVisibilityBarrier(this) : null;
		}
		return serviceType.IsInstanceOfType(this) ? this : null;
	}

    private sealed class GeneratedStoreView(ElasticSearchProjectionStore<TProjection> store, JsonTypeInfo<TProjection> typeInfo, JsonTypeInfo<TProjection> effectiveTypeInfo)
        : IAotProjectionStore<TProjection>
    {
        public JsonTypeInfo<TProjection> TypeInfo => typeInfo;
        public Task<TProjection?> GetByIdAsync(string id, CancellationToken token) => store.GetByIdAsyncCore(id, token, effectiveTypeInfo);
        public Task<(TProjection? Projection, ProjectionPosition Position)> GetWithPositionAsync(string id, CancellationToken token) => store.GetWithPositionAsyncCore(id, token, effectiveTypeInfo);
        public Task<ProjectionAdvanceResult> UpsertAtPositionAsync(string id, TProjection state, long? expected, long next, CancellationToken token) => store.UpsertAtPositionAsyncCore(id, state, expected, next, token, effectiveTypeInfo);
        public async Task<ProjectionAdvanceResult> UpsertAtPositionAsync(string id, TProjection state, long? expected, long next, long fencingToken, CancellationToken token) =>
            await store.IsFencedAsync(fencingToken, token).ConfigureAwait(false)
                ? new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Fenced, null)
                : await store.UpsertAtPositionAsyncCore(id, state, expected, next, token, effectiveTypeInfo).ConfigureAwait(false);
        public Task<ProjectionRefoldResult> RefoldAtPositionAsync(string id, TProjection state, long position, CancellationToken token) => store.RefoldAtPositionAsyncCore(id, state, position, token, effectiveTypeInfo);
        public Task UpsertUnnumberedAsync(string id, TProjection state, CancellationToken token) => store.UpsertUnnumberedAsyncCore(id, state, token, effectiveTypeInfo);
    }

	private sealed class ConfiguredDestinationIdentity(string identity) : IProjectionDestinationIdentity
	{
		public string Identity { get; } = identity;
	}

	private sealed class ConfiguredDestinationScope(string scope) : IProjectionDestinationScope
	{
		public string Scope { get; } = scope;
	}

	private sealed class SearchVisibilityBarrier(ElasticSearchProjectionStore<TProjection> store)
		: IProjectionVisibilityBarrier
	{
		public async Task EnsureVisibleAsync(CancellationToken cancellationToken)
		{
			ObjectDisposedException.ThrowIf(store._disposed, store);
			await store.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
			var response = await store._client!.Indices.RefreshAsync(store._indexName, cancellationToken)
				.ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();
			if (!response.IsValidResponse || response.Shards is null || response.Shards.Failed > 0)
			{
				throw new InvalidOperationException($"Projection search visibility failed for index '{store._indexName}'. {response.DebugInformation}");
			}
		}
	}

	private Refresh WriteRefresh => _options.Index.WaitForSearchVisibilityOnWrite ? Refresh.WaitFor : Refresh.False;

	private async Task ValidateIndexMappingAsync(CancellationToken cancellationToken)
	{
		var serializer = _client!.RequestResponseSerializer;
		var expected = JsonNode.Parse(serializer.SerializeToString(_declaredMapping))!.AsObject();
		var stored = await ReadMappingAsync(cancellationToken).ConfigureAwait(false);
		if (_readOnly)
		{
			var conflict = ProjectionMappingCompatibility.FindMismatch(expected, stored);
			if (conflict is not null)
			{
				throw IncompatibleMapping(conflict);
			}
			return;
		}

		var mismatch = ProjectionMappingCompatibility.PlanAdditions(expected, stored, out var additions);
		if (mismatch is not null)
		{
			throw IncompatibleMapping(mismatch);
		}

		if (additions.Count == 0)
		{
			return;
		}

		// Adding an unindexed retirement marker cannot make historical tombstones searchable.
		if (additions.ContainsKey(PositionField))
		{
			throw IncompatibleMapping($"properties.{PositionField} is missing");
		}

		using var payload = new MemoryStream(Encoding.UTF8.GetBytes(additions.ToJsonString()));
		var properties = await serializer.DeserializeAsync<Properties>(payload, cancellationToken).ConfigureAwait(false);
		var request = new PutMappingRequest(_indexName) { Properties = properties };
		var update = await _client.Indices.PutMappingAsync(request, cancellationToken).ConfigureAwait(false);
		cancellationToken.ThrowIfCancellationRequested();
		if (!update.IsValidResponse || !update.Acknowledged)
		{
			throw new InvalidOperationException($"Cannot add missing fields to projection index '{_indexName}'. {update.DebugInformation}");
		}

		// Another host may also be provisioning this index. Require a complete, compatible readback.
		stored = await ReadMappingAsync(cancellationToken).ConfigureAwait(false);
		mismatch = ProjectionMappingCompatibility.FindMismatch(expected, stored);
		if (mismatch is not null)
		{
			throw IncompatibleMapping(mismatch);
		}
	}

	private InvalidOperationException IncompatibleMapping(string mismatch) =>
		new($"Projection index '{_indexName}' has an incompatible mapping: {mismatch}. Recreate or migrate the index before processing.");

	private async Task<JsonObject> ReadMappingAsync(CancellationToken cancellationToken)
	{
		var response = await _client!.Indices.GetMappingAsync(_indexName, cancellationToken).ConfigureAwait(false);
		cancellationToken.ThrowIfCancellationRequested();
		if (!response.IsValidResponse || response.Mappings.Count != 1 || !response.Mappings.ContainsKey(_indexName))
		{
			throw new InvalidOperationException($"Cannot validate mapping for projection index '{_indexName}'. {response.DebugInformation}");
		}

		var actual = response.Mappings[_indexName].Mappings?.Properties
			?? throw new InvalidOperationException($"Projection index '{_indexName}' has no declared field mappings.");
		return JsonNode.Parse(_client.RequestResponseSerializer.SerializeToString(actual))!.AsObject();
	}

	private async Task CreateIndexIfNotExistsAsync(CancellationToken cancellationToken)
	{
		var existsResponse = await _client!.Indices
			.ExistsAsync(_indexName, cancellationToken)
			.ConfigureAwait(false);
		cancellationToken.ThrowIfCancellationRequested();

		if (existsResponse.Exists)
		{
			return;
		}

		if (_readOnly)
		{
			throw new InvalidOperationException($"Projection index '{_indexName}' is unavailable. A read-only store cannot create it.");
		}

		if (!_options.Index.CreateIndexOnInitialize)
		{
			throw new InvalidOperationException(
				$"Projection index '{_indexName}' does not exist and CreateIndexOnInitialize is false. "
				+ "Provision the declared projection mapping before starting the processor.");
		}
		// The mapping composed in the constructor, which the query-side field table is also derived from.
		// Three-tier strategy, in BuildDeclaredIndexMapping: explicit IElasticIndexConfiguration<TProjection>,
		// then reflection over public properties, then whatever Elasticsearch infers dynamically for types
		// neither covers. Projections are stored flat -- the TProjection is the document root, and each type
		// gets its own index, so no envelope metadata is needed.
		var properties = _declaredMapping;

		var createResponse = await _client!.Indices
			.CreateAsync(_indexName, c => c
				.Settings(s => s
					.NumberOfShards(_options.Index.NumberOfShards)
					.NumberOfReplicas(_options.Index.NumberOfReplicas)
					.RefreshInterval(_options.Index.RefreshInterval))
				.Mappings(m => m
					.Properties(properties)), cancellationToken)
			.ConfigureAwait(false);

		cancellationToken.ThrowIfCancellationRequested();

		if (!ElasticIndexProvisioning.Failed(createResponse))
		{
			return;
		}

		// Raise rather than serve. The declared mapping, the position field, the shard and replica counts
		// and the refresh interval all live in this request, so a store that carries on after it failed has
		// the first write auto-create the index with a dynamically inferred mapping -- discarding every one
		// of those settings while reporting healthy.
		var errorMessage = createResponse.ApiCallDetails?.ToString() ?? "Unknown error";
		LogIndexCreationFailed(_indexName, errorMessage);

		throw new InvalidOperationException($"Failed to create index '{_indexName}': {errorMessage}");
	}

	[LoggerMessage(DataElasticsearchEventId.ProjectionStoreInitialized, LogLevel.Debug,
		"Scoped ElasticSearch projection store instance ready for index '{IndexName}' and type '{ProjectionType}'")]
	private partial void LogInitialized(string indexName, string projectionType);

	[LoggerMessage(DataElasticsearchEventId.ProjectionUpserted, LogLevel.Debug, "Upserted projection {ProjectionType}/{Id}")]
	private partial void LogUpserted(string projectionType, string id);

	[LoggerMessage(DataElasticsearchEventId.ProjectionDeleted, LogLevel.Debug, "Deleted projection {ProjectionType}/{Id}")]
	private partial void LogDeleted(string projectionType, string id);

	[LoggerMessage(DataElasticsearchEventId.ProjectionIndexCreationFailed, LogLevel.Warning,
		"Failed to create index '{IndexName}': {ErrorMessage}")]
	private partial void LogIndexCreationFailed(string indexName, string errorMessage);

	private sealed record ProjectionFieldDefinition(
		string JsonName,
		ProjectionFieldType FieldType,
		bool RequiresKeywordSuffix,
		bool SupportsLiteralContains = true);
	/// <summary>
	/// Reserved document field holding the last global-stream position folded into this projection.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A single reserved root field, not an envelope. The store's whole point is that the projection is
	/// the document root so a consumer can query it with natural field names, and wrapping it to carry
	/// one number would take that away.
	/// </para>
	/// <para>
	/// The name carries a prefix rather than a leading underscore: underscore-prefixed names are the
	/// engine's own metadata namespace, and a document field there is a collision waiting for a version
	/// that adds a metafield of that name.
	/// </para>
	/// </remarks>
	private const string PositionField = "excaliburProjectionPosition";

	/// <inheritdoc />
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public Task<(TProjection? Projection, ProjectionPosition Position)> GetWithPositionAsync(
		string id,
		CancellationToken cancellationToken) =>
        GetWithPositionAsyncCore(id, cancellationToken);

	private async Task<(TProjection? Projection, ProjectionPosition Position)> GetWithPositionAsyncCore(
        string id, CancellationToken cancellationToken, JsonTypeInfo<TProjection>? typeInfo = null)
	{
		var read = await ReadForUpdateAsync(id, cancellationToken, typeInfo).ConfigureAwait(false);
		return (read.Projection, read.Position);
	}

	/// <inheritdoc />
	/// <remarks>
	/// <para>
	/// <b>Why not external versioning, which looks like it was made for this.</b> Indexing with
	/// <c>version_type=external</c> refuses any version not strictly greater than the stored one, so it
	/// gives monotonicity — and only monotonicity. It cannot express the other half of the contract:
	/// that the state being written was folded from the position it claims to advance FROM. A writer
	/// holding a stale read and a high position satisfies external versioning and silently drops every
	/// event in between.
	/// </para>
	/// <para>
	/// So the condition is the engine's optimistic-concurrency pair (<c>if_seq_no</c> /
	/// <c>if_primary_term</c>) taken from the read, plus the position comparison the read makes
	/// possible. The sequence pair makes the write atomic against a concurrent writer; the position
	/// comparison is what refuses a re-delivery.
	/// </para>
	/// <para>
	/// <b>A spurious refusal is possible and it is safe.</b> Any unrelated write moves the sequence
	/// number, so a caller can be told <c>Superseded</c> while the position is unchanged. It re-reads
	/// and retries, which is correct — ignoring the pair would accept a write that clobbered the other
	/// writer.
	/// </para>
	/// <para>
	/// The read-back is sound despite the engine being near-real-time for SEARCH: a get by document id
	/// is realtime, so it observes a write that no refresh has exposed to a query yet.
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
        UpsertAtPositionAsyncCore(id, projection, expectedPosition, newPosition, cancellationToken);

	/// <inheritdoc />
	/// <remarks>
	/// <b>The fence is checked before the write and not atomically with it</b>, because a document store without
	/// multi-document transactions cannot condition one document's write on another's. A clear that commits between the
	/// check and the write is not detected; the write lands after the clear.
	/// </remarks>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public async Task<ProjectionAdvanceResult> UpsertAtPositionAsync(
		string id,
		TProjection projection,
		long? expectedPosition,
		long newPosition,
		long fencingToken,
		CancellationToken cancellationToken) =>
		await IsFencedAsync(fencingToken, cancellationToken).ConfigureAwait(false)
			? new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Fenced, null)
			: await UpsertAtPositionAsyncCore(id, projection, expectedPosition, newPosition, cancellationToken).ConfigureAwait(false);

	private async Task<ProjectionAdvanceResult> UpsertAtPositionAsyncCore(
		string id,
		TProjection projection,
		long? expectedPosition,
		long newPosition,
		CancellationToken cancellationToken, JsonTypeInfo<TProjection>? typeInfo = null)
	{
		EnsureWritable();
		ObjectDisposedException.ThrowIf(_disposed, this);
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

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var document = BuildDocument(projection, ProjectionPosition.At(newPosition), typeInfo);

		if (expectedPosition is null)
		{
			// Create-only. The engine's 409 IS the refusal -- never an index-as-upsert, which would let
			// a late starter reset a projection another writer is already advancing.
			var created = await _client!
				.IndexAsync(
					document,
					r => r.Index(_indexName).Id(id).OpType(OpType.Create).Refresh(WriteRefresh),
					cancellationToken).ConfigureAwait(false);

			if (created.IsValidResponse)
			{
				return new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Applied, newPosition);
			}

			if (IsVersionConflict(created))
			{
				// Something is already there, and NOTHING here adopts it. A numberless document used to be
				// ADOPTED -- written over at the sequence number just read -- on the reasoning that its state
				// is a complete fold whose coordinate is merely unknown. That reasoning is unsound from this
				// caller's position: it read NO number, so it knows nothing about which prefix the stored
				// state covers, and the position it stamped could therefore assert a prefix the state does
				// not hold. Every event below that position is then absent from the read model while the
				// position says it is present, and nothing downstream can see it. It is refused instead, and
				// the refusal is repairable: RebuildAtPositionAsync folds the whole stream and numbers the
				// row from what it folded.
				//
				// The two refusals are DIFFERENT. A positioned document means a real writer is already
				// advancing it -- the late starter this branch exists to refuse -- and the caller re-reads
				// and retries. A document carrying no number can never be advanced from at all, so telling
				// the caller to retry would spin it forever against a document that will not change.
				var conflicting = await ReadForUpdateAsync(id, cancellationToken, typeInfo).ConfigureAwait(false);

				// CHECKED FIRST, and the order is load-bearing. A read that finds no sequence pair means the
				// document was deleted between the create and this read, and its position then reads as a
				// no-number state that is not a reading of anything -- classifying on the position before
				// testing existence would report a TERMINAL refusal for a transient race the next attempt
				// resolves by creating.
				if (conflicting.Position.Kind == ProjectionPositionKind.Retired || conflicting.SequenceNumber is null || conflicting.PrimaryTerm is null)
				{
					return new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Vanished, null);
				}

				if (conflicting.Position.Kind == ProjectionPositionKind.Retired) { return new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Vanished, null); }
				return conflicting.Position.Kind == ProjectionPositionKind.Positioned
					? new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Superseded, conflicting.Position.Value)
					: new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Unplaceable, null);
			}

			throw IndexingFailure(created);
		}

		var read = await ReadForUpdateAsync(id, cancellationToken, typeInfo).ConfigureAwait(false);

		if (read.Position.Kind == ProjectionPositionKind.Retired || read.SequenceNumber is not { } sequenceNumber || read.PrimaryTerm is not { } primaryTerm)
		{
			// Gone: deleted, which is how erasure removes personal data. Re-folding the event stream
			// would reinstate it, so this is settled rather than retried.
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
		if (read.Position.Kind != ProjectionPositionKind.Positioned)
		{
			return new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Unplaceable, null);
		}

		// Both conjuncts. The second is not redundant: the caller obtained its expected value BY READING
		// IT, so a re-delivery satisfies the first by construction and only monotonicity refuses it.
		var held = read.Position.ExpectedPositionOrNull;
		if (held != expectedPosition || newPosition <= held)
		{
			return new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Superseded, held);
		}

		return await WriteAtSequenceAsync(
			id, document, sequenceNumber, primaryTerm, newPosition, cancellationToken, typeInfo)
			.ConfigureAwait(false);
	}

	/// <inheritdoc />
	/// <remarks>
	/// <para>
	/// Reads the document's sequence number and primary term, checks the position matches, and writes
	/// conditional on that pair. There is no create path: an absent document means the projection was
	/// DELETED, deletion is how erasure removes personal data, and recreating it would reinstate what
	/// the erasure removed.
	/// </para>
	/// <para>
	/// The sequence number makes the write conditional on the document not having changed between the
	/// read and the write, so a concurrent writer is not overwritten even though the position does not
	/// move.
	/// </para>
	/// </remarks>
	[RequiresUnreferencedCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	[RequiresDynamicCode("Implementations serialize the projection type reflectively; supply JsonSerializerOptions with a source-generated resolver for trimming and AOT.")]
	public Task<ProjectionRefoldResult> RefoldAtPositionAsync(
		string id,
		TProjection projection,
		long atPosition,
		CancellationToken cancellationToken) =>
        RefoldAtPositionAsyncCore(id, projection, atPosition, cancellationToken);

	private async Task<ProjectionRefoldResult> RefoldAtPositionAsyncCore(
		string id,
		TProjection projection,
		long atPosition,
		CancellationToken cancellationToken, JsonTypeInfo<TProjection>? typeInfo = null)
	{
		EnsureWritable();
		ArgumentException.ThrowIfNullOrWhiteSpace(id);
		ArgumentOutOfRangeException.ThrowIfNegative(atPosition);
		ArgumentNullException.ThrowIfNull(projection);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var read = await ReadForUpdateAsync(id, cancellationToken, typeInfo).ConfigureAwait(false);

		if (read.Position.Kind == ProjectionPositionKind.Retired || read.SequenceNumber is not { } sequenceNumber || read.PrimaryTerm is not { } primaryTerm)
		{
			return new ProjectionRefoldResult(ProjectionRefoldOutcome.Vanished, null);
		}

		if (read.Position.Kind != ProjectionPositionKind.Positioned)
		{
			// No established position -- unnumbered or unplaceable, and neither can be matched -- so
			// there is nothing for the re-fold to be placed against, and re-reading cannot change that.
			return new ProjectionRefoldResult(ProjectionRefoldOutcome.RequiresRebuild, null);
		}

		if (read.Position.Value != atPosition)
		{
			return new ProjectionRefoldResult(ProjectionRefoldOutcome.Superseded, read.Position.Value);
		}

		// Carries atPosition, so the position is written back unchanged.
		var document = BuildDocument(projection, ProjectionPosition.At(atPosition), typeInfo);

		var advanced = await WriteAtSequenceAsync(
			id, document, sequenceNumber, primaryTerm, atPosition, cancellationToken, typeInfo)
			.ConfigureAwait(false);

		// The helper speaks the ADVANCE vocabulary. Translating here rather than reusing its result type is
		// the whole point of the separate type: an advance's Superseded is settled when the store is ahead,
		// and a re-fold's never is.
		//
		// EVERY MEMBER IS NAMED, and the catch-all THROWS rather than choosing. A `_ =>` arm that returned
		// Superseded is what turned a TERMINAL refusal into an unbounded retry here: the helper also answers
		// Unplaceable, that fell through, and Superseded means "re-read and try again" against a row whose
		// position will never change. ProjectionRefoldOutcome already carries the right member for it.
		return advanced.Outcome switch
		{
			ProjectionAdvanceOutcome.Applied => new(ProjectionRefoldOutcome.Applied, atPosition),
			ProjectionAdvanceOutcome.Vanished => new(ProjectionRefoldOutcome.Vanished, null),

			// TERMINAL, never Superseded. The row carries no position to match, so re-reading yields the same
			// refusal and a retrying caller loops forever. The caller escalates and rebuilds instead.
			ProjectionAdvanceOutcome.Unplaceable => new(ProjectionRefoldOutcome.RequiresRebuild, null),

			ProjectionAdvanceOutcome.Superseded =>
				new(ProjectionRefoldOutcome.Superseded, advanced.CurrentPosition),

			_ => throw new InvalidOperationException(
				$"Unhandled projection advance outcome '{advanced.Outcome}' in a re-fold translation. Every "
				+ "member must be handled explicitly: a fall-through here decides, silently, whether a "
				+ "terminal refusal is retried forever or treated as a conflict."),
		};
	}

	/// <summary>
	/// Writes the document only if it still carries the optimistic-concurrency pair the caller read.
	/// </summary>
	/// <remarks>
	/// The sequence pair is what makes the write atomic against a concurrent writer. The position
	/// comparison the caller already performed is what refuses a re-delivery; neither substitutes for
	/// the other.
	/// </remarks>
    private async Task WriteLiveAsync(string id, JsonObject document, CancellationToken cancellationToken,
        JsonTypeInfo<TProjection>? typeInfo = null)
    {
        for (var attempt = 0; attempt < ConditionalWriteAttempts; attempt++)
        {
            var read = await ReadForUpdateAsync(id, cancellationToken, typeInfo, materialize: false).ConfigureAwait(false);
            if (read.Position.Kind == ProjectionPositionKind.Retired)
            {
                throw new InvalidOperationException("This projection key is retired. Use a new projection generation to rebuild it.");
            }
            var response = await _client!.IndexAsync(document, r =>
            {
                r.Index(_indexName).Id(id).Refresh(WriteRefresh);
                if (read.SequenceNumber is { } sequence && read.PrimaryTerm is { } term)
                {
                    r.IfSeqNo(sequence).IfPrimaryTerm(term);
                }
                else
                {
                    r.OpType(OpType.Create);
                }
            }, cancellationToken).ConfigureAwait(false);
            if (response.IsValidResponse) { return; }
            if (!IsVersionConflict(response)) { throw IndexingFailure(response); }
        }
        throw new InvalidOperationException("Projection write exhausted its concurrency retry limit.");
    }

	private async Task<ProjectionAdvanceResult> WriteAtSequenceAsync(
		string id,
		JsonObject document,
		long sequenceNumber,
		long primaryTerm,
		long newPosition,
		CancellationToken cancellationToken, JsonTypeInfo<TProjection>? typeInfo = null)
	{
		var response = await _client!
			.IndexAsync(
				document,
				r => r.Index(_indexName).Id(id).IfSeqNo(sequenceNumber).IfPrimaryTerm(primaryTerm).Refresh(WriteRefresh),
				cancellationToken).ConfigureAwait(false);

		if (response.IsValidResponse)
		{
			LogUpserted(_projectionType, id);
			return new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Applied, newPosition);
		}

		if (IsVersionConflict(response))
		{
			var current = await ReadForUpdateAsync(id, cancellationToken, typeInfo).ConfigureAwait(false);

			// Same discrimination as the pre-write check, and it has to be repeated here because the row
			// can LOSE its number BETWEEN the caller's read and this write -- an unconditional upsert or an
			// unnumbered write landing in that window is exactly what moves the sequence number and causes
			// this conflict. Reporting Superseded for a numberless row would hand the caller a null position
			// to retry against, forever.
			if (current.Position.Kind == ProjectionPositionKind.Retired) { return new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Vanished, null); }
			return current.Position.Kind == ProjectionPositionKind.Positioned
				? new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Superseded, current.Position.Value)
				: new ProjectionAdvanceResult(ProjectionAdvanceOutcome.Unplaceable, null);
		}

		throw IndexingFailure(response);
	}

	/// <summary>
	/// Reads the document as raw JSON, returning the projection, its stored position and the
	/// optimistic-concurrency pair a conditional write needs.
	/// </summary>
	/// <remarks>
	/// Read as JSON rather than as <typeparamref name="TProjection"/> because the position is a document
	/// field the projection type does not declare, and deserializing straight to the projection would
	/// discard it. The projection is then materialised through the client's OWN source serializer, so it
	/// is the same shape the unconditional read produces -- deserializing with a separately-configured
	/// serializer would diverge the moment a consumer customises naming or converters.
	/// </remarks>
	private async Task<PositionedRead> ReadForUpdateAsync(string id, CancellationToken cancellationToken, JsonTypeInfo<TProjection>? typeInfo = null, bool materialize = true)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(id);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// The explicit request, not the (index, id) shorthand: the shorthand is ambiguous when the
		// document type is itself a JSON node, since a node is also a candidate document.
		var response = await _client!
			.GetAsync<JsonNode>(new GetRequest(_indexName, id), cancellationToken)
			.ConfigureAwait(false);

		if (response.Source is not JsonObject source || !response.Found)
		{
			// UNPLACEABLE, because an absent document is not a fold over any prefix -- that is the true
			// reading, not a convenient one. Unnumbered would assert a complete fold over state that does
			// not exist.
			//
			// CORRECTED: this comment used to read "NOT `default`. A defaulted ProjectionPosition is
			// Positioned(0), not 'no position' -- the struct's zero value is a real coordinate". That was
			// FALSE and inverted the type's central safety property. ProjectionPositionKind.Unplaceable IS
			// the zero member, deliberately, and ToStored() derives from Kind, so default(ProjectionPosition)
			// round-trips as the unplaceable sentinel -- the fail-safe state, not a claim about position 0.
			// A reader who believed the old comment would conclude the default was unsafe and reorder the
			// enum to "fix" it, which is exactly the mutation
			// ProjectionPositionShould.NeverReportADefaultConstructedValueAsAMeasuredPosition reddens on.
			// `default` would in fact be correct here; the named value is used for legibility at the return
			// site, which is a style choice and not a safety one.
			return new PositionedRead(null, ProjectionPosition.Unplaceable, null, null);
		}

		// The stored value decodes to one of THREE states, and the two that carry no number are both
		// refused by a positioned writer -- they differ in what the row asserts about itself.
		//
		// EVERY FAILURE CASE GOES THROUGH FromStored WITH A NULL, which is what makes "the eight providers
		// cannot drift" true rather than merely intended. An absent field and a field holding something
		// other than a number are the same answer: nobody knows what prefix this state covers. The direct
		// GetValue<long>() this replaces THREW on the second case, which turned a rebuildable row into a
		// failure on the read path.
		var position = ProjectionPosition.FromStored(
			source.TryGetPropertyValue(PositionField, out var stored)
				? ReadStoredLong(stored)
				: null);

		// The position is the store's bookkeeping, not part of the projection.
		_ = source.Remove(PositionField);

		return new PositionedRead(
			!materialize || position.Kind == ProjectionPositionKind.Retired ? null : Deserialize(source, typeInfo),
			position,
			response.SeqNo,
			response.PrimaryTerm);
	}


	/// <summary>
	/// Extracts the stored number, or <see langword="null"/> when the value cannot be decoded as one.
	/// </summary>
	/// <remarks>
	/// <b>An undecodable value must not throw, and must not read as the trustworthy state.</b> A read is an
	/// observation. A row whose position field holds a string or a boolean is repairable by rebuild, so
	/// throwing here would turn a repairable row into an outage on the read path -- a consumer could not even
	/// discover what state the projection is in, because looking is what broke. And it is reachable without
	/// corruption: a field written as text by another serializer, a manual fix-up, or a migration script all
	/// arrive here. Returning <see langword="null"/> routes the failure into
	/// <see cref="ProjectionPosition.FromStored"/> alongside absence and a negative, which is one answer for
	/// one reason: nobody knows, so it reads fail-safe.
	/// </remarks>
	private static long? ReadStoredLong(JsonNode? value) =>
		value is JsonValue number && number.TryGetValue<long>(out var stored) ? stored : null;

	/// <summary>
	/// Serializes the projection with the client's own source serializer and stamps onto it what this
	/// write asserts about the prefix folded into the state.
	/// </summary>
	/// <remarks>
	/// The field is written for all three states, including the two that carry no number. An absent
	/// field is indistinguishable from a field nobody wrote, so leaving it out is how "this state
	/// cannot be placed" became "this state was never placed" -- the one distinction a positioned
	/// writer has to act on.
	/// </remarks>
	private JsonObject BuildDocument(TProjection projection, ProjectionPosition position, JsonTypeInfo<TProjection>? typeInfo = null)
	{
		if (typeInfo is not null)
        {
            var generated = JsonSerializer.SerializeToNode(projection, typeInfo) as JsonObject
                ?? throw new InvalidOperationException("Projection metadata must describe a JSON object.");
            generated[PositionField] = position.ToStored();
            return generated;
        }
        using var buffer = new MemoryStream();
		_client!.ElasticsearchClientSettings.SourceSerializer.Serialize(projection, buffer);

		buffer.Position = 0;

		var document = JsonNode.Parse(buffer) as JsonObject
			?? throw new InvalidOperationException(
				$"The projection type '{typeof(TProjection).Name}' did not serialize to a JSON object, so "
				+ "it cannot be stored as a document. Projections must be object-shaped.");

		document[PositionField] = position.ToStored();
		return document;
	}

	/// <summary>Materializes a projection from stored JSON using the client's own source serializer.</summary>
	private TProjection? Deserialize(JsonObject source, JsonTypeInfo<TProjection>? typeInfo = null)
	{
		if (typeInfo is not null) { return source.Deserialize(typeInfo); }
        using var buffer = new MemoryStream(Encoding.UTF8.GetBytes(source.ToJsonString()));
		return _client!.ElasticsearchClientSettings.SourceSerializer.Deserialize<TProjection>(buffer);
	}

	/// <summary>
	/// How many times a rebuild will re-read and retry a write the engine refused.
	/// </summary>
	/// <remarks>
	/// Bounded rather than unbounded because a document that keeps moving means the projection's
	/// processor is still running, which a rebuild's contract forbids. Looping forever would turn a
	/// caller's error into a hang; throwing names it.
	/// </remarks>
	private const int ConditionalWriteAttempts = 3;

	/// <summary>Whether a write was refused because another writer got there first.</summary>
	private static bool IsVersionConflict(TransportResponse response) =>
		response.ApiCallDetails?.HttpStatusCode == (int)HttpStatusCode.Conflict;

	/// <summary>Builds the failure for a write the engine rejected for a reason that is not a conflict.</summary>
	private Exception IndexingFailure(TransportResponse response)
	{
		var errorMessage = response.ApiCallDetails?.ToString() ?? "Unknown error";
		return new ElasticsearchIndexingException(
			_indexName,
			typeof(TProjection),
			errorMessage,
			response.ApiCallDetails?.OriginalException);
	}

	/// <summary>What one read of a stored projection yields for a conditional write.</summary>
	/// <param name="Projection">The stored state, or <see langword="null"/> when absent.</param>
	/// <param name="Position">What the stored row asserts about the prefix folded into it.</param>
	/// <param name="SequenceNumber">
	/// The document's sequence number, or <see langword="null"/> when the document is absent -- which is
	/// how the caller distinguishes a vanished projection from a merely un-positioned one.
	/// </param>
	/// <param name="PrimaryTerm">The document's primary term, paired with the sequence number.</param>
	private readonly record struct PositionedRead(
		TProjection? Projection,
		ProjectionPosition Position,
		long? SequenceNumber,
		long? PrimaryTerm);

}
