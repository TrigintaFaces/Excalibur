# Excalibur.Security — message signing and in-flight encryption guarantees

This document states what the message signing and message encryption middleware guarantee, how each
guarantee is achieved, the tests that fail when it is violated, and what remains the consumer's job.

## Where a message came from is decided by the pipeline

Both middlewares behave differently for a message that is **received** and one that **leaves the
process**. Neither reads that from the message.

- **Received** means a receive path recorded `MessageDirection.Inbound` on the context's typed
  `IMessageDirectionFeature`. The framework's receive paths do this:
  `TransportInboundPump` (the inbound pump every transport receiver runs under),
  `TransportContextFactory.CreateForReceive` (every broker adapter),
  `InMemoryTransportAdapter.ReceiveAsync`, `GrpcTransportAdapter.ReceiveAsync`,
  `MessageContextSerializer.DeserializeFromDictionary`, and `DefaultCloudEventBatchProcessor`.
  A consumer that receives through its own loop calls `context.SetMessageDirection(MessageDirection.Inbound)`
  before dispatching. A header or `Items` entry cannot set it, and a child context does not inherit it.
- **Leaves the process** means the dispatcher's routing decision names a transport endpoint other than
  `local` (`MessageBoundary.LeavesTheProcess`, `Internal/MessageBoundary.cs`). The terminal pipeline step
  hands such a message to that transport.
- Anything else is a local dispatch. Neither middleware signs, verifies, or refuses it.

## Guarantee: signing (`Signing/MessageSigningMiddleware.cs`)

With `RequireValidSignature = true` (the default):

1. **A received message reaches its handler only if it carries a signature that verifies** under the
   receiver's configured algorithm (`TenantAlgorithms`, else `DefaultAlgorithm`) and key
   (`DefaultKeyId`). Algorithm, key id and purpose values carried by the message are ignored
   (`BuildSigningContext`, `:402`).
2. **The signature covers** the message's declared name, the tenant it was signed for, a 128-bit nonce
   from `RandomNumberGenerator`, the JSON of the message, and the signing time to the second. Changing
   any of them, including relabelling the tenant or moving the timestamp, fails verification. A
   receiving context that carries its own tenant must carry the signed one.
3. **Replay window.** A received signature whose signing time differs from the receiver's clock
   (`TimeProvider`) by more than `MaxSignatureAgeMinutes`, in either direction, is refused (`:361`).
   Within the window, one process handles a given signed content at most once with a successful result.
   Acceptance is an atomic claim on the SHA-256 of what was authenticated (`:396`, `:235`), so a
   re-spelled or second valid signature over the same content is the same claim. The claim has two
   states:
   - **claimed**, while the handler runs, for at most `ReplayClaimLease`. Another copy arriving then is
     answered **in flight**: a non-success result, so the transport redelivers it later. It is never
     answered as a completed duplicate, because the first copy may still fail or never finish.
   - **consumed**, once the handler succeeds (`:276`), until the end of the replay window. A copy
     arriving then completes successfully without running its handler.
   If the handler fails or throws, its claim is released (`:270`, `:286`) so a redelivery is handled. A
   holder that never finishes (a hung or crashed handler) cannot pin the message: its claim lapses
   after the lease, and a redelivery inside the window takes it over. Release applies only to the
   caller's own claim, never to one that replaced it. Recording success does not depend on still
   holding the claim: a copy that outlived its lease and then succeeds still marks the message consumed,
   so a replay inside the window is refused, and the double execution is logged (event 70237).
4. **A message that leaves the process is signed before the terminal step sends it** (`:154`). The
   signature, signing time, nonce and signed tenant are set as propagated items. A CloudEvents transport
   writes each as a lower-case extension attribute, and the verifier reads it from the decoded event the
   pump places on the context. Every message bus's default path writes each as a header of its own name
   (`OutboundTransportHeaders`), except Amazon SQS and SNS, which allow ten attributes and carry all
   propagated items in one (`dispatch-items`) that the SQS receiver unpacks. The inbound pump hands the
   pipeline the headers the message arrived with, and the verifier reads them there. EventBridge's
   default path has no attribute channel, so it refuses a send that carries propagated items rather than
   send it unsigned.

## Evidence: signing

- `tests/unit/Excalibur.Security.Tests/Security/InboundSignatureVerificationShould.cs` — a real
  container and the in-memory transport's receive path: an unsigned received message never reaches its
  handler; a local dispatch of the same message does.
- `tests/unit/Excalibur.Security.Tests/Security/SignatureReplayWindowShould.cs` — real HMAC: round trip,
  replay refused, re-spelled replay refused, redelivery after a failed handling admitted, window edges in
  both directions, body, tenant and timestamp tampering refused, sender-chosen algorithm and key
  ignored, a header claiming "outgoing" ignored, child contexts not inbound, local dispatch not signed.
- Native AOT: `tests/harnesses/AotDefaultsProbe` signs and verifies a message in a published native
  executable. The JSON the signature covers comes from the registered `DispatchJsonSerializer`, so an
  application registers one built over its `JsonSerializerContext`.
- `tests/integration/Excalibur.Integration.Tests/Security/SqlServerSignatureReplayStoreShould.cs` (real
  SQL Server, on the shipped script, read committed snapshot off and on): exactly one of 32 concurrent
  claims wins, a lapsed lease is taken over on the server's clock, a success after a takeover is recorded
  and reported and survives the new holder's release, a stale token cannot release a live claim, the
  consumed mark expires after its retention, and a fresh store instance refuses a replay.
- `tests/integration/Excalibur.Integration.Tests/Security/RedisSignatureReplayStoreShould.cs` (real
  Redis): exactly one of 32 concurrent claims wins, a lapsed lease is taken over on the server's clock, a
  success after a takeover is recorded and reported and survives the new holder's release, a stale token
  cannot release a live claim, and the consumed mark expires after its retention.
- `tests/integration/Excalibur.Dispatch.Integration.Tests/Transport/*/*SignedRoundTripShould.cs` (real
  RabbitMQ, Kafka, SQS and Service Bus): a message signed and sent through the bus's default path is
  verified and handled through the inbound pump, and an unsigned copy sent ahead of it is refused. The SQS
  arm also shows a signed send with a full context stays within the ten-attribute limit.
- `tests/unit/Excalibur.Dispatch.Transport.Tests/DefaultSendPathHeadersShould.cs`: the buses with no broker
  fixture (Pub/Sub, SNS, Event Hubs, Pulsar) carry the type and the propagated items, and EventBridge
  refuses a send whose items cannot travel.
- `SignatureReplayClockSkewShould`: a receiver 50 s behind still sees the consumed mark after the store's
  clock passes the window.
- Receive paths mark the context: `TransportContextFactoryShould`, `Excalibur.Dispatch.Transport.Abstractions.Tests.Serialization.MessageContextSerializerShould`
  (`Excalibur.Dispatch.Transport.Abstractions.Tests`), `GrpcTransportAdapterShould`
  (`Excalibur.Dispatch.Transport.Tests`).

## Signing consumer obligations

- **Choose the replay store for the deployment.** Accepted signatures are recorded in an
  `ISignatureReplayStore`. The default (`AddMessageSigning`) is per process and lasts only as long as the
  process: a restart, a cold start or another instance does not know what it accepted. With
  `Excalibur.Security.Redis` (`AddRedisSignatureReplayStore`) every instance connected to one Redis server
  shares the record. **Redis is best effort across a failover**: it replicates asynchronously, so a
  failover can lose a claim or a consumed mark the old primary acknowledged, and a replay of that message
  can then be accepted. For a strict guarantee use `Excalibur.Security.SqlServer`
  (`AddSqlServerSignatureReplayStore`, after applying the schema script it ships): each operation is one
  transaction that reads the key under `UPDLOCK, HOLDLOCK`, every expiry is written and compared with
  `SYSUTCDATETIME()`, and a committed record is durable before it is acknowledged, so it survives a restart
  and, on a synchronously replicated database, a failover.
- **Handlers must still be idempotent.** A handler that outlives `ReplayClaimLease`, or a crash between a
  handler's side effect and the consumed mark, runs the message again.
- Set `ReplayClockSkew` to bound the clock skew between any receiver and the replay store. The consumed
  mark is kept for the window plus this bound on the store's clock; a receiver further out of step can
  accept a replay after the mark expires.
- Set `MaxSignatureAgeMinutes` no smaller than the clock skew between senders and receivers, and no
  smaller than the longest time a message can wait in a transport. A message older than the window when
  it arrives is refused permanently, and so is one re-driven from a dead-letter queue after the window.
- Set `ReplayClaimLease` longer than a handler normally takes: a handler still running when its lease
  lapses can be run a second time by a redelivery.
- Senders and receivers must share key material under the same `DefaultKeyId` (and per-tenant keys
  when tenants sign). The framework never supplies keys.
- A consumer's own receive loop must mark the context inbound; a dispatch it does not mark is treated as
  local and is not verified.

## Signing known gaps

- With the default store, replay protection is per process and in memory. With the Redis store it is
  best effort across a failover. A backward step of a receiver's clock beyond `ReplayClockSkew`, after a
  mark expires, can reopen its window.
- ASP.NET Core endpoint dispatch is not marked as received; HTTP requests are authenticated by the
  host's authentication, not by message signatures.
- A partial effect a handler made before failing is repeated when the redelivery is handled, as with
  any at-least-once delivery.

## Guarantee: encryption (`Encryption/MessageEncryptionMiddleware.cs`)

1. **A message that must be encrypted never leaves the process with its body in plaintext.** A message
   must be encrypted when it implements `ISensitiveMessage`, or when `EncryptByDefault` is set (the
   default) and its type is not excluded. **The marker is sufficient on its own.** The two opt-outs, an entry in
   `ExcludedMessageTypes` (a type's full name, or its simple name, which matches every type of that name)
   and the per-message context item `DisableEncryption`, switch off DEFAULT encryption only; neither can
   send a message that implements `ISensitiveMessage` in plaintext. One decision,
   `MessageEncryptionPolicy.MustEncrypt`, serves both the pipeline middleware and a direct send, and it
   tests the marker first. Evidence: `MessageEncryptionDecisionShould` (fifteen rows across both paths;
   each condition mutant-proven). Routed to a transport, the middleware marks it, and every message
   bus encrypts the body after serializing it, through the `ITransportPayloadProtector` that
   `AddMessageEncryption` registers (`MessageEncryptionPayloadProtector`, over `IMessageEncryptionService`,
   by default ASP.NET Core Data Protection). The marker `DispatchEncryption` travels as a header (on SQS and
   SNS inside `dispatch-items`); on a CloudEvents transport the event's data is encrypted, its content type
   becomes `application/octet-stream`, and the marker is the extension attribute `dispatchencryption`, so
   every other attribute stays readable. EventBridge without CloudEvents has no attribute channel and
   refuses the send.
2. **The inbound pump decrypts a body that arrives with the marker before it is read**, and dead-letters
   it when no protector is registered or the body does not decrypt.
   **A transport's keyed `ITransportSender` and `ITransportReceiver` used directly apply the same
   protector** (`PayloadProtectingTransportSender` / `PayloadRestoringTransportReceiver`, registered for every
   transport): a direct send of a message type that must be encrypted (by the middleware's rule, applied to
   the type the sender is given) leaves encrypted with the marker in its properties, a protector that refuses
   stops the send, and a direct receive restores the body and records it so the pump does not restore it
   twice.
3. **A sensitive message received in plaintext is never handled** unless the host sets
   `AllowPlaintextSensitiveInbound`; a body the pump decrypted is not plaintext.

## Evidence: encryption

- `tests/integration/Excalibur.Dispatch.Integration.Tests/Transport/RabbitMQ/RabbitMqEncryptedRoundTripShould.cs`
  (real RabbitMQ): a sensitive message leaves with its body encrypted (a tap queue on the same exchange
  does not see the plaintext) and its marker in a header, and is handled decrypted through the pump.
- `tests/unit/Excalibur.Dispatch.Transport.Abstractions.Tests/CloudEvents/CloudEventPayloadProtectionShould.cs`:
  only the data is replaced, the extension attribute records it, the other attributes are unchanged.
- `TransportInboundPumpShould`: a protected body and protected CloudEvent data are restored before they are
  read; a protected body with no protector, or one that does not restore, is dead-lettered.
- `RabbitMqEncryptedRoundTripShould.Encrypt_a_direct_send_and_decrypt_a_direct_receive` (real RabbitMQ): a
  direct `ITransportSender` send of a sensitive type leaves encrypted, and a direct `ITransportReceiver`
  receive decrypts it and the bus's send alike. `PayloadProtectingTransportShould` and
  `MessageEncryptionPayloadProtectorShould` cover the decorators, a refusing protector, and the rule.
- `tests/unit/Excalibur.Security.Tests/Security/SensitiveMessageInFlightShould.cs` — a send is marked for
  body encryption, plaintext inbound refused, a decrypted body accepted, the opt-in admits plaintext, local
  dispatch handled, an ordinary message sent when only sensitive messages must be encrypted.

## Encryption known gaps

- **A receive path other than the pump or a transport's keyed `ITransportReceiver`** (a consumer's own
  broker client, for one) gets the encrypted body.
- **A direct send that names no message type** is encrypted only when `EncryptByDefault` is set; the
  middleware's sensitive-type rule needs the type.
- **Senders and receivers must share the Data Protection key ring** (`AddDataProtection` with a shared
  key store and application name); a receiver with a different key ring dead-letters every encrypted
  message.
