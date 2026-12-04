# Compliance Audit Logging Sample

This sample demonstrates compliance audit logging for enterprise applications, covering SOC2, HIPAA, and GDPR requirements with `Excalibur.Security`.

## Prerequisites

- [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)

## Quick Start

```bash
dotnet run
```

No external dependencies required - uses in-memory storage for demonstration.

## What This Sample Demonstrates

### Audit Logging Middleware

All commands and queries are automatically logged with timestamps and user context:

```csharp
public sealed class AuditLoggingMiddleware : IDispatchMiddleware
{
    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PostProcessing;
    public MessageKinds ApplicableMessageKinds => MessageKinds.All;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate nextDelegate,
        CancellationToken cancellationToken)
    {
        var startTime = DateTimeOffset.UtcNow;
        var redactedPayload = RedactSensitiveData(message);

        _logger.LogInformation(
            "[AUDIT] Starting {MessageType} at {Timestamp}",
            message.GetType().Name,
            startTime);

        var result = await nextDelegate(message, context, cancellationToken);

        _logger.LogInformation(
            "[AUDIT] Completed {MessageType}. Payload: {Payload}",
            message.GetType().Name,
            redactedPayload);

        return result;
    }
}
```

### PII Redaction

Sensitive fields are automatically redacted in audit logs:

```csharp
// Original data
var command = new UpdateCustomerCommand(
    Email: "john.doe@example.com",
    PhoneNumber: "+1-555-123-4567",
    SocialSecurityNumber: "123-45-6789");

// Audit log shows:
// {"email":"[EMAIL REDACTED]","phoneNumber":"[PHONE REDACTED]",
//  "socialSecurityNumber":"[SSN REDACTED]"}
```

### Security Event Logging

Log security events with severity levels:

```csharp
await securityEventLogger.LogSecurityEventAsync(
    SecurityEventType.AuthorizationFailure,
    "User attempted admin access without privileges",
    SecuritySeverity.High,
    context);
```

### Verifying the Audit Trail

The sample registers the hash-chained audit store, writes three records, and verifies them. The window
it asks for ends at the present instant; the result states which records were actually examined, and
that is what belongs in a report:

```csharp
var now = DateTimeOffset.UtcNow;
var verification = await auditStore.VerifyChainIntegrityAsync(now.AddDays(-1), now, CancellationToken.None);

if (verification.Outcome == AuditIntegrityOutcome.Verified)
{
    logger.LogInformation(
        "Verified {Count} records: positions {First} to {Last}, as committed before {AsOf:O}.",
        verification.EventsVerified,
        verification.FirstSequenceNumber,
        verification.LastSequenceNumber,
        verification.CoveredAsOf);
}
```

`NoEventsInScope` is not a pass, and `ViolationsDetected` names the record. Records written after
`CoveredAsOf` belong to the next verification. The signing key comes from an `IAuditSigningKeyProvider`;
the sample's lives only as long as the process, and a real one reads a secret manager.

### User Identity Capture

Track user context for all operations:

```csharp
context.SetItem("User:MessageId", "user-12345");
context.SetItem("Client:IP", "192.168.1.100");
context.SetItem("Client:UserAgent", "MyApp/1.0");
```

## Project Structure

```
AuditLogging/
├── Messages/
│   └── OrderCommand.cs         # Sample commands
├── Middleware/
│   └── AuditLoggingMiddleware.cs # Audit logging pipeline
├── Program.cs                   # Demo scenarios
├── appsettings.json            # Configuration
└── README.md                   # This file
```

## Redaction Patterns

| Data Type | Pattern | Redacted Value |
|-----------|---------|----------------|
| Email | `*@*.com` | `[EMAIL REDACTED]` |
| Phone | `+1-555-123-4567` | `[PHONE REDACTED]` |
| Credit Card | 13-19 digits | `[CARD REDACTED]` |
| SSN | `123-45-6789` | `[SSN REDACTED]` |
| Named Fields | `Password`, `Secret`, etc. | `[REDACTED]` |

### Configuring Sensitive Fields

Redaction is **not configured by a list of field names.** There is no
`AuditLogging:SensitiveFields` setting — a configuration key the binder does not recognise is ignored
in silence, so a list like that would leave every value unredacted while looking configured.

Two real mechanisms, and they compose:

**1. Mark the member.** `[Sensitive]` carries a `Classification` (default `Confidential`), so the
member is declared sensitive at the type rather than matched by name at runtime — which is also what
keeps it working under trimming and Native AOT.

```csharp
using Excalibur.Compliance;

public sealed record PaymentSubmitted(
    string OrderId,
    [property: Sensitive] string CardNumber,
    [property: Sensitive(Classification = DataClassification.Restricted)] string Ssn);
```

**2. Choose the pattern rules.** `MaskingRules` drives `IDataMasker` by value *shape* rather than by
field name, which catches a credit-card number that happens to be in a field nobody thought to list.
Four presets ship — `MaskingRules.Default`, `.Strict`, `.PciDss` (card numbers only) and `.Hipaa`
(PHI patterns) — and each toggle is settable individually: `MaskEmail`, `MaskPhone`, `MaskSsn`,
`MaskCardNumber`, `MaskIpAddress`, `MaskDateOfBirth`.

```csharp
using Excalibur.Compliance;
using Excalibur.Compliance.Masking;

var masker = new RegexDataMasker(MaskingRules.PciDss);
```

## Compliance Mapping

### SOC2 Type II

| Control | Implementation |
|---------|---------------|
| CC6.1 | User identity tracking in audit logs |
| CC6.6 | Automatic logging of all system activities |
| CC6.7 | Security event monitoring with severity |

### HIPAA

| Safeguard | Implementation |
|-----------|---------------|
| 164.312(b) | Audit controls for all data access |
| 164.312(c) | Integrity via structured, append-only logs |
| 164.312(d) | User authentication tracking |

### GDPR

| Article | Implementation |
|---------|---------------|
| Art. 30 | Records of processing activities |
| Art. 32 | Pseudonymization via field redaction |
| Art. 33 | Security event tracking for breach notification |

## Security Event Types

| Event Type | Severity | Description |
|------------|----------|-------------|
| `AuthenticationSuccess` | Low | Successful login |
| `AuthenticationFailure` | Medium | Failed login attempt |
| `AuthorizationFailure` | High | Access denied |
| `RateLimitExceeded` | Medium | Too many requests |
| `SuspiciousActivity` | Critical | Potential attack |
| `InjectionAttempt` | Critical | SQL/XSS detected |

## Production Configuration

### SQL Server Storage

```csharp
builder.Services.AddSingleton<ISecurityEventStore, SqlSecurityEventStore>();
```

### Elasticsearch Storage

```csharp
builder.Services.AddSingleton<ISecurityEventStore, ElasticsearchSecurityEventStore>();
```

### File-Based Storage

```csharp
builder.Services.AddSingleton<ISecurityEventStore, FileSecurityEventStore>(sp =>
    new FileSecurityEventStore("/var/log/audit/", sp.GetRequiredService<ILogger<FileSecurityEventStore>>()));
```

## Best Practices

1. **Always redact PII** - Never log sensitive data in plaintext
2. **Include user context** - Track who performed each operation
3. **Use structured logging** - Enable log analysis and alerting
4. **Set appropriate severity** - Critical for security incidents
5. **Retain logs appropriately** - Follow compliance requirements (e.g., 7 years for SOC2)
6. **Secure log access** - Logs contain sensitive metadata

## Audit Log Format

```json
{
  "timestamp": "2026-01-21T12:00:00Z",
  "eventType": "AuditLogAccess",
  "severity": "Low",
  "description": "Command executed: CreateOrderCommand (Duration: 45ms)",
  "userId": "user-12345",
  "sourceIp": "192.168.1.100",
  "messageType": "CreateOrderCommand",
  "correlationId": "abc-123-def",
  "payload": "{\"orderId\":\"ORD-001\",\"customerEmail\":\"[EMAIL REDACTED]\"}"
}
```

## Related Samples

- [MessageEncryption](../MessageEncryption/) - Field-level encryption
- [AzureKeyVault](../AzureKeyVault/) - Azure Key Vault integration
- [AwsSecretsManager](../AwsSecretsManager/) - AWS Secrets Manager integration

## Learn More

- [SOC2 Compliance](https://www.aicpa.org/soc2)
- [HIPAA Security Rule](https://www.hhs.gov/hipaa/for-professionals/security/)
- [GDPR Requirements](https://gdpr-info.eu/)
- [Excalibur.Security Package](../../../src/Excalibur/Excalibur.Security/)
