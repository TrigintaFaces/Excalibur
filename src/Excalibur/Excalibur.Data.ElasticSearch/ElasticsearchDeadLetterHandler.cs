// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using Elastic.Clients.Elasticsearch;

using Excalibur.Data.ElasticSearch.Internal;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Data.ElasticSearch;

/// <summary>
/// Handles dead letter messages for Elasticsearch operations.
/// </summary>
/// <remarks>
/// <para>
/// The dead-letter document is serialized by this package, not by the client's source serializer, so what is
/// stored does not depend on how the client was built.
/// </para>
/// <para>
/// The original document is the application's type. Where reflection-based serialization is available it is
/// written by reflection. On a trimmed or Native AOT host it is written with the metadata supplied in
/// <see cref="ElasticsearchDeadLetterOptions.PayloadTypeInfoResolver"/>, and a type that metadata does not cover
/// is refused with a <see cref="NotSupportedException"/> rather than stored empty.
/// </para>
/// </remarks>
/// <param name="client"> The Elasticsearch client. </param>
/// <param name="options"> Dead letter handler options. </param>
/// <param name="logger"> Logger instance. </param>
public sealed class ElasticsearchDeadLetterHandler(
	ElasticsearchClient client,
	IOptions<ElasticsearchDeadLetterOptions> options,
	ILogger<ElasticsearchDeadLetterHandler> logger)
{
	private readonly ElasticsearchClient _client = client ?? throw new ArgumentNullException(nameof(client));
	private readonly ElasticsearchDeadLetterOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
	private readonly ILogger<ElasticsearchDeadLetterHandler> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

	// The application's metadata, under the same naming and null handling the stored documents have always had.
	private readonly JsonSerializerOptions _generatedPayloadOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		TypeInfoResolver = options?.Value?.PayloadTypeInfoResolver ?? JsonTypeInfoResolver.Combine(),
	};

	/// <summary>
	/// Handles a dead letter document.
	/// </summary>
	/// <typeparam name="T"> The document type. </typeparam>
	/// <param name="document"> The document to handle. </param>
	/// <param name="error"> The error that caused the dead letter. </param>
	/// <param name="cancellationToken"> Cancellation token. </param>
	/// <returns> A task representing the asynchronous operation. </returns>
	/// <exception cref="InvalidOperationException"> The dead letter document was not stored. </exception>
	/// <exception cref="NotSupportedException">
	/// Reflection-based serialization is unavailable and
	/// <see cref="ElasticsearchDeadLetterOptions.PayloadTypeInfoResolver"/> does not cover <typeparamref name="T"/>
	/// or a type it contains. Nothing is stored.
	/// </exception>
	public async Task HandleDeadLetterAsync<T>(T document, Exception error, CancellationToken cancellationToken)
		where T : class
	{
		ArgumentNullException.ThrowIfNull(error);
		_logger.LogWarning(error, "Handling dead letter document of type {DocumentType}", typeof(T).Name);

		var deadLetterDoc = new DeadLetterDocument<object>
		{
			OriginalDocument = document is null ? null : SerializePayload(document),
			ErrorMessage = error.Message,
			ErrorType = error.GetType().Name,
			Timestamp = DateTimeOffset.UtcNow,
			RetryCount = 0,
		};

		var indexName = $"{IndexNameNormalizer.Normalize(_options.DeadLetterIndexPrefix)}-{DateTimeOffset.UtcNow:yyyy-MM}";

		var response = await FrameworkDocumentTransport
			.WriteAsync(_client, indexName, id: null, deadLetterDoc, FrameworkDocumentJson.For<DeadLetterDocument<object>>(), "op_type=create", configuration: null, cancellationToken)
			.ConfigureAwait(false);

		if (!response.Success)
		{
			_logger.LogError("Failed to store dead letter document: {Error}", response.DebugInformation);
			throw new InvalidOperationException($"Failed to store dead letter document: {response.DebugInformation}");
		}

		_logger.LogInformation("Dead letter document stored successfully with ID: {MessageId}", response.Id);
	}

	/// <summary>
	/// Retries processing of dead letter documents.
	/// </summary>
	/// <param name="indexName"> The dead letter index to retry from. </param>
	/// <param name="maxRetries"> Maximum number of documents to retry. </param>
	/// <param name="cancellationToken"> Cancellation token. </param>
	/// <returns> Number of successfully retried documents. </returns>
	public async Task<int> RetryDeadLettersAsync(string indexName, int maxRetries, CancellationToken cancellationToken)
	{
		_logger.LogInformation("Retrying dead letters from index {IndexName}", indexName);

		var searchResponse = await FrameworkDocumentTransport
			.SearchAsync(
				_client,
				indexName,
				writer =>
				{
					writer.WriteNumber("size", maxRetries);
					writer.WriteStartObject("query");
					writer.WriteStartObject("range");
					writer.WriteStartObject("retryCount");
					writer.WriteNumber("lt", _options.MaxRetryCount);
					writer.WriteEndObject();
					writer.WriteEndObject();
					writer.WriteEndObject();
				},
				FrameworkDocumentJson.For<DeadLetterDocument<object>>(),
				scroll: null,
				cancellationToken)
			.ConfigureAwait(false);

		if (!searchResponse.Success)
		{
			_logger.LogError("Failed to search dead letter documents: {Error}", searchResponse.DebugInformation);
			return 0;
		}

		// Process retry logic here This would typically involve re-processing the original document
		var successCount = searchResponse.Hits.Count;

		_logger.LogInformation("Successfully retried {Count} dead letter documents", successCount);
		return successCount;
	}

	// The original document as JSON, written by its declared type. The two switches are tested here, in the
	// method that makes the reflective call, so a trimmed build drops that call instead of carrying it.
	private JsonElement SerializePayload<T>(T document)
		where T : class
	{
		if (RuntimeFeature.IsDynamicCodeSupported && JsonSerializer.IsReflectionEnabledByDefault)
		{
#pragma warning disable IL2026, IL3050 // Reached only where the reflection serializer is available; other hosts take the generated branch below.
			return JsonSerializer.SerializeToElement(document, FrameworkDocumentJson.Options);
#pragma warning restore IL2026, IL3050
		}

		return SerializePayloadGenerated(document);
	}

	// No reflection fallback here: a type the supplied metadata does not cover is refused by name.
	internal JsonElement SerializePayloadGenerated<T>(T document)
		where T : class
	{
		try
		{
			return JsonSerializer.SerializeToElement(document, _generatedPayloadOptions.GetTypeInfo(typeof(T)));
		}
		catch (NotSupportedException ex)
		{
			throw new NotSupportedException(
				$"A dead letter of type '{typeof(T)}' cannot be stored on a host without reflection-based JSON serialization "
				+ $"unless {nameof(ElasticsearchDeadLetterOptions)}.{nameof(ElasticsearchDeadLetterOptions.PayloadTypeInfoResolver)} "
				+ $"covers it and every type it contains. {ex.Message}",
				ex);
		}
	}
}
