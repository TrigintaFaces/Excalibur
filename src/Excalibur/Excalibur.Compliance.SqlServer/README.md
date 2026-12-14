# Excalibur.Compliance.SqlServer

SQL Server implementation of IKeyEscrowService for the Excalibur framework. Provides key escrow storage with Shamir's Secret Sharing for split-knowledge key recovery using Dapper.

## Part Of

This package is included in the following metapackages:

| Metapackage | Tier | What It Adds |
|---|---|---|
| `Excalibur.SqlServer` | Complete | Everything for SQL Server: ES + Outbox + Inbox + Saga + LE + Audit + Compliance + Data |

> **Tip:** Install `Excalibur.SqlServer` for a production-ready SQL Server stack with a single package reference.

## Installation

```bash
dotnet add package Excalibur.Compliance.SqlServer
```

## Quick Start

```csharp
services.AddSqlServerErasureStore(options =>
    options.ConnectionString = connectionString);
```

## Schema

This package ships the scripts below under `scripts/`. Apply **all** of them, in numeric order —
only `002` is optional, and only if you never register key escrow.

| Script | Required when you use | Affects |
|---|---|---|
| `001_CreateComplianceSchema.sql` | the erasure, data-inventory and legal-hold stores | `ErasureRequests`, `ErasureCertificates`, `ErasureDestroyedKeys`, `ErasureDestructionIntents`, `DataInventoryRegistrations`, `DiscoveredDataLocations`, `LegalHolds` |
| `002_CreateKeyEscrowSchema.sql` | key escrow (`AddSqlServerKeyEscrow`) | `KeyEscrow`, `RecoveryTokens`, `KeyEscrowWrap` |
| `003_ReplaceLegalBasisColumns.sql` | the legal-hold store | column changes only |
| `004_AddLegalHoldReleaseAndVersion.sql` | the legal-hold store | column changes only |
| `005_AddKeyDestructionLedger.sql` | the erasure store | `ErasureDestroyedKeys`, `ErasureDestructionIntents` — already made by 001, so a no-op on a fresh database and the upgrade path for one provisioned earlier |
| `006_AddKeyMintLedger.sql` | the erasure store | `ErasureMintedKeys` |
| `007_AddDataSubjectTokenFingerprint.sql` | the erasure store | `ErasureTokenFingerprint` |
| `008_AddRetentionDeclarationLedger.sql` | the erasure store | `ErasureRetentionDeclarations` |
| `009_AddErasureClaimLease.sql` | the erasure store | column changes only: who holds an erasure request, and until when |
| `010_AddCertificatePayloadColumns.sql` | the erasure store | column changes only |
| `011_AddErasureHandleOutcomes.sql` | the erasure store | column changes only: what the erasure established about each key handle |
| `012_AddErasureSubjectSeal.sql` | the erasure store | `ErasureSubjectSeals`, and the `AbandonedAt` column on `ErasureMintedKeys`: the seal an erasure holds on a data subject while it destroys the subject's keys |
| `013_AddKeyEscrowWrappedDataKey.sql` | key escrow | column changes only: the wrapped data key on `KeyEscrow` and `KeyEscrowWrap`. **Required if you applied `002` before this release** — see below |

They make the `compliance` schema if it is absent, and every statement in every script is guarded, so
the set is safe to re-run and safe to apply to a database that already holds some of the tables.

```sh
for f in 001_*.sql 002_*.sql 003_*.sql 004_*.sql 005_*.sql 006_*.sql 007_*.sql 008_*.sql 009_*.sql 010_*.sql 011_*.sql 012_*.sql 013_*.sql; do
  sqlcmd -S server -d database -i "$f"
done
```

**`013` is required if you applied `002` before this release, and your next escrow write fails without
it.** Every statement in `002` is guarded on the table existing, so re-running it against a database
provisioned earlier adds no columns and reports success — the escrow store then writes to
`WrappedKeyBlob` and the server reports an invalid column name. On a fresh database `002` already
creates the columns and `013` is a no-op, so applying it is safe either way.

Rows already written are unaffected if your key service exports key material: an absent wrapped key is
their true reading and they keep recovering. **Rows written under a key service that only wraps — a cloud
KMS or an HSM — were never recoverable and cannot be repaired**, because repairing one would require
reading it, which is the operation that does not work. Re-escrow those keys from the keys themselves if
you still hold them, and treat the existing rows as holding nothing.

**`006` and `007` are required, not optional.** The erasure store will not start without
`ErasureMintedKeys`: the erasure enumerates the key handles it destroys from that ledger rather than
re-deriving them, so a missing ledger would mean a handle holding the subject's data that nothing
destroys. And `ErasureTokenFingerprint` is what refuses startup when the data-subject hashing key has
changed, which would otherwise orphan every pseudonymised record. Startup fails fast and names the
missing table, so a partial provision is loud rather than silent — but it does mean the store never
starts.

A database provisioned by an earlier prerelease has no in-place upgrade path; re-provision it from
these scripts.

#### `DiscoveredDataLocations` constrains the session settings of every writer

The table enforces its natural key through an indexed computed column, because SQL Server's 900-byte
index limit cannot hold the key values directly. SQL Server then refuses any `INSERT` or `UPDATE`
from a session whose `QUOTED_IDENTIFIER` is `OFF` — including `sqlcmd`, which defaults it off. The
application is unaffected, because the client turns it on when it connects. Ad-hoc repair, bulk
import and ETL against that table are not: set `QUOTED_IDENTIFIER ON` first, or the write is rejected
with an error that names the setting and not the cause.

#### Never rewrite a stored tenant term on `KeyEscrow`

The tenant term there is not only a column: the escrow service feeds it into the authenticated
encryption of the key material and reads it back out of the column to decrypt. Rewriting a stored
term therefore invalidates the ciphertext, which cannot be re-authenticated without the master key —
the row still looks correct and the key can never be recovered again.

### Erasure, data inventory and legal holds

These stores verify their schema on startup and throw if it is absent, so a missing table is
reported before any request is recorded.

Setting `AutoCreateSchema = true` makes a store create its own tables on first use instead. That
is a convenience for development: it requires the application's own credentials to hold DDL
rights, which production deployments usually withhold deliberately, and it puts schema changes
outside whatever change control governs the database. On the erasure and legal-hold surfaces that
is rarely the right trade — prefer the script.

### Ordering legal holds against key destruction

When the legal-hold store and the erasure store are in one database, a hold that commits before a key's
destruction decision always blocks that key. Placing a hold and updating one are both ordered. **Both
connection strings must name the database** (`Initial Catalog=`) and spell the server the same way: a connection string
with no database orders nothing, and the server is compared as written. When the ordering is not in force
the host logs one Warning at start-up giving the reason. A hold write that had to wait for an open key
decision logs a Warning naming the hold.

### Tenant identity in legal holds and data inventory

Tenant IDs are exact values: `tenant-a` and `tenant-a ` address different partitions.
Legal-hold reads include global holds, but a scoped caller can update only its own holds.
Global data-inventory registrations remain visible to scoped readers; visibility does not
allow a tenant to overwrite or remove the global registration. The named tenant
`__untenanted__ ` is distinct from the reserved `__untenanted__` partition.

Both the shipped create script and `AutoCreateSchema` include the computed `TenantIdLength`
column in the registration natural key. This allows otherwise identical registrations for
tenant IDs that differ by trailing spaces. Discovery records retain their length-prefixed
natural-key hash. Data-map counts and registration matching use exact tenant identity too.

Provision fresh databases with the shipped scripts. Existing tables are not upgraded by
`AutoCreateSchema` or by rerunning the guarded create script. A registration table missing
`TenantIdLength` is rejected on initialization; the presence check does not certify a manually
modified key or computed-column definition. Use the shipped schema for this alpha.

### Retention declarations

The retention ledger records exact `(TenantId, AggregateType)` pairs, including case and trailing
spaces. Repeated declarations preserve existing withdrawal tombstones. Recording succeeds only
when the exact row is present; a duplicate error for another unique key is reported as an incomplete
advance while later declarations are still attempted. Withdrawal holds a serializable transaction
through the update and outcome classification, preserving the first withdrawal's actor and reason.

Script `008_AddRetentionDeclarationLedger.sql` and automatic creation use a narrow surrogate
primary key and a unique nonclustered natural key with both byte lengths. This supports the full
64-character tenant and 512-character aggregate-type columns. Startup verifies the natural key
and the persisted length expressions. Existing tables are not upgraded; provision a fresh schema
from the current scripts for this alpha.

### Key escrow

Key escrow behaves differently, and the difference matters: it does **not** verify its schema on
startup and has no `AutoCreateSchema` option. If the tables are missing you will not find out at
startup — you will find out on the first escrow write, as `Invalid object name`.

Run `002_CreateKeyEscrowSchema.sql`, then escrow one key and recover it, before you rely on escrow
to protect a key you cannot afford to lose. An escrow you have never recovered from is a backup
you have never restored.

If you override `SchemaName` or any table name, rename the corresponding objects in the script to
match.

### The encryption provider, and where the master key comes from

Escrow encrypts every key it stores before writing it, so `AddSqlServerKeyEscrow` needs an
`IEncryptionProvider` registered. If none is, the host now refuses to start and says so. It does
not start and fail later, because "later" for escrow means recovery, and recovery is the moment
you no longer have the thing you were protecting.

```csharp
services.AddComplianceEncryption(/* ... */);   // register this
services.AddSqlServerKeyEscrow(options => { /* ... */ });
```

**The provider behind it must outlive the process.** This is the part that is easy to get wrong,
because the wrong choice works perfectly in development:

| Key source | Survives restart | Use for |
|---|---|---|
| `InMemoryKeyManagementProvider` | **No** | development and tests only |
| AWS KMS, Azure Key Vault, HashiCorp Vault | Yes | production |

A key held in memory is gone at the next restart, and everything escrowed under it becomes
unreadable. Nothing reports this at the time — escrow keeps accepting writes, and the loss only
becomes visible when someone tries to recover.

Cloud key services do not hand out key material; that non-export property is the reason to use
one. They are supported through **envelope encryption** instead: the framework generates a
single-use data key, encrypts your payload with it locally, and asks the key service to wrap that
data key. Only the wrapped form is stored, and unwrapping it requires reaching the key service. A
provider supplies this by implementing `IKeyWrappingProvider`, which the AWS, Azure and Vault
providers do.

Whichever you choose, escrow one key and recover it before you rely on escrow — an escrow you
have never recovered from is a backup you have never restored.

## Documentation

See the [main documentation](https://github.com/TrigintaFaces/Excalibur) for detailed guides and API reference.

## License

This package is part of the Excalibur framework. See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for license details.
