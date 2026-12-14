// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Text.Json;

using Excalibur.Data.ElasticSearch.Internal;

using Excalibur.Dispatch;

namespace Excalibur.Inbox.ElasticSearch;

public sealed partial class ElasticsearchInboxStore
{
	private const string RecoveryDispositionScript = """
		if ((ctx._source.status != params.failed && ctx._source.status != params.processing)
			|| ctx._source.retryCount != params.expectedRetryCount
			|| (ctx._source.recoveryDisposition != null && ctx._source.recoveryDisposition != 0)
			|| (params.leased && (ctx._source.status != params.processing || ctx._source.leaseToken != params.token))) {
			ctx.op = 'noop'; return;
		}
		ctx._source.status = params.failed;
		ctx._source.recoveryDisposition = params.disposition;
		ctx._source.lastError = params.error;
		if (params.recordFailure) {
			ctx._source.retryCount = params.nextCount;
			ctx._source.lastAttemptAt = params.at;
		}
		ctx._source.remove('leaseToken');
		ctx._source.remove('leaseExpiresAt');
		""";

	/// <inheritdoc/>
	public ValueTask<InboxRetryLease?> TryAcquireRecoveryLeaseAsync(
		string messageId, string handlerType, TimeSpan leaseDuration, DateTimeOffset lastAttemptBefore,
		CancellationToken cancellationToken) =>
		AcquireLeaseAsync(messageId, handlerType, leaseDuration, null, lastAttemptBefore, cancellationToken, recoveryOnly: true);

	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsRecoveryEntriesAsync(
		DateTimeOffset? olderThan, int batchSize, CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
		await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);
		var response = await FrameworkDocumentTransport.SearchAsync(
			_client, _options.IndexName,
			body =>
			{
				body.WriteNumber("size", batchSize);
				body.WriteStartObject("query");
				body.WriteStartObject("bool");
				body.WriteStartArray("filter");
				WriteUnmarkedRecoveryFilter(body);
				if (olderThan.HasValue)
				{
					WriteRecoveryAgeFilter(body, olderThan.Value);
				}

				body.WriteEndArray();
				body.WriteStartArray("should");
				WriteStatusTerm(body, InboxStatus.Failed);
				body.WriteStartObject();
				body.WriteStartObject("bool");
				body.WriteStartArray("filter");
				WriteStatusTerm(body, InboxStatus.Processing);
				WriteLessThan(body, "leaseExpiresAt", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
				body.WriteEndArray();
				body.WriteEndObject();
				body.WriteEndObject();
				body.WriteEndArray();
				body.WriteNumber("minimum_should_match", 1);
				body.WriteEndObject();
				body.WriteEndObject();
			},
			ElasticsearchInboxJson.Document, scroll: null, cancellationToken).ConfigureAwait(false);
		if (!response.Success)
		{
			throw new InvalidOperationException($"Failed to search inbox recovery entries: {response.DebugInformation}");
		}

		return response.Hits.Select(hit => FromDocument(hit.Source));
	}

	/// <inheritdoc/>
	public ValueTask<bool> RecordRecoveryDispositionAsync(
		string messageId, string handlerType, InboxRetryLease lease, InboxRecoveryDisposition disposition,
		bool recordFailure, string errorMessage, CancellationToken cancellationToken) =>
		RecordRecoveryDispositionCoreAsync(CurrentTenantPartition, messageId, handlerType, lease.RetryCount,
			lease.Token, disposition, recordFailure, errorMessage, cancellationToken);

	/// <inheritdoc/>
	public ValueTask<bool> RecordRecoveryDispositionAsync(
		KeyedTenantPartition tenant, string messageId, string handlerType, int expectedRetryCount,
		InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken) =>
		RecordRecoveryDispositionCoreAsync(tenant, messageId, handlerType, expectedRetryCount,
			null, disposition, recordFailure, errorMessage, cancellationToken);

	private async ValueTask<bool> RecordRecoveryDispositionCoreAsync(
		KeyedTenantPartition tenant, string messageId, string handlerType, int expectedRetryCount, LeaseToken? lease,
		InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);
		ArgumentOutOfRangeException.ThrowIfNegative(expectedRetryCount);
		if (disposition is not (InboxRecoveryDisposition.DeadLetterAcknowledged or InboxRecoveryDisposition.Discarded))
		{
			throw new ArgumentOutOfRangeException(nameof(disposition));
		}

		if (recordFailure && expectedRetryCount == int.MaxValue)
		{
			throw new ArgumentOutOfRangeException(nameof(expectedRetryCount));
		}

		cancellationToken.ThrowIfCancellationRequested();
		if (lease.HasValue && string.IsNullOrEmpty(lease.Value.Value))
		{
			return false;
		}

		await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);
		var docId = ComposeDocumentId(tenant.TenantId, messageId, handlerType);
		for (var attempt = 0; attempt < ReleaseMaxRetries; attempt++)
		{
			var response = await InboxDocumentTransport.UpdateByScriptAsync(
				_client, _options.IndexName, docId, RecoveryDispositionScript,
				parameters =>
				{
					parameters.WriteNumber("failed", (int)InboxStatus.Failed);
					parameters.WriteNumber("processing", (int)InboxStatus.Processing);
					parameters.WriteNumber("expectedRetryCount", expectedRetryCount);
					parameters.WriteBoolean("leased", lease.HasValue);
					parameters.WriteString("token", lease?.Value ?? string.Empty);
					parameters.WriteNumber("disposition", (int)disposition);
					parameters.WriteBoolean("recordFailure", recordFailure);
					parameters.WriteString("error", errorMessage);
					if (recordFailure)
					{
						parameters.WriteNumber("nextCount", checked(expectedRetryCount + 1));
						parameters.WriteString("at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
					}
				},
				upsert: null, RefreshQuery, cancellationToken).ConfigureAwait(false);
			if (response.Success)
			{
				return response.Result == "updated";
			}

			if (response.StatusCode == 404)
			{
				return false;
			}

			if (response.StatusCode != 409)
			{
				throw new InvalidOperationException($"Failed to record inbox recovery disposition: {response.DebugInformation}");
			}
		}

		throw ContendedWrite("record recovery disposition on", messageId, handlerType);
	}

	private static void WriteUnmarkedRecoveryFilter(Utf8JsonWriter writer)
	{
		writer.WriteStartObject();
		writer.WriteStartObject("bool");
		writer.WriteStartArray("should");
		writer.WriteStartObject();
		writer.WriteStartObject("term");
		writer.WriteNumber("recoveryDisposition", 0);
		writer.WriteEndObject();
		writer.WriteEndObject();
		WriteMissingRecoveryField(writer, "recoveryDisposition");
		writer.WriteEndArray();
		writer.WriteNumber("minimum_should_match", 1);
		writer.WriteEndObject();
		writer.WriteEndObject();
	}

	private static void WriteRecoveryAgeFilter(Utf8JsonWriter writer, DateTimeOffset olderThan)
	{
		writer.WriteStartObject();
		writer.WriteStartObject("bool");
		writer.WriteStartArray("should");
		WriteMissingRecoveryField(writer, "lastAttemptAt");
		writer.WriteStartObject();
		writer.WriteStartObject("range");
		writer.WriteStartObject("lastAttemptAt");
		writer.WriteString("lt", olderThan.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
		writer.WriteEndObject();
		writer.WriteEndObject();
		writer.WriteEndObject();
		writer.WriteEndArray();
		writer.WriteNumber("minimum_should_match", 1);
		writer.WriteEndObject();
		writer.WriteEndObject();
	}

	private static void WriteMissingRecoveryField(Utf8JsonWriter writer, string field)
	{
		writer.WriteStartObject();
		writer.WriteStartObject("bool");
		writer.WriteStartObject("must_not");
		writer.WriteStartObject("exists");
		writer.WriteString("field", field);
		writer.WriteEndObject();
		writer.WriteEndObject();
		writer.WriteEndObject();
		writer.WriteEndObject();
	}
}
