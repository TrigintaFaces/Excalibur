---
sidebar_position: 2
title: Encryption Architecture
description: Comprehensive data protection and encryption patterns for Excalibur
---

# Encryption Architecture

Excalibur provides comprehensive encryption capabilities for data at rest and in transit, supporting enterprise compliance requirements including FedRAMP, GDPR, SOC 2, and HIPAA.

## Before You Start

- **.NET 10.0**
- Install the required packages:
  ```bash
  dotnet add package Excalibur.Security
  dotnet add package Excalibur.Compliance.Abstractions
  ```
- Familiarity with [middleware concepts](../middleware/index.md) and [encryption providers](./encryption-providers.md)

## Overview

The encryption architecture is built on three core components:

| Component | Purpose | Package |
|-----------|---------|---------|
| `IEncryptionProvider` | Field-level encryption/decryption | `Excalibur.Compliance.Abstractions` |
| `IKeyManagementProvider` | Key lifecycle and rotation | `Excalibur.Compliance.Abstractions` |
| `MessageEncryptionMiddleware` | Pipeline message encryption | `Excalibur.Security` |

```mermaid
flowchart TB
    subgraph Application["Application Layer"]
        MSG[Message]
        EVT[Domain Event]
        ENT[Entity]
    end

    subgraph Middleware["Dispatch Pipeline"]
        MEM[MessageEncryptionMiddleware]
    end

    subgraph Providers["Encryption Providers"]
        AES[AesGcmEncryptionProvider]
        REG[EncryptionProviderRegistry]
    end

    subgraph KeyMgmt["Key Management"]
        KMP[IKeyManagementProvider]
        AKV[Azure Key Vault]
        AWS[AWS KMS]
        HCV[HashiCorp Vault]
        MEM2[In-Memory]
    end

    subgraph Storage["Storage Layer"]
        ES[EncryptingEventStoreDecorator]
        PS[EncryptingProjectionStoreDecorator]
        IS[EncryptingInboxStoreDecorator]
        OS[EncryptingOutboxStoreDecorator]
    end

    MSG --> MEM
    MEM --> AES
    EVT --> ES
    ES --> AES
    AES --> REG
    REG --> KMP
    KMP --> AKV
    KMP --> AWS
    KMP --> HCV
    KMP --> MEM2
```

## Stored envelope framing

The at-rest field, inbox/outbox, projection and snapshot paths store an `EncryptedData`
JSON body inside a binary frame. `EncryptedData` owns the frame; each package keeps its
source-generated JSON serializer.

| Stored form | Reader behavior |
|---|---|
| `EXCR` + `00 01` + UTF-8 JSON | The current writer emits frame version 1. |
| `EXCR` + UTF-8 JSON | Permanently supported for valid existing envelopes, including leading JSON whitespace. |
| `EXCR` + `00` + another version | Recognized as encrypted; refused as an unsupported frame. |

The bytes `00 01` are hexadecimal. The outer frame version is independent of the
body's `FormatVersion` and the `EXCR1:` string carrier. Existing append-only events
do not need a rewrite, and support for their valid unversioned frames has no removal
window. This does not relax the crypto-shredding checks for a supported body format
and a key generation.

Use `EncryptedData.WrapEnvelope` and `UnwrapEnvelope` when integrating a serialized
body with this format. `UnwrapEnvelope` rejects a truncated or unsupported header
with `EncryptionException`; it does not validate JSON or authenticate ciphertext.
Consumer deserializers can still report malformed JSON separately. `EncryptedData.TryParse`
reads envelope metadata without keys and returns `false` with a null result for
malformed or unsupported input. Existing `ContinueOnError` and encryption-mode
policies still apply to the higher-level operations.

The discriminator is not authenticated and provides no downgrade resistance:
removing the two version bytes produces the supported legacy form. Ciphertext
authentication remains the encryption provider's responsibility.

### Upgrading applications that share encrypted storage

Old binaries cannot read new versioned writes. Quiesce affected writes and reads
as needed, upgrade every process that can consume the stored values, then resume
activity. Upgrading a process that both reads and writes immediately enables the
new writer; there is no separate writer-version switch or mixed-version deployment
guarantee. Include background jobs and delayed event replay in the reader inventory.

The header adds two bytes per newly encrypted value, which can add four characters
after Base64 encoding. Check application-defined column limits before upgrading.
The framework does not migrate databases or rewrite stored events automatically.

## AES-256-GCM Encryption

The default encryption provider uses AES-256-GCM, providing authenticated encryption with associated data (AEAD).

### Technical Specifications

| Parameter | Value | Description |
|-----------|-------|-------------|
| Algorithm | AES-256-GCM | NIST-approved, FIPS 140-2 compatible |
| Key Size | 256 bits (32 bytes) | Maximum AES key strength |
| Nonce Size | 96 bits (12 bytes) | GCM standard, randomly generated |
| Auth Tag | 128 bits (16 bytes) | Maximum authentication tag size |

### Basic Usage

```csharp
using Excalibur.Compliance;

// Inject IEncryptionProvider
public class MyService
{
    private readonly IEncryptionProvider _encryption;

    public MyService(IEncryptionProvider encryption)
    {
        _encryption = encryption;
    }

    public async Task<EncryptedData> EncryptSensitiveDataAsync(
        byte[] plaintext,
        CancellationToken ct)
    {
        var context = new EncryptionContext
        {
            TenantId = "tenant-123",
            Purpose = "pii-field"
        };

        return await _encryption.EncryptAsync(plaintext, context, ct);
    }

    public async Task<byte[]> DecryptSensitiveDataAsync(
        EncryptedData encrypted,
        CancellationToken ct)
    {
        var context = new EncryptionContext
        {
            TenantId = "tenant-123"
        };

        return await _encryption.DecryptAsync(encrypted, context, ct);
    }
}
```

### Encryption Context

The `EncryptionContext` provides tenant isolation, key selection, and associated authenticated data (AAD):

```csharp
var context = new EncryptionContext
{
    // Key selection
    KeyId = "my-encryption-key",      // Specific key (optional)
    KeyVersion = 3,                    // Specific version (optional)

    // Multi-tenant isolation
    TenantId = "tenant-123",           // Binds ciphertext to tenant

    // Operational metadata
    Purpose = "pii-field",             // For audit and key selection
    Classification = DataClassification.Confidential,

    // Additional authenticated data
    AssociatedData = Encoding.UTF8.GetBytes("order-123"),

    // Compliance
    RequireFipsCompliance = true       // Enforce FIPS mode
};
```

:::tip Multi-Tenant Security

`TenantId` is always included in the AAD (Associated Authenticated Data) as a length-prefixed field, even when empty or null. This ensures a stable, unambiguous AAD format across all tenancy modes. When a non-empty `TenantId` is provided, it cryptographically binds the ciphertext to the tenant -- attempting to decrypt with a different tenant ID will fail authentication, even with the correct key.
:::

## Key Management

### Key Lifecycle

Keys follow a defined lifecycle:

```mermaid
stateDiagram-v2
    [*] --> Active: Create/Rotate
    Active --> DecryptOnly: Rotate
    DecryptOnly --> PendingDestruction: Schedule Deletion
    PendingDestruction --> Destroyed: Retention Period Expires
    Active --> Suspended: Security Concern
    DecryptOnly --> Suspended: Security Concern
    Suspended --> Active: Reactivate
    Suspended --> Destroyed: Destroy
```

| Status | Encrypt | Decrypt | Description |
|--------|---------|---------|-------------|
| `Active` | ✅ | ✅ | Current key for new encryption |
| `DecryptOnly` | ❌ | ✅ | Rotated out, can still decrypt old data |
| `PendingDestruction` | ❌ | ❌ | Awaiting deletion, no operations |
| `Destroyed` | ❌ | ❌ | Permanently deleted |
| `Suspended` | ❌ | ❌ | Frozen due to security concern |

### IKeyManagementProvider Interface

```csharp
public interface IKeyManagementProvider
{
    // Key retrieval
    Task<KeyMetadata?> GetKeyAsync(string keyId, CancellationToken ct);
    Task<KeyMetadata?> GetKeyVersionAsync(string keyId, int version, CancellationToken ct);
    Task<KeyMetadata?> GetActiveKeyAsync(string? purpose, CancellationToken ct);

    // Key lifecycle
    Task<KeyRotationResult> RotateKeyAsync(string keyId, EncryptionAlgorithm algorithm,
        string? purpose, DateTimeOffset? expiresAt, CancellationToken ct);
}

// Administrative operations are a separate interface, so ordinary encryption paths cannot
// enumerate, suspend or delete keys.
public interface IKeyManagementAdmin
{
    Task<IReadOnlyList<KeyMetadata>> ListKeysAsync(KeyStatus? status, string? purpose, CancellationToken ct);
    Task<bool> SuspendKeyAsync(string keyId, string reason, CancellationToken ct);
    Task<bool> ReactivateKeyAsync(string keyId, CancellationToken ct);
    Task<bool> DeleteKeyAsync(string keyId, int retentionDays, CancellationToken ct);
}
```

## Key Management Providers

### In-Memory (Development Only)

```csharp
using Excalibur.Compliance;

// Development/testing only — keys are stored in memory
builder.Services.AddDevEncryption();
// Or: builder.Services.AddEncryption(e => e.UseInMemoryKeyManagement("dev"));
```

:::warning Development Only

`InMemoryKeyManagementProvider` stores keys in memory. Keys are lost on restart. **Never use in production.**
:::

### Azure Key Vault

```csharp
using Excalibur.Compliance.Azure;

builder.Services.AddAzureKeyVaultKeyManagement(azure =>
{
    azure.VaultUri(new Uri("https://my-vault.vault.azure.net/"))
         // Key naming
         .KeyNamePrefix("dispatch-encryption-")
         // Require Premium (HSM-backed) keys in production
         .RequirePremiumTier();
});
// Authentication uses DefaultAzureCredential (Managed Identity, environment,
// or developer credentials) unless a custom TokenCredential is supplied.
```

### AWS KMS

```csharp
using Excalibur.Compliance.Aws;

builder.Services.AddAwsKmsKeyManagement(aws => aws
    .Region("us-east-1")

    // Optional: Custom endpoint for LocalStack testing
    .ServiceUrl(configuration["AWS:ServiceUrl"]!)

    // Alias prefix used when keys are created and rotated
    .KeyAliasPrefix("alias/dispatch-encryption"));

// The key ARN is not a provider-builder setting, and it is not on the Compliance encryption
// options either -- it belongs to Excalibur.Security's own EncryptionOptions. The two types share
// a name, so qualify it.
builder.Services.Configure<Excalibur.Security.EncryptionOptions>(options =>
    options.AwsKmsKeyArn = "arn:aws:kms:us-east-1:123456789:key/12345678-...");
```

### HashiCorp Vault

```csharp
using Excalibur.Compliance.Vault;

// Core connection settings via the fluent builder
builder.Services.AddVaultKeyManagement(vault =>
    vault.VaultUri(new Uri("https://vault.example.com:8200"))
         .TransitMountPath("transit")
         .KeyNamePrefix("dispatch-"));   // Keys named: dispatch-{keyId}

// Authentication via Configure<VaultOptions> (grouped Auth sub-options)
builder.Services.Configure<VaultOptions>(options =>
{
    // Token auth
    options.Auth.AuthMethod = VaultAuthMethod.Token;
    options.Auth.Token = configuration["Vault:Token"];

    // Or AppRole auth
    // options.Auth.AuthMethod = VaultAuthMethod.AppRole;
    // options.Auth.AppRoleId = configuration["Vault:RoleId"];
    // options.Auth.AppRoleSecretId = configuration["Vault:SecretId"];
});
```

## Message-Level Encryption

### MessageEncryptionMiddleware

The middleware keeps a message that must be encrypted from crossing the process boundary in plaintext:

```csharp
using Excalibur.Security;

builder.Services.AddDispatch();
builder.Services.AddMessageEncryption(options =>
    {
        options.Enabled = true;
        options.EncryptByDefault = false;  // Only ISensitiveMessage types must be encrypted
        options.ExcludedMessageTypes = new HashSet<string> { "HealthCheckQuery" };
    });
```

An entry in `ExcludedMessageTypes` is a type's full name (namespace included), which matches that one type, or
its simple name, which matches every type of that name in any namespace; prefer the full name. An exclusion
switches off default encryption only. A message that implements `ISensitiveMessage` is always encrypted, whether
or not its name is listed, and the per-message context item `DisableEncryption` has the same limit.

### ISensitiveMessage Marker

Mark messages whose content must never cross a process boundary in plaintext:

```csharp
using Excalibur.Security;

public class CreatePatientAction : IDispatchAction, ISensitiveMessage
{
    public string FirstName { get; set; }
    public string LastName { get; set; }
    public string SSN { get; set; }  // Sensitive!
}

// Regular messages must be encrypted only when EncryptByDefault is set
public class GetOrderAction : IDispatchAction<Order>
{
    public Guid OrderId { get; set; }
}
```

### Pipeline Behavior

| Dispatch | Message must be encrypted | Result |
|----------|---------------------------|--------|
| Local (no transport endpoint) | any | handled normally |
| Routed to a transport | yes | sent with its body encrypted |
| Routed to a transport | no | sent |
| Received with an encrypted body | any | envelope admission runs first where supported; continuing deliveries are decrypted before payload deserialization and dispatch |
| Received in plaintext (context marked `MessageDirection.Inbound`) | `ISensitiveMessage` | refused, unless `AllowPlaintextSensitiveInbound` is set |
| Received | not sensitive | handled normally |

Every message bus encrypts the body it serializes, through the Data Protection key ring, and the marker
travels with it: a `DispatchEncryption` header, or on a CloudEvents transport the extension attribute
`dispatchencryption`, with the event's data encrypted and every other attribute readable. EventBridge without
CloudEvents cannot carry the marker and refuses the send. Senders and receivers must share the key ring:

```csharp
services.AddDataProtection()
    .SetApplicationName("Excalibur.Security")
    .PersistKeysToFileSystem(new DirectoryInfo(sharedKeyPath)); // or any shared key store
services.AddMessageEncryption();
```

`EncryptByDefault` defaults to `true`, so with the defaults every message routed to a transport is
encrypted. Set it to `false` to restrict encryption to `ISensitiveMessage` types. A transport's
`ITransportSender` and `ITransportReceiver` used directly apply the same encryption, by the message type the
sender is given; the inbound pump and those receivers decrypt, and a consumer reading through its own broker
client gets the encrypted body.

The standard pump defers its outer receiver's decryption until
[envelope admission](../transports/index.md#envelope-admission-before-payload-restoration) continues.
Invalid envelope metadata, or a proved absence of handlers in the finite standard local composition,
can be settled without opening the encrypted body. With `AcknowledgeUnhandledMessages` enabled, a
proved-unhandled delivery can therefore be acknowledged without authenticating or validating its
unused payload. Content-dependent authorization remains in the normal pipeline; admission is not a
replacement for it.

Continuing deliveries use the original receiver restoration routine, preserving the received body,
the same CloudEvent's data, restoration/failure markers, and the original `tenant-id` property passed
to the protector. Deferred calls are serialized per receiver wrapper under the per-message timeout and
delivery-lost cancellation token. Direct receiver calls still restore immediately, opaque outer
decorators retain their behavior, and serverless retains its processor-owned restoration path.

## Field-Level Encryption

### [PersonalData] Attribute

`[PersonalData]` marks fields that are encrypted at rest under the key of the record's **data subject**,
so destroying that subject's key crypto-shreds their personal fields while the rest of the record stays
readable. The attribute alone is not sufficient: the record must also name the data subject whose key
protects it.

```csharp
using Excalibur.Compliance;
using Excalibur.Dispatch;

// Subject-keyed field encryption applies to events written through the event store,
// so the annotated type here is an event. See the scope limits below.
[MessageName("patient.admitted.v1")]
public sealed record PatientAdmitted : DomainEvent
{
    // REQUIRED. Without a [DataSubjectId] member there is no subject key, and a write
    // through an encrypting store is REFUSED rather than stored in the clear.
    // May be a string, a Guid, or an integral type; it is formatted invariantly.
    [DataSubjectId]
    public Guid PatientId { get; set; }

    // Encrypted at rest under the subject's key. Must be a readable AND writable
    // string or byte[] to hold the ciphertext envelope.
    [PersonalData]
    public string FirstName { get; set; } = string.Empty;

    [PersonalData]
    public string LastName { get; set; } = string.Empty;

    [PersonalData]
    [Sensitive]  // Additional classification (masking/redaction); not what encrypts the field
    public string Ssn { get; set; } = string.Empty;

    public DateTime AdmittedOn { get; set; }  // NOT encrypted
}
```

Destroying this subject's key crypto-shreds `FirstName`, `LastName` and `Ssn` while `PatientId` and
`AdmittedOn` stay readable, so the event still loads after erasure.

#### Scope limits

These bound what `[PersonalData]` encrypts. Each is enforced, and where a field would otherwise be
written in the clear the write **fails closed** with an `EncryptionException` naming the type and the
member — it is never silently skipped.

| Limit | Behavior |
|---|---|
| **A data subject must be declared.** A type carrying `[PersonalData]` with no `[DataSubjectId]` member has no key to encrypt under. | Refused at the write, and at startup for registered types. |
| **One data subject per record.** The first `[DataSubjectId]` property found is the subject. | Additional annotations are not used. |
| **Only `string` and `byte[]` properties can carry ciphertext**, and each must be readable and writable (`{ get; set; }`). | A `[PersonalData]` member of any other type is refused. |
| **Only events written through the event store are subject-key encrypted**, and only once `AddEventSourcingCryptoShredding()` is registered. | Everywhere else the attribute selects nothing. |

That last limit is the one most often misread, so it is worth stating plainly: **`[PersonalData]` is
selected only on the event-store path.** In projections, snapshots, the inbox, the outbox, saga state,
and any repository of your own, `[PersonalData]` encrypts nothing. Those paths encrypt
`[EncryptedField]`/`[Sensitive]` properties under a *purpose* key instead — see the next section — and the
two selections are disjoint: a purpose-keyed field is not bound to a data subject, so erasing that
subject does not shred it.

`AddInboxEncryption()`, `AddOutboxEncryption()`, `AddProjectionEncryption()` and
`AddSnapshotEncryption()` protect those stores under a purpose key. They are worth registering — an
unencrypted inbox or outbox row holds the same payload in the clear — but they are not crypto-shredding,
and a host that configures crypto-shredding while leaving the inbox or outbox unencrypted is refused at
startup for that reason.

To store a type's personal data in the clear deliberately, declare it rather than leaving it to the
refusal:

```csharp
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.StorePersonalDataUnencrypted<AuditTrailEntry>();

public sealed record AuditTrailEntry(Guid Id);
```

:::warning A checklist row is only as true as this page
Field-level encryption is a technical capability this framework provides. It is not, by itself, evidence
that a given deployment satisfies a regulatory control: that depends on which paths you registered, which
properties you annotated, and whether your key-management provider is durable.
:::

### [EncryptedField] Attribute

For encryption under a stated **purpose key** rather than a data subject's key. `[EncryptedField]` and
`[Sensitive]` select a disjoint set of properties from `[PersonalData]`: purpose-keyed fields are not
bound to a data subject, so erasing a subject does not shred them.

```csharp
using Excalibur.Compliance;

public class PaymentInfo
{
    // string and byte[] are both supported, and each must be readable and writable.
    // An annotation on any other property type is REJECTED at construction rather
    // than skipped, so it cannot silently leave the value in plaintext.
    [EncryptedField(Purpose = "payment-data")]
    public required byte[] CardNumber { get; set; }

    [EncryptedField(Purpose = "payment-data")]
    public required string CVV { get; set; }
}
```

A `byte[]` property holds the envelope verbatim; a `string` property holds a versioned prefix followed by
the Base64 of the same envelope, which is how an already-encrypted value is told apart from plaintext.

## Encrypting Store Decorators

Transparent encryption for persistence layers using the decorator pattern:

### Event Store Encryption

```csharp
// AddEventSourcingCryptoShredding wires the encrypting decorators across the event
// store, inbox and outbox. Behaviour is configured on EncryptionOptions.
// The KEY-MANAGEMENT provider is what you register; the encryption provider is constructed over
// it. A host that registers none does NOT START -- the key-durability gate runs under
// ValidateOnStart and refuses. Register one of the three durable providers
// (AddAwsKmsKeyManagement, AddAzureKeyVaultKeyManagement, AddVaultKeyManagement), or
// UseInMemoryKeyManagement for development, which sets the explicit volatile opt-in.
builder.Services.AddEncryption(encryption => encryption
    .UseKeyManagement<AesGcmEncryptionProvider>("primary")
    .ConfigureOptions(options =>
    {
        options.Mode = EncryptionMode.EncryptAndDecrypt;
        options.DefaultPurpose = "event-data";
    }));

builder.Services.AddEventSourcingCryptoShredding();
```

### Encryption Modes

| Mode | Write Behavior | Read Behavior | Use Case |
|------|---------------|---------------|----------|
| `EncryptAndDecrypt` | Encrypt all | Decrypt all | Normal operation |
| `EncryptNewDecryptAll` | Encrypt new | Decrypt old & new | After migration |
| `DecryptOnlyWritePlaintext` | Write plaintext | Decrypt if encrypted | During migration |
| `DecryptOnlyReadOnly` | Reject writes | Decrypt only | Maintenance mode |
| `Disabled` | Pass through | Decrypt anything written encrypted earlier (inbox, outbox, projection store, bulk decryption; not yet the event store) | After migration completes |

### Available Decorators

| Decorator | Package | Purpose |
|-----------|---------|---------|
| `EncryptingEventStoreDecorator` | `Excalibur.EventSourcing` | Event store encryption |
| `EncryptingProjectionStoreDecorator` | `Excalibur.EventSourcing` | Projection encryption |
| `EncryptingInboxStoreDecorator` | `Excalibur.Compliance` | Inbox message encryption |
| `EncryptingOutboxStoreDecorator` | `Excalibur.Compliance` | Outbox message encryption |

The event-store decorator validates nonblank stream identifiers and required arguments before
encrypting caller events or accessing storage. This also applies to its transactional append capability,
which requires a staging callback. Invalid arguments raise argument exceptions in every encryption
mode. With valid arguments, an already-cancelled call raises `OperationCanceledException` before
personal fields are changed. A valid, uncancelled write in read-only mode remains prohibited.

### Inbox and outbox registration

Register all inbox and outbox implementations before calling `AddInboxEncryption` or
`AddOutboxEncryption`. These helpers cover independent unkeyed registrations as well as provider and
`"default"` keyed registrations. Forwarding aliases reuse the decorated result; independently registered
stores receive their own layer. Public registration order, service keys and lifetimes remain unchanged.
A store registered later is not covered by an earlier decoration call, so keep encryption decoration
after store registration in the composition root.

For custom `DecorateKeyedStores` factories, respect the original store's disposal ownership. Instances
supplied by the caller remain caller-owned; disposable type/factory activations remain container-owned.
Return a non-owning wrapper rather than a borrowed disposable instance unchanged. Use asynchronous
scope/provider disposal when an owned store implements only `IAsyncDisposable`. As with ordinary
container aliases, disposal implementations must be idempotent.

### Outbox caller ownership

For preencoded outbox writes, `EncryptAndDecrypt` and `EncryptNewDecryptAll` encrypt an owned snapshot
rather than replacing the caller's payload. Ordinary Stage, multi-transport Stage and the atomic
sent-plus-inbox batch route capture payload bytes, scalar fields, dictionary containers and transport
records before encryption awaits. Retrying the same caller envelope therefore starts from its plaintext,
including after an encryption or inner-store failure. Nested objects inside headers/metadata retain their
existing value semantics; this is not recursive cloning of arbitrary application object graphs.

`DecryptOnlyWritePlaintext` and `Disabled` retain their pass-through envelope/payload/transport references.
`DecryptOnlyReadOnly` rejects these writes before copying or enumerating caller transports. An undefined
mode is rejected before encryption, enumeration or inner writes; it never silently selects plaintext.
Each write captures its mode once. Changing configuration affects later writes, not an in-flight write's
chosen behavior. Read behavior and typed completion/capability forwarding remain separate from this
payload-ownership boundary.

Legacy `EnqueueAsync` keeps serialization and envelope construction inside the owning provider.
Encrypting modes require its optional `IOutboxPayloadTransformStore` capability, so encryption receives
the exact serialized bytes and prepared record tenant before any row is accepted. A missing capability
refuses the legacy write with an actionable error; it never substitutes generic JSON or stores plaintext.
Preencoded `StageMessageAsync` remains available without this legacy capability. The raw transform
writer is deliberately hidden by the encryption decorator to prevent callers bypassing encryption.

The provider copies callback-owned output before persistence and checks cancellation after the callback,
before accepting the write. Callback failure/cancellation causes no accepting row mutation. Cancellation
racing with persistence retains that provider's existing transaction and uncertainty semantics.
This capability retains the legacy serialization warnings; it is not a NativeAOT certification.

### Tenant Binding in the Store Decorators

The decorators build the `EncryptionContext` for you, per record, and bind a tenant into the AAD. Which tenant depends on whether the record carries one:

| Decorator | Tenant bound on write | Tenant bound on read |
|-----------|----------------------|----------------------|
| `EncryptingOutboxStoreDecorator` | the message's `TenantId` | the stored message's `TenantId` |
| `EncryptingInboxStoreDecorator` | the ambient tenant (the one the inbox store stamps on the entry) | the stored entry's `TenantId` |
| `EncryptingProjectionStoreDecorator` | the ambient tenant | the ambient tenant |
| `EncryptingEventStoreDecorator` | not applicable (personal fields use per-subject keys) | the ambient tenant |

- **Outbox and inbox bind the record's own tenant on read**, never the reader's ambient tenant. Both are drained for every tenant by background processors that run outside any tenant scope, so the record's tenant is the only value that can be re-derived at drain time. A payload moved into a row carrying a different tenant fails authentication.
- **A record with no tenant** (`null`, empty, or whitespace) binds the reserved untenanted partition value, the same value the store returns for it on read.
- **Ambient context is separate from record ownership.** Decorators that consume `ITenantContext` receive the configured tenant context. Outbox writes and drains bind the message's own `TenantId`; the outbox decorator does not require an ambient request tenant to drain records for different tenants.
- **Keys are not per tenant on these paths.** One active key per purpose serves every tenant, so the AAD tenant is the only cryptographic tenant separation the decorators provide. Authorization and each store's query scope remain separate controls. Outbox workers and `GetAllTenants` administration are estate-wide, so this AAD binding does not turn those operations into tenant-confined queries.

### Mixed-Mode Migration

The decorators support seamless migration from plaintext to encrypted data:

```csharp
using Excalibur.Compliance;               // EncryptionMode
using Excalibur.Compliance.Configuration; // EncryptionOptions

// Phase 1: Start encrypting new data, decrypt both old and new
builder.Services.Configure<EncryptionOptions>(o =>
    o.Mode = EncryptionMode.EncryptNewDecryptAll);

// Phase 2: Run background re-encryption job
// (See Key Rotation section below)

// Phase 3: All data encrypted, normal operation
builder.Services.Configure<EncryptionOptions>(o =>
    o.Mode = EncryptionMode.EncryptAndDecrypt);
```

## Key Rotation

### IReEncryptionService

Re-encrypt data when keys rotate:

```csharp
using Excalibur.Compliance;

public class KeyRotationJob : BackgroundService
{
    private readonly IReEncryptionService _reEncryption;
    private readonly IKeyManagementProvider _keyManagement;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Rotate key
        var result = await _keyManagement.RotateKeyAsync(
            keyId: "my-key",
            algorithm: EncryptionAlgorithm.Aes256Gcm,
            purpose: "event-data",
            expiresAt: DateTimeOffset.UtcNow.AddDays(90),
            ct);

        // Re-encrypt existing data with new provider
        var options = new ReEncryptionOptions
        {
            SourceProviderId = "old-provider",
            TargetProviderId = "new-provider",
            BatchSize = 1000,
            ContinueOnError = true
        };

        var processed = 0;
        await foreach (var item in _reEncryption.ReEncryptBatchAsync(
            GetEntitiesAsync(), options, ct))
        {
            if (item.Success)
                processed += item.FieldsReEncrypted;
        }

        _logger.LogInformation("Re-encrypted {Count} fields", processed);
    }
}
```

### Lazy Re-Encryption

Configure lazy migration to automatically re-encrypt plaintext data on read/write:

```csharp
using Excalibur.Compliance;               // LazyMigrationMode
using Excalibur.Compliance.Configuration; // EncryptionOptions

builder.Services.Configure<EncryptionOptions>(options =>
{
    options.LazyMigrationEnabled = true;
    options.LazyMigrationMode = LazyMigrationMode.OnRead;
});
```

## FIPS 140-2 Compliance

### Validation

```csharp
// Check if running in FIPS mode
var provider = serviceProvider.GetRequiredService<IEncryptionProvider>();
var isFipsCompliant = await provider.ValidateFipsComplianceAsync(ct);

if (!isFipsCompliant)
{
    _logger.LogWarning("System is not running in FIPS 140-2 mode");
}
```

### Configuration

```csharp
builder.Services.AddEncryption(encryption => encryption
    .ConfigureOptions(options => options.RequireFipsCompliance = true));

// Per-operation enforcement
var context = new EncryptionContext
{
    RequireFipsCompliance = true  // Throws if not FIPS compliant
};
```

### Platform Requirements

| Platform | FIPS Mode |
|----------|-----------|
| Windows | Registry value `FipsAlgorithmPolicy` under `HKLM\SYSTEM\CurrentControlSet\Control\Lsa` |
| Linux | `/proc/sys/crypto/fips_enabled = 1` |
| Azure | Azure FIPS-enabled VMs |
| AWS | AWS GovCloud, FIPS endpoints |

### How detection works

On Windows, FIPS status is read from the `FipsAlgorithmPolicy` registry value named above. On Linux it is read from `/proc/sys/crypto/fips_enabled`.

:::caution Re-generate Windows compliance evidence produced by an earlier version
Detection previously read `CryptoConfig.AllowOnlyFipsAlgorithms`. .NET Core and later pin that property to `false` and never populate it from the host policy, so **every Windows host reported *not FIPS compliant*, including one genuinely running under FIPS policy**. That result feeds the SOC 2 encryption control validator, so evidence generated on a Windows host you believe is FIPS-enabled recorded a false negative. Re-generate it.
:::

#### Unconfirmed is not the same as disabled

`FipsDetectionResult` carries a boolean `IsFipsEnabled` and a `ValidationDetails` string, and there are three outcomes rather than two:

| Outcome | `IsFipsEnabled` | What it means |
|---------|-----------------|---------------|
| Policy on | `true` | The host policy enables FIPS. |
| Policy off | `false` | The host policy is present and disabled — a deployment decision. |
| Policy unreadable | `false` | The value is absent or inaccessible. `ValidationDetails` states that compliance is **unconfirmed**. |

The third outcome reports `false` because the check cannot assert compliance it did not establish — but it is a different problem from a policy deliberately turned off. **Read `ValidationDetails`, not only the boolean.** An unconfirmed result usually means the process cannot read the registry key and is an operational fault to resolve; reporting it as a settled *not compliant* would assert something the check never determined.

`AesGcmEncryptionProvider` resolves this through the detector rather than reading the runtime property itself, so the provider and the compliance report cannot disagree. It accepts an optional `IFipsDetector`; hosts that supply none are unaffected.

## Crypto-Shredding (GDPR)

For GDPR right-to-erasure compliance, delete the encryption key to render all data unrecoverable:

```csharp
// Crypto-shredding for GDPR compliance
public class GdprErasureHandler
{
    // Key deletion is an administrative operation, so this takes IKeyManagementAdmin.
    private readonly IKeyManagementAdmin _keyManagement;

    public async Task ExecuteErasureAsync(string userId, CancellationToken ct)
    {
        // User's data was encrypted with a user-specific key
        var userKeyId = $"user-{userId}-pii";

        // Delete the key - all encrypted data becomes unrecoverable
        await _keyManagement.DeleteKeyAsync(
            keyId: userKeyId,
            retentionDays: 7,  // Grace period for recovery
            ct);
    }
}
```

## Compliance Mapping

| Feature | FedRAMP | GDPR | SOC 2 | HIPAA |
|---------|---------|------|-------|-------|
| AES-256-GCM | SC-28 | Art 32 | C2 | §164.312(a)(2)(iv) |
| Key rotation | SC-12 | Art 32 | C2 | §164.312(a)(2)(iv) |
| Tenant isolation | AC-4 | Art 25 | CC5 | §164.312(a)(1) |
| FIPS compliance | SC-13 | - | - | §164.312(a)(2)(iv) |
| Crypto-shredding | - | Art 17 | C3 | Disposal |
| Audit logging | AU-3 | Art 30 | CC4 | §164.312(b) |

## Best Practices

### Do

- Use tenant-specific encryption contexts for multi-tenant applications
- Rotate keys regularly (90 days recommended)
- Enable FIPS mode for government/healthcare workloads
- Use cloud KMS (Azure Key Vault, AWS KMS) in production
- Test key rotation and re-encryption procedures

### Don't

- Store encryption keys in code or configuration files
- Use `InMemoryKeyManagementProvider` in production
- Skip AAD (Associated Authenticated Data) for tenant-bound data
- Ignore `DecryptOnly` keys - they contain historical data
- Delete keys without a retention period

## Related Documentation

- [Compliance Quick Start](../compliance/quick-start.md) - Getting started with compliance features
- [Audit Logging](audit-logging.md) - Security audit trails
- [GDPR Compliance](../compliance/checklists/gdpr.md) - Data protection requirements
- [FedRAMP Compliance](../compliance/checklists/fedramp.md) - Federal security requirements

## See Also

- [Encryption Providers](./encryption-providers.md) — Detailed configuration for AES-GCM, Azure Key Vault, AWS KMS, and HashiCorp Vault providers
- [Authorization & Audit (A3)](./authorization.md) — Activity-based authorization and access control for encrypted resources
- [Data Masking](../compliance/data-masking.md) — Field-level data masking and PII redaction for compliance
