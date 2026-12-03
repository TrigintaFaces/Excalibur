// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Data.CosmosDb.Diagnostics;

using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.Cdc.CosmosDb;

/// <summary>
/// Processes CosmosDb Change Feed in AllVersionsAndDeletes mode,
/// capturing insert, update, and delete operations with before/after state.
/// </summary>
/// <remarks>
/// <para>
/// This processor uses the Azure Cosmos DB SDK AllVersionsAndDeletes change feed mode
/// (full fidelity), which provides:
/// </para>
/// <list type="bullet">
/// <item><description>Insert events with the new document</description></item>
/// <item><description>Update events with both previous and current document state</description></item>
/// <item><description>Delete events with the deleted document's previous state</description></item>
/// </list>
/// <para>
/// The account must have continuous backup enabled and the all versions and deletes feature turned on. The feed
/// starts when the processor first initializes its leases and resumes from those leases afterwards; it cannot be
/// started from an earlier point in time, and changes older than the account's continuous backup retention cannot
/// be read.
/// </para>
/// <para>
/// The <see cref="CosmosClient"/> must use the System.Text.Json serializer, because each change's document is
/// delivered as a <see cref="JsonDocument"/>.
/// </para>
/// </remarks>
public sealed partial class CosmosDbAllVersionsChangeFeedProcessor : IAsyncDisposable
{
	private readonly CosmosClient _client;
	private readonly CosmosDbCdcOptions _cdcOptions;
	private readonly CosmosDbAllVersionsChangeFeedOptions _options;
	private readonly ILogger<CosmosDbAllVersionsChangeFeedProcessor> _logger;
	private Exception? _lastFeedError;

	private ChangeFeedProcessor? _changeFeedProcessor;
	private volatile bool _disposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="CosmosDbAllVersionsChangeFeedProcessor"/> class.
	/// </summary>
	/// <param name="client">The CosmosDB client from DI.</param>
	/// <param name="cdcOptions">The base CDC options for database/container configuration.</param>
	/// <param name="options">The AllVersionsAndDeletes change feed options.</param>
	/// <param name="logger">The logger.</param>
	public CosmosDbAllVersionsChangeFeedProcessor(
		CosmosClient client,
		IOptions<CosmosDbCdcOptions> cdcOptions,
		IOptions<CosmosDbAllVersionsChangeFeedOptions> options,
		ILogger<CosmosDbAllVersionsChangeFeedProcessor> logger)
	{
		ArgumentNullException.ThrowIfNull(client);
		ArgumentNullException.ThrowIfNull(cdcOptions);
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(logger);

		_client = client;
		_cdcOptions = cdcOptions.Value;
		_options = options.Value;
		_logger = logger;
	}

	/// <summary>
	/// Starts the AllVersionsAndDeletes change feed processor.
	/// </summary>
	/// <param name="eventHandler">The handler invoked for each change event.</param>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>A task representing the asynchronous start operation.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown when <paramref name="eventHandler"/> is null.
	/// </exception>
	public async Task StartAsync(
		Func<CosmosDbDataChangeEvent, CancellationToken, Task> eventHandler,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(eventHandler);
		cancellationToken.ThrowIfCancellationRequested();
		ObjectDisposedException.ThrowIf(_disposed, this);

		var database = _client.GetDatabase(_cdcOptions.DatabaseId);
		var monitoredContainer = database.GetContainer(_cdcOptions.ContainerId);
		var leaseContainer = database.GetContainer(_options.LeaseContainer);

		var builder = monitoredContainer
			.GetChangeFeedProcessorBuilderWithAllVersionsAndDeletes<JsonDocument>(
				_options.ProcessorName,
				(context, changes, ct) => HandleChangesAsync(changes, eventHandler, ct))
			.WithInstanceName(Environment.MachineName)
			.WithLeaseContainer(leaseContainer)
			.WithPollInterval(_options.FeedPollInterval)
			.WithMaxItems(_options.MaxBatchSize)
			// The processor does its work on background tasks owned by the SDK, so without this an
			// exception inside the feed loop is observable NOWHERE: StartAsync still succeeds, the
			// processor reports no fault, and it simply never delivers another change. That is the
			// worst shape a change feed can fail in -- nothing downstream ever learns. The SDK exposes
			// this delegate for exactly that reason, so a fault becomes a logged, readable event and
			// LastFeedError lets a health check answer "is this feed actually working?".
			.WithErrorNotification((leaseToken, exception) =>
			{
				Volatile.Write(ref _lastFeedError, exception);
				LogChangeFeedError(leaseToken, exception);
				return Task.CompletedTask;
			});

		_changeFeedProcessor = builder.Build();

		LogStartingAllVersionsProcessor(_options.ProcessorName, _cdcOptions.DatabaseId, _cdcOptions.ContainerId);

		await _changeFeedProcessor.StartAsync().ConfigureAwait(false);
	}

	/// <summary>
	/// Gets the most recent error the change feed reported, or <see langword="null"/> when it has reported none
	/// since this processor started.
	/// </summary>
	/// <value>
	/// The last exception the change feed surfaced for any lease, or <see langword="null"/> when none has been
	/// surfaced.
	/// </value>
	/// <remarks>
	/// A change feed processor runs on background tasks, so a fault inside the feed loop does not surface from
	/// <see cref="StartAsync"/> and does not stop the processor object. Read this to tell a feed that is
	/// delivering nothing because nothing changed from one that is delivering nothing because it is broken --
	/// the two are otherwise indistinguishable from outside. A non-null value means at least one lease stopped
	/// making progress; the value is not cleared, because the fact that a fault occurred stays true.
	/// </remarks>
	public Exception? LastFeedError => Volatile.Read(ref _lastFeedError);

	/// <summary>
	/// Stops the AllVersionsAndDeletes change feed processor.
	/// </summary>
	/// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
	/// <returns>A task representing the asynchronous stop operation.</returns>
	public async Task StopAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (_changeFeedProcessor is not null)
		{
			LogStoppingAllVersionsProcessor(_options.ProcessorName);
			await _changeFeedProcessor.StopAsync().ConfigureAwait(false);
		}
	}

	/// <inheritdoc />
	public async ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;

		if (_changeFeedProcessor is not null)
		{
			try
			{
				await _changeFeedProcessor.StopAsync().ConfigureAwait(false);
			}
			catch (InvalidOperationException)
			{
				// Processor was never started - safe to ignore
			}
		}
	}

	private async Task HandleChangesAsync(
		IReadOnlyCollection<ChangeFeedItem<JsonDocument>> changes,
		Func<CosmosDbDataChangeEvent, CancellationToken, Task> eventHandler,
		CancellationToken cancellationToken)
	{
		LogBatchReceived(_options.ProcessorName, changes.Count);

		foreach (var change in changes)
		{
			var changeEvent = ParseAllVersionsChangeEvent(change);
			await eventHandler(changeEvent, cancellationToken).ConfigureAwait(false);
		}
	}

	private CosmosDbDataChangeEvent ParseAllVersionsChangeEvent(ChangeFeedItem<JsonDocument> change)
	{
		var metadata = change.Metadata;
		var current = change.Current;
		var previous = change.Previous;

		// The operation type is the feed's own statement of what happened, never inferred from which images
		// are present: a delete carries no current image, and a replace may carry no previous one.
		var changeType = metadata?.OperationType switch
		{
			ChangeFeedOperationType.Create => CosmosDbDataChangeType.Insert,
			ChangeFeedOperationType.Delete => CosmosDbDataChangeType.Delete,
			_ => CosmosDbDataChangeType.Update,
		};

		// A delete has no document, so its id and partition key come from the change's metadata.
		var source = current ?? previous;
		var documentId = metadata?.Id;
		if (string.IsNullOrEmpty(documentId) && source is not null
			&& source.RootElement.TryGetProperty("id", out var idProp))
		{
			documentId = idProp.GetString();
		}

		string? partitionKey = null;
		var partitionKeyKind = CosmosDbPartitionKeyKind.None;
		if (source is not null)
		{
			// Same single shared resolver as the incremental processor: one implementation of what a
			// partition-key path means, so the two paths cannot drift apart again.
			partitionKey = CosmosDbPartitionKeyExtractor.Extract(
				source.RootElement,
				_cdcOptions.PartitionKeyPath,
				out partitionKeyKind);
		}

		// Not an else: a delete can arrive with an image that is present and empty, and an image without the key
		// says nothing about a change whose metadata states it.
		if (partitionKey is null && metadata?.PartitionKey is { Count: > 0 } metadataKey)
		{
			using var keyDocument = ToJsonDocument(metadataKey);
			partitionKey = CosmosDbPartitionKeyExtractor.Extract(
				keyDocument.RootElement,
				_cdcOptions.PartitionKeyPath,
				out partitionKeyKind);
		}

		var timestamp = metadata is not null && metadata.ConflictResolutionTimestamp != default
			? new DateTimeOffset(DateTime.SpecifyKind(metadata.ConflictResolutionTimestamp, DateTimeKind.Utc))
			: DateTimeOffset.UtcNow;
		var lsn = metadata?.Lsn ?? 0;
		var position = CosmosDbCdcPosition.Now();

		return changeType switch
		{
			CosmosDbDataChangeType.Insert => CosmosDbDataChangeEvent.CreateInsert(
				position, documentId ?? string.Empty, partitionKey, current!, timestamp, lsn, null, partitionKeyKind),
			CosmosDbDataChangeType.Delete => CosmosDbDataChangeEvent.CreateDelete(
				position, documentId ?? string.Empty, partitionKey, previous, timestamp, lsn, partitionKeyKind),
			_ => CosmosDbDataChangeEvent.CreateUpdate(
				position, documentId ?? string.Empty, partitionKey, current!, previous, timestamp, lsn, null, partitionKeyKind),
		};
	}

	// The metadata names each partition-key property and its value; written out as a document it is read by the
	// same path resolver as a document's own properties. The values are JsonElement under the System.Text.Json
	// serializer this processor requires; anything else is written as its string form.
	private static JsonDocument ToJsonDocument(Dictionary<string, object> partitionKey)
	{
		var buffer = new System.Buffers.ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			writer.WriteStartObject();
			foreach (var (name, value) in partitionKey)
			{
				writer.WritePropertyName(name);
				switch (value)
				{
					case JsonElement element:
						element.WriteTo(writer);
						break;
					case null:
						writer.WriteNullValue();
						break;
					case bool flag:
						writer.WriteBooleanValue(flag);
						break;
					case double or float or long or int or decimal:
						writer.WriteRawValue(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!);
						break;
					default:
						writer.WriteStringValue(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture));
						break;
				}
			}

			writer.WriteEndObject();
		}

		return JsonDocument.Parse(buffer.WrittenMemory);
	}

	[LoggerMessage(DataCosmosDbEventId.ChangeFeedProcessorStarted, LogLevel.Information,
		"Starting AllVersionsAndDeletes CDC processor '{ProcessorName}' on {DatabaseId}/{ContainerId}")]
	private partial void LogStartingAllVersionsProcessor(string processorName, string databaseId, string containerId);

	[LoggerMessage(DataCosmosDbEventId.ChangeFeedProcessorStopped, LogLevel.Information,
		"Stopping AllVersionsAndDeletes CDC processor '{ProcessorName}'")]
	private partial void LogStoppingAllVersionsProcessor(string processorName);

	[LoggerMessage(DataCosmosDbEventId.ChangeFeedItemsProcessed, LogLevel.Debug,
		"AllVersionsAndDeletes processor '{ProcessorName}' received batch of {Count} changes")]
	private partial void LogBatchReceived(string processorName, int count);

	[LoggerMessage(DataCosmosDbEventId.ChangeFeedError, LogLevel.Error,
		"AllVersionsAndDeletes change feed reported an error on lease '{LeaseToken}'. The feed is not delivering "
		+ "changes for that lease. This mode requires an account with continuous backup enabled and the all "
		+ "versions and deletes feature turned on; an account without them accepts the subscription and yields "
		+ "no changes")]
	private partial void LogChangeFeedError(string leaseToken, Exception exception);
}
