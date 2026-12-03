---
sidebar_position: 3
title: Message Signing
description: Ensure message integrity and authenticity with HMAC, ECDSA, and RSA signing algorithms.
---

# Message Signing

Excalibur.Dispatch provides message signing to ensure messages haven't been tampered with during transmission. The signing infrastructure supports both symmetric (HMAC) and asymmetric (ECDSA, RSA) algorithms.

**Package:** `Excalibur.Security`

## Architecture

The signing system follows a composite pattern (similar to ASP.NET Core `CompositeFileProvider`):

```
IMessageSigningService
├── HmacMessageSigningService      (default, symmetric)
└── CompositeMessageSigningService  (multi-algorithm)
    ├── HmacSignatureAlgorithmProvider    (HMAC-SHA256/512)
    ├── EcdsaSignatureAlgorithmProvider   (ECDSA with SHA-256, P-256 or stronger)
    └── RsaSignatureAlgorithmProvider     (RSA PKCS#1 / PSS, SHA-256)
```

- **`AddMessageSigning()`** — Registers `HmacMessageSigningService` for HMAC-only scenarios
- **`AddAsymmetricSigning()`** — Registers `CompositeMessageSigningService` with all algorithm providers for non-repudiation scenarios

Both methods register `MessageSigningMiddleware` in the Dispatch pipeline automatically.

## Supported Algorithms

| Algorithm | Enum Value | Type | Use Case |
|-----------|------------|------|----------|
| HMAC-SHA256 | `SigningAlgorithm.HMACSHA256` | Symmetric | Internal service-to-service (default) |
| HMAC-SHA512 | `SigningAlgorithm.HMACSHA512` | Symmetric | Higher security symmetric |
| ECDSA with SHA-256 | `SigningAlgorithm.ECDSASHA256` | Asymmetric | Non-repudiation, cross-boundary. The curve comes from the key you supply; P-256 is the enforced minimum and anything weaker is rejected at sign and verify |
| RSA-SHA256 | `SigningAlgorithm.RSASHA256` | Asymmetric | Legacy interoperability (RSASSA-PKCS1-v1_5) |
| RSA-PSS-SHA256 | `SigningAlgorithm.RSAPSSSHA256` | Asymmetric | Modern RSA with PSS padding |

## Setup

### HMAC Signing (Symmetric)

For service-to-service signing where all parties share a secret key:

```csharp
builder.Services.AddMessageSigning(opt =>
{
    opt.Enabled = true;
    opt.DefaultAlgorithm = SigningAlgorithm.HMACSHA256;
    opt.DefaultKeyId = "service-signing-key";
    opt.MaxSignatureAgeMinutes = 5;
});
```

### Asymmetric Signing (ECDSA / RSA)

For non-repudiation scenarios where the signer and verifier use different keys:

```csharp
builder.Services.AddAsymmetricSigning(opt =>
{
    opt.Enabled = true;
    opt.DefaultAlgorithm = SigningAlgorithm.ECDSASHA256;
    opt.DefaultKeyId = "ecdsa-signing-key";
    opt.MaxSignatureAgeMinutes = 5;
    opt.KeyRotationIntervalDays = 30;
});
```

`AddAsymmetricSigning()` registers all algorithm providers (HMAC, ECDSA, RSA) via `CompositeMessageSigningService`, so you can use any supported algorithm at runtime.

### Per-Tenant Algorithms

Override the signing algorithm for specific tenants:

```csharp
builder.Services.AddAsymmetricSigning(opt =>
{
    opt.DefaultAlgorithm = SigningAlgorithm.HMACSHA256;
    opt.TenantAlgorithms["tenant-financial"] = SigningAlgorithm.ECDSASHA256;
    opt.TenantAlgorithms["tenant-healthcare"] = SigningAlgorithm.RSAPSSSHA256;
});
```

### Full Security Registration

Use `UseSecurity()` on the dispatch builder to register signing alongside encryption, rate limiting, and authentication:

```csharp
builder.Services.AddDispatch(dispatch =>
{
    dispatch.UseSecurity(builder.Configuration);
});
```

Security options are configured via `IConfiguration` (e.g., `appsettings.json`):

:::caution Every component is off unless you turn it on, and the key is always `Enabled`
On this path each component defaults to **off**, so every line below is a deliberate non-default. The
key is `Enabled` — not `EnableSigning`, `EnableEncryption` or `EnableAuthentication`. This overload
reads `Security:<Component>:Enabled`, and a section that sets one of the longer names instead leaves
that component uncomposed with no error. Turning signing on also obliges you to register an
`IKeyProvider`; see [Key Provider](#key-provider) below.
:::

```json
{
  "Security": {
    "Signing": {
      "Enabled": true,
      "SigningAlgorithm": "ECDSASHA256"
    },
    "Encryption": {
      "Enabled": true
    },
    "Authentication": {
      "Enabled": true
    }
  }
}
```

## Key Provider

Signing is **opt-in**, as every security component is: `Signing.EnableSigning` defaults to `false`, and
so do the encryption, rate limiting and authentication flags. Signing then asks more of you than the
others do. It needs an `IKeyProvider` supplying key material shared by every process that signs or
verifies, and which key that is can only be a deployment decision.

**The framework registers no key provider and never mints signing keys.** A key nobody chose produces
signatures no other instance can verify — and because `RequireValidSignature` defaults to `true`, every
such message is rejected by the receiving instance as an authorization failure. Enabling signing without
registering an `IKeyProvider` therefore fails at host startup, naming the missing provider, rather than
starting a host that cannot verify its own traffic.

So enabling signing means two steps, together: turn it on, **and** register a durable provider. Which
switch turns it on depends on how you compose security, and the three are easy to confuse:

| How you compose | The switch that turns signing on | Default |
|---|---|---|
| `UseSecurity(configuration)` / `AddDispatchSecurityMiddleware(IConfiguration)` | the `Security:Signing:Enabled` configuration key | off |
| `AddDispatchSecurityMiddleware(Action<SecurityOptions>)` | `options.Signing.EnableSigning` | off |
| `AddMessageSigning(...)` / `AddAsymmetricSigning(...)` called directly | `SigningOptions.Enabled` | on — calling the method *is* the opt-in |

The first two compose signing only when their switch is on. The third is already an explicit request for
signing, so its own `Enabled` flag defaults to `true` and is there to let you disable it again without
removing the call. All three still require an `IKeyProvider`.

Cloud-specific packages provide Secrets-backed implementations that fail closed (a resolution error never
yields a null/empty key) and cache resolved key material for a bounded TTL (`CacheTtlSeconds`, default
300s; disable with `EnableCache = false`):

- **`Excalibur.Security.Azure`** — Azure Key Vault (`AddAzureKeyVaultKeyProvider`)
- **`Excalibur.Security.Aws`** — AWS Secrets Manager (`AddAwsSecretsManagerKeyProvider`)

```csharp
// Azure Key Vault
builder.Services.AddAzureKeyVaultKeyProvider(o =>
{
    o.VaultUri = builder.Configuration["Signing:VaultUri"];
    o.SecretNamePrefix = "dispatch-signing-";   // optional
    o.CacheTtlSeconds = 300;                     // bounded cache (default)
});

// AWS Secrets Manager
builder.Services.AddAwsSecretsManagerKeyProvider(o =>
{
    o.Region = "us-east-1";
    o.SecretNamePrefix = "dispatch-signing-";   // optional
});
```

Both registrations validate their options at startup (`ValidateOnStart`) and register their `IKeyProvider`
with `AddSingleton`, so an explicit selection wins whichever order the calls are made in. There is no
fallback provider for it to win against — the framework registers none. To supply your own instead,
register it after the cloud call, or on its own with no cloud call at all:

```csharp
builder.Services.AddSingleton<IKeyProvider, MyLocalKeyProvider>();
```

### Asymmetric Key Resolution

For asymmetric algorithms (ECDSA, RSA), the `CompositeMessageSigningService` automatically appends `:pub` to the key ID when resolving keys for verification. Store your keys using this convention:

| Operation | Key ID resolved |
|-----------|----------------|
| Signing | `signing:{tenantId}:{keyId}` |
| Verification | `signing:{tenantId}:{keyId}:pub` |

## SigningOptions Reference

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Enabled` | `bool` | `true` | Enable/disable signing |
| `DefaultAlgorithm` | `SigningAlgorithm` | `HMACSHA256` | Default algorithm |
| `DefaultKeyId` | `string?` | `null` | Default key identifier |
| `MaxSignatureAgeMinutes` | `int` | `5` | Replay window: how far a received signature's signing time may be from the receiver's clock, in either direction |
| `ReplayClockSkew` | `TimeSpan` | 1 minute | Bound on clock skew between any receiver and the replay store; the consumed mark is kept for the window plus this bound |
| `ReplayClaimLease` | `TimeSpan` | 1 minute | How long a received message's claim lasts while its handler runs; must be positive and no longer than the replay window |
| `RequireValidSignature` | `bool` | `true` | Refuse a received message that is unsigned or fails verification |
| `KeyRotationIntervalDays` | `int` | `30` | Key rotation interval |
| `TenantAlgorithms` | `Dictionary<string, SigningAlgorithm>` | empty | Per-tenant algorithm overrides |

## Pipeline Integration

`MessageSigningMiddleware` runs at the `Validation` stage of the Dispatch pipeline. Which path it takes
is decided by the pipeline, never by anything the message carries:

1. **A message routed to a transport** is signed *before* the transport sends it. The signature covers the
   message's name, its tenant, a random nonce, its JSON and the signing time to the second. The
   signature, signing time, nonce and tenant travel as propagated items: CloudEvents extension attributes on
   a CloudEvents transport, otherwise message headers. Amazon SQS and SNS allow ten message attributes, so
   there every propagated item travels in one attribute, `dispatch-items`. EventBridge without CloudEvents
   has no attribute channel and refuses to send a signed message; enable CloudEvents for it. The algorithm
   and key do not travel.
2. **A received message** — one whose context a receive path marked `MessageDirection.Inbound` — is
   verified with the receiver's own algorithm (`TenantAlgorithms`, else `DefaultAlgorithm`) and key
   (`DefaultKeyId`). It is refused when it is unsigned, when verification fails, or when its signing time
   is outside `MaxSignatureAgeMinutes`. Within the window, a signature this process has already handled
   successfully completes without running the handler again. A copy that arrives while another copy is
   still being handled is answered as in flight (a non-success result, so the transport redelivers it);
   that claim lapses after `ReplayClaimLease` if its holder never finishes. If the handler fails, the claim
   is released so a redelivery is handled.
3. **A local dispatch** is neither signed nor verified, because nothing crosses a process boundary.

The JSON a signature covers is produced by the registered `DispatchJsonSerializer`. A trimmed or Native AOT
application registers one built over its own `JsonSerializerContext`, which must include every signed
message type:

```csharp
builder.Services.AddSingleton(_ => new DispatchJsonSerializer(jsonContext: AppJsonContext.Default));
```

The framework's transport receive paths mark the context for you. If you receive messages through your
own loop, mark the context before dispatching:

```csharp
var context = new MessageContext(message, serviceProvider);
context.SetMessageDirection(MessageDirection.Inbound);
await dispatcher.DispatchAsync(message, context, cancellationToken);
```

### Replay protection across instances

Accepted signatures are recorded in an `ISignatureReplayStore`. The default is per process: a restarted
process, a cold start, or another instance does not know which signatures it accepted. To refuse replays
across instances, share a store:

```csharp
services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect("redis:6379"));
services.AddMessageSigning(opt => opt.DefaultKeyId = "service-signing-key");
services.AddRedisSignatureReplayStore();   // Excalibur.Security.Redis
```

:::caution Redis is best effort across a failover
Redis replicates asynchronously, so a failover can lose a record the old primary acknowledged, and a replay
of that message can then be accepted. For a strict guarantee use the SQL Server store below. Handlers must
still be idempotent either way.
:::

For a strict guarantee, use SQL Server. Apply `scripts/001_CreateSignatureReplaySchema.sql` from the
`Excalibur.Security.SqlServer` package to the database once, then:

```csharp
services.AddMessageSigning(opt => opt.DefaultKeyId = "service-signing-key");
services.AddSqlServerSignatureReplayStore(opt => opt.ConnectionString = replayConnectionString);
```

Every claim and expiry is decided by the database server's clock, and a committed record is durable before
it is acknowledged, so it survives a restart and, on a synchronously replicated database, a failover.

Size `MaxSignatureAgeMinutes` to cover clock skew and the longest time a message can wait in a transport: a
message older than the window when it arrives is refused. Set `ReplayClockSkew` to the largest clock
difference between any receiver and the store.

The middleware is registered automatically by both `AddMessageSigning()` and `AddAsymmetricSigning()`.

## See Also

- [Encryption Architecture](./encryption-architecture.md) — Message encryption for confidentiality
- [Encryption Providers](./encryption-providers.md) — Cloud-specific encryption providers
- [Security Overview](./index.md) — Security infrastructure overview
