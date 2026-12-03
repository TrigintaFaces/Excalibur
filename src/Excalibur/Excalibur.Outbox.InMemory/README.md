# Excalibur.Outbox.InMemory

In-memory implementation of the outbox pattern for Excalibur, suitable for development and testing.

## Claim ownership

Each lease acquisition returns a detached envelope with a new `DispatcherId`. Keep that identity
with the acquisition. Use `IClaimScopedOutboxStore` for ungated success/failure/backoff and
`IClaimScopedDeadLetterableOutboxStore` for ungated dead-letter completion. Fenced workers pass
`OutboxWriteAuthority` to success/failure and dead-letter authority overloads.
A late report from an older acquisition returns `ClaimLost`, including when the current lease was
already released or expired even if no successor has claimed it yet. Guards, outcomes, mutation and
lease/floor cleanup share the same claim lock. Tokens must be positive and claim identities nonblank. A newer tenure is still
reported as `FenceRefused` before row-level outcomes.

A lease is valid until, but not including, its expiration instant. At the expiration instant,
completion with its old identity is refused and a new acquisition may receive a different identity.
Retry schedules and failure floors still apply independently.

Staging and reads copy the envelope, payload bytes, top-level headers and transport delivery records.
Header values are not deep-cloned; callers must treat nested consumer header objects as immutable.
Lease timeout, retry floors and sent-message retention are unchanged.

The older completion overloads carrying only a message ID or tenure token do not establish
same-tenure acquisition ownership. They remain weaker direct administrative APIs; framework workers
use the strong capabilities. These changes do not strengthen the token-only success or dead-letter
contracts or make an in-memory high-water mark durable across application restart.

## Immutable prepared submissions

Register explicit generated header metadata to expose `IOutboxPreparer` through the selected
`IOutboxStore.GetService`. The same metadata registration works with `UseInMemory()`:

```csharp
services.AddSingleton(new OutboxMetadataSerialization(options => new AppHeaderJson(options)));
services.AddInMemoryOutboxStore(options => options.MaxPreparedSubmissions = 10000);
```

The generated context must include `Dictionary<string, object>` and every actual nested header value
type. Preparation serializes headers once through the owning codec, freezes the envelope, payload and
transport records, and returns an immutable handle. Prepared headers use persisted metadata semantics:
non-null values on reads are independent `JsonElement` values, as in SQL storage. The ordinary staging
API retains the shallow header-object behavior described above; it does not advertise deep cloning.

Retain the same prepared handle for retry. `Staged` and `AlreadyStaged` establish atomic acceptance of
the complete message, transports and receipt **only for this store instance's lifetime**. Disposal or
process restart loses the data; this provider is for development and testing, not durable production
recovery. Canonical identity includes the store instance, normalized tenant, all frozen values, transport
order, and the fixed UTC deadline. Receipts rely on SHA-256 collision resistance. Message IDs remain
globally unique within the store; a legacy row or a different tenant's row is not matching receipt
proof and produces `Unknown`, never `AlreadyStaged`.

`MaxPreparedSubmissions` is positive and bounds receipt count independently of `MaxMessages`.
Payload cleanup and terminal eviction preserve unexpired receipts. Exact retries work even when either
capacity is full; new admissions fail before insertion when receipt capacity is exhausted. No live
receipt is evicted to make room. These are count limits, not a limit on total payload bytes.

Admission and receipt cleanup share a nondecreasing maximum observed provider time. Moving the clock
backwards cannot resurrect an expired handle after evidence has been removed. A forward clock jump
can shorten admission availability, and moving it back does not undo expiry. A retained receipt can
still prove earlier acceptance after the deadline. An expired handle without evidence cannot insert.

Run the shared [PreparedOutbox sample](../../../samples/04-reliability/PreparedOutbox/README.md) for
public registration, generated metadata, exact retry/conflict handling and drain verification. No
additional host template is needed for this optional testing capability.

## License

This project is multi-licensed under:
- [Excalibur License 1.1](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-EXCALIBUR.txt)
- [AGPL-3.0-or-later](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-AGPL-3.0.txt)
- [SSPL-1.0](https://github.com/TrigintaFaces/Excalibur/blob/main/licenses/LICENSE-SSPL-1.0.txt)

See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for details.
