// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// Compliance Audit Logging Sample
// ================================
// This sample demonstrates compliance audit logging for SOC2, HIPAA, and GDPR:
// - Command/query logging with timestamps
// - User identity capture
// - Sensitive field redaction (PII, PCI)
// - Structured audit log output
//
// Prerequisites:
// 1. Run the sample: dotnet run

#pragma warning disable CA1303 // Sample code uses literal strings
#pragma warning disable CA1506 // Sample has high coupling by design

using AuditLoggingSample;
using AuditLoggingSample.Messages;
using AuditLoggingSample.Middleware;

using Excalibur.AuditLogging;
using Excalibur.Compliance;

using Excalibur.Outbox.InMemory;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Messaging;
using Excalibur.Security;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.ErrorHandling;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Build configuration
var builder = new HostApplicationBuilder(args);

// Add appsettings.json configuration
builder.Configuration.AddJsonFile("appsettings.json", optional: true, reloadOnChange: true);

// Configure logging for visibility
builder.Services.AddLogging(logging =>
{
	_ = logging.AddConsole();
	_ = logging.SetMinimumLevel(LogLevel.Information);
});

// ============================================================
// Configure Dispatch with audit logging middleware
// ============================================================
builder.Services.AddDispatch(dispatch =>
{
	_ = dispatch.AddHandlersFromAssembly(typeof(Program).Assembly);

	// Register JSON serializer via the builder serialization API

	// Configure security auditing (encryption, signing, rate limiting, validation)
	_ = dispatch.UseSecurity(builder.Configuration);

	// Register the sample's custom audit logging middleware in the pipeline
	_ = dispatch.UseMiddleware<AuditLoggingMiddleware>();

	// The inbox store and hosted drain registered below do nothing without this call: UseInbox is what
	// places the middleware that suppresses an already-handled message. This sample dispatches
	// in-process, so there is no redelivery to suppress -- the call is here so the three registrations
	// form a working whole rather than an inert one a reader might copy.
	_ = dispatch.UseInbox();
});

// ============================================================
// Configure outbox/inbox for reliable messaging
// ============================================================
// AddInMemoryOutboxStore() is the in-memory provider's own entry point. The generic
// AddOutbox<TStore>() cannot be used with it: the store's constructor is internal, so container
// activation has nothing public to call and the host fails to start.
// The audit trail itself: a hash-chained store, and the key its records are signed with.
builder.Services.AddSingleton<IAuditSigningKeyProvider, ProcessLifetimeSigningKeyProvider>();
builder.Services.AddAuditLogging();

builder.Services.AddInMemoryOutboxStore();
builder.Services.AddInMemoryInboxStore();
// The inbox/outbox processors require an EXPLICIT dead-letter decision. There is no default, so
// that no deployment can ever silently discard a message it failed to deliver. This sample chooses
// discard because it has no durable store to dead-letter into; a real deployment should register a
// durable queue instead -- AddSqlServerDeadLetterQueue(o => o.ConnectionString = ...) -- so
// exhausted messages are kept for inspection and replay rather than dropped. SQL Server is the
// only durable IDeadLetterQueue the framework ships; on any other store, implement the interface.
builder.Services.AddSingleton<IDeadLetterQueue>(NullDeadLetterQueue.Instance);

builder.Services.AddInboxHostedService();

// AddOutboxHostedService() is deliberately NOT called here.
//
// The outbox background service drains staged messages through an IOutboxPublisher, and a
// publisher needs a transport (Kafka, RabbitMQ, Azure Service Bus, ...). This sample registers the
// in-memory outbox store to show the composition shape, but nothing is staged into it: staging takes
// dispatch.UseOutbox() on the pipeline or an event-sourced repository that writes the store, and this
// sample wires neither. It registers no transport either, so starting the drain would abort startup:
//   Unable to resolve service for type 'Excalibur.Dispatch.IOutboxPublisher'
// Register the transport and AddOutboxHostedService() together -- see
// samples/04-reliability/OutboxPattern for the full stage-and-drain path.

// ============================================================
// Build and start the host
// ============================================================
using var host = builder.Build();

var logger = host.Services.GetRequiredService<ILogger<Program>>();
var securityEventLogger = host.Services.GetRequiredService<ISecurityEventLogger>();
var dispatcher = host.Services.GetRequiredService<IDispatcher>();
var context = DispatchContextInitializer.CreateDefaultContext();

// Add user context for audit logging.
// Input validation accepts a user id that is either a GUID or 3-50 alphanumeric characters, so a
// hyphenated id is rejected and the dispatch throws before the handler runs.
context.SetItem("User:MessageId", "user12345");
context.SetItem("Client:IP", "192.168.1.100");
context.SetItem("Client:UserAgent", "AuditLoggingSample/1.0");

logger.LogInformation("Starting Compliance Audit Logging Sample...");
logger.LogInformation("Demonstrating audit logging with PII redaction");

await host.StartAsync().ConfigureAwait(false);

// ============================================================
// Demonstrate command logging with PII redaction
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== Command Audit Logging Demo ===");

// Create an order (demonstrates basic audit logging)
var createOrder = new CreateOrderCommand(
	OrderId: "ORD-2026-001",
	CustomerId: "CUST-12345",
	CustomerEmail: "john.doe@example.com",
	TotalAmount: 299.99m,
	CreditCardLast4: "1234");

logger.LogInformation("Dispatching CreateOrderCommand...");
await dispatcher.DispatchAsync(createOrder, context, cancellationToken: default).ConfigureAwait(false);

// Short delay for visibility
await Task.Delay(500).ConfigureAwait(false);

// ============================================================
// Demonstrate PII redaction in audit logs
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== PII Redaction Demo ===");

// Update customer with sensitive data (demonstrates field redaction)
var updateCustomer = new UpdateCustomerCommand(
	CustomerId: "CUST-12345",
	Name: "John Doe",
	Email: "john.doe@example.com",
	PhoneNumber: "+1-555-123-4567",
	SocialSecurityNumber: "123-45-6789");

logger.LogInformation("Dispatching UpdateCustomerCommand with PII...");
logger.LogInformation("  Original Email: john.doe@example.com");
logger.LogInformation("  Original Phone: +1-555-123-4567");
logger.LogInformation("  Original SSN: 123-45-6789");
logger.LogInformation("Watch the audit log - these values will be REDACTED");

await dispatcher.DispatchAsync(updateCustomer, context, cancellationToken: default).ConfigureAwait(false);

await Task.Delay(500).ConfigureAwait(false);

// ============================================================
// Demonstrate sensitive operation logging
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== Sensitive Operation Logging Demo ===");

// Delete an order (demonstrates elevated severity for destructive operations)
var deleteOrder = new DeleteOrderCommand(
	OrderId: "ORD-2026-001",
	Reason: "Customer requested cancellation",
	DeletedBy: "admin@company.com");

logger.LogInformation("Dispatching DeleteOrderCommand (sensitive operation)...");
await dispatcher.DispatchAsync(deleteOrder, context, cancellationToken: default).ConfigureAwait(false);

await Task.Delay(500).ConfigureAwait(false);

// ============================================================
// Demonstrate direct security event logging
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== Security Event Logging Demo ===");

// Log authentication success
await securityEventLogger.LogSecurityEventAsync(
	SecurityEventType.AuthenticationSuccess,
	"User successfully authenticated via SSO",
	SecuritySeverity.Low,
	CancellationToken.None, context).ConfigureAwait(false);

logger.LogInformation("Logged: AuthenticationSuccess (Low severity)");

// Log authorization failure (simulated)
await securityEventLogger.LogSecurityEventAsync(
	SecurityEventType.AuthorizationFailure,
	"User attempted to access admin panel without privileges",
	SecuritySeverity.High,
	CancellationToken.None, context).ConfigureAwait(false);

logger.LogInformation("Logged: AuthorizationFailure (High severity)");

// Log suspicious activity
await securityEventLogger.LogSecurityEventAsync(
	SecurityEventType.SuspiciousActivity,
	"Multiple failed login attempts detected from same IP",
	SecuritySeverity.Critical,
	CancellationToken.None, context).ConfigureAwait(false);

logger.LogInformation("Logged: SuspiciousActivity (Critical severity)");

// Log rate limit exceeded
await securityEventLogger.LogSecurityEventAsync(
	SecurityEventType.RateLimitExceeded,
	"API rate limit exceeded: 100 requests/minute",
	SecuritySeverity.Medium,
	CancellationToken.None, context).ConfigureAwait(false);

logger.LogInformation("Logged: RateLimitExceeded (Medium severity)");

await Task.Delay(500).ConfigureAwait(false);

// ============================================================
// Verifying the audit trail, and reading what the verification covered
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== Audit Trail Integrity Verification Demo ===");

var auditStore = host.Services.GetRequiredService<IAuditStore>();

// Records are read back under the tenant in force, so they are written under it too.
var auditTenant = host.Services.GetRequiredService<ITenantContext>().TenantId;

foreach (var action in new[] { "Order.Create", "Customer.Update", "Order.Delete" })
{
	_ = await auditStore.StoreAsync(
		new AuditEvent
		{
			EventId = Guid.NewGuid().ToString("N"),
			EventType = AuditEventType.DataModification,
			Action = action,
			Outcome = AuditOutcome.Success,
			Timestamp = DateTimeOffset.UtcNow,
			ActorId = "user12345",
			TenantId = auditTenant,
		},
		CancellationToken.None).ConfigureAwait(false);
}

// The window ends at the present instant, which is the ordinary request. On a system that is writing
// audit records, that is not where the examined records end: the result says where they do.
var now = DateTimeOffset.UtcNow;
var verification = await auditStore
	.VerifyChainIntegrityAsync(now.AddDays(-1), now, CancellationToken.None).ConfigureAwait(false);

switch (verification.Outcome)
{
	case AuditIntegrityOutcome.Verified:
		logger.LogInformation(
			"Verified {Count} records: positions {First} to {Last}, as committed before {AsOf:O}.",
			verification.EventsVerified,
			verification.FirstSequenceNumber,
			verification.LastSequenceNumber,
			verification.CoveredAsOf);
		logger.LogInformation("  Records written after that instant belong to the next verification.");
		break;

	case AuditIntegrityOutcome.ViolationsDetected:
		logger.LogCritical(
			"Audit trail altered at record {EventId}: {Description}",
			verification.FirstViolationEventId,
			verification.ViolationDescription);
		break;

	case AuditIntegrityOutcome.NoEventsInScope:
		// Not a pass: nothing was examined, so nothing is attested.
		logger.LogWarning("No audit records in the window; this run is no evidence of integrity.");
		break;
}

// ============================================================
// Summary of compliance patterns
// ============================================================
logger.LogInformation("");
logger.LogInformation("=== Compliance Patterns Summary ===");
logger.LogInformation("");
logger.LogInformation("SOC2 Controls Demonstrated:");
logger.LogInformation("  CC6.1 - Logical access security (user identity tracking)");
logger.LogInformation("  CC6.6 - Audit logging of system activities");
logger.LogInformation("  CC6.7 - Security event monitoring");
logger.LogInformation("");
logger.LogInformation("HIPAA Safeguards Demonstrated:");
logger.LogInformation("  164.312(b) - Audit controls for PHI access");
logger.LogInformation("  164.312(c) - Integrity controls (tamper-evident logs)");
logger.LogInformation("  164.312(d) - Person/entity authentication tracking");
logger.LogInformation("");
logger.LogInformation("GDPR Requirements Demonstrated:");
logger.LogInformation("  Art. 30 - Records of processing activities");
logger.LogInformation("  Art. 32 - Security of processing (pseudonymization via redaction)");
logger.LogInformation("  Art. 33 - Breach notification support (security event tracking)");
logger.LogInformation("");
logger.LogInformation("Redaction Patterns:");
logger.LogInformation("  - Email addresses: [EMAIL REDACTED]");
logger.LogInformation("  - Phone numbers: [PHONE REDACTED]");
logger.LogInformation("  - Credit card numbers: [CARD REDACTED]");
logger.LogInformation("  - Social Security Numbers: [SSN REDACTED]");
logger.LogInformation("  - Named sensitive fields: [REDACTED]");
logger.LogInformation("");
logger.LogInformation("Sample completed.");

// Wait for shutdown signal
// The demo is a fixed script, not a service: everything above has run, so stop the host and
// exit. Waiting for shutdown here would leave a finished sample sitting idle until killed.
await host.StopAsync().ConfigureAwait(false);

#pragma warning restore CA1506
#pragma warning restore CA1303
