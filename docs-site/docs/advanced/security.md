---
sidebar_position: 1
title: Security Guide
description: Security hardening guide for Excalibur applications
---

# Security Guide

This guide covers security hardening for Excalibur applications, including encryption, authentication, authorization, and audit logging.

## Before You Start

- **.NET 10.0**
- Install the required packages:
  ```bash
  dotnet add package Excalibur.Security
  ```
- Familiarity with [middleware](../middleware/index.md) and [encryption providers](../security/encryption-providers.md)

## Overview

Excalibur provides multiple security capabilities for building compliant, secure applications:

| Capability | Description | Standards |
|------------|-------------|-----------|
| [Encryption](#encryption) | Field-level AES-256-GCM encryption | SOC 2 CC6, GDPR Art. 32 |
| [Authorization](#authorization) | Role-based access control | SOC 2 CC5 |
| [Audit Logging](#audit-logging) | Tamper-evident hash chains | SOC 2 CC4 |
| [Key Management](#key-management) | Cloud KMS integration | SOC 2 CC6.1 |

---

## Encryption

### Field-Level Encryption

`[PersonalData]` **classifies** a property. On its own it changes no behaviour: applying it does not
encrypt, mask, audit or erase anything. It is the selector that the features below consult, and each of
those features must itself be registered before it reads the annotation.

**Encryption at rest is applied by the encrypting store decorators** — the event store, the projection
store, the inbox store and the outbox store — and only when all four of these hold:

1. the declaring type also carries `[DataSubjectId]` on the property identifying the subject, whose value
   the per-subject key is derived from;
2. crypto-shredding is registered, so that key exists;
3. the record is written **through one of those four stores**, not by your own persistence code; and
4. the annotated property is a readable *and writable* `string` or `byte[]`.

A property of any other type, or with no setter, is not encrypted **and no diagnostic is raised** — for
such a property the attribute is classification metadata only.

:::danger `[PersonalData]` on your own persistence path encrypts nothing

If you annotate a type and then save it through your own SQL, your own document store, or any store
that is not one of the four above, **the data is written in plaintext and nothing warns you.** The
attribute compiles and looks active. Protect that data with storage-level encryption, or route it
through one of the framework's encrypting stores.

This is the single most common way to believe you have field-level encryption and not have it.
:::

`[Sensitive]` is a classification and log-masking marker alongside it — it does not encrypt either:

```csharp
public class Customer
{
    // REQUIRED for encryption. Without a [DataSubjectId] there is no per-subject key to derive, so
    // NOTHING on this type is encrypted -- however many [PersonalData] properties it carries.
    [DataSubjectId]
    public Guid Id { get; set; }

    public string Name { get; set; }

    // A writable string, so the encryption path can act on it: ciphertext at rest when this record is
    // written through an encrypting store with crypto-shredding registered. Plaintext otherwise.
    [PersonalData(Category = PersonalDataCategory.ContactInfo)]
    public string Email { get; set; }

    [PersonalData(Category = PersonalDataCategory.Identity)]
    [Sensitive]  // Classification + masked in logs. Does NOT encrypt on its own.
    public string SocialSecurityNumber { get; set; }

    // Classified, but NOT encrypted: an int is not an encryptable property type, and no diagnostic
    // tells you so. The annotation still drives erasure reporting and retention.
    [PersonalData(Category = PersonalDataCategory.Identity)]
    public int NationalIdNumber { get; set; }
}
```

:::caution `[Sensitive]` and encryption: check the version you hold

**`10.0.0-alpha.21` carries it: `[Sensitive]` selects a property for encryption at rest**, under the
configured default key purpose, as well as masking it in logs. Measured from that package's own shipped
documentation rather than from our source.

**This note previously said the change was "not in any released version", and that was stale.** It
promised to name the version once a release carried one; alpha.21 does. If you read the older note and
added `[EncryptedField]` alongside `[Sensitive]` to be safe, that is harmless — selection is a union and
the value is encrypted exactly once — but it was never necessary on a release that carries this.

What we have **not** narrowed is which release first carried it. The source change landed 2026-09-18,
which is after `alpha.11`; we did not test the releases between. So on a version between `alpha.11` and
`alpha.21`, confirm against the package you restored.

In every published version up to and including `10.0.0-alpha.11`, `[Sensitive]` classified and masked
only and did **not** cause encryption at rest.
:::

### Configuration

```csharp
builder.Services.AddAzureKeyVaultKeyManagement(options =>
{
    options.VaultUri = new Uri(configuration["KeyVault:Uri"]!);
    // Uses DefaultAzureCredential by default (supports managed identity)
});
```

### Encryption Providers

| Provider | Use Case | Configuration |
|----------|----------|---------------|
| Azure Key Vault | Production, Azure | `AddAzureKeyVaultKeyManagement()` |
| AWS KMS | Production, AWS | `AddAwsKmsKeyManagement()` |
| HashiCorp Vault | Multi-cloud | `AddVaultKeyManagement()` |

### Transport Encryption

All network communication should use TLS 1.2 or higher:

```csharp
builder.WebHost.ConfigureKestrel(options =>
{
    options.ConfigureHttpsDefaults(https =>
    {
        https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
    });
});
```

---

## Authorization

Excalibur uses **interface-based authorization** where messages declare their authorization requirements by implementing specific interfaces. The `AuthorizationMiddleware` automatically enforces these requirements during message processing.

### Authorization Interfaces

| Interface | Purpose | Key Properties |
|-----------|---------|----------------|
| `IRequireAuthorization` | Base interface for all authorized messages | `ActivityName` |
| `IRequireRoleAuthorization` | Role-based authorization | `RequiredRoles` |
| `IRequireActivityAuthorization` | Activity/resource-based authorization | `ResourceId`, `ResourceTypes` |
| `IRequireCustomAuthorization` | Custom authorization requirements | `AuthorizationRequirements` |

### Basic Authorization

Implement `IRequireAuthorization` to require a specific activity permission:

```csharp
using Excalibur.A3.Authorization;

public class DeleteUserCommand : IDispatchAction, IRequireAuthorization
{
    public Guid UserId { get; set; }

    // Required activity permission
    public string ActivityName => "Users.Delete";
}
```

### Role-Based Authorization

Implement `IRequireRoleAuthorization` to require specific roles:

```csharp
public class AdminOnlyCommand : IDispatchAction, IRequireRoleAuthorization
{
    public string ActivityName => "Admin.Execute";

    // Require one or more roles
    public IReadOnlyCollection<string>? RequiredRoles => new[] { "Admin", "SuperUser" };
}
```

### Activity-Based Authorization (Resource-Specific)

Implement `IRequireActivityAuthorization` for resource-level permissions:

```csharp
public class UpdateOrderCommand : IDispatchAction, IRequireActivityAuthorization
{
    public Guid OrderId { get; set; }

    public string ActivityName => "Orders.Update";

    // Resource being accessed
    public string? ResourceId => OrderId.ToString();

    // Resource types for permission lookup
    public string[] ResourceTypes => new[] { "Order" };
}

public class TransferFundsCommand : IDispatchAction, IRequireActivityAuthorization
{
    public Guid FromAccountId { get; set; }
    public Guid ToAccountId { get; set; }
    public decimal Amount { get; set; }

    public string ActivityName => Amount > 10000
        ? "Transfers.HighValue"
        : "Transfers.Create";

    public string? ResourceId => FromAccountId.ToString();
    public string[] ResourceTypes => new[] { "Account" };
}
```

### Custom Authorization Requirements

Implement `IRequireCustomAuthorization` for complex authorization scenarios:

```csharp
using Microsoft.AspNetCore.Authorization;

public class ComplexCommand : IDispatchAction, IRequireCustomAuthorization
{
    public string ActivityName => "Complex.Execute";

    public IEnumerable<IAuthorizationRequirement> AuthorizationRequirements => new[]
    {
        new ClaimsAuthorizationRequirement("department", new[] { "Engineering" }),
        new MinimumAgeRequirement(18)
    };
}
```

### Authorization Middleware

The `AuthorizationMiddleware` is built-in and automatically processes messages that implement `IRequireAuthorization`:

```csharp
// Registration - middleware is automatically included with A3 services
builder.Services.AddExcaliburA3()
    .UseSqlServer();

// Or register the middleware manually if needed
builder.Services.AddDispatch(options =>
{
    options.UseMiddleware<AuthorizationMiddleware>();
});
```

The middleware:
1. Checks if the message implements `IRequireAuthorization`
2. Builds a `ClaimsPrincipal` from the current `IAccessToken`
3. Constructs appropriate authorization requirements based on the interface type
4. Calls `IDispatchAuthorizationService.AuthorizeAsync()`
5. Returns `403 Forbidden` if authorization fails

### Authorization Result

Authorization results are stored in the message context. A handler reads them from its `context` parameter:

```csharp
public sealed class MyCommandHandler : IActionHandler<MyCommand>
{
    public async ValueTask HandleAsync(MyCommand command, IMessageContext context, CancellationToken ct)
    {
        // Access authorization result from context (stored as extension method)
        var authResult = context.AuthorizationResult() as IAuthorizationResult;

        // Note: Authorization middleware typically blocks unauthorized requests
        // before the handler is called. This is for additional fine-grained checks.
        if (authResult is not null && !authResult.IsAuthorized)
        {
            throw new ForbiddenException("MyCommand", "execute");
        }

        // Process authorized command...
    }
}
```

### Diagnosing a Denial

A 401 or 403 response body carries a generic message and **never** names the policy, role or permission that refused the request:

```json
{
  "title": "Authorization Failed",
  "status": 403,
  "detail": "You do not have permission to access this resource"
}
```

This matches ASP.NET Core, whose own 403 carries no reason. A legitimate caller cannot act on a policy name, and disclosing one tells an attacker enumerating your endpoints exactly which authorization vocabulary gates them.

The specific reason is written to **your** logs instead, at `Warning`, with the correlation id:

**There are two denial paths and they log under different categories.** Search the one your
application actually uses — grepping for the wrong string finds nothing and looks like silence:

```text
# ASP.NET Core [Authorize] path
warn: Excalibur.Dispatch.Hosting.AspNetCore.Authorization.AspNetCoreAuthorizationMiddleware
      ASP.NET Core authorization denied for message type PlaceOrder (correlation 7f3a...): Policy 'AdminOnly' evaluation failed.

# A3 [RequirePermission] path
warn: Excalibur.A3.Authorization.A3AuthorizationMiddleware
      A3 authorization denied (correlation 7f3a...): Condition not met: subject.Role == 'admin'
```

> **The correlation value can be empty.** `MessageContext.CorrelationId` returns `null` unless it
> has been set — most often from an incoming `X-Correlation-ID` header, but any code that assigns
> it counts — or unless lazy generation is enabled, in which case one is created on first access.
> With neither, the line renders `(correlation )`. Set or propagate a correlation id if you want
> denials to be findable per request in a shared environment.

So when a 403 surprises you, search your logs for the correlation id rather than expecting the reason in the response body.

---

## Attribute-Based Authorization

For simpler authorization scenarios, Excalibur supports attribute-based authorization using the `[RequirePermission]` attribute. This provides a cleaner syntax when you don't need complex authorization logic.

### RequirePermission Attribute

Apply the attribute directly to your message class:

```csharp
using Excalibur.A3.Authorization;

[RequirePermission("users.delete")]
public class DeleteUserCommand : IDispatchAction
{
    public Guid UserId { get; set; }
}
```

### Attribute Properties

| Property | Type | Description |
|----------|------|-------------|
| `Permission` | string | The required permission name (e.g., "users.delete") |
| `ResourceTypes` | string[] | Optional resource types for resource-level authorization |
| `When` | string? | Condition evaluated after the grant check passes; a false or malformed condition denies. `resource.Id` is the identifier from `IAuthorizationResource` |

### Resource-Level Authorization

Specify resource types on the attribute, and implement `IAuthorizationResource` on the message to name the resource. Every `[RequirePermission]` on the message is then checked against that resource. The middleware reads it through the interface, not by property name, so the check needs no reflection and works in trimmed and Native AOT applications.

```csharp
[RequirePermission("orders.update",
    ResourceTypes = new[] { "Order" })]
public class UpdateOrderCommand : IDispatchAction, IAuthorizationResource
{
    public Guid OrderId { get; set; }
    public string Status { get; set; }

    string? IAuthorizationResource.ResourceId => OrderId.ToString();
}
```

### Resource-Level with Multiple Resource Types

Combine resource types for cross-resource permission checks:

```csharp
[RequirePermission("transfers.create",
    ResourceTypes = new[] { "Account" })]
public class TransferFundsCommand : IDispatchAction, IAuthorizationResource
{
    public decimal Amount { get; set; }
    public Guid FromAccount { get; set; }
    public Guid ToAccount { get; set; }

    string? IAuthorizationResource.ResourceId => FromAccount.ToString();
}
```

### Multiple Permissions

Apply multiple attributes for AND logic (all permissions required):

```csharp
[RequirePermission("accounts.read")]
[RequirePermission("audit.view")]
public class GetAccountAuditHistoryQuery : IDispatchAction
{
    public Guid AccountId { get; set; }
}
```

### Combining Interfaces and Attributes

When a message implements `IRequireAuthorization` AND has `[RequirePermission]`, both are evaluated with AND logic:

```csharp
// Both interface AND attribute requirements must pass
[RequirePermission("admin.elevated")]
public class ElevatedAdminCommand : IDispatchAction, IRequireRoleAuthorization
{
    public string ActivityName => "Admin.Elevated";
    public IReadOnlyCollection<string>? RequiredRoles => new[] { "Admin" };
}
```

### Performance: AttributeAuthorizationCache

The framework uses `AttributeAuthorizationCache` for cached reflection lookups, avoiding repeated attribute scanning:

```csharp
// Internal caching - no configuration needed
// Attributes are cached on first access per message type
// Subsequent authorizations use cached metadata
```

---

## Interface vs Attribute: When to Use Each

| Approach | Use When | Benefits |
|----------|----------|----------|
| **Interfaces** | Complex authorization with custom requirements | Full control, type-safe, supports computed properties |
| **Attributes** | Simple permission checks | Cleaner syntax, less boilerplate, declarative |
| **Both** | Layered security requirements | AND logic ensures both pass |

### Interface Pattern (Complex Scenarios)

```csharp
// Use interfaces when authorization logic is dynamic
public class TransferFundsCommand : IDispatchAction, IRequireActivityAuthorization
{
    public decimal Amount { get; set; }

    // Dynamic activity based on amount
    public string ActivityName => Amount > 10000
        ? "Transfers.HighValue"
        : "Transfers.Standard";

    public string? ResourceId => FromAccountId.ToString();
    public string[] ResourceTypes => new[] { "Account" };
}
```

### Attribute Pattern (Simple Scenarios)

```csharp
// Use attributes when authorization is static and simple
[RequirePermission("users.delete")]
public class DeleteUserCommand : IDispatchAction
{
    public Guid UserId { get; set; }
}
```

---

## Audit Logging

### Tamper-Evident Audit Logs

The framework provides hash-chained audit logs for compliance:

```csharp
// Default in-memory audit store (for development/testing)
builder.Services.AddAuditLogging();

// Or use SQL Server for production (includes options configuration)
builder.Services.AddSqlServerAuditStore(options =>
{
    options.ConnectionString = builder.Configuration.GetConnectionString("Compliance");
    options.SchemaName = "audit";
    options.EnableHashChain = true;
});
```

Hash chaining is automatically enabled via `AuditHasher`. For SOC 2 compliance, use a persistent audit store with appropriate retention policies at the database level.

### Audit Event Recording

```csharp
public class OrderService
{
    private readonly IAuditLogger _auditLogger;

    public async Task PlaceOrderAsync(Order order, CancellationToken ct)
    {
        // Business logic...

        await _auditLogger.LogAsync(new AuditEvent
        {
            EventId = Guid.NewGuid().ToString(),
            EventType = AuditEventType.DataModification,
            Action = "OrderPlaced",
            Outcome = AuditOutcome.Success,
            Timestamp = DateTimeOffset.UtcNow,
            ActorId = order.CustomerId.ToString(),
            ResourceType = "Order",
            ResourceId = order.Id.ToString(),
            Metadata = new Dictionary<string, string>
            {
                ["total"] = order.Total.ToString(),
                ["items"] = order.Items.Count.ToString()
            }
        }, ct);
    }
}
```

### Audit Middleware

```csharp
builder.Services.AddDispatch(options =>
{
    options.UseMiddleware<AuditLoggingMiddleware>();
});

public class AuditLoggingMiddleware : IDispatchMiddleware
{
    private readonly IAuditLogger _auditLogger;

    public AuditLoggingMiddleware(IAuditLogger auditLogger)
    {
        _auditLogger = auditLogger;
    }

    public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PostProcessing;

    public async ValueTask<IMessageResult> InvokeAsync(
        IDispatchMessage message,
        IMessageContext context,
        DispatchRequestDelegate nextDelegate,
        CancellationToken cancellationToken)
    {
        var startTime = DateTimeOffset.UtcNow;
        var outcome = AuditOutcome.Success;

        try
        {
            return await nextDelegate(message, context, cancellationToken);
        }
        catch (Exception)
        {
            outcome = AuditOutcome.Failure;
            throw;
        }
        finally
        {
            await _auditLogger.LogAsync(new AuditEvent
            {
                EventId = Guid.NewGuid().ToString(),
                EventType = AuditEventType.DataAccess,
                Action = message.GetType().Name,
                Outcome = outcome,
                Timestamp = startTime,
                ActorId = context.CorrelationId ?? "system",
                CorrelationId = context.CorrelationId,
            }, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
```

---

## Key Management

### Key Rotation

Configure automatic key rotation for compliance:

```csharp
builder.Services.AddKeyRotation(options =>
{
    // The policy carries the rotation settings: 90-day rotation, a warning 14 days ahead.
    options.DefaultPolicy = KeyRotationPolicy.Default with
    {
        AutoRotateEnabled = true,
        WarningDaysBeforeRotation = 14,
    };

    // A key whose rotation fails is retried this many times, then reported on every check.
    options.Retry.MaxRetryAttempts = 3;
});

// AddKeyRotation registers a background service that checks every options.CheckInterval.
```

Automatic rotation is not coordinated across instances: two instances that both run it can each rotate
the same due key. Run it on one instance, for example behind leader election or by setting
`options.Enabled` on one instance only.

### Key Rotation Policies

| Policy | Max Age | Use Case |
|--------|---------|----------|
| `Default` | 90 days | SOC 2 / PCI DSS compliance |
| `HighSecurity` | 30 days | Financial data, FIPS required |
| `Archival` | 365 days | Long-term storage |

### Multi-Region Keys

For disaster recovery and data sovereignty:

```csharp
builder.Services.AddMultiRegionKeyManagement(options =>
{
    // One primary and one secondary region, each a RegionConfiguration.
    options.Primary = new RegionConfiguration { RegionId = "us-east-1" };
    options.Secondary = new RegionConfiguration { RegionId = "eu-west-1" };
    options.ReplicationMode = ReplicationMode.Asynchronous;
});
```

---

## Secret Management

### Azure Key Vault

```csharp
builder.Configuration.AddAzureKeyVault(
    new Uri(configuration["KeyVault:Uri"]),
    new DefaultAzureCredential());

builder.Services.AddAzureKeyVaultKeyManagement(options =>
{
    options.VaultUri = new Uri(configuration["KeyVault:Uri"]);
    options.RequirePremiumTier = true;  // HSM-backed keys
});
```

### AWS Secrets Manager

```csharp
builder.Configuration.AddSecretsManager(options =>
{
    options.SecretFilter = entry => entry.Name.StartsWith("dispatch/");
});

// Keys are addressed by alias: the prefix plus the environment name form the alias.
builder.Services.AddAwsKmsKeyManagement(aws => aws
    .Region("us-east-1")
    .KeyAliasPrefix(configuration["AWS:KmsKeyAliasPrefix"])
    .Environment("prod")
    .UseFipsEndpoint(true));
```

### HashiCorp Vault

```csharp
builder.Services.AddVaultKeyManagement(vault =>
    vault.VaultUri(new Uri(configuration["Vault:Address"]!))
         .TransitMountPath("transit"));

builder.Services.Configure<VaultOptions>(options =>
{
    options.Auth.AuthMethod = VaultAuthMethod.AppRole;
});
```

---

## Password Hashing

Excalibur.Security ships an Argon2id password hasher behind `IPasswordHasher`. Argon2id is the
OWASP-recommended choice for credential storage: it resists both the side-channel attacks Argon2d is
exposed to and the GPU attacks Argon2i is exposed to.

### Registration

```csharp
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddPasswordHasher();

// or configure the work factors explicitly
builder.Services.AddPasswordHasher(options =>
{
    options.MemorySize = 65536;   // KiB
    options.Iterations = 4;
    options.Parallelism = 4;
});
```

`AddPasswordHasher` registers `Argon2idPasswordHasher` as a singleton `IPasswordHasher` via
`TryAddSingleton`, so your own implementation registered first is kept.

### Hashing and verifying

```csharp
public sealed class CredentialService(IPasswordHasher hasher)
{
    public async Task<PasswordHashResult> RegisterAsync(string password, CancellationToken ct)
        => await hasher.HashPasswordAsync(password, ct);

    public async Task<bool> SignInAsync(
        string password,
        PasswordHashResult stored,
        CancellationToken ct)
    {
        var result = await hasher.VerifyPasswordAsync(password, stored, ct);

        return result switch
        {
            PasswordVerificationResult.Success => true,

            // Correct password, but the stored hash predates your current work factors.
            // Re-hash and persist before returning.
            PasswordVerificationResult.SuccessRehashNeeded => true,

            _ => false,
        };
    }
}
```

`PasswordHashResult` carries `Hash`, `Salt`, `Algorithm`, `Version`, and the `Parameters` the hash was
produced with — persist the whole record, not just the hash, so a later parameter change is detectable.
`SuccessRehashNeeded` is what makes that migration gradual: raise the work factors, and each user's hash
is upgraded on their next successful sign-in without a password reset.

### Options

| Option | Default | Meaning |
|--------|---------|---------|
| `MemorySize` | `65536` | Memory cost in KiB |
| `Iterations` | `4` | Time cost (passes) |
| `Parallelism` | `4` | Degree of parallelism |
| `HashLength` | `32` | Output length in bytes |
| `SaltLength` | `16` | Salt length in bytes |
| `Version` | `1` | Your parameter-set version, used to detect rehash-needed |

Bind them from configuration under the `Argon2` section, or pass an `Action<Argon2Options>`. The
configuration-binding overload uses reflection; on Native AOT use the `Action<Argon2Options>` overload.

---

## Input Validation

### FluentValidation Integration

```csharp
builder.Services.AddDispatch(options =>
{
    options.UseMiddleware<ValidationMiddleware>();
});

builder.Services.AddValidatorsFromAssemblyContaining<CreateOrderCommandValidator>();

public class CreateOrderCommandValidator : AbstractValidator<CreateOrderCommand>
{
    public CreateOrderCommandValidator()
    {
        RuleFor(x => x.CustomerId)
            .NotEmpty()
            .WithMessage("CustomerId is required");

        RuleFor(x => x.Total)
            .GreaterThan(0)
            .WithMessage("Total must be positive");

        RuleFor(x => x.Items)
            .NotEmpty()
            .WithMessage("Order must have at least one item");
    }
}
```

### SQL Injection Prevention

Always use parameterized queries with Dapper:

```csharp
// CORRECT - Parameterized query
var order = await connection.QuerySingleOrDefaultAsync<Order>(
    "SELECT * FROM Orders WHERE Id = @Id",
    new { Id = orderId });

// INCORRECT - SQL injection vulnerability
var order = await connection.QuerySingleOrDefaultAsync<Order>(
    $"SELECT * FROM Orders WHERE Id = '{orderId}'");  // NEVER do this!
```

---

## CORS and CSP

### CORS Configuration

```csharp
builder.Services.AddCors(options =>
{
    options.AddPolicy("Production", policy =>
    {
        policy.WithOrigins("https://app.example.com")
            .AllowCredentials()
            .WithMethods("GET", "POST", "PUT", "DELETE")
            .WithHeaders("Authorization", "Content-Type");
    });
});
```

### Content Security Policy

```csharp
app.Use(async (context, next) =>
{
    context.Response.Headers.Add(
        "Content-Security-Policy",
        "default-src 'self'; script-src 'self'; style-src 'self'");
    await next();
});
```

---

## Security Headers

```csharp
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;

    headers.Add("X-Content-Type-Options", "nosniff");
    headers.Add("X-Frame-Options", "DENY");
    headers.Add("X-XSS-Protection", "1; mode=block");
    headers.Add("Referrer-Policy", "strict-origin-when-cross-origin");
    headers.Add("Permissions-Policy", "geolocation=(), microphone=()");

    await next();
});
```

---

## Security Checklist

### Development

- [ ] Use parameterized queries (Dapper)
- [ ] Validate all user input
- [ ] Never log sensitive data
- [ ] Use secrets manager for credentials

### Production

- [ ] Enable TLS 1.2+ only
- [ ] Configure CORS appropriately
- [ ] Enable security headers
- [ ] Configure key rotation
- [ ] Enable audit logging
- [ ] Set up alerting for security events

### Compliance

- [ ] Review [SOC 2 Checklist](../../docs/compliance/checklists/soc2.md)
- [ ] Review [GDPR Checklist](../../docs/compliance/checklists/gdpr.md)
- [ ] Document security controls
- [ ] Schedule penetration testing

---

## Related Documentation

- [Encryption Architecture](../security/encryption-architecture.md) - Data protection and key management
- [Audit Logging Guide](../security/audit-logging.md) - Audit implementation
- [Compliance Checklists](../compliance/index.md) - Regulatory guidance
- [Deployment Guide](deployment.md) - Secure deployment patterns

## See Also

- [Encryption Providers](../security/encryption-providers.md) — Detailed guide to AES-256-GCM, Azure Key Vault, AWS KMS, and HashiCorp Vault providers
- [Authorization](../security/authorization.md) — In-depth authorization patterns and policy configuration
- [Audit Logging](../security/audit-logging.md) — Tamper-evident hash chain implementation and compliance logging
- [Encryption Architecture](../security/encryption-architecture.md) — Data protection design and key management internals
