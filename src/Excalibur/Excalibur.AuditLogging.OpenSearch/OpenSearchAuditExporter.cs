// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Excalibur.Compliance;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Excalibur.AuditLogging.OpenSearch;

/// <summary>
/// Exports audit events to OpenSearch via the Bulk API.
/// </summary>
/// <remarks>
/// <para>
/// This exporter uses the OpenSearch Bulk API to efficiently index audit events.
/// Documents are indexed with time-based index names for easy lifecycle management.
/// </para>
/// <para>
/// Supports optional API key authentication and configurable refresh policies.
/// </para>
/// </remarks>
public sealed partial class OpenSearchAuditExporter : IAuditLogExporter
{
    private readonly HttpClient _httpClient;
    private readonly OpenSearchExporterOptions _options;
    private readonly ILogger<OpenSearchAuditExporter> _logger;
    private readonly Uri _bulkApiUri;

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenSearchAuditExporter"/> class.
    /// </summary>
    /// <param name="httpClient">The HTTP client for making requests.</param>
    /// <param name="options">The OpenSearch exporter options.</param>
    /// <param name="logger">The logger.</param>
    public OpenSearchAuditExporter(
        HttpClient httpClient,
        IOptions<OpenSearchExporterOptions> options,
        ILogger<OpenSearchAuditExporter> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;

        // Prefer NodeUrls for cluster support, fall back to single OpenSearchUrl.
        // The request is built against the first node as a template; per-attempt node failover
        // (round-robin across the cluster) is applied by NodeFailoverHandler in the HttpClient pipeline.
        var nodeUrls = _options.NodeUrls is { Count: > 0 }
            ? _options.NodeUrls
            : [_options.OpenSearchUrl!];

        _bulkApiUri = new Uri($"{nodeUrls[0].TrimEnd('/')}/_bulk?refresh={ToWireValue(_options.RefreshPolicy)}");
    }

    /// <inheritdoc />
    public string Name => "OpenSearch";

    /// <inheritdoc />
    public async Task<AuditExportResult> ExportAsync(
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);

        try
        {
            var ndjson = BuildBulkPayload([auditEvent]);
            using var response = await SendBulkAsync(ndjson, cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                LogAuditEventExported(auditEvent.EventId);

                return new AuditExportResult { Success = true, EventId = auditEvent.EventId, ExportedAt = DateTimeOffset.UtcNow };
            }

            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var isTransient = IsTransientStatusCode(response.StatusCode);

            LogAuditExportFailed(auditEvent.EventId, response.StatusCode, errorBody);

            return new AuditExportResult
            {
                Success = false,
                EventId = auditEvent.EventId,
                ExportedAt = DateTimeOffset.UtcNow,
                ErrorMessage = $"HTTP {(int)response.StatusCode}: {errorBody}",
                IsTransientError = isTransient
            };
        }
        catch (HttpRequestException ex)
        {
            LogAuditExportHttpError(ex, auditEvent.EventId);

            return new AuditExportResult
            {
                Success = false,
                EventId = auditEvent.EventId,
                ExportedAt = DateTimeOffset.UtcNow,
                ErrorMessage = ex.Message,
                IsTransientError = true
            };
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogAuditExportTimeout(ex, auditEvent.EventId);

            return new AuditExportResult
            {
                Success = false,
                EventId = auditEvent.EventId,
                ExportedAt = DateTimeOffset.UtcNow,
                ErrorMessage = "Request timed out",
                IsTransientError = true
            };
        }
    }

    /// <inheritdoc />
    public async Task<AuditExportBatchResult> ExportBatchAsync(
        IReadOnlyList<AuditEvent> auditEvents,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(auditEvents);

        if (auditEvents.Count == 0)
        {
            return new AuditExportBatchResult { TotalCount = 0, SuccessCount = 0, FailedCount = 0, ExportedAt = DateTimeOffset.UtcNow };
        }

        var failedEventIds = new List<string>();
        var errors = new Dictionary<string, string>();
        var successCount = 0;

        // Process in chunks if batch is larger than max batch size
        var chunks = auditEvents
            .Select((e, i) => new { Event = e, Index = i })
            .GroupBy(x => x.Index / _options.BulkBatchSize)
            .Select(g => g.Select(x => x.Event).ToList())
            .ToList();

        foreach (var chunk in chunks)
        {
            try
            {
                var result = await ExportChunkAsync(chunk, cancellationToken).ConfigureAwait(false);

                if (result.success)
                {
                    successCount += chunk.Count;
                }
                else
                {
                    foreach (var evt in chunk)
                    {
                        failedEventIds.Add(evt.EventId);
                        errors[evt.EventId] = result.errorMessage ?? "Unknown error";
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogAuditExportBatchChunkError(ex);

                foreach (var evt in chunk)
                {
                    failedEventIds.Add(evt.EventId);
                    errors[evt.EventId] = ex.Message;
                }
            }
        }

        LogAuditExportBatchSummary(auditEvents.Count, successCount, failedEventIds.Count);

        return new AuditExportBatchResult
        {
            TotalCount = auditEvents.Count,
            SuccessCount = successCount,
            FailedCount = failedEventIds.Count,
            ExportedAt = DateTimeOffset.UtcNow,
            FailedEventIds = failedEventIds.Count > 0 ? failedEventIds : null,
            Errors = errors.Count > 0 ? errors : null
        };
    }

    /// <inheritdoc />
    public async Task<AuditExporterHealthResult> CheckHealthAsync(CancellationToken cancellationToken)
    {
        var startTimestamp = Stopwatch.GetTimestamp();

        try
        {
            var primaryUrl = _options.NodeUrls is { Count: > 0 } ? _options.NodeUrls[0] : _options.OpenSearchUrl;
            var healthUri = new Uri($"{primaryUrl.TrimEnd('/')}/_cluster/health");
            using var request = new HttpRequestMessage(HttpMethod.Get, healthUri);
            ApplyAuthentication(request);

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

            var isHealthy = response.IsSuccessStatusCode;
            var elapsedMs = (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

            return new AuditExporterHealthResult
            {
                IsHealthy = isHealthy,
                ExporterName = Name,
                Endpoint = _options.OpenSearchUrl,
                LatencyMs = elapsedMs,
                CheckedAt = DateTimeOffset.UtcNow,
                ErrorMessage = isHealthy ? null : $"Unexpected status code: {response.StatusCode}",
                Diagnostics = new Dictionary<string, string>
                {
                    ["StatusCode"] = ((int)response.StatusCode).ToString(),
                    ["IndexPrefix"] = _options.IndexPrefix,
                    ["RefreshPolicy"] = ToWireValue(_options.RefreshPolicy)
                }
            };
        }
        catch (Exception ex)
        {
            LogHealthCheckFailed(ex);
            var elapsedMs = (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

            return new AuditExporterHealthResult
            {
                IsHealthy = false,
                ExporterName = Name,
                Endpoint = _options.OpenSearchUrl,
                LatencyMs = elapsedMs,
                CheckedAt = DateTimeOffset.UtcNow,
                ErrorMessage = ex.Message
            };
        }
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private string BuildBulkPayload(IReadOnlyList<AuditEvent> events)
    {
        var sb = new StringBuilder();

        foreach (var auditEvent in events)
        {
#pragma warning disable CA1308 // Search index names must be lowercase
            var indexName = $"{_options.IndexPrefix.ToLowerInvariant()}-{auditEvent.Timestamp:yyyy.MM.dd}";
#pragma warning restore CA1308
            var action = new BulkIndexAction
            {
                Index = new BulkActionMeta { IndexName = indexName, Id = auditEvent.EventId }
            };
            _ = sb.Append(JsonSerializer.Serialize(action, OpenSearchAuditJsonContext.Default.BulkIndexAction));
            _ = sb.Append('\n');

            var payload = CreatePayload(auditEvent, _options.ApplicationName);
            _ = sb.Append(JsonSerializer.Serialize(payload, OpenSearchAuditJsonContext.Default.OpenSearchAuditPayload));
            _ = sb.Append('\n');
        }

        return sb.ToString();
    }

    internal static OpenSearchAuditPayload CreatePayload(AuditEvent auditEvent, string? applicationName = null)
    {
        return new OpenSearchAuditPayload
        {
            EventId = auditEvent.EventId,
            EventType = auditEvent.EventType.ToString(),
            Action = auditEvent.Action,
            Outcome = auditEvent.Outcome.ToString(),
            Timestamp = auditEvent.Timestamp,
            ActorId = auditEvent.ActorId,
            ActorType = auditEvent.ActorType,
            ResourceId = auditEvent.ResourceId,
            ResourceType = auditEvent.ResourceType,
            ResourceClassification = auditEvent.ResourceClassification?.ToString(),
            TenantId = auditEvent.TenantId,
            CorrelationId = auditEvent.CorrelationId,
            SessionId = auditEvent.SessionId,
            IpAddress = auditEvent.IpAddress,
            UserAgent = auditEvent.UserAgent,
            Reason = auditEvent.Reason,
            Metadata = auditEvent.Metadata,
            EventHash = auditEvent.EventHash,
            ApplicationName = auditEvent.ApplicationName ?? applicationName
        };
    }

    private async Task<(bool success, string? errorMessage)> ExportChunkAsync(
        List<AuditEvent> events,
        CancellationToken cancellationToken)
    {
        var ndjson = BuildBulkPayload(events);
        using var response = await SendBulkAsync(ndjson, cancellationToken).ConfigureAwait(false);

        if (response.IsSuccessStatusCode)
        {
            return (true, null);
        }

        var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return (false, $"HTTP {(int)response.StatusCode}: {errorBody}");
    }

    // Sends the bulk payload once. Transient-fault retry and per-attempt node failover are owned by
    // the HttpClient pipeline (standard resilience handler + NodeFailoverHandler), configured in DI.
    private async Task<HttpResponseMessage> SendBulkAsync(
        string ndjson,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(ndjson);
        return await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private HttpRequestMessage CreateRequest(string ndjson)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, _bulkApiUri)
        {
            Content = new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson")
        };

        ApplyAuthentication(request);

        return request;
    }

    private void ApplyAuthentication(HttpRequestMessage request)
    {
        if (!string.IsNullOrEmpty(_options.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("ApiKey", _options.ApiKey);
        }
    }

    [LoggerMessage(OpenSearchAuditLoggingEventId.EventForwarded, LogLevel.Debug,
        "Exported audit event {EventId} to OpenSearch")]
    private partial void LogAuditEventExported(string eventId);

    [LoggerMessage(OpenSearchAuditLoggingEventId.ForwardFailedStatus, LogLevel.Warning,
        "Failed to export audit event {EventId} to OpenSearch. Status: {StatusCode}, Response: {Response}")]
    private partial void LogAuditExportFailed(string eventId, HttpStatusCode statusCode, string response);

    [LoggerMessage(OpenSearchAuditLoggingEventId.ForwardFailedHttpError, LogLevel.Error,
        "HTTP error exporting audit event {EventId} to OpenSearch")]
    private partial void LogAuditExportHttpError(Exception exception, string eventId);

    [LoggerMessage(OpenSearchAuditLoggingEventId.ForwardFailedTimeout, LogLevel.Error,
        "Timeout exporting audit event {EventId} to OpenSearch")]
    private partial void LogAuditExportTimeout(Exception exception, string eventId);

    [LoggerMessage(OpenSearchAuditLoggingEventId.ForwardFailedBatchChunk, LogLevel.Error,
        "Error exporting batch chunk to OpenSearch")]
    private partial void LogAuditExportBatchChunkError(Exception exception);

    [LoggerMessage(OpenSearchAuditLoggingEventId.BatchForwarded, LogLevel.Information,
        "Exported batch of {TotalCount} audit events to OpenSearch. Success: {SuccessCount}, Failed: {FailedCount}")]
    private partial void LogAuditExportBatchSummary(int totalCount, int successCount, int failedCount);

    [LoggerMessage(OpenSearchAuditLoggingEventId.HealthCheckFailed, LogLevel.Warning,
        "OpenSearch health check failed")]
    private partial void LogHealthCheckFailed(Exception exception);

    /// <summary>
    /// OpenSearch audit event payload.
    /// </summary>
    internal sealed class OpenSearchAuditPayload
    {
        [JsonPropertyName("event_id")] public string? EventId { get; init; }

        [JsonPropertyName("event_type")] public string? EventType { get; init; }

        [JsonPropertyName("action")] public string? Action { get; init; }

        [JsonPropertyName("outcome")] public string? Outcome { get; init; }

        [JsonPropertyName("@timestamp")] public DateTimeOffset Timestamp { get; init; }

        [JsonPropertyName("actor_id")] public string? ActorId { get; init; }

        [JsonPropertyName("actor_type")] public string? ActorType { get; init; }

        [JsonPropertyName("resource_id")] public string? ResourceId { get; init; }

        [JsonPropertyName("resource_type")] public string? ResourceType { get; init; }

        [JsonPropertyName("resource_classification")]
        public string? ResourceClassification { get; init; }

        [JsonPropertyName("tenant_id")] public string? TenantId { get; init; }

        [JsonPropertyName("correlation_id")] public string? CorrelationId { get; init; }

        [JsonPropertyName("session_id")] public string? SessionId { get; init; }

        [JsonPropertyName("ip_address")] public string? IpAddress { get; init; }

        [JsonPropertyName("user_agent")] public string? UserAgent { get; init; }

        [JsonPropertyName("reason")] public string? Reason { get; init; }

        [JsonPropertyName("metadata")] public IReadOnlyDictionary<string, string>? Metadata { get; init; }

        [JsonPropertyName("event_hash")] public string? EventHash { get; init; }

        [JsonPropertyName("application_name")] public string? ApplicationName { get; init; }
    }

    /// <summary>
    /// Bulk API index action wrapper.
    /// </summary>
    internal sealed class BulkIndexAction
    {
        [JsonPropertyName("index")] public BulkActionMeta? Index { get; init; }
    }

    /// <summary>
    /// Bulk API action metadata.
    /// </summary>
    internal sealed class BulkActionMeta
    {
        [JsonPropertyName("_index")] public string? IndexName { get; init; }

        [JsonPropertyName("_id")] public string? Id { get; init; }
    }

	/// <summary>
	/// Maps the configured policy onto the exact token the cluster's <c>refresh</c> query parameter accepts.
	/// </summary>
	/// <remarks>
	/// The ONE place a policy becomes text. Total over the enumeration, so an unrecognised value is not a
	/// reachable state rather than a case that falls through to a default nobody chose.
	/// </remarks>
	private static string ToWireValue(OpenSearchAuditRefreshPolicy policy) => policy switch
	{
		OpenSearchAuditRefreshPolicy.Immediate => "true",
		OpenSearchAuditRefreshPolicy.WaitFor => "wait_for",
		_ => "false",
	};

}
