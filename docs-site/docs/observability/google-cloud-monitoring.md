---
sidebar_position: 6
title: Google Cloud Monitoring Integration
description: Monitor Dispatch applications with Google Cloud Monitoring
---

# Google Cloud Monitoring Integration

Dispatch integrates with Google Cloud Monitoring for comprehensive observability of applications running on Cloud Run, GKE, Cloud Functions, and Compute Engine. This guide covers metrics, logging with Cloud Logging, tracing with Cloud Trace, and custom dashboards.

## Before You Start

- **.NET 10.0**
- A Google Cloud project with Monitoring API enabled
- Familiarity with [production observability](./production-observability.md) and [metrics reference](./metrics-reference.md)

## Installation

```bash
# Core observability
dotnet add package Excalibur.Dispatch.Observability

# Google Cloud Functions hosting
dotnet add package Excalibur.Dispatch.Hosting.GoogleCloudFunctions

# Google Pub/Sub transport (includes Cloud Monitoring metrics)
dotnet add package Excalibur.Dispatch.Transport.GooglePubSub

# OpenTelemetry Google Cloud exporters
dotnet add package OpenTelemetry.Exporter.GoogleCloud
dotnet add package Google.Cloud.Monitoring.V3
```

## Basic Configuration

### Enable Dispatch Observability

```csharp
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddDispatch(dispatch =>
{
    dispatch.UseObservability(options =>
    {
        options.Enabled = true;
        options.Export.ServiceName = "my-dispatch-service";
        options.Export.ServiceVersion = "1.0.0";
    });
});
```

### From Configuration

```csharp
builder.Services.AddDispatch(dispatch =>
{
    dispatch.UseObservability(builder.Configuration);
});
```

```json
{
  "Dispatch": {
    "Observability": {
      "Enabled": true,
      "Export": {
        "ServiceName": "my-dispatch-service",
        "ServiceVersion": "1.0.0",
        "OtlpEndpoint": "http://localhost:4317"
      }
    }
  }
}
```

## OpenTelemetry Integration

### Add Dispatch Metrics to OpenTelemetry

```csharp
using Excalibur.Dispatch.Observability.Metrics;

builder.Services.AddOpenTelemetry()
    .AddDispatchMetrics()      // Core Dispatch metrics
    .AddTransportMetrics()     // Transport-level metrics
    // Or add both at once:
    .AddAllDispatchMetrics();
```

### Available Metrics

#### Core Dispatch Metrics (`Excalibur.Dispatch`)

| Metric | Type | Description |
|--------|------|-------------|
| `dispatch.messages.processed` | Counter | Total messages processed |
| `dispatch.messages.duration` | Histogram | Processing duration in ms |
| `dispatch.messages.published` | Counter | Messages published |
| `dispatch.messages.failed` | Counter | Failed message processing |
| `dispatch.sessions.active` | Gauge | Active processing sessions |

#### Transport Metrics (`Excalibur.Dispatch.Transport`)

| Metric | Type | Description |
|--------|------|-------------|
| `dispatch.transport.errors_total` | Counter | Transport errors |
| `messaging.client.operation.duration` | Histogram | Send and receive duration in seconds (`messaging.operation.name` = `send` or `receive`) |
| `dispatch.transport.starts_total` | Counter | Transport starts |
| `dispatch.transport.stops_total` | Counter | Transport stops |
| `dispatch.transport.connection_status` | Gauge | Connection status |
| `dispatch.transport.pending_messages` | Gauge | Pending messages |

### Configure Cloud Trace

```csharp
builder.Services.AddOpenTelemetry()
    .AddAllDispatchMetrics()
    .WithTracing(tracing =>
    {
        tracing
            .AddSource("Excalibur.Dispatch")
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddGrpcClientInstrumentation()
            .AddOtlpExporter(otlp =>
            {
                otlp.Endpoint = new Uri("http://localhost:4317");
            });
    });
```

## Google Cloud Functions Integration

### Configure Cloud Functions Hosting

```csharp
builder.Services.AddGoogleCloudFunctionsServerless(options =>
{
    options.EnableColdStartOptimization = true;
    options.ExecutionTimeout = TimeSpan.FromSeconds(30);
    options.MemoryLimitMB = 512;
});
```

Deploy-plane concerns such as the runtime version, min/max instance counts, ingress settings,
and VPC connector are configured through your infrastructure-as-code (gcloud/Terraform) or the
Cloud Functions console — the messaging runtime does not read them, so they are not surfaced as
framework options.

### ServerlessHostOptions

```csharp
public sealed class ServerlessHostOptions
{
    // Preferred platform; null = auto-detect.
    public ServerlessPlatform? PreferredPlatform { get; set; }

    // Enable cold start optimization (default: true).
    public bool EnableColdStartOptimization { get; set; } = true;

    // Tracing/metrics/logging toggles (platform-provisioned).
    public ServerlessTelemetryOptions Telemetry { get; set; } = new();

    // Upper bound on a single invocation. Only ever shortens the platform's own remaining-time
    // budget (less a fixed cleanup reserve); null = run to the platform limit.
    public TimeSpan? ExecutionTimeout { get; set; }

    // Memory limit in MB; null = platform default.
    public int? MemoryLimitMB { get; set; }

    // Custom environment variables.
    public IDictionary<string, string> EnvironmentVariables { get; }
}
```

### Cloud Function with Dispatch

```csharp
using Google.Cloud.Functions.Framework;
using Google.Events.Protobuf.Cloud.PubSub.V1;

public class Function : ICloudEventFunction<MessagePublishedData>
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IDispatcher _dispatcher;

    public Function()
    {
        var services = new ServiceCollection();

        services.AddDispatch(dispatch =>
        {
            dispatch.AddHandlersFromAssembly(typeof(Function).Assembly);
            dispatch.UseObservability(obs => obs.Export.ServiceName = "order-processor");
        });

        services.AddGoogleCloudFunctionsServerless();

        _serviceProvider = services.BuildServiceProvider();
        _dispatcher = _serviceProvider.GetRequiredService<IDispatcher>();
    }

    public async Task HandleAsync(CloudEvent cloudEvent, MessagePublishedData data, CancellationToken ct)
    {
        var messageData = data.Message?.TextData;
        if (string.IsNullOrEmpty(messageData)) return;

        var message = JsonSerializer.Deserialize<OrderMessage>(messageData);
        await _dispatcher.DispatchAsync(new ProcessOrderAction(message), ct);
    }
}
```

## Custom Metrics

Use standard `System.Diagnostics.Metrics` APIs to publish custom metrics. The OpenTelemetry SDK exports them to Cloud Monitoring automatically when configured with the OTLP exporter.

### Custom Metrics Example

```csharp
public class OrderProcessingService
{
    private static readonly Meter OrderMeter = new("OrderService");
    private static readonly Counter<long> OrdersProcessed = OrderMeter.CreateCounter<long>("orders.processed");
    private static readonly Counter<long> OrdersFailed = OrderMeter.CreateCounter<long>("orders.failed");
    private static readonly Histogram<double> OrderDuration = OrderMeter.CreateHistogram<double>("orders.duration_ms");

    private readonly ILogger<OrderProcessingService> _logger;

    public OrderProcessingService(
        ILogger<OrderProcessingService> logger)
    {
        _logger = logger;
        _logger = logger;
    }

    public async Task ProcessOrderAsync(Order order, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            await ProcessAsync(order, ct);

            // Record success metric
            OrdersProcessed.Add(1,
                new KeyValuePair<string, object?>("order_type", order.Type.ToString()),
                new KeyValuePair<string, object?>("region", order.Region));
        }
        catch (Exception ex)
        {
            OrdersFailed.Add(1);
            throw;
        }
        finally
        {
            // Record duration
            OrderDuration.Record(stopwatch.Elapsed.TotalMilliseconds);
        }
    }
}
```

## Google Pub/Sub Integration

When using Google Pub/Sub as a transport, additional metrics and telemetry are automatically collected.

### Configure Pub/Sub Transport

```csharp
builder.Services.AddGooglePubSubTransport("orders", pubsub =>
{
    pubsub.ProjectId("my-gcp-project")
          .TopicId("orders-topic")
          .SubscriptionId("orders-subscription")
          .ConfigureOptions(options =>
          {
              // Telemetry settings
              options.Telemetry.EnableOpenTelemetry = true;
              options.Telemetry.ExportToCloudMonitoring = true;
              options.Telemetry.TelemetryExportIntervalSeconds = 60;
          });
});
```

### GooglePubSubOptions

```csharp
public sealed class GooglePubSubOptions
{
    // Optional transport name
    public string? Name { get; set; }

    // Connection identity (project / topic / subscription)
    public PubSubConnectionOptions Connection { get; set; } = new();

    public bool EnableEncryption { get; set; }

    // Subscriber-side settings (pull, ack, flow control, dead letter)
    public PubSubSubscriberOptions Subscriber { get; set; } = new();

    // Telemetry / tracing settings
    public PubSubTelemetryOptions Telemetry { get; set; } = new();

    public Dictionary<Type, string> TopicMappings { get; }
    public GooglePubSubCloudEventOptions? CloudEvents { get; set; }
}

public sealed class PubSubConnectionOptions
{
    public string ProjectId { get; set; } = string.Empty;
    public string TopicId { get; set; } = string.Empty;
    public string SubscriptionId { get; set; } = string.Empty;
}

public sealed class PubSubSubscriberOptions
{
    public int MaxPullMessages { get; set; } = 100;
    public int AckDeadlineSeconds { get; set; } = 60;
    public bool EnableAutoAckExtension { get; set; } = true;
    public int MaxConcurrentAcks { get; set; } = 10;
    public int? MaxPayloadBytes { get; set; } = 10 * 1024 * 1024; // null opts out
    public bool EnableMessageOrdering { get; set; }
    public bool EnableExactlyOnceDelivery { get; set; }
    public PubSubDeadLetterOptions DeadLetter { get; set; } = new();
}

public sealed class PubSubTelemetryOptions
{
    public bool EnableOpenTelemetry { get; set; } = true;
    public bool ExportToCloudMonitoring { get; set; }
    public string? OtlpEndpoint { get; set; }
    public int TelemetryExportIntervalSeconds { get; set; } = 60;
    public Dictionary<string, string> TelemetryResourceLabels { get; set; }
}
```

### Pub/Sub with All Optimizations

```csharp
builder.Services.AddGooglePubSubTransport(pubsub =>
{
    pubsub.ProjectId("my-project");
    pubsub.TopicId("my-topic");
    pubsub.SubscriptionId("my-subscription");
    pubsub.ConfigureOptions(options =>
    {
        options.Telemetry.EnableOpenTelemetry = true;
        options.Telemetry.ExportToCloudMonitoring = true;
    });
});
```

### Pub/Sub-Specific Metrics

| Metric | Type | Description |
|--------|------|-------------|
| `pubsub.messages.enqueued` | Counter | Messages enqueued for processing |
| `pubsub.messages.processed` | Counter | Messages successfully processed |
| `pubsub.messages.failed` | Counter | Messages that failed processing |
| `pubsub.message.queue_time` | Histogram | Time messages spend in queue |
| `pubsub.message.processing_time` | Histogram | Message processing duration |
| `pubsub.batches.created` | Counter | Batches created |
| `pubsub.batches.completed` | Counter | Batches completed |
| `pubsub.batch.size` | Histogram | Batch sizes |
| `pubsub.connections.created` | Counter | Connections created |
| `pubsub.connections.closed` | Counter | Connections closed |
| `pubsub.flow_control.permits` | Gauge | Available flow control permits |
| `pubsub.flow_control.bytes` | Gauge | Available flow control bytes |
| `pubsub.worker.active_count` | Gauge | Active worker count |
| `pubsub.worker.utilization` | Gauge | Worker utilization percentage |

### IGooglePubSubMetrics Interface

```csharp
public interface IGooglePubSubMetrics
{
    void MessageEnqueued();
    void MessageDequeued(TimeSpan queueTime);
    void MessageProcessed(TimeSpan duration);
    void MessageFailed();
    void BatchCreated(int size);
    void BatchCompleted(int size, TimeSpan duration);
    void ConnectionCreated();
    void ConnectionClosed();
    void RecordFlowControl(int permits, int bytes);
}
```

## Cloud Monitoring Alerting Policies

### Recommended Alerting Policies

Create alerting policies in Google Cloud Console or via Terraform:

```hcl
# Terraform example
resource "google_monitoring_alert_policy" "dispatch_high_error_rate" {
  display_name = "Dispatch High Error Rate"
  combiner     = "OR"

  conditions {
    display_name = "Error rate exceeds threshold"

    condition_threshold {
      filter          = "metric.type=\"custom.googleapis.com/cloudmessaging/messages/failed\" AND resource.type=\"global\""
      duration        = "300s"
      comparison      = "COMPARISON_GT"
      threshold_value = 10

      aggregations {
        alignment_period   = "60s"
        per_series_aligner = "ALIGN_RATE"
      }
    }
  }

  notification_channels = [google_monitoring_notification_channel.email.name]
}

resource "google_monitoring_alert_policy" "dispatch_high_latency" {
  display_name = "Dispatch High Latency"
  combiner     = "OR"

  conditions {
    display_name = "P95 latency exceeds threshold"

    condition_threshold {
      filter          = "metric.type=\"custom.googleapis.com/cloudmessaging/messages/duration\" AND resource.type=\"global\""
      duration        = "300s"
      comparison      = "COMPARISON_GT"
      threshold_value = 5000

      aggregations {
        alignment_period     = "60s"
        per_series_aligner   = "ALIGN_PERCENTILE_95"
      }
    }
  }

  notification_channels = [google_monitoring_notification_channel.email.name]
}

resource "google_monitoring_alert_policy" "pubsub_dead_letter_depth" {
  display_name = "Pub/Sub Dead Letter Queue Depth"
  combiner     = "OR"

  conditions {
    display_name = "Dead letter queue depth exceeds threshold"

    condition_threshold {
      filter          = "metric.type=\"pubsub.googleapis.com/subscription/dead_letter_message_count\" AND resource.type=\"pubsub_subscription\""
      duration        = "300s"
      comparison      = "COMPARISON_GT"
      threshold_value = 100

      aggregations {
        alignment_period   = "60s"
        per_series_aligner = "ALIGN_MEAN"
      }
    }
  }

  notification_channels = [google_monitoring_notification_channel.email.name]
}
```

## Cloud Logging Queries

### Useful Log Explorer Queries

**Find failed message processing:**
```
resource.type="cloud_function" OR resource.type="cloud_run_revision"
severity>=ERROR
jsonPayload.message=~"Failed to process message"
```

**Analyze processing duration by message type:**
```
resource.type="cloud_function"
jsonPayload.message=~"Message processed"
| json messageType, duration
| GROUP BY messageType
| AGGREGATE AVG(duration), MAX(duration), MIN(duration)
```

**Track dead letter queue activity:**
```
resource.type="pubsub_subscription"
jsonPayload.message=~"Dead letter"
| json messageId, reason
| GROUP BY reason
| COUNT(*)
```

**Find correlation across services:**
```
labels."logging.googleapis.com/trace"="projects/my-project/traces/abc123"
| ORDER BY timestamp ASC
```

## Cloud Monitoring Dashboards

### Pre-built Dashboard JSON

```json
{
  "displayName": "Dispatch Message Processing",
  "gridLayout": {
    "columns": "2",
    "widgets": [
      {
        "title": "Message Throughput",
        "xyChart": {
          "dataSets": [
            {
              "timeSeriesQuery": {
                "timeSeriesFilter": {
                  "filter": "metric.type=\"custom.googleapis.com/cloudmessaging/messages/processed\"",
                  "aggregation": {
                    "alignmentPeriod": "60s",
                    "perSeriesAligner": "ALIGN_RATE"
                  }
                }
              }
            },
            {
              "timeSeriesQuery": {
                "timeSeriesFilter": {
                  "filter": "metric.type=\"custom.googleapis.com/cloudmessaging/messages/published\"",
                  "aggregation": {
                    "alignmentPeriod": "60s",
                    "perSeriesAligner": "ALIGN_RATE"
                  }
                }
              }
            }
          ]
        }
      },
      {
        "title": "Error Rate",
        "xyChart": {
          "dataSets": [
            {
              "timeSeriesQuery": {
                "timeSeriesFilter": {
                  "filter": "metric.type=\"custom.googleapis.com/cloudmessaging/messages/failed\"",
                  "aggregation": {
                    "alignmentPeriod": "60s",
                    "perSeriesAligner": "ALIGN_RATE"
                  }
                }
              }
            }
          ]
        }
      },
      {
        "title": "Processing Latency (P95)",
        "xyChart": {
          "dataSets": [
            {
              "timeSeriesQuery": {
                "timeSeriesFilter": {
                  "filter": "metric.type=\"custom.googleapis.com/cloudmessaging/messages/duration\"",
                  "aggregation": {
                    "alignmentPeriod": "60s",
                    "perSeriesAligner": "ALIGN_PERCENTILE_95"
                  }
                }
              }
            }
          ]
        }
      },
      {
        "title": "Pub/Sub Flow Control",
        "xyChart": {
          "dataSets": [
            {
              "timeSeriesQuery": {
                "timeSeriesFilter": {
                  "filter": "metric.type=\"custom.googleapis.com/cloudmessaging/pubsub/flow_control/permits\"",
                  "aggregation": {
                    "alignmentPeriod": "60s",
                    "perSeriesAligner": "ALIGN_MEAN"
                  }
                }
              }
            }
          ]
        }
      }
    ]
  }
}
```

## PubSubTelemetryProvider

For advanced telemetry needs, use the `PubSubTelemetryProvider`:

```csharp
public class MessageProcessingService
{
    private readonly PubSubTelemetryProvider _telemetry;

    public MessageProcessingService(PubSubTelemetryProvider telemetry)
    {
        _telemetry = telemetry;
    }

    public async Task ProcessMessageAsync(PubsubMessage message, string subscription, CancellationToken ct)
    {
        // Start distributed trace
        using var activity = _telemetry.RecordMessageReceived(message, subscription);

        var stopwatch = Stopwatch.StartNew();

        try
        {
            await ProcessAsync(message, ct);
            _telemetry.RecordMessageAcknowledged(message.MessageId, subscription, stopwatch.Elapsed);
        }
        catch (Exception ex)
        {
            _telemetry.RecordMessageNacked(message.MessageId, subscription, ex.GetType().Name);
            throw;
        }
    }
}
```

### Export to Cloud Monitoring

```csharp
// Manual export to Cloud Monitoring
await _telemetry.ExportToCloudMonitoringAsync(cancellationToken);
```

## Best Practices

### 1. Use Structured Logging

```csharp
_logger.LogInformation(
    "Processing message {MessageId} of type {MessageType} for tenant {TenantId}",
    message.Id,
    message.GetType().Name,
    context.GetTenantId());
```

### 2. Add Custom Labels

```csharp
_metricsCollector.RecordCounter("orders.processed", 1,
    new Dictionary<string, string>
    {
        ["environment"] = Environment.GetEnvironmentVariable("ENVIRONMENT") ?? "unknown",
        ["region"] = order.Region,
        ["order_type"] = order.Type.ToString()
    });
```

### 3. Configure Appropriate Log Retention

```csharp
// In Cloud Logging, configure log bucket retention
// Recommended: 30 days for detailed logs
// Recommended: 400 days for aggregated metrics
```

### 4. Enable Trace Sampling

Sampling is an OpenTelemetry SDK concern, not a transport setting — set the sampler on the tracer
provider. Trace context propagates automatically through `Activity`, so there is nothing to enable
for it.

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource("Excalibur.Dispatch")
        // Sample 10% of traces.
        .SetSampler(new TraceIdRatioBasedSampler(0.1)));
```

The transport's own telemetry switch is separate, and turns its instrumentation on or off:

```csharp
builder.Services.Configure<GooglePubSubOptions>("google-pubsub", options =>
{
    options.Telemetry.EnableOpenTelemetry = true;
});
```

### 5. Use Log-Based Metrics

Create log-based metrics in Cloud Monitoring for custom analysis:

```
# Create a log-based metric for slow message processing
filter: "resource.type=\"cloud_run_revision\" AND jsonPayload.duration > 5000"
metric_descriptor:
  type: "logging.googleapis.com/user/slow_message_processing"
  metric_kind: DELTA
  value_type: INT64
```

### 6. Set Up Error Reporting Integration

```csharp
// Errors logged with appropriate severity are automatically captured
_logger.LogError(exception,
    "Failed to process message {MessageId}: {ErrorType}",
    message.Id,
    exception.GetType().Name);
```

## Configuration Reference

### ContextObservabilityOptions

```csharp
public class ContextObservabilityOptions
{
    // Enable observability (default: false)
    public bool Enabled { get; set; }

    // Service name for telemetry
    public string ServiceName { get; set; } = "dispatch-service";

    // Service version
    public string ServiceVersion { get; set; } = "1.0.0";

    // OTLP endpoint for exporting telemetry
    public string? OtlpEndpoint { get; set; }

    // Export to Prometheus (default: false)
    public bool ExportToPrometheus { get; set; }

    // Export to Application Insights (default: false)
    public bool ExportToApplicationInsights { get; set; }

    // Application Insights connection string
    public string? ApplicationInsightsConnectionString { get; set; }

    // Custom resource attributes
    public Dictionary<string, string> ResourceAttributes { get; }
}
```

### GooglePubSubTelemetry Constants

```csharp
public static class GooglePubSubTelemetry
{
    // Activity source name for distributed tracing
    public const string ActivitySourceName = "Excalibur.Dispatch.Transport.GooglePubSub.PubSub";

    // OpenTelemetry tag names
    public static class Tags
    {
        public const string MessageId = "messaging.message_id";
        public const string OrderingKey = "messaging.ordering_key";
        public const string WorkerId = "messaging.worker_id";
        public const string Subscription = "messaging.destination";
        public const string Topic = "messaging.destination_kind";
        public const string ProjectId = "gcp.project_id";
        public const string BatchSize = "messaging.batch.message_count";
        public const string ErrorType = "error.type";
    }

    // Metric names
    public static class TelemetryMetrics
    {
        public const string MessagesEnqueued = "pubsub.messages.enqueued";
        public const string MessagesProcessed = "pubsub.messages.processed";
        public const string MessagesFailed = "pubsub.messages.failed";
        public const string QueueTime = "pubsub.message.queue_time";
        public const string ProcessingTime = "pubsub.message.processing_time";
        public const string WorkerUtilization = "pubsub.worker.utilization";
        public const string ActiveWorkers = "pubsub.worker.active_count";
    }
}
```

## Related Documentation

- [Health Checks](health-checks.md) - Application health monitoring
- [Observability Overview](index.md) - Distributed tracing and metrics setup
- [AWS CloudWatch](aws-cloudwatch.md) - AWS observability

## See Also

- [Production Observability](../observability/production-observability.md) — Operational best practices for monitoring Dispatch in production environments
- [Metrics Reference](../observability/metrics-reference.md) — Complete catalog of all OpenTelemetry metrics exposed by Dispatch
- [Google Cloud Functions Deployment](../deployment/google-cloud-functions.md) — Deploy Dispatch applications as Google Cloud Functions
