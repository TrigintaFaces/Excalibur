# At-least-once delivery with a SQL inbox

This bounded consumer example executes the framework's public `ILeasedInboxStore` protocol against
SQL Server. It completes and exits; a failed assertion, SQL failure or 60-second deadline produces a
nonzero exit. It does not publish through a broker or run an outbox background service. The configured
`OutboxDeliveryGuarantee.AtLeastOnce` illustrates the producer policy that can cause redelivery.

## Run

Use a dedicated SQL Server database. Create the database first and set its connection string through
configuration; do not commit credentials. From the repository root, in PowerShell:

```powershell
$env:ConnectionStrings__Inbox = '<connection string for your dedicated sample database>'
dotnet run --project samples/09-advanced/deployment/BackgroundServices/AtLeastOnceWithInbox `
  -p:BuildExamplesAndTests=true -- --Provision=true
```

`--Provision=true` explicitly applies the canonical multi-tenant schema embedded from
[src/Excalibur/Excalibur.Inbox.SqlServer/Scripts/001_CreateInboxSchema.MultiTenant.sql](../../../../../src/Excalibur/Excalibur.Inbox.SqlServer/Scripts/001_CreateInboxSchema.MultiTenant.sql).
There is no copied schema in this sample. It uses the default `dbo.inbox_messages` table. Provisioning
requires DDL permission and creates missing objects; it does not drop or upgrade existing tables.
Use a fresh database if an earlier sample created an incompatible table.

After provisioning, run without `--Provision=true` using a login with the necessary table permissions.
Normal execution performs no DDL. Every run uses new message IDs, so reruns do not reuse earlier results.

## What the executable verifies

- Sixteen attempts begin together for one message and stable handler identity. The winner holds its
  lease until all competing acquisition calls return: exactly one handler effect and one recorded
  completion must occur.
- A subsequent delivery is suppressed after processed state has been verified. A fresh service
  provider must independently read that persisted state.
- `sample-tenant` and `neighbor-tenant` use the same message/handler identity independently. Each
  provider has a fixed tenant context; concurrent calls never mutate a shared context.
- A simulated handler rejection before any effect is recorded with `FailAsync`. A new lease then
  admits the retry, and completion must persist successfully.

Successful output begins with `PASS` and reports each of these checks. These executable assertions
are acceptance checks, not a throughput benchmark or a broker integration test.

## Consumer protocol

Acquire with `TryAcquireLeaseAsync` before executing the handler. Keep the returned lease token and
pass it to `CompleteAsync` after success, or to `FailAsync` when the handler fails. Failure is ownership
fenced: `FailAsync` returns false when the caller no longer owns the entry. Successful completion is
deliberately unfenced and records effects that happened even after another caller reclaimed the lease.
`CompleteAsync` returns false only when the entry no longer exists; its token is not permission to
discard an already-successful handler outcome. Check both results according to these different meanings.

The embedded creation script includes `RecoveryDisposition`. Provisioning this sample does not upgrade
existing tables: stop old writers and apply the provider's `003_AddRecoveryDisposition.sql` migration
after any required lease-token migration before using an existing inbox with the new binaries.

A null acquisition means **not acquired**: the message may already be processed, or another processor
may still be running. Do not blindly acknowledge a broker delivery on that result. Your transport's
redelivery/acknowledgment policy must distinguish those cases appropriately.

Do not catch a completion timeout and call `FailAsync` as though the handler failed. The completion
may already have committed; its outcome is uncertain. Reconcile durable state under the supported
consumer protocol before deciding what to retry.

The five-minute lease exceeds this demonstration's 60-second execution deadline. That bound does not
prove safety during arbitrary process pauses. A crash after an external business effect but before
completion can repeat the effect on redelivery. Use idempotent business operations or the framework's
supported shared-transaction integration when effects and inbox completion must commit atomically.
This example's in-memory counter demonstrates admission; it is not a durable business transaction.

## Deployment scope

This example is explicitly multi-tenant (`RequireTenant = true`). Its canonical schema includes the
exact tenant discriminator and computed byte-length key. The single-tenant schema is a different
mode and is intentionally rejected here. See the [SQL inbox package guide](../../../../../src/Excalibur/Excalibur.Inbox.SqlServer/README.md)
for deployment-specific provisioning. No runtime source generation or NativeAOT claim is made by
this managed SQL demonstration.
