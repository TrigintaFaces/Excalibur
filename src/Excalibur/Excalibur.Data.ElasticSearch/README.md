# Excalibur.Data.ElasticSearch

Elasticsearch data provider for the Excalibur framework, providing enterprise-grade document storage, full-text search, and projection management with comprehensive resilience, performance, and monitoring capabilities.

## Overview

This package provides Elasticsearch integration for Excalibur applications, enabling:

- **Document Storage**: Type-safe repository pattern with CRUD operations
- **Full-Text Search**: Rich query DSL support with aggregations
- **Index Management**: Lifecycle management, templates, and schema evolution
- **Projections**: Event sourcing projection support with rebuild capabilities
- **Resilience**: Circuit breaker, retry policies, and dead letter handling
- **Performance**: Connection pooling with configurable pool types and node sniffing
- **Monitoring**: OpenTelemetry integration, metrics, and health checks
- **Security**: API key, certificate, and basic authentication; security monitoring and alerting

Every C# example in this file is compiled against the package source, and every `ElasticSearch` configuration
example is bound to the options type with unknown keys refused, so what is shown here builds and binds.

## Installation

```bash
dotnet add package Excalibur.Data.ElasticSearch
```

**Dependencies:**
- `Elastic.Clients.Elasticsearch` (9.x)
- `Microsoft.Extensions.DependencyInjection`
- `Microsoft.Extensions.Options`

## Configuration

### Basic Connection

Name the node, or the nodes, in code:

```csharp
services.AddExcaliburElasticSearch(es => es.NodeUri(new Uri("https://localhost:9200")));
```

```csharp
services.AddExcaliburElasticSearch(es => es.NodeUris(
[
    new Uri("https://node1:9200"),
    new Uri("https://node2:9200"),
    new Uri("https://node3:9200"),
]));
```

### Connection From Configuration

The connection, its credentials and its timeouts are settings of `ElasticsearchConfigurationOptions`. Its
properties are init-only, so they are set by binding configuration, not by a `Configure` delegate:

```csharp
// Binds the "ElasticSearch" section, validates it at start-up and registers the client.
services.AddElasticsearchServices(configuration, registry: null);
```

```json
{
  "ElasticSearch": {
    "Url": "https://localhost:9200",
    "ConnectionPoolType": "Static",
    "EnableSniffing": false,
    "Connection": {
      "ApiKey": "your-api-key",
      "RequestTimeout": "00:00:30",
      "PingTimeout": "00:00:05",
      "MaximumConnectionsPerNode": 80,
      "SniffingInterval": "01:00:00"
    }
  }
}
```

### Elastic Cloud

```json
{
  "ElasticSearch": {
    "CloudId": "my-deployment:dXMtY2VudHJhbDE...",
    "Connection": {
      "ApiKey": "your-api-key"
    }
  }
}
```

In code, the builder takes the identifier together with the credentials. An Elastic Cloud identifier is not a
URL and a deployment is not reachable without credentials, so `CloudId` without them is refused when the
services are registered:

```csharp
services.AddExcaliburElasticSearch(es => es.CloudId(
    "my-deployment:dXMtY2VudHJhbDE...",
    new ApiKey("your-api-key")));
```

### Authentication Options

Set one of these under `ElasticSearch:Connection`.

#### API Key (Recommended)

```json
{
  "ElasticSearch": {
    "Connection": {
      "ApiKey": "your-api-key"
    }
  }
}
```

`Base64ApiKey` takes the same key already Base64-encoded.

#### Basic Authentication

```json
{
  "ElasticSearch": {
    "Connection": {
      "Username": "elastic",
      "Password": "your-password"
    }
  }
}
```

#### Certificate Fingerprint

```json
{
  "ElasticSearch": {
    "Connection": {
      "CertificateFingerprint": "A1:B2:C3:...",
      "DisableCertificateValidation": false
    }
  }
}
```

Keep `DisableCertificateValidation` false in production.

### Environment Variables

The same settings as environment variables, read by the configuration binding above:

```bash
ELASTICSEARCH__URL=https://localhost:9200
ELASTICSEARCH__CONNECTION__APIKEY=your-api-key
ELASTICSEARCH__CONNECTION__USERNAME=elastic
ELASTICSEARCH__CONNECTION__PASSWORD=your-password
```

### Your Own Client

To control every client setting yourself, build the client and hand it over:

```csharp
var settings = new ElasticsearchClientSettings(new Uri("https://localhost:9200"))
    .Authentication(new ApiKey("your-api-key"))
    .RequestTimeout(TimeSpan.FromSeconds(30));

services.AddExcaliburElasticSearch(es => es.Client(new ElasticsearchClient(settings)));
```

## Security

Two distinct secret-handling capabilities live in this package, and they are deliberately separate abstractions:

### Connection-credential storage

`IElasticsearchKeyStorage` stores the opaque credentials this package uses to authenticate to Elasticsearch
itself -- OAuth tokens, service-account secrets, passwords, API keys. An in-memory development store is wired
by default. To back it with Azure Key Vault instead, install the optional
**`Excalibur.Data.ElasticSearch.Azure`** package and call `AddAzureKeyVaultCredentialStorage(configuration)`
before registering authentication. That provider lives in its own package so this one does not put the Azure
SDK on consumers who never use Key Vault.

### Field-level encryption key management

Field-level encryption (`AddFieldEncryption()`) delegates key resolution and cryptographic operations entirely
to `Excalibur.Compliance`'s `IKeyManagementProvider` and `IEncryptionProviderRegistry` -- this package never
sees a raw encryption key. Call `AddKeyManagement(configuration)` to select a provider:

- `Local` -- the in-process development provider (`Excalibur.Compliance`'s `AddDevEncryption()`). Keys are lost on restart; never use in production.
- `AzureKeyVault` / `AwsKms` / `GoogleCloudKms` / `HashiCorpVault` -- register the corresponding `Excalibur.Compliance.Azure` / `.Aws` / `.Vault` package's key-management extension (e.g. `services.AddEncryption(e => e.UseKeyManagement<AzureKeyVaultProvider>())`) *before* calling `AddKeyManagement`; it is refused otherwise, so a cloud selection can never silently fall back to the development provider.

### Security monitoring and alerts

```csharp
// Binds "Elasticsearch:Security:Monitoring" and starts the alert-processing loop with the host.
services.AddSecurityMonitoring(configuration);
```

```csharp
// Inject IElasticsearchSecurityMonitor. Hand it every sign-in: a failed one is stored, and the one
// that reaches FailedLoginThreshold for its user within 30 days is detected and stored as a threat.
var analysis = await _monitor.AnalyzeAuthenticationEventAsync(signIn, ct);
if (analysis.HasError)
{
    _logger.LogError("Sign-in analysis failed: {Error}", analysis.ErrorMessage);
}

// Turn the threats detected in a window into stored, pending alerts. Throws if the threats cannot
// be read or an alert cannot be stored.
var alerts = await _monitor.GenerateSecurityAlertsAsync(
    new SecurityAlertRequest { StartTime = DateTimeOffset.UtcNow.AddHours(-1), EndTime = DateTimeOffset.UtcNow },
    ct);

// The hosted loop calls this every MonitoringInterval; each pending alert is processed once.
var processed = await _monitor.ProcessSecurityAlertsAsync(ct);
```

**The monitor owns its indices.** Each kind of document it stores or reads has an index named by
`SecurityMonitoringOptions.Indices`, and every request names that index; the client's default index and its
`DefaultMappingFor<T>` mappings are not consulted. Unset names are derived from one prefix:

| Setting (`Elasticsearch:Security:Monitoring:Indices`) | Default | Holds |
|---|---|---|
| `Prefix` | `excalibur-security` | the prefix of every name left unset |
| `Alerts` | `{Prefix}-alerts` | generated alerts and their processing status |
| `Threats` | `{Prefix}-threats` | detected threats |
| `SignIns` | `{Prefix}-signins` | the failed sign-ins handed to the monitor |
| `SecurityEvents` | `{Prefix}-events` | the security events the risk calculation reads; **your application stores these** |
| `MonitoringEvents` | `{Prefix}-monitoring` | monitored security events |
| `ThreatIndicators` | `{Prefix}-indicators` | threat intelligence indicators |

The names are validated when the host starts: a name Elasticsearch would reject, or two kinds of document
resolving to one index, stops the host. The monitor creates the alert, threat and sign-in indices with the
field mappings its own searches need.

**An alert is processed at least once, and never lost.** A generated alert is stored with the status
`Pending`. A processing pass claims it (`Claimed`, with the claiming instance and the instant), runs the
response, and then records the completion (`Processed`). Both writes are conditional on the alert not having
changed, so only one host holds a claim, and several hosts can run the loop against one alert index. A host
that stops after claiming leaves the alert `Claimed`; once `AlertClaimLeaseDuration` (five minutes by
default) has passed, the next pass on any host claims and processes it. The same happens when a response
throws.

**Your responders must be idempotent.** A response runs again when a host stopped between responding and
recording the completion, when a response threw, or when a response took longer than the lease and another
host took the alert over. The duplicate window is bounded by the lease: a second run of a response starts no
earlier than `AlertClaimLeaseDuration` after the claim, and only for an alert whose completion was never
recorded. Set the lease longer than your slowest response. The lease is measured by Elasticsearch's clock,
not by the hosts'.

**One alert per threat.** An alert's identifier is derived from the threat it reports. Generating alerts
again over the same window stores nothing new and raises `SecurityAlertGenerated` for nothing; the call
returns the alerts that already exist, as stored, with their current status.

**Failures surface.** A generated alert that is not stored, and a read of threats or claimable alerts that
Elasticsearch does not answer, throw `InvalidOperationException`. The hosted loop logs a failed alert pass as
an error (event id 106703) and a failed sign-in deletion as an error (event id 106704), and runs the next
pass after `MonitoringInterval`.

**The risk calculation reads at most 1000 security events** of the last 24 hours. When more match, it
calculates from 1000 of them and logs a warning that the read was cut.

**Stored sign-ins are personal data, and they are deleted after `SignInRetentionPeriod`.** A failed sign-in
handed to the monitor is stored whole: the event identifier, timestamp, user identifier, authentication
method, result, and whatever else you put in the `AuthenticationEvent` (IP address, user agent, session
identifier, location, failure reason, context). Successful sign-ins are not stored. The hosted loop deletes
stored sign-ins whose timestamp is older than `SignInRetentionPeriod` on every pass, up to 10,000 per pass.
The default is 30 days, the window sign-ins are counted over; a shorter period shortens that window to what
is still stored. Set it under `Elasticsearch:Security:Monitoring:SignInRetentionPeriod`. With monitoring
disabled (`Enabled: false`) the loop does not run and nothing is deleted. Threats and alerts are not deleted
by this package: apply a retention policy to those indices.

## Index Management

### Index Lifecycle Management

```csharp
public class IndexSetup
{
    private readonly IIndexLifecycleManager _lifecycleManager;

    public IndexSetup(IIndexLifecycleManager lifecycleManager) => _lifecycleManager = lifecycleManager;

    public async Task ConfigureIndexAsync(CancellationToken ct)
    {
        var policy = new IndexLifecyclePolicy
        {
            Hot = new HotPhaseConfiguration
            {
                Rollover = new RolloverConditions
                {
                    MaxAge = TimeSpan.FromDays(7),
                    MaxSize = "50gb",
                },
            },
            Warm = new WarmPhaseConfiguration { MinAge = TimeSpan.FromDays(30) },
            Delete = new DeletePhaseConfiguration { MinAge = TimeSpan.FromDays(90) },
        };

        await _lifecycleManager.CreateLifecyclePolicyAsync("my-policy", policy, ct);
    }
}
```

### Index Templates

```csharp
// Inject IIndexTemplateManager
var template = new IndexTemplateConfiguration
{
    IndexPatterns = ["logs-*"],
    Priority = 100,
};

await _templateManager.CreateOrUpdateTemplateAsync("my-template", template, ct);
```

## Projections

### Projection Store

```csharp
public class OrderProjection
{
    public string OrderId { get; set; } = string.Empty;
    public string CustomerId { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public DateTime LastModified { get; set; }
}
```

```csharp
services.AddElasticSearchProjectionStore<OrderProjection>(
    "https://localhost:9200",
    options => options.Index.IndexPrefix = "orders");
```

On first use, the store checks the concrete index against the declared projection mapping.
If application fields are missing, it adds them with `PUT _mapping` and verifies the result.
The account needs permission to update mappings when fields are added. A compatible index
requires no mapping write. Existing field conflicts and missing reserved projection position
metadata stop initialization before any mapping update.
Automatic additions support field types, object properties, multi-fields and the
scaling factor for scaled floats. Provision fields with other options such as
`ignore_above` explicitly before deploying. This prevents a concurrent initializer
from overwriting a field setting that another host just added.

Adding a mapping leaves existing documents unchanged. Replay or rebuild projections if older
documents need values for new fields. For an incompatible field type, migrate to a new index.

For a query host set `options.ReadOnly = true` in the projection store registration.
This overrides index creation and automatic field additions. The store validates the existing
mapping, rejects writes and rebuilds, and does not expose a search refresh barrier. The default
is writable. Register projection handlers and processing only on the writer. Use separate
Elasticsearch credentials to enforce the same permissions for direct clients.

### Projection Rebuild

```csharp
// Inject IProjectionRebuildManager, then state the CHANGE you are making. The mechanism follows
// from it, so you cannot pick one that cannot serve your change.

// A LIKE-FOR-LIKE MOVE -- same document shape, new index. Copies the documents, which is much
// cheaper than a replay. The target name becomes an alias on a new, dated index; the alias is
// created if it does not exist yet and moved if it does, so readers query the alias.
var move = ProjectionRebuildRequest.ForIndexMove(
    typeof(OrderProjection),
    sourceIndexName: "orders-v1",
    targetIndexName: "orders");

// A SHAPE CHANGE -- a new or renamed field. Re-folds from the event stream, which is the only
// mechanism that can populate a field no stored document carries. A copy would complete and leave
// the new field absent from every document.
var shapeChange = ProjectionRebuildRequest.ForEventRefold<OrderProjection>();

var result = await _rebuildManager.StartRebuildAsync(shapeChange, ct);

// A re-fold replays the whole stream and can run for a long time. The state stays in progress for
// its whole duration and reaches completed only once the replay has finished.
var status = await _rebuildManager.GetRebuildStatusAsync(result.OperationId, ct);
```

An index move names its target as an alias, so the target name must not be the name of an existing index. A
move whose alias cannot be created or moved finishes as failed, with the reason in the status.

For online shape changes, use a new `[ProjectionVersion]` and let normal projection processing populate its separate destination. `ForEventRefold` repairs the existing destination: first stop and drain all application writers, projection processors, competing rebuilds and readers; decommission every durable reader pointer that pins this generation; then configure `ProjectionRebuildOptions.OfflineRebuildAcknowledged = true`. The acknowledgement is an operator prerequisite, not a distributed lock. A refold does not remove obsolete rows whose keys no longer occur in retained events.


### Eventual Consistency Tracking

```csharp
// Inject IEventualConsistencyTracker
var eventId = Guid.NewGuid().ToString();
await _tracker.TrackWriteModelEventAsync(eventId, "order-1", "OrderCreated", DateTime.UtcNow, ct);
await _tracker.TrackReadModelProjectionAsync(eventId, nameof(OrderProjection), DateTime.UtcNow, ct);

// Check lag
var lag = await _tracker.GetConsistencyLagAsync(nameof(OrderProjection), ct);
if (!lag.IsWithinSLA)
{
    _logger.LogWarning("Projection lagging by {Events} events", lag.PendingEvents);
}
```

Tracking is diagnostic and does not fail the caller: a tracking write Elasticsearch does not accept is logged
as a warning naming the event or projection, and the call returns. Lag figures are then computed without that
write.

### Schema Evolution

```csharp
// Inject ISchemaEvolutionHandler
var comparison = await _schemaHandler.CompareSchemaAsync("orders-v1", "orders-v2", ct);

if (!comparison.IsBackwardsCompatible)
{
    var migrationRequest = new SchemaMigrationRequest
    {
        ProjectionType = nameof(OrderProjection),
        SourceIndex = "orders-v1",
        TargetIndex = "orders-v2",
        Strategy = MigrationStrategy.AliasSwitch,
        NewSchema = new Elastic.Clients.Elasticsearch.Mapping.Properties
        {
            { "orderId", new Elastic.Clients.Elasticsearch.Mapping.KeywordProperty() },
            { "status", new Elastic.Clients.Elasticsearch.Mapping.KeywordProperty() },
            { "total", new Elastic.Clients.Elasticsearch.Mapping.DoubleNumberProperty() },
        },
    };

    var plan = await _schemaHandler.PlanMigrationAsync(migrationRequest, ct);
    await _schemaHandler.ExecuteMigrationAsync(plan, ct);
}
```

## Resilience

```csharp
// The client plus retry, circuit breaker and timeouts, read from "ElasticSearch:Resilience".
services.AddResilientElasticsearchServices(configuration);

// The same, with metrics, tracing and request logging, read from "ElasticSearch:Monitoring".
services.AddMonitoredResilientElasticsearchServices(configuration);
```

Inject `IResilientElasticsearchClient` to send requests through the retry and the circuit breaker.

Those two registrations bind configuration by reflection, which a trimmed or Native AOT host cannot do: there
the settings stay unset and start-up fails saying so. Such a host builds the client and hands the settings
over:

```csharp
// No configuration binding: the form for a trimmed or Native AOT host.
var client = new ElasticsearchClient(new ElasticsearchClientSettings(new Uri("https://localhost:9200")));

services.AddMonitoredResilientElasticsearchServices(client, new ElasticsearchConfigurationOptions
{
    Resilience = new ElasticsearchResilienceOptions
    {
        Retry = new ElasticSearchRetryPolicyOptions { MaxAttempts = 3 },
    },
    Monitoring = new ElasticsearchMonitoringOptions
    {
        Tracing = new TracingOptions { Enabled = true },
    },
});
```

`AddResilientElasticsearchServices(client, options)` is the same without the monitoring.

### Circuit Breaker and Retry Policy

```json
{
  "ElasticSearch": {
    "Url": "https://localhost:9200",
    "Resilience": {
      "Enabled": true,
      "CircuitBreaker": {
        "Enabled": true,
        "MinimumThroughput": 10,
        "BreakDuration": "00:00:30",
        "SamplingDuration": "00:01:00",
        "FailureRatio": 0.5
      },
      "Retry": {
        "Enabled": true,
        "MaxAttempts": 3,
        "BaseDelay": "00:00:00.100",
        "MaxDelay": "00:00:30",
        "UseExponentialBackoff": true,
        "UseJitter": true
      },
      "Timeouts": {
        "SearchTimeout": "00:00:30",
        "IndexTimeout": "00:01:00",
        "BulkTimeout": "00:02:00",
        "DeleteTimeout": "00:00:30"
      }
    }
  }
}
```

`MinimumThroughput` is the number of requests in the sampling window before the breaker evaluates; it opens at
the `FailureRatio` and stays open for `BreakDuration`.

### Dead Letter Handling

```csharp
services.Configure<ElasticsearchDeadLetterOptions>(options =>
{
    options.DeadLetterIndexPrefix = "dead-letters";
    options.MaxRetryCount = 3;
    options.RetentionPeriod = TimeSpan.FromDays(30);

    // Needed on a trimmed or Native AOT host only: source-generated metadata for the document types
    // you dead-letter. A type it does not cover is refused there with a NotSupportedException.
    options.PayloadTypeInfoResolver = MyAppJsonContext.Default;
});

// The handler is not registered for you: register it, then inject it.
services.AddSingleton<ElasticsearchDeadLetterHandler>();
```

```csharp
await _deadLetters.HandleDeadLetterAsync(order, exception, ct);
```

## Monitoring

### OpenTelemetry Metrics

```csharp
services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddMeter("Excalibur.Data.ElasticSearch"))
    .WithTracing(tracing => tracing.AddSource("Excalibur.Data.ElasticSearch"));
```

### Monitoring Settings

```json
{
  "ElasticSearch": {
    "Url": "https://localhost:9200",
    "Monitoring": {
      "Enabled": true,
      "Level": "Standard",
      "Metrics": { "Enabled": true },
      "Tracing": { "Enabled": true, "RecordRequestResponse": false },
      "RequestLogging": {
        "Enabled": true,
        "LogFailuresOnly": true,
        "LogRequestBody": false,
        "LogResponseBody": false,
        "MaxBodySizeBytes": 1024
      },
      "Performance": {
        "Enabled": true,
        "SlowOperationThreshold": "00:00:01",
        "SamplingRate": 0.1
      }
    }
  }
}
```

**What a monitored operation is labelled with.** The trace, the metrics and the request log of an operation
sent through the monitored client carry the index and, for a single-document operation, the document
identifier that the request itself names. A request that names neither (a bulk request that names its index
per operation, a health check) carries neither label: nothing is guessed. The labels are read from the
request's own properties, without reflection, so they are the same on a trimmed or Native AOT host.

**Bodies.** A request body, when `LogRequestBody` or `Tracing:RecordRequestResponse` is on, is the request as
the client's own serializer writes it. A response body is the one Elasticsearch sent, and is recorded only
when the client captured it (`DisableDirectStreaming` on the client settings or the request). A body that
cannot be produced is left out and the operation is unaffected. Logged bodies are redacted to
`AllowedBodyProperties` and bounded by `MaxBodySizeBytes`.

## Health Checks

```csharp
services.AddHealthChecks()
    .AddElasticHealthCheck("elasticsearch", timeout: TimeSpan.FromSeconds(10));
```

The check reports unhealthy when the cluster cannot be reached and carries the tags `Feedback` and `Database`.

## Repository Pattern

### Define Repository

```csharp
public class Order
{
    public string Id { get; set; } = string.Empty;
    public string CustomerId { get; set; } = string.Empty;
}

public class OrderRepository : ElasticRepositoryBase<Order>
{
    public OrderRepository(ElasticsearchClient client)
        : base(client, "orders")
    {
    }

    public async Task<IReadOnlyCollection<Order>> FindByCustomerAsync(string customerId, CancellationToken ct)
    {
        var response = await SearchAsync(
            new SearchRequestDescriptor<Order>().Query(q => q.Term(t => t.Field("customerId").Value(customerId))),
            ct);
        return response.Documents;
    }
}
```

### Register and Use

```csharp
services.AddScoped<OrderRepository>();
```

```csharp
public class OrderService
{
    private readonly OrderRepository _orders;

    public OrderService(OrderRepository orders) => _orders = orders;

    public Task<Order?> GetAsync(string id, CancellationToken ct) => _orders.GetByIdAsync(id, ct);
}
```

## Troubleshooting

### Common Issues

The repository and client wrappers of this package report failures as exceptions from
`Excalibur.Data.ElasticSearch.Exceptions` (for example `ElasticsearchSearchException`,
`ElasticsearchIndexingException`, `ElasticsearchGetByIdException`); the exception the transport raised, when
there is one, is the inner exception.

#### Connection Refused

The inner exception reports that no node could be reached.

**Solutions:**
- Verify Elasticsearch is running
- Check URL and port configuration
- Verify firewall allows connections
- Check certificate fingerprint for HTTPS

#### Authentication Failed

The response status is `401 Unauthorized`.

**Solutions:**
- Verify API key or credentials
- Check user has required permissions
- Ensure authentication method matches server configuration

#### Index Not Found

The response status is `404` with the error type `index_not_found_exception`.

**Solutions:**
- Verify index exists: `GET /_cat/indices`
- Check index name spelling (case-sensitive)
- Create index if using auto-create

### Logging Configuration

```json
{
  "Logging": {
    "LogLevel": {
      "Excalibur.Data.ElasticSearch": "Debug",
      "Elastic.Transport": "Warning"
    }
  }
}
```

## Complete Configuration Reference

```json
{
  "ElasticSearch": {
    "Url": "https://localhost:9200",
    "Urls": [ "https://node1:9200", "https://node2:9200" ],
    "CloudId": null,
    "ConnectionPoolType": "Static",
    "EnableSniffing": false,
    "Connection": {
      "Username": null,
      "Password": null,
      "ApiKey": "your-api-key",
      "Base64ApiKey": null,
      "CertificateFingerprint": null,
      "DisableCertificateValidation": false,
      "RequestTimeout": "00:00:30",
      "PingTimeout": "00:00:05",
      "MaximumConnectionsPerNode": 80,
      "SniffingInterval": "01:00:00"
    },
    "Resilience": { "Enabled": true },
    "Monitoring": { "Enabled": true },
    "Projections": { "IndexPrefix": "projections" }
  }
}
```

The security monitor has a section of its own, bound by `AddSecurityMonitoring(configuration)`:

```json
{
  "Elasticsearch": {
    "Security": {
      "Monitoring": {
        "Enabled": true,
        "AutomatedResponseEnabled": false,
        "MonitoringInterval": "00:05:00",
        "FailedLoginThreshold": 5,
        "StoreAlertsInElasticsearch": true,
        "AlertClaimLeaseDuration": "00:05:00",
        "SignInRetentionPeriod": "30.00:00:00",
        "Indices": {
          "Prefix": "excalibur-security"
        }
      }
    }
  }
}
```

## See Also

- [Elasticsearch Official Documentation](https://www.elastic.co/guide/en/elasticsearch/reference/current/index.html)
- [Elastic.Clients.Elasticsearch NuGet](https://www.nuget.org/packages/Elastic.Clients.Elasticsearch)

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
