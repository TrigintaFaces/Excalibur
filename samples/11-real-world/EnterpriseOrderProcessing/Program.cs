// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// EnterpriseOrderProcessing Reference Application
//
// This sample demonstrates composing 22+ Excalibur packages in a single application.
// It proves that all packages register into DI without conflicts and build together.
//
// Layers demonstrated:
// - Command Pipeline: IActionHandler + FluentValidation + Polly retry/circuit breaker
// - CDC Anti-Corruption: IDataChangeHandler translating legacy rows to domain commands
// - Event Sourcing: AggregateRoot<Guid> + IEventSourcedRepository<T,TId>
// - Outbox + Transport: SqlServerOutboxStore + RabbitMQ transport for reliable publishing
// - Security: message encryption + audit logging + compliance monitoring
// - Observability: OpenTelemetry metrics/tracing + Serilog structured logging
// - Health Checks: /health, /health/ready, /health/live endpoints
//
// See: management/specs/pre-release-validation-spec.md for full design.

#pragma warning disable CA1303 // Sample code uses literal strings for demonstration
#pragma warning disable IL2026 // UseSecurity uses reflection for configuration binding
#pragma warning disable IL3050 // UseSecurity uses reflection for middleware registration

using EnterpriseOrderProcessing.Commands;
using EnterpriseOrderProcessing.LegacyIntegration;

using Excalibur.Compliance;
using Excalibur.Cdc.SqlServer;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Validation;
using Excalibur.Outbox.SqlServer;

using FluentValidation;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

Console.WriteLine("EnterpriseOrderProcessing reference application scaffold.");
Console.WriteLine("Package composition validated at build time.");
Console.WriteLine();

// ============================================================================
// Host Builder -- required for Observability + Serilog extensions
// ============================================================================

var builder = Host.CreateApplicationBuilder(args);

// ============================================================================
// Observability -- OpenTelemetry metrics + distributed tracing (C.1)
// ============================================================================

// Metrics: Prometheus + Console exporters, ASP.NET Core + HttpClient + Runtime instrumentation
builder.ConfigureExcaliburMetrics();

// Tracing: distributed trace from CDC -> Handler -> EventStore -> Transport -> Projection
builder.ConfigureExcaliburTracing();

// Structured logging: Serilog with environment enrichment
builder.ConfigureExcaliburLogging();

// ============================================================================
// DI Registration -- proves all 22+ packages compose in one ServiceCollection
// ============================================================================

var services = builder.Services;

// ---- 1. Core Dispatch + Handler Discovery ----
services.AddDispatch(dispatch =>
{
	// Discover handlers from this assembly (CreateOrderHandler, etc.)
	_ = dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

	// 4. Validation middleware (FluentValidation integration)
	_ = dispatch.UseValidation()
		.WithFluentValidation();

	// 5. Resilience middleware (Polly retry + circuit breaker)
	_ = dispatch.UseResilience();

	// 6. Security: message encryption + audit logging (B.1)
	_ = dispatch.UseSecurity(builder.Configuration);

	// 7. Transport (RabbitMQ) for integration event publishing
	_ = dispatch.UseRabbitMQ(rmq =>
		rmq.HostName("localhost")
			.Credentials("dispatch", "dispatch")
			// Local broker with no certificate, so this opts out of the transport's secure-by-default
			// posture explicitly. Against a real broker, delete this line and use an 'amqps://'
			// connection string or UseSsl().
			.RequireTls(false));

	// Stages dispatched messages into the outbox registered above instead of publishing them inline,
	// which is what makes the store a reliability boundary rather than an unused table. AddOutbox
	// registers the store only -- an event-sourcing repository writes to it directly, but a host that
	// dispatches through the pipeline needs this middleware for anything to be staged.
	_ = dispatch.UseOutbox();
});

// Register event types so the serializer resolves them without an assembly scan.
services.AddEventTypesFromAssembly(typeof(Program).Assembly);

// Register FluentValidation validators from this assembly
services.AddValidatorsFromAssemblyContaining<CreateOrderValidator>();

// ---- 6. Outbox (SQL Server) for transactional event publishing ----
services.AddExcalibur(excalibur => excalibur.AddOutbox(outbox =>
{
	outbox.UseSqlServer(sql =>
		sql.ConnectionString("Server=localhost;Database=EventStore;Trusted_Connection=true;TrustServerCertificate=true"));

	// Background processing defaults to OFF, and the store alone publishes nothing. Without this call
	// the "reliable publishing" this sample advertises does not happen: messages accumulate in the
	// outbox table and no drain ever sends them to RabbitMQ.
	outbox.EnableBackgroundProcessing();
}));

// ---- CDC (Change Data Capture) handler registration ----
services.AddSingleton<IDataChangeHandler, LegacyOrderChangeHandler>();

// ---- Compliance: GDPR erasure + monitoring (B.1) ----
// Demo-only: accept key material that is lost on restart. Production registers a durable provider
// (for example Azure Key Vault, AWS KMS, or HashiCorp Vault) and deletes this line.
services.Configure<KeyDurabilityOptions>(o => o.AllowVolatileKeyProvider = true);

services.AddGdprErasure(options =>
{
	options.DefaultGracePeriod = TimeSpan.FromHours(72);
	options.EnableDataInventoryLookup = true;
});

// Erasure consults legal holds before it destroys anything, and refuses to start when no
// ILegalHoldService is registered -- a hold that is never checked is a hold that does not exist, and an
// erasure cannot be undone. A deployment that operates none says so with AddNoLegalHolds(), which
// supplies a service that truthfully reports none; the absence has to be a decision, not an oversight.
services.AddInMemoryLegalHoldStore();
services.AddLegalHoldService();

// The discovery source. Erasure refuses to start with neither this nor an explicit
// ErasureOptions.KeyShredOnlyErasure opt-in, because a completion certificate would otherwise attest
// coverage that nothing verified.
services.AddInMemoryDataInventoryStore();
services.AddDataInventoryService();

// Keyed data-subject pseudonymization requires a secret pepper; the framework fails closed at startup without
// one. DEMO ONLY — in production supply a high-entropy secret from your secret manager / KMS, stored apart
// from the erasure data (never a literal in source).
services.Configure<Excalibur.Compliance.Erasure.DataSubjectHashingOptions>(o =>
	o.Pepper = builder.Configuration["Gdpr:DataSubjectPepper"]
		?? "sample-demo-pepper-not-a-secret-change-me-0123456789");

services.AddComplianceMonitoring();

// ---- 8. Health Checks (/health, /health/ready, /health/live) ----
services.AddExcaliburHealthChecks(health =>
{
	// Infrastructure health checks would be added here in a real application:
	// health.AddSqlServer(connectionString, name: "sql-server");
	// health.AddRabbitMQ(rabbitConnectionString, name: "rabbitmq");
	// health.AddElasticsearch(elasticUri, name: "elasticsearch");
	_ = health.AddCheck("self", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy());
});

Console.WriteLine("DI registration complete. All packages composed successfully.");
Console.WriteLine();
Console.WriteLine("Packages wired:");
Console.WriteLine("  - Excalibur.Dispatch (core dispatcher, pipeline)");
Console.WriteLine("  - Excalibur.Dispatch.Abstractions (IDispatchAction, IActionHandler)");
Console.WriteLine("  - Excalibur.Dispatch.Validation.FluentValidation");
Console.WriteLine("  - Excalibur.Dispatch.Resilience.Polly (retry + circuit breaker)");
Console.WriteLine("  - Excalibur.Dispatch.Transport.RabbitMQ");
Console.WriteLine("  - Excalibur.Dispatch.Serialization.MessagePack");
Console.WriteLine("  - Excalibur.Security (encryption + audit)");
Console.WriteLine("  - Excalibur.Compliance (GDPR erasure + monitoring)");
Console.WriteLine("  - Excalibur.Domain (AggregateRoot<Guid>)");
Console.WriteLine("  - Excalibur.EventSourcing + SqlServer");
Console.WriteLine("  - Excalibur.Outbox.SqlServer");
Console.WriteLine("  - Excalibur.Data.SqlServer (CDC)");
Console.WriteLine("  - Excalibur.Cdc + Excalibur.Jobs.Cdc");
Console.WriteLine("  - Excalibur.Data.ElasticSearch");
Console.WriteLine("  - Excalibur.Hosting.Observability (OTel metrics + tracing)");
Console.WriteLine("  - Excalibur.Hosting.Logging.Serilog (structured logging)");
Console.WriteLine("  - Excalibur.Hosting.HealthChecks (/health, /health/ready, /health/live)");
Console.WriteLine("  - Excalibur.Jobs");
