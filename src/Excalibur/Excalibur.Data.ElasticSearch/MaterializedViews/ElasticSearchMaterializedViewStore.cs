// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Mapping;
using Elastic.Transport;

using Excalibur.Data.ElasticSearch.Diagnostics;
using Excalibur.Data.ElasticSearch.Internal;
using Excalibur.EventSourcing;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Excalibur.Dispatch;

namespace Excalibur.Data.ElasticSearch.MaterializedViews;

/// <summary>
/// Elasticsearch implementation of <see cref="IMaterializedViewStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// Stores materialized views as JSON documents in Elasticsearch with the following schema:
/// <list type="bullet">
/// <item>Views index for view data with document ID as viewName:viewId</item>
/// <item>Positions index for position tracking with document ID as viewName</item>
/// </list>
/// </para>
/// <para>
/// Uses upsert operations for thread-safe save operations.
/// </para>
/// <para>
/// Does not implement <see cref="Excalibur.EventSourcing.IAtomicMaterializedViewStore"/>: a view and its
/// checkpoint live in different indices and there is no cross-index transaction to commit them together, so
/// this store cannot offer exactly-once projection. Wiring it to a projection that requires exactly-once is
/// refused at startup rather than degrading to at-least-once in production.
/// </para>
/// <para>
/// Views and checkpoints are partitioned by tenant. The tenant term is part of each document's
/// identifier rather than a filter applied over it, so two tenants projecting the same named view hold
/// distinct documents and distinct checkpoints. Keyed on view name and view id alone they shared one
/// document: the later writer's data silently replaced the earlier one's, and a read returned whichever
/// tenant wrote last. The checkpoint was worse -- keyed on view name alone it held ONE position for
/// every tenant, so one tenant's progress advanced another's and that tenant's projector skipped every
/// event in between, permanently.
/// </para>
/// <para>
/// A document written before this partitioning existed carries the un-prefixed identifier, so a scoped
/// read does not find it. That direction is the safe one and it is chosen deliberately: an unfound
/// checkpoint reads as unset, and an unset checkpoint replays from the beginning, which re-derives the
/// view. The alternative failure -- a tenant inheriting a checkpoint written by another -- would skip
/// the events in between with no error and no way to detect it afterwards. Replay costs time; a skip
/// costs data.
/// </para>
/// </remarks>
public sealed partial class ElasticSearchMaterializedViewStore : IMaterializedViewStore, IAsyncDisposable
{
	/// <summary>
	/// The monotonic position advance, performed server-side so concurrent writers need no coordination.
	/// </summary>
	/// <remarks>
	/// <b>The field names are the SERIALIZED names, not the C# property names.</b> The client's source
	/// serializer applies <see cref="System.Text.Json.JsonNamingPolicy.CamelCase"/> by default, so the
	/// document members are <c>position</c>, <c>viewName</c> and so on. A script written against the
	/// PascalCase property names compiles, runs, and silently compares <see langword="null"/> — which is
	/// the mistake a first draft of this made, and which passed a probe that had written its own documents
	/// with the wrong casing.
	/// </remarks>
	private const string PositionAdvanceScript =
		"if (ctx.op == 'create') {"
		+ " ctx._source.position = params.pos;"
		+ " ctx._source.viewName = params.view;"
		+ " ctx._source.tenantId = params.tenant;"
		+ " ctx._source.createdAt = params.now;"
		+ " ctx._source.updatedAt = params.now;"
		+ " } else if (params.pos > ctx._source.position) {"
		+ " ctx._source.position = params.pos;"
		+ " ctx._source.updatedAt = params.now;"
		+ " } else { ctx.op = 'noop'; }";

	private readonly ElasticSearchMaterializedViewStoreOptions _options;
	private readonly ILogger<ElasticSearchMaterializedViewStore> _logger;
	private readonly JsonSerializerOptions _jsonOptions;
	private ElasticsearchClient? _client;
	// Serialises first-time initialisation. Without it concurrent first callers each run the
	// provisioning below, and where more than one field is assigned a second caller can observe
	// a partly-built state and dereference null. Same defect class as the MongoDB stores.
	private readonly SemaphoreSlim _initLock = new(1, 1);

	// volatile: read on the fast path outside the lock.
	private volatile bool _initialized;
	private volatile bool _disposed;

	private readonly ITenantContext _tenantContext;

	/// <summary>
	/// Gets the tenant term this store runs under, resolved in one place so every identifier it builds
	/// uses the same value. The context is a required dependency, so the term is decided identically on
	/// every path: the store cannot resolve one partition on write and a different one on read.
	/// </summary>
	private KeyedTenantPartition CurrentTenantPartition =>
		KeyedTenantPartition.FromContext(_tenantContext);

	/// <summary>
	/// Initializes a new instance of the <see cref="ElasticSearchMaterializedViewStore"/> class.
	/// </summary>
	/// <param name="options">The store options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions documents by tenant, and it resolves
	/// that partition from here, so there is no state in which the partition is undecided. A single-tenant
	/// host receives the framework default context and operates as the one canonical tenant.
	/// </param>
	/// <param name="jsonOptions">Optional JSON serializer options.</param>
	public ElasticSearchMaterializedViewStore(
		IOptions<ElasticSearchMaterializedViewStoreOptions> options,
		ILogger<ElasticSearchMaterializedViewStore> logger,
		ITenantContext tenantContext,
		JsonSerializerOptions? jsonOptions = null)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);
		ArgumentNullException.ThrowIfNull(tenantContext);

		_tenantContext = tenantContext;

		_options = options.Value;
		_options.Validate();
		_logger = logger;
		// Read-model serialization — intentionally NOT the event canonical contract (a view is not an event;
		// consumer-injectable). The numeric-enum representation is preserved: this JSON is a queryable,
		// consumer-facing surface (SQL/search filters) where enum-as-string would break range/equality queries.
		_jsonOptions = jsonOptions ?? new JsonSerializerOptions
		{
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
			WriteIndented = false
		};
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="ElasticSearchMaterializedViewStore"/> class with an existing client.
	/// </summary>
	/// <param name="client">An existing Elasticsearch client.</param>
	/// <param name="options">The store options.</param>
	/// <param name="logger">The logger instance.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions documents by tenant, and it resolves
	/// that partition from here, so there is no state in which the partition is undecided. A single-tenant
	/// host receives the framework default context and operates as the one canonical tenant.
	/// </param>
	/// <param name="jsonOptions">Optional JSON serializer options.</param>
	public ElasticSearchMaterializedViewStore(
		ElasticsearchClient client,
		IOptions<ElasticSearchMaterializedViewStoreOptions> options,
		ILogger<ElasticSearchMaterializedViewStore> logger,
		ITenantContext tenantContext,
		JsonSerializerOptions? jsonOptions = null)
	{
		ArgumentNullException.ThrowIfNull(client);
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);
		ArgumentNullException.ThrowIfNull(tenantContext);

		_tenantContext = tenantContext;

		_client = client;
		_options = options.Value;
		_options.Validate();
		_logger = logger;
		// Read-model serialization — intentionally NOT the event canonical contract (a view is not an event;
		// consumer-injectable). The numeric-enum representation is preserved: this JSON is a queryable,
		// consumer-facing surface (SQL/search filters) where enum-as-string would break range/equality queries.
		_jsonOptions = jsonOptions ?? new JsonSerializerOptions
		{
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
			WriteIndented = false
		};
	}
	/// <inheritdoc/>
	[RequiresUnreferencedCode("JSON deserialization might require types that cannot be statically analyzed.")]
	[RequiresDynamicCode("JSON deserialization might require runtime code generation.")]
	public async ValueTask<TView?> GetAsync<TView>(
		string viewName,
		string viewId,
		CancellationToken cancellationToken)
		where TView : class
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(viewName);
		ArgumentException.ThrowIfNullOrWhiteSpace(viewId);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var documentId = CreateDocumentId(viewName, viewId);

		// Read as JSON this package deserializes with generated metadata, not through the client's source
		// serializer: on a trimmed host that serializer has no metadata for the document and cannot build it.
		var document = await ManagementDocumentTransport
			.GetAsync(_client!, _options.ViewsIndexName, documentId, FrameworkDocumentJson.For<MaterializedViewDocument>(), cancellationToken)
			.ConfigureAwait(false);

		if (document is null)
		{
			LogViewNotFound(viewName, viewId);
			return null;
		}

		LogViewLoaded(viewName, viewId);

		// Deserialize the view data from JSON string
		return JsonSerializer.Deserialize<TView>(document.Data, _jsonOptions);
	}
	/// <inheritdoc/>
	[RequiresUnreferencedCode("JSON serialization might require types that cannot be statically analyzed.")]
	[RequiresDynamicCode("JSON serialization might require runtime code generation.")]
	public async ValueTask SaveAsync<TView>(
		string viewName,
		string viewId,
		TView view,
		CancellationToken cancellationToken)
		where TView : class
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(viewName);
		ArgumentException.ThrowIfNullOrWhiteSpace(viewId);
		ArgumentNullException.ThrowIfNull(view);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var documentId = CreateDocumentId(viewName, viewId);
		var now = DateTimeOffset.UtcNow;

		var document = new MaterializedViewDocument
		{
			TenantId = CurrentTenantPartition.TenantId,
			ViewName = viewName,
			ViewId = viewId,
			Data = JsonSerializer.Serialize(view, _jsonOptions),
			CreatedAt = now,
			UpdatedAt = now
		};

		// Written as JSON this package serializes with generated metadata. Handed to the client's source
		// serializer instead, the document is stored as an empty object on a trimmed host and the write
		// still reports success.
		var response = await FrameworkDocumentTransport
			.WriteAsync(
				_client!,
				_options.ViewsIndexName,
				documentId,
				document,
				FrameworkDocumentJson.For<MaterializedViewDocument>(),
				"refresh=" + _options.RefreshPolicy,
				configuration: null,
				cancellationToken)
			.ConfigureAwait(false);

		if (!response.Success)
		{
			throw new InvalidOperationException(
				$"Failed to save materialized view {viewName}/{viewId}: {response.DebugInformation}");
		}

		LogViewSaved(viewName, viewId);
	}

	/// <inheritdoc/>
	public async ValueTask DeleteAsync(
		string viewName,
		string viewId,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(viewName);
		ArgumentException.ThrowIfNullOrWhiteSpace(viewId);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var documentId = CreateDocumentId(viewName, viewId);

		var deleteRequest = new DeleteRequest(_options.ViewsIndexName, new Id(documentId));
		var response = await _client!
			.DeleteAsync(deleteRequest, cancellationToken)
			.ConfigureAwait(false);

		if (response.Result == Result.Deleted)
		{
			LogViewDeleted(viewName, viewId);
		}
	}

	/// <inheritdoc/>
	public async ValueTask<long?> GetPositionAsync(
		string viewName,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(viewName);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var document = await ManagementDocumentTransport
			.GetAsync(
				_client!,
				_options.PositionsIndexName,
				CreatePositionDocumentId(viewName),
				FrameworkDocumentJson.For<MaterializedViewPositionDocument>(),
				cancellationToken)
			.ConfigureAwait(false);

		if (document is null)
		{
			return null;
		}

		LogPositionLoaded(viewName, document.Position);
		return document.Position;
	}

	/// <inheritdoc/>
	/// <remarks>
	/// <para>
	/// <b>The monotonic comparison happens in a Painless script, NOT in the document version.</b> An
	/// earlier form used the position itself as an external document version with
	/// <c>ExternalGte</c>, which refuses a lower value — elegant, and wrong in two ways that both reached
	/// shipped behaviour. It made a legitimate reset impossible, because a reset IS a lower value; and a
	/// delete does not forget a version, it increments it and keeps a tombstone, so even after the
	/// document was removed a low write stayed refused ("current version [4000002] is higher than the one
	/// provided [1]", measured on real Elasticsearch).
	/// </para>
	/// <para>
	/// <b>The root cause was conflating two different things.</b> External versioning exists to mirror a
	/// monotonic version owned by an external system. A projection checkpoint is not monotonic — it must
	/// be resettable, which is the entire point of a rebuild. A scripted update keeps the comparison
	/// server-side, where it belongs, without borrowing the version field for it.
	/// </para>
	/// <para>
	/// <b>The response tells us the outcome, so no second round trip is needed.</b> Painless reports
	/// <c>noop</c> when the script declines to change the document, which is exactly a refused advance.
	/// </para>
	/// </remarks>
	public async ValueTask<ViewPositionSaveOutcome> SavePositionAsync(
		string viewName,
		long position,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(viewName);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		var request = new UpdateRequest<MaterializedViewPositionDocument, MaterializedViewPositionDocument>(
			_options.PositionsIndexName,
			CreatePositionDocumentId(viewName))
		{
			ScriptedUpsert = true,
			Upsert = new MaterializedViewPositionDocument(),
			Refresh = GetRefresh(),
			Script = new Script
			{
				Source = PositionAdvanceScript,
				Params = new Dictionary<string, object>(StringComparer.Ordinal)
				{
					["pos"] = position,
					["view"] = viewName,
					["tenant"] = CurrentTenantPartition.TenantId,
					["now"] = DateTimeOffset.UtcNow,
				},
			},
		};

		var response = await _client!.UpdateAsync(request, cancellationToken).ConfigureAwait(false);

		if (!response.IsValidResponse)
		{
			throw new InvalidOperationException(
				$"Failed to save position for {viewName}: {response.DebugInformation}");
		}

		// NoOp is the script declining to move the checkpoint backwards: a refused advance, not a failure.
		if (response.Result == Result.NoOp)
		{
			return ViewPositionSaveOutcome.RefusedAsStale;
		}

		LogPositionSaved(viewName, position);
		return ViewPositionSaveOutcome.Advanced;
	}

	/// <inheritdoc/>
	public async ValueTask ResetPositionAsync(string viewName, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(viewName);

		await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

		// Deleting the position document is the reset, and it is the only form that works here: an indexing
		// write cannot lower an external version, which is precisely what the monotonic guard above is for.
		// Absence is already how GetPositionAsync reports "no checkpoint", so nothing new is encoded.
		// Deleting the position document is the reset. It is unconditional by contract, and since the
		// monotonic comparison now lives in a script rather than in the document version, a subsequent
		// LOW advance is accepted immediately — verified against real Elasticsearch and real OpenSearch.
		// Absence is already how GetPositionAsync reports "no checkpoint", so nothing new is encoded.
		var deleteRequest = new DeleteRequest(_options.PositionsIndexName, new Id(CreatePositionDocumentId(viewName)));
		var response = await _client!.DeleteAsync(deleteRequest, cancellationToken).ConfigureAwait(false);

		// NotFound is success: a view with no checkpoint is already in the requested state. Anything else
		// is a real failure and must not be swallowed -- that is the defect this member exists to fix.
		if (!response.IsValidResponse && response.ApiCallDetails?.HttpStatusCode != 404)
		{
			throw new InvalidOperationException(
				$"Failed to reset position for {viewName}: {response.DebugInformation}");
		}
	}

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

	/// <summary>
	/// Prefixes a document identifier with the ambient tenant, confining it to that tenant's partition.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The tenant segment is length-prefixed rather than merely delimited. A tenant identifier may
	/// legally contain the delimiter, and without the prefix ("a", "b:c") and ("a:b", "c") compose to
	/// the SAME identifier -- a cross-tenant collision reintroduced by the very code meant to prevent
	/// one. The prefix makes the segment self-delimiting, so no two distinct tenants can produce the
	/// same identifier.
	/// </para>
	/// <para>
	/// A printable prefix is used rather than the ASCII unit separator the in-process cursor store
	/// uses for the same purpose, because this identifier travels in a URL path.
	/// </para>
	/// <para>
	/// The term is always present. <see cref="KeyedTenantPartition"/> has no empty inhabitant, so an
	/// unscoped host binds the reserved untenanted sentinel rather than omitting the segment: "this
	/// deployment has no tenants" and "somebody forgot to supply one" cannot become the same document.
	/// </para>
	/// </remarks>
	/// <param name="key">The un-partitioned document identifier.</param>
	/// <returns>The identifier confined to the ambient tenant's partition.</returns>
	private string QualifyWithTenant(string key)
	{
		return TenantScopedKey.Compose(CurrentTenantPartition.TenantId, key);
	}

	// The view name and id are composed through the injective composer BEFORE being qualified. Pre-joining
	// them with a bare separator left the tail ambiguous even though the tenant term was self-delimiting:
	// ("a", "b:c") and ("a:b", "c") produced one document id within a single tenant.
	private string CreateDocumentId(string viewName, string viewId) =>
		QualifyWithTenant(SegmentedKey.Compose(viewName, viewId));

	/// <summary>
	/// Builds the checkpoint document identifier for a view, confined to the ambient tenant.
	/// </summary>
	/// <param name="viewName">The view whose checkpoint is addressed.</param>
	/// <returns>The tenant-partitioned checkpoint identifier.</returns>
	private string CreatePositionDocumentId(string viewName) =>
		QualifyWithTenant(viewName);

	private Refresh GetRefresh() =>
		_options.RefreshPolicy == "true" ? Refresh.True
		: _options.RefreshPolicy == "false" ? Refresh.False
		: Refresh.WaitFor;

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
			if (_client == null)
			{
				var settings = new ElasticsearchClientSettings(new Uri(_options.NodeUri))
					.RequestTimeout(TimeSpan.FromSeconds(_options.RequestTimeoutSeconds));

				if (!string.IsNullOrWhiteSpace(_options.Auth.Username) && !string.IsNullOrWhiteSpace(_options.Auth.Password))
				{
					settings = settings.Authentication(new BasicAuthentication(_options.Auth.Username, _options.Auth.Password));
				}
				else if (!string.IsNullOrWhiteSpace(_options.Auth.ApiKey))
				{
					settings = settings.Authentication(new ApiKey(_options.Auth.ApiKey));
				}

				if (_options.EnableDebugMode)
				{
					settings = settings.DisableDirectStreaming();
				}

				_client = new ElasticsearchClient(settings);
			}

			if (_options.CreateIndexOnInitialize)
			{
				await EnsureViewsIndexExistsAsync(cancellationToken).ConfigureAwait(false);
				await EnsurePositionsIndexExistsAsync(cancellationToken).ConfigureAwait(false);
			}

			_initialized = true;
		}
		finally
		{
			_ = _initLock.Release();
		}
	}

	private async Task EnsureViewsIndexExistsAsync(CancellationToken cancellationToken)
	{
		var existsResponse = await _client!.Indices.ExistsAsync(
			_options.ViewsIndexName,
			cancellationToken).ConfigureAwait(false);

		if (existsResponse.Exists)
		{
			return;
		}

		var createResponse = await _client.Indices.CreateAsync(
			_options.ViewsIndexName,
			c => c
				.Settings(s => s
					.NumberOfShards(_options.NumberOfShards)
					.NumberOfReplicas(_options.NumberOfReplicas)
					.RefreshInterval(_options.RefreshInterval))
				.Mappings(m => m
					.Properties(new Properties
					{
						{ "tenantId", new KeywordProperty() },
						{ "viewName", new KeywordProperty() },
						{ "viewId", new KeywordProperty() },
						{ "data", new TextProperty { Index = false } },
						{ "createdAt", new DateProperty() },
						{ "updatedAt", new DateProperty() }
					})),
			cancellationToken).ConfigureAwait(false);

		// A create refused because the index already exists is NOT a failure: two instances starting
		// together both observe it absent above and both attempt it, and the loser was told the index is
		// in the state it wanted. Throwing there crash-loops every follower on a rolling deploy or a
		// scale-out, which is the deployment shape this store is built for. The exemption lives in the
		// shared predicate so it cannot be present in one creator and missing from another -- which is
		// exactly how this path came to be the one without it.
		if (ElasticIndexProvisioning.Failed(createResponse))
		{
			throw new InvalidOperationException(
				$"Failed to create views index: {createResponse.DebugInformation}");
		}
	}

	private async Task EnsurePositionsIndexExistsAsync(CancellationToken cancellationToken)
	{
		var existsResponse = await _client!.Indices.ExistsAsync(
			_options.PositionsIndexName,
			cancellationToken).ConfigureAwait(false);

		if (existsResponse.Exists)
		{
			return;
		}

		var createResponse = await _client.Indices.CreateAsync(
			_options.PositionsIndexName,
			c => c
				.Settings(s => s
					.NumberOfShards(_options.NumberOfShards)
					.NumberOfReplicas(_options.NumberOfReplicas)
					.RefreshInterval(_options.RefreshInterval))
				.Mappings(m => m
					.Properties(new Properties
					{
						{ "tenantId", new KeywordProperty() },
						{ "viewName", new KeywordProperty() },
						{ "position", new LongNumberProperty() },
						{ "createdAt", new DateProperty() },
						{ "updatedAt", new DateProperty() }
					})),
			cancellationToken).ConfigureAwait(false);

		// Same race, same exemption as the views index above: a loser told the index already exists got
		// the state it wanted, and crashing it would take down every follower that started concurrently.
		if (ElasticIndexProvisioning.Failed(createResponse))
		{
			throw new InvalidOperationException(
				$"Failed to create positions index: {createResponse.DebugInformation}");
		}
	}

	#region Logging

	[LoggerMessage(
		EventId = DataElasticsearchEventId.DocumentRetrieved,
		Level = LogLevel.Debug,
		Message = "View {ViewName}/{ViewId} loaded")]
	private partial void LogViewLoaded(string viewName, string viewId);

	[LoggerMessage(
		EventId = DataElasticsearchEventId.DocumentNotFound,
		Level = LogLevel.Debug,
		Message = "View {ViewName}/{ViewId} not found")]
	private partial void LogViewNotFound(string viewName, string viewId);

	[LoggerMessage(
		EventId = DataElasticsearchEventId.DocumentIndexed,
		Level = LogLevel.Debug,
		Message = "View {ViewName}/{ViewId} saved")]
	private partial void LogViewSaved(string viewName, string viewId);

	[LoggerMessage(
		EventId = DataElasticsearchEventId.DocumentDeleted,
		Level = LogLevel.Debug,
		Message = "View {ViewName}/{ViewId} deleted")]
	private partial void LogViewDeleted(string viewName, string viewId);

	[LoggerMessage(
		EventId = 106206,
		Level = LogLevel.Debug,
		Message = "Position for {ViewName} loaded: {Position}")]
	private partial void LogPositionLoaded(string viewName, long position);

	[LoggerMessage(
		EventId = 106207,
		Level = LogLevel.Debug,
		Message = "Position for {ViewName} saved: {Position}")]
	private partial void LogPositionSaved(string viewName, long position);

	#endregion Logging

	#region Internal Document Types

	/// <summary>
	/// Internal document model for materialized views.
	/// </summary>
	internal sealed class MaterializedViewDocument
	{
		/// <summary>
		/// The owning tenant. The identifier already confines the document to its partition; this field
		/// makes that partition visible to a query and to an operator reading the index.
		/// </summary>
		public string TenantId { get; set; } = string.Empty;
		public string ViewName { get; set; } = string.Empty;
		public string ViewId { get; set; } = string.Empty;
		public string Data { get; set; } = string.Empty;
		public DateTimeOffset CreatedAt { get; set; }
		public DateTimeOffset UpdatedAt { get; set; }
	}

	/// <summary>
	/// Internal document model for position tracking.
	/// </summary>
	internal sealed class MaterializedViewPositionDocument
	{
		/// <summary>
		/// The owning tenant. The identifier already confines the checkpoint to its partition; this field
		/// makes that partition visible to a query and to an operator reading the index.
		/// </summary>
		public string TenantId { get; set; } = string.Empty;
		public string ViewName { get; set; } = string.Empty;
		public long Position { get; set; }
		public DateTimeOffset CreatedAt { get; set; }
		public DateTimeOffset UpdatedAt { get; set; }
	}

	#endregion Internal Document Types
}
