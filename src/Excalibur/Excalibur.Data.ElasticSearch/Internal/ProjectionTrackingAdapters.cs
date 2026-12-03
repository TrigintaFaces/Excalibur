// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.IndexManagement;
using Elastic.Clients.Elasticsearch.Mapping;

#pragma warning disable CS8604 // Possible null reference argument -- Elastic client API nullability annotations are overly strict for query builder lambdas

namespace Excalibur.Data.ElasticSearch.Internal;

/// <summary>
/// Default <see cref="IProjectionEventIngest"/> implementation. Stores each document through
/// <see cref="ManagementDocumentTransport"/>, as JSON this package serializes itself.
/// </summary>
internal sealed class ProjectionEventIngestAdapter : IProjectionEventIngest
{
	private readonly ElasticsearchClient _inner;
	private readonly string _writeIndexName;
	private readonly string _readIndexName;
	private readonly string _checkpointIndexName;

	public ProjectionEventIngestAdapter(
		ElasticsearchClient inner,
		string writeIndexName,
		string readIndexName,
		string checkpointIndexName)
	{
		ArgumentNullException.ThrowIfNull(inner);
		_inner = inner;
		_writeIndexName = writeIndexName;
		_readIndexName = readIndexName;
		_checkpointIndexName = checkpointIndexName;
	}

	public async Task<bool> IndexWriteEventAsync(WriteEventDocument document, string id, CancellationToken cancellationToken)
	{
		return await ManagementDocumentTransport
			.IndexAsync(_inner, _writeIndexName, id, document, ProjectionManagementJsonContext.Default.WriteEventDocument, cancellationToken)
			.ConfigureAwait(false);
	}

	public async Task<bool> IndexReadEventAsync(ReadEventDocument document, string id, CancellationToken cancellationToken)
	{
		return await ManagementDocumentTransport
			.IndexAsync(_inner, _readIndexName, id, document, ProjectionManagementJsonContext.Default.ReadEventDocument, cancellationToken)
			.ConfigureAwait(false);
	}

	public async Task<bool> IndexCheckpointAsync(ProjectionCheckpointDocument document, string projectionType, CancellationToken cancellationToken)
	{
		return await ManagementDocumentTransport
			.IndexAsync(_inner, _checkpointIndexName, projectionType, document, ProjectionManagementJsonContext.Default.ProjectionCheckpointDocument, cancellationToken)
			.ConfigureAwait(false);
	}
}

/// <summary>
/// Default <see cref="IProjectionEventLookup"/> implementation.
/// </summary>
internal sealed class ProjectionEventLookupAdapter : IProjectionEventLookup
{
	private readonly ElasticsearchClient _inner;
	private readonly string _writeIndexName;
	private readonly string _readIndexName;
	private readonly string _checkpointIndexName;

	public ProjectionEventLookupAdapter(
		ElasticsearchClient inner,
		string writeIndexName,
		string readIndexName,
		string checkpointIndexName)
	{
		ArgumentNullException.ThrowIfNull(inner);
		_inner = inner;
		_writeIndexName = writeIndexName;
		_readIndexName = readIndexName;
		_checkpointIndexName = checkpointIndexName;
	}

	public async Task<WriteEventDocument?> GetWriteEventByIdAsync(string eventId, CancellationToken cancellationToken)
	{
		return await ManagementDocumentTransport
			.GetAsync(_inner, _writeIndexName, eventId, ProjectionManagementJsonContext.Default.WriteEventDocument, cancellationToken)
			.ConfigureAwait(false);
	}

	public async Task<ReadEventDocument?> GetLatestReadForProjectionAsync(string projectionType, CancellationToken cancellationToken)
	{
		var documents = await ManagementDocumentTransport
			.SearchAsync(
				_inner,
				_readIndexName,
				writer =>
				{
					writer.WriteNumber("size", 1);
					writer.WritePropertyName("query");
					ManagementDocumentTransport.WriteTermQuery(writer, "projectionType", projectionType);
					ManagementDocumentTransport.WriteSort(writer, "readTimestamp", descending: true);
				},
				ProjectionManagementJsonContext.Default.ReadEventDocument,
				cancellationToken)
			.ConfigureAwait(false);

		return documents is { Count: > 0 } ? documents[0] : null;
	}

	public async Task<IReadOnlyList<string>> GetProjectionTypesAsync(CancellationToken cancellationToken)
	{
		var documents = await ManagementDocumentTransport
			.SearchAsync(
				_inner,
				_checkpointIndexName,
				static writer => writer.WriteNumber("size", 1000),
				ProjectionManagementJsonContext.Default.ProjectionCheckpointDocument,
				cancellationToken)
			.ConfigureAwait(false);

		if (documents is null)
		{
			return [];
		}

		return documents
			.Select(d => d.ProjectionType)
			.Where(p => !string.IsNullOrWhiteSpace(p))
			.Distinct(StringComparer.Ordinal)
			.ToArray();
	}
}

/// <summary>
/// Default <see cref="IProjectionEventScan"/> implementation.
/// </summary>
internal sealed class ProjectionEventScanAdapter : IProjectionEventScan
{
	private readonly ElasticsearchClient _inner;
	private readonly string _writeIndexName;
	private readonly string _readIndexName;

	public ProjectionEventScanAdapter(
		ElasticsearchClient inner,
		string writeIndexName,
		string readIndexName)
	{
		ArgumentNullException.ThrowIfNull(inner);
		_inner = inner;
		_writeIndexName = writeIndexName;
		_readIndexName = readIndexName;
	}

	public async Task<DateTimeOffset?> GetLatestWriteTimestampAsync(CancellationToken cancellationToken)
	{
		var documents = await ManagementDocumentTransport
			.SearchAsync(
				_inner,
				_writeIndexName,
				static writer =>
				{
					writer.WriteNumber("size", 1);
					ManagementDocumentTransport.WriteSort(writer, "writeTimestamp", descending: true);
				},
				ProjectionManagementJsonContext.Default.WriteEventDocument,
				cancellationToken)
			.ConfigureAwait(false);

		return documents is { Count: > 0 } ? documents[0].WriteTimestamp : null;
	}

	public async Task<IReadOnlyList<ReadEventDocument>> SearchReadsAsync(ReadEventSearch search, CancellationToken cancellationToken)
	{
		var maxResults = search.MaxResults ?? 1000;
		var documents = await ManagementDocumentTransport
			.SearchAsync(
				_inner,
				_readIndexName,
				writer =>
				{
					writer.WriteNumber("size", maxResults);

					// An empty filter list matches every document.
					writer.WriteStartObject("query");
					writer.WriteStartObject("bool");
					writer.WriteStartArray("filter");

					if (!string.IsNullOrEmpty(search.EventId))
					{
						ManagementDocumentTransport.WriteTermQuery(writer, "eventId", search.EventId);
					}

					if (search.EventIds is { Count: > 0 })
					{
						writer.WriteStartObject();
						writer.WriteStartObject("terms");
						writer.WriteStartArray("eventId");
						foreach (var id in search.EventIds)
						{
							writer.WriteStringValue(id);
						}

						writer.WriteEndArray();
						writer.WriteEndObject();
						writer.WriteEndObject();
					}

					if (!string.IsNullOrEmpty(search.ProjectionType))
					{
						ManagementDocumentTransport.WriteTermQuery(writer, "projectionType", search.ProjectionType);
					}

					if (search.FromTimestamp.HasValue || search.ToTimestamp.HasValue)
					{
						ManagementDocumentTransport.WriteDateRangeQuery(writer, "readTimestamp", search.FromTimestamp, search.ToTimestamp);
					}

					writer.WriteEndArray();
					writer.WriteEndObject();
					writer.WriteEndObject();

					if (search.SortByReadTimestampDesc)
					{
						ManagementDocumentTransport.WriteSort(writer, "readTimestamp", descending: true);
					}
				},
				ProjectionManagementJsonContext.Default.ReadEventDocument,
				cancellationToken)
			.ConfigureAwait(false);

		return documents ?? [];
	}

	public async Task<IReadOnlyList<WriteEventDocument>> SearchWritesOlderThanAsync(DateTime cutoff, int maxResults, CancellationToken cancellationToken)
	{
		var documents = await ManagementDocumentTransport
			.SearchAsync(
				_inner,
				_writeIndexName,
				writer =>
				{
					writer.WriteNumber("size", maxResults);
					writer.WritePropertyName("query");
					ManagementDocumentTransport.WriteDateRangeQuery(writer, "writeTimestamp", from: null, to: cutoff);
					ManagementDocumentTransport.WriteSort(writer, "writeTimestamp", descending: false);
				},
				ProjectionManagementJsonContext.Default.WriteEventDocument,
				cancellationToken)
			.ConfigureAwait(false);

		return documents ?? [];
	}

	public async Task<long> GetDocumentCountAsync(string indexName, ProjectionCountFilter filter, string? filterValue, CancellationToken cancellationToken)
	{
		var response = await _inner.CountAsync<WriteEventDocument>(c =>
		{
			_ = c.Indices(indexName);
			if (filter == ProjectionCountFilter.ReadsByProjectionType && !string.IsNullOrEmpty(filterValue))
			{
				_ = c.Query(q => q.Term(t => t.Field("projectionType").Value(filterValue)));
			}
		}, cancellationToken).ConfigureAwait(false);

		return response.IsValidResponse ? response.Count : 0;
	}
}

/// <summary>
/// Default <see cref="IProjectionIndexProvisioning"/> implementation. Owns the
/// three consistency-tracking index mappings.
/// </summary>
internal sealed class ProjectionIndexProvisioningAdapter : IProjectionIndexProvisioning
{
	private readonly ElasticsearchClient _inner;

	public ProjectionIndexProvisioningAdapter(ElasticsearchClient inner)
	{
		ArgumentNullException.ThrowIfNull(inner);
		_inner = inner;
	}

	public async Task<bool> IndexExistsAsync(string indexName, CancellationToken cancellationToken)
	{
		var response = await _inner.Indices.ExistsAsync(indexName, cancellationToken).ConfigureAwait(false);
		return response.Exists;
	}

	public async Task<bool> CreateIndexAsync(string indexName, ConsistencyIndexKind kind, CancellationToken cancellationToken)
	{
		var mapping = BuildMapping(kind);
		var createRequest = new CreateIndexRequest(indexName)
		{
			Mappings = mapping,
			Settings = new IndexSettings { NumberOfShards = 1, NumberOfReplicas = 0 },
		};

		var response = await _inner.Indices.CreateAsync(createRequest, cancellationToken).ConfigureAwait(false);
		return response.IsValidResponse;
	}

	private static TypeMapping BuildMapping(ConsistencyIndexKind kind) => kind switch
	{
		ConsistencyIndexKind.WriteEvents => new TypeMapping
		{
			Properties = new Properties
			{
				["eventId"] = new KeywordProperty(),
				["aggregateId"] = new KeywordProperty(),
				["eventType"] = new KeywordProperty(),
				["writeTimestamp"] = new DateProperty { Format = "strict_date_time" },
			},
		},
		ConsistencyIndexKind.ReadEvents => new TypeMapping
		{
			Properties = new Properties
			{
				["eventId"] = new KeywordProperty(),
				["projectionType"] = new KeywordProperty(),
				["readTimestamp"] = new DateProperty { Format = "strict_date_time" },
			},
		},
		ConsistencyIndexKind.Checkpoints => new TypeMapping
		{
			Properties = new Properties
			{
				["projectionType"] = new KeywordProperty(),
				["lastEventId"] = new KeywordProperty(),
				["lastProcessedAt"] = new DateProperty { Format = "strict_date_time" },
				["updatedAt"] = new DateProperty { Format = "strict_date_time" },
			},
		},
		_ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown consistency index kind."),
	};
}
