// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.IndexManagement;
using Elastic.Clients.Elasticsearch.Mapping;

namespace Excalibur.Data.ElasticSearch.Internal;

/// <summary>
/// Default <see cref="IMigrationHistoryStore"/> implementation that
/// forwards to <c>_inner.Indices.ExistsAsync</c> / <c>CreateAsync</c> on a real
/// <see cref="ElasticsearchClient"/> and stores and reads the history document
/// through <see cref="ManagementDocumentTransport"/>, as JSON this package
/// serializes itself.
/// </summary>
internal sealed class MigrationHistoryStoreAdapter : IMigrationHistoryStore
{
	private readonly ElasticsearchClient _inner;

	/// <summary>
	/// Initializes a new instance of the <see cref="MigrationHistoryStoreAdapter"/> class.
	/// </summary>
	public MigrationHistoryStoreAdapter(ElasticsearchClient inner)
	{
		ArgumentNullException.ThrowIfNull(inner);
		_inner = inner;
	}

	/// <inheritdoc/>
	public async Task<bool> WriteMigrationResultAsync(
		string indexName,
		string documentId,
		MigrationHistoryRecord record,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
		ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
		ArgumentNullException.ThrowIfNull(record);

		var document = new MigrationHistoryDocument
		{
			ProjectionType = record.ProjectionType,
			PlanId = record.PlanId,
			RecordedAt = record.RecordedAt,
			ResultJson = record.ResultJson,
		};

		return await ManagementDocumentTransport
			.IndexAsync(_inner, indexName, documentId, document, ProjectionManagementJsonContext.Default.MigrationHistoryDocument, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <inheritdoc/>
	public async Task<IReadOnlyList<MigrationHistoryRecord>> QueryHistoryAsync(
		string indexName,
		string projectionType,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
		ArgumentException.ThrowIfNullOrWhiteSpace(projectionType);

		var documents = await ManagementDocumentTransport
			.SearchAsync(
				_inner,
				indexName,
				writer =>
				{
					writer.WriteNumber("size", 1000);
					writer.WritePropertyName("query");
					ManagementDocumentTransport.WriteTermQuery(writer, "projectionType", projectionType);
					ManagementDocumentTransport.WriteSort(writer, "recordedAt", descending: true);
				},
				ProjectionManagementJsonContext.Default.MigrationHistoryDocument,
				cancellationToken)
			.ConfigureAwait(false);

		if (documents is null)
		{
			return [];
		}

		var results = new List<MigrationHistoryRecord>(documents.Count);
		foreach (var doc in documents)
		{
			results.Add(new MigrationHistoryRecord
			{
				ProjectionType = doc.ProjectionType,
				PlanId = doc.PlanId,
				RecordedAt = doc.RecordedAt,
				ResultJson = doc.ResultJson,
			});
		}

		return results;
	}

	/// <inheritdoc/>
	public async Task<bool> EnsureHistoryIndexAsync(
		string indexName,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(indexName);

		var exists = await _inner.Indices.ExistsAsync(indexName, cancellationToken)
			.ConfigureAwait(false);

		if (exists.Exists)
		{
			return true;
		}

		var createRequest = new CreateIndexRequest(indexName)
		{
			Mappings = BuildMigrationMapping(),
			Settings = new IndexSettings { NumberOfShards = 1, NumberOfReplicas = 0 },
		};

		var response = await _inner.Indices.CreateAsync(createRequest, cancellationToken)
			.ConfigureAwait(false);

		return response.IsValidResponse;
	}

	private static TypeMapping BuildMigrationMapping()
	{
		return new TypeMapping
		{
			Properties = new Properties
			{
				["projectionType"] = new KeywordProperty(),
				["planId"] = new KeywordProperty(),
				["recordedAt"] = new DateProperty(),
				["resultJson"] = new TextProperty(),
			},
		};
	}

	internal sealed class MigrationHistoryDocument
	{
		public string ProjectionType { get; init; } = string.Empty;

		public string PlanId { get; init; } = string.Empty;

		public DateTimeOffset RecordedAt { get; init; }

		public string ResultJson { get; init; } = string.Empty;
	}
}
