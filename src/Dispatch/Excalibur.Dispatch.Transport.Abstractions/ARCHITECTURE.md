# Transport abstractions

This package defines the transport contracts every provider implements — `ITransportSender`,
`ITransportReceiver` and `ITransportSubscriber` — the decorators layered over them (telemetry, dead-letter
routing, reconnection, CloudEvents encoding and decoding), and the CloudEvents protocol bindings. This
document states what those contracts guarantee: settlement, the dead-letter outcome, CloudEvents decoding,
and subscriber reconnection.

## Which event-driven pattern this is

NONE OF THE FOUR, AND THAT IS THE ANSWER RATHER THAN AN OMISSION. A transport is a CARRIER: it moves an
envelope and never interprets its body, so the pattern is whatever the publisher chose and this contract is
agnostic to it. What a transport owes is settlement, ordering and at-least-once delivery of the bytes it
was handed, which is what the guarantees below are about.

A transport cannot answer the question for a consumer, so the subsystem that PRODUCES the message must --
see the outbox and event-sourcing contracts.

The distinction is not cosmetic and it decides a CONSUMER OBLIGATION. An event NOTIFICATION says
something happened and carries only enough to identify it, so a consumer may ignore it or call back for
detail. EVENT-CARRIED STATE TRANSFER carries the state itself, so a consumer may keep a local replica
and must apply it to stay correct. Reading one as the other is how a consumer either calls back
needlessly or silently serves stale data.


## Guarantees at a glance

| Contract | Guarantee | Section |
|---|---|---|
| Settlement | Normal return means the provider completed the requested operation without an observed failure or refusal; an observed failure, refusal or unsupported disposition throws `TransportSettlementException`. Delivery is at-least-once: handlers must be idempotent. | [Settlement semantics](#settlement-semantics) |
| Dead-letter outcome | `RejectAsync(requeue: false)` and `MessageAction.Reject` never remove a message that the transport's configured dead-letter destination would have kept. Without a destination, Kafka and Pulsar keep the message (the receiver refuses the reject); SQS and Pub/Sub discard it with a warning; IBM MQ throws. | [The dead-letter outcome](#the-dead-letter-outcome) |
| Inbound pump | `AddTransportInboundPump` delivers each received message to its handlers at least once and settles it by a fixed mapping; it never acknowledges a message no handler completed, and refuses to start without a dead-letter destination. | [Inbound pump](#inbound-pump) |
| CloudEvents decoding | A received message carrying no `specversion` marker passes through unchanged; one that decodes is attached as a `CloudEvent` (`TryGetCloudEvent`); one that carries the marker and is malformed or declares an unsupported `specversion` is delivered with a decode error (`TryGetCloudEventDecodeError`), never dropped. Binary mode keeps every attribute carried under the binding. | [CloudEvents decoding](#cloudevents-decoding) |
| Default CloudEvents envelope | With no CloudEvents registration, every message bus except SQS, SNS and EventBridge publishes a complete binary-mode CloudEvent (`specversion`, `id`, `type`, `source`, `time`; `datacontenttype` in the transport's content-type slot) under its binding; the event id is the message id the receiver reads; a protected payload is described as `application/octet-stream`. `PublishCloudEventAttributes = false` opts out. | [CloudEvents encoding](#cloudevents-encoding) |
| Subscriber reconnection | None unless `UseReconnect(...)` is applied. | [Subscriber reconnection](#subscriber-reconnection) |

## Subscriber reconnection

**There is no framework-level reconnection guarantee for a transport subscriber unless you opt in.**

`ReconnectingTransportSubscriber` is a decorator, applied only by calling `UseReconnect(...)` on a
`TransportSubscriberBuilder`. Nothing applies it for you. A subscriber built without that call has
exactly the recovery behaviour of the client SDK underneath it, and for several transports that is
none.

Stated falsifiably: **if the decorator is applied, a subscription whose underlying subscribe call
fails is retried on the caller-supplied backoff schedule until the supplied cancellation token is
signalled.** It does not deduplicate, does not replay messages delivered before the failure, and
does not bound total retry time — the schedule and the token are the only limits.

## Why this is opt-in rather than default

Most client SDKs already reconnect. Wrapping one that does layers two independent backoff loops
over the same broker: the SDK is retrying while the decorator is also retrying, so the effective
retry rate is the product rather than either schedule, and a broker restart is met with a
reconnect storm from every instance at once. Applying the decorator by default would introduce
that on the majority of transports to fix a minority.

So the decision is per transport, and it turns on a distinction coarser descriptions miss:
**re-establishing the connection is not the same as resuming the subscription.** A client that
restores its connection but not its consumer looks healthy — the connection is up, nothing throws —
while delivering no messages. That silent-but-idle state is worse than a clean failure, because
nothing surfaces for an operator to act on. The table below answers the two separately.

## Per-transport behaviour

Read from each client's own documentation or source at the version this repository references.
"Subscription resumed" is the load-bearing column: a *no* there means a subscriber can sit on a
healthy connection delivering nothing.

> **The last column is a recommendation to you, not a description of what this framework does.**
> No transport applies the decorator for you — not even the two that need it. If your transport's
> row says **yes**, you have no reconnection until you call `UseReconnect(...)` yourself.

| Transport | Client library | Connection restored | Subscription resumed | On by default | Apply `UseReconnect` |
|---|---|---|---|---|---|
| RabbitMQ | `RabbitMQ.Client` 7.2.1 | yes | yes | yes | **no** |
| Azure Service Bus | `Azure.Messaging.ServiceBus` 7.20.1 | yes | yes | yes | **no** |
| Google Pub/Sub | `Google.Cloud.PubSub.V1` 3.33.0 | yes | yes | yes | **no** |
| Kafka | `Confluent.Kafka` 2.14.0 | yes | yes | yes | **no** |
| Pulsar | `DotPulsar` 5.3.0 | yes | yes | yes | **no** |
| MQTT | `MQTTnet` 5.2.0.1603 | no | no | — | **yes** |
| gRPC | `Grpc.Net.Client` 2.76.0 | yes | **no** | — | **yes** |
| IBM MQ | `IBMMQDotnetClient` 10.0.0 | opt-in | unestablished | no | **undecided** |
| Amazon SQS | `AWSSDK.SQS` 4.0.2.25 | not applicable | not applicable | — | **no** |

**MQTT** — `MQTTnet` ships two clients with different recovery behaviour. The managed client
maintains its connection and re-subscribes; the plain client does neither. This package constructs
the plain one (`MqttConnectionProvider.cs:38`, `_factory.CreateMqttClient()`), so nothing recovers a
dropped subscription today.

**gRPC** — the channel transparently reconnects for *new* calls, but a server-streaming call that
has already yielded a message is not retried by the client's own retry policy, and the subscriber
here is exactly that shape (`GrpcTransportSubscriber.cs:84`, `AsyncServerStreamingCall`, consumed
through `ResponseStream.MoveNext`). This is the connection-restored-but-subscription-dead case.

**IBM MQ** — reconnection is off unless the connection is opened with the reconnect option, and
the documentation states that open object handles are restored. Whether a non-durable topic
subscription is restored on the same terms as a queue handle **could not be established from the
documentation**, and it is not inferred here in either direction: wrapping a client that already
restores the subscription re-introduces the double-backoff problem, and not wrapping one that does
not leaves a dead subscriber. The decision is therefore recorded as undecided rather than defaulted.

**Amazon SQS** — there is no persistent connection or server-side subscription to lose. Receiving
is a discrete long-poll request, and the SDK retries each request internally. The decorator has
nothing to recover, and adding it would place a second retry loop around one that already exists.

## Settlement semantics

`ITransportReceiver.AcknowledgeAsync` and `RejectAsync` return `Task`. Normal completion means the
provider completed its supported operation without an observed failure or refusal through its available
response. Confirmation depends on the provider: completion does not universally prove durable broker
acceptance or prevent redelivery. An observed failure, refusal, or unsupported disposition must throw.

An exception also does not prove that settlement failed at the broker. A request can be accepted before
its response is lost. `TransportSettlementException` carries two independent axes:

| Property | Meaning |
|---|---|
| `RedeliveryExpectation` | What the receiver knows about delivery of the message. `Unspecified` means redelivery remains possible; it does not prove the broker refused settlement. |
| `Retryability` | Whether repeating this settlement call could succeed. `Permanent` includes a consumed local handle; `Unspecified` gives no basis for an unbounded retry loop. |

Provider exceptions remain available as `InnerException`. Already classified portable exceptions retain
their identity. Callers must remain idempotent and distinguish retrying a settlement from processing a
later redelivery.

### Three settlement edge cases

A consumer deciding whether a retry loop may safely re-settle a handle it is unsure about needs an answer,
and the possible answers differ in whether they lose a message. Each row is a requirement on a receiver,
followed by what is actually measured.

| case | the requirement | what it must NOT do |
|---|---|---|
| **A handle the receiver never issued** | Throw. A receiver must not treat an unrecognised handle as a no-op success | Return normally. A caller cannot then tell "already settled" from "settled something else" |
| **A handle whose delivery claim has ended** — the lease lapsed, the partition was revoked, the session closed | Throw, and classify it: redelivery IS expected, because the broker will hand the message to whoever holds the claim now | Report success. The message is going to be redelivered and the caller would record it as settled |
| **Two concurrent settlements of one handle** | At most one may succeed. The loser throws with `Retryability.Permanent`, which is the same answer a consumed handle gets, because it is the same fact | Allow both to succeed, or corrupt the receipt table |

**MEASURED ON ONE RECEIVER, and the scope is stated rather than implied.** Fifteen types implement
`ITransportReceiver` in this tree, counting decorators. The behaviour above is read from **Kafka**
(`KafkaTransportReceiver`):

- an unrecognised handle, **or a recognised handle whose cached entry is no longer the one the message
  carries**, throws a settlement refusal naming the handle. The identity check is reference equality, so a
  recycled handle whose entry was replaced is refused too — which is the case a key-only lookup would
  silently admit;
- a settlement whose partition assignment has ended throws a refusal and **removes the receipt**, so a
  retry of the same call gets the unknown-handle refusal rather than a second ended-assignment one;
- the receipt table is a concurrent map settled through an atomic compare-and-remove keyed on the
  entry, so two concurrent settlements of one handle cannot both remove it.

**The other fourteen are NOT characterised here.** Do not read their absence as agreement: the table above
is a requirement they are expected to meet and a measurement of one that does. A provider conformance
table across every receiver is owed and is not this.



### Bounded source observations

These rows describe the inspected receiver paths, not a complete implementation census or a live-broker
certification. Deterministic tests of client seams establish local exception and ownership behavior;
they cannot establish broker durability, failover, or eventual redelivery.

| Receiver | Supported operation and observed failure classification |
|---|---|
| RabbitMQ | Calls native ack/nack with an independent timeout. Its receipt claim is consumed before I/O; native failures report `Unspecified` redelivery and `Permanent` retryability. Callback completion supplies no separate broker acceptance response. |
| Azure Service Bus | Retains the native receipt for every returned delivery and calls complete, abandon, or dead-letter with an independent timeout. The local claim is consumed; failures report `Unspecified` / `Permanent`. More than 10,000 outstanding receipts produces a warning, not a settlement cutoff or memory bound. Retained native messages keep their payload and metadata alive; consumers must control outstanding processing and settle deliveries promptly. |
| SQS | Calls delete or changes visibility to zero with an independent timeout; reject without requeue leaves the message for redrive when a dead-letter queue is configured. Native failures report `Unspecified` / `Unspecified`; missing or malformed receipt data is `Unspecified` / `Permanent`. The receipt remains on the message. |
| gRPC | Checks the settlement RPC response. Explicit server refusal reports `Expected` / `Unspecified`; native RPC failures report `Unspecified` / `Unspecified`. It uses an independent token and the configured RPC deadline. |
| Pulsar | Serializes settlement for the original delivery receipt and forwards the caller token; a retired receipt cannot settle a later delivery with the same native message ID. Native failures report `Unspecified` / `Unspecified`; invalid or already settled receipts are permanent. Exact requested caller cancellation remains cancellation. |
| Google Pub/Sub | Calls acknowledge or modifies the ack deadline to zero with an independent timeout; reject without requeue nacks when a dead-letter policy is configured. Native failures report `Unspecified` / `Unspecified`; missing or malformed ack IDs are permanent. |
| Kafka | Settles partition offsets through shared progress state and binds settlement to the original delivery receipt; retired receipts cannot settle a repeated offset. Native failures report `Unspecified` / `Unspecified`; stale or invalid delivery state is permanent. A shared operation gate serializes local progress and native operations, with bounded subscriber polling. Receiver and subscriber regressions pass; these controls do not certify remote ownership fencing. |
| MQTT | Completes the native acknowledgement callback, or withholds acknowledgement for requeue when the delivery's captured connection settings request a retained session. Clean sessions allow acknowledgment and rejection without requeue; unavailable requeue is refused before claiming the receipt (`Unspecified` / `Permanent`), leaving those alternatives usable. Callback failures report `Unspecified` / `Permanent` after the local claim is consumed. Exact requested caller cancellation remains cancellation and does not restore the claim. Captured settings do not prove broker retention; redelivery requires reconnecting to the retained session. |
| IBM MQ | Uses a unique delivery receipt, preserving the public MQMD message ID, to commit or back out the claimed unit of work; reject without requeue moves to a backout queue before commit. Native failures consume the local handle and are permanent. Commit or backout failure leaves redelivery unspecified; only an observed successful rollback before any commit attempt supports `Expected`. Cleanup attempts are independent of settlement classification. |

Cancellation behavior follows each provider's operation. A canceled caller token does not identify an
unrelated internal timeout, particularly where settlement uses an independent token. An implementation
must not report a failed or unsupported disposition as successful completion.

### The dead-letter outcome

`requeue: false` on `ITransportReceiver.RejectAsync`, and `MessageAction.Reject` from a subscriber handler,
mean *do not deliver this again*: the dead-letter outcome.

- **With a dead-letter destination configured**, the message goes there, or is left where the broker will
  move it there. A receiver must not delete or acknowledge a message its dead-letter destination would have
  kept. SQS (`SqsTransportReceiver.RejectAsync`, `SqsTransportSubscriber`) leaves it in place so the redrive
  policy moves it once `maxReceiveCount` is exceeded; Pub/Sub (`PubSubTransportReceiver.RejectAsync`,
  `PubSubTransportSubscriber`) nacks it so the subscription's dead-letter policy routes it; Service Bus
  dead-letters it; RabbitMQ nacks without requeue so the dead-letter exchange receives it; IBM MQ moves it to
  the backout queue; Kafka copies it to its keyed `IDeadLetterQueueManager` before the offset is settled
  (`KafkaTransportReceiver.DeadLetterAsync`, `KafkaTransportSubscriber.TryDeadLetterRejectedAsync`); Pulsar
  produces it to `PulsarReceiveTuningOptions.DeadLetterTopic` before acknowledging the original
  (`PulsarTransportReceiver.DeadLetterThenAcknowledgeAsync`), because its client has no dead-letter policy.
  When the dead-letter decorator (`UseDeadLetterQueue`) took the copy, it marks the message so Kafka settles
  the original without a second copy.
- **Without one, Kafka and Pulsar never discard.** The receiver refuses the reject with a permanent
  `TransportSettlementException` and the message stays owed; the Kafka subscriber seeks it back and logs an
  error. IBM MQ throws, because its backout queue is required. SQS and Pub/Sub still discard (delete or
  acknowledge) with a warning, because a message that must not be redelivered and has nowhere to go would
  otherwise loop. A receiver reports whether it has a destination through
  `TransportReceiverCapabilities.HasDeadLetterDestination`; the SQS, Service Bus, Pub/Sub, IBM MQ, Kafka, MQTT,
  Pulsar and RabbitMQ receivers report it.
- **On SQS and Pub/Sub the destination is driven by the delivery count**, so a rejected message is
  redelivered until that count is exceeded before it reaches the dead-letter destination.

The SQS and Pub/Sub decisions are single-sourced in `SqsPoisonPayloadSettlement` and
`PoisonPayloadSettlement`, which also settle an oversized payload, so the two paths cannot diverge.

## Inbound pump

`AddTransportInboundPump(transportName, configure)` registers `TransportInboundPump`
(`Pump/TransportInboundPump.cs`), a hosted service over the transport's keyed **pull** receiver. Push
subscribers are not used: they await handlers inline and cannot honour a concurrency limit. The design is
checked as a model in `spec/tla/TransportInboundPump.tla` (run `bash spec/tla/check-models.sh`).

The properties are about messages, not deliveries: one message has many deliveries, and an
acknowledgement through any of them removes it.

| | Property, falsifiable | How | Evidence |
|---|---|---|---|
| S1 NoLoss | A message the pump acknowledges was completed by a handler, or reported processed by the inbox. A message that fails for good is dead-lettered, never acknowledged. | `Classify` and `SettleAsync`; `StartAsync` refuses a receiver whose `TransportReceiverCapabilities.HasDeadLetterDestination` is false. | `TransportInboundPumpShould` (unknown type, in flight elsewhere, attempt limit, no-dead-letter refusal); `AwsSqsInboundPumpIntegrationShould` on LocalStack, red when the in-flight outcome is acknowledged. Model arms `_TP_LightDup`, `_TP_NoDLQ`. |
| S2 Fence | Only the inbox lease holder finalises the inbox record. | The inbox (`InboxMiddleware` full mode); the pump does not touch it. | Inbox suites. |
| S3 Class | At least once. Two executions of one message can overlap when a handler outlives its lock or lease; a crash between handler success and the acknowledgement re-runs the handler. **Handlers must be idempotent.** | | Model arm `TransportInboundPump` (NoLoss holds with overlapping deliveries). |
| S4 Order | Messages sharing an ordering key (`MessageGroupId`, else `PartitionKey`) are handed to handlers one at a time, in receive order, absent failure. A failure releases the key; no order is promised under failure. A null key means no constraint. | `Admit` / `ReleaseKey`; a run permit is taken only by the head of a key's queue. | `TransportInboundPumpShould.Handle_messages_sharing_an_ordering_key_one_at_a_time...`; model arms `_TP_OrderNoFault` (holds) and `_TP_KeyOrder` (order under failure refuted). |
| S5 Identity | The inbox key is `TransportReceivedMessage.MessageId`: the producer's id, else a broker id stable across redelivery (Kafka `topic:partition:offset`, SQS message id, Pulsar message id). With none (RabbitMQ without a publisher id) the message is dispatched unkeyed and the pump logs it. A delivery tag is never a key. For an `IDomainEvent` the inbox keys on `EventId`. | `DispatchAsync` sets `MessageContext.MessageId` only from `MessageId`. | `TransportInboundPumpShould.Key_the_message_on_its_redelivery_stable_identity`; `RabbitMqDeliveryIdentityShould`; `KafkaDeliveryIdentityShould`. |
| S6 Type | The CLR type comes from the CloudEvents `type` or the `message-type` header through `MessageTypeRegistry`, which the source generator populates; an unknown name is dead-lettered. No reflection over assemblies. | `DispatchAsync`. | `TransportInboundPumpShould.Dead_letter_a_message_whose_type_is_unknown...`. |
| S7 Tenant | `Single`: no tenant from the message. `PerEndpoint`: the configured tenant; a message naming another is dead-lettered. `FromMessage`: the CloudEvents `tenantid` extension or the `tenant-id` property; none, or two that disagree, is dead-lettered. The tenant is set on each message's own context. | `TryResolveTenant`. | `TransportInboundPumpShould.Dead_letter_a_message_with_no_tenant...` (with its liveness arm). |
| S8 Bound | At most `MaxConcurrentMessages` handlers run at once, and at most twice that many messages are received and not yet settled; the receiver is asked only for as many as there is room for, so a slow handler slows the pull instead of growing a queue in memory. A requeue waiting out its backoff still counts as unsettled. Every message past either bound is still received and handled once there is room. | `_runPermits` and `_bufferSlots` in `TransportInboundPump`: `ExecuteAsync` takes a buffer slot per message it asks for, `RunAsync` takes a run permit and returns both. | `TransportInboundPumpShould.Never_run_more_handlers_at_once_than_the_concurrency_limit...` and `...Never_hold_more_unsettled_messages_than_twice_the_concurrency_limit...`, each at a limit of one and above, each with its liveness half. Mutants: drop the run permit, and the first goes RED; ask for a full buffer without taking slots, and the second goes RED. Not in the model. |

**Settlement.** Success, or `SuppressedAsDuplicate`, acknowledges. `InFlightElsewhere` requeues after the
backoff and never acknowledges. An unknown type, an undecodable payload or CloudEvent, a tenant refusal, or a
validation or authorization result dead-letters at once. Any other failure requeues after the backoff until
`MaxDeliveryAttempts`, then dead-letters. A settlement that throws leaves the message with the broker.

**A received event with no handler.** An event that arrives and has no handler registered in this process is
dead-lettered at once with the reason "no handler is registered", never acknowledged: an acknowledgement would
tell the broker a message was handled that nothing handled, and redelivering it to the same process changes
nothing. It is not recorded as processed by the inbox, so a redelivery after a handler is deployed is not
suppressed as a duplicate. An endpoint that legitimately receives types it does not handle (a subscription to
a shared topic) sets `TransportConsumerOptions.AcknowledgeUnhandledMessages`; such a message is then
acknowledged and logged as a warning. An event published in-process with no subscriber is unaffected and
still succeeds. Evidence: `TransportInboundPumpShould.Dead_letter_a_received_event_that_no_handler_is_registered_for`,
`…_through_the_inbox_without_recording_it_as_processed` (with its control,
`Run_the_handler_once_for_a_redelivered_event_through_the_inbox`), `Acknowledge_a_received_event_that_a_handler_is_registered_for`
and `Acknowledge_a_received_event_with_no_handler_when_the_endpoint_declares_it_expects_them`. Both safety arms
fail when the bus reports the no-handler publish as success. A received command with no handler is settled
the same way, on its first delivery, on the default host and through middleware
(`Dead_letter_a_received_command_that_no_handler_is_registered_for_on_its_first_delivery`; it was requeued
until `MaxDeliveryAttempts` before). A document with no handler raises the same exception and takes the same
branch; **that is not exercised by a test.**

**A message that arrives at an older version.** When the host registers message upcasting, a received event
or action at an older version is handed to the current version's handler. The upcast happens where the
handler is chosen, after the inbox has identified the message as it arrived, so the deduplication key and
the attempt count of a message already in flight do not change when a new version is deployed, and an
upcaster that gives its result a new identifier does not defeat deduplication. An upcaster that throws
fails the delivery like a handler that throws: requeued, then dead-lettered at `MaxDeliveryAttempts`.
Evidence, in `TransportInboundPumpShould`: `Hand_the_current_version_handler_an_event_that_arrived_at_an_older_version`,
`…_an_action_that_arrived_at_an_older_version`, `Hand_the_handler_a_current_version_message_as_it_was_sent`
(liveness), `Run_the_current_version_handler_once_for_an_older_version_event_delivered_twice` (fails, with
the handler run twice, when the upcast is moved in front of the inbox) and
`Requeue_then_dead_letter_an_event_whose_upcaster_throws`. **Not covered:** a document; a fleet running two
versions of the consumer at once; any real broker.

**Attempts and delay.** The attempt count is the broker's where the receiver reports
`ReportsDeliveryCount`. Otherwise it is the retry count the inbox store recorded on the message's entry
(raised each time the inbox marks an attempt failed, so it survives a restart or a partition move), and the
pump refuses to start when no inbox store is registered. Only when the entry cannot be read does the pump
fall back to a count kept in process. Every requeue waits `RedeliveryBackoff` (1 s doubling per delivery,
capped at 60 s): SQS applies it as the visibility timeout, RabbitMQ and Kafka receivers wait before the
nack or seek (`PacesRedelivery`), and for any other receiver the pump waits itself.

**Cancellation.** The handler's token is cancelled on shutdown, on `ProcessingTimeout`, and when the
transport reports the delivery lost (`TransportDeliveryLease`: Kafka attaches a token cancelled when the
partition tenure ends). A lost delivery is not settled; a shutdown requeues unfinished work.

**Startup refusals.** No `ITransportReceiver` under the name; no dead-letter destination; no
`IPayloadSerializer`.

## Serverless inbound dispatcher

`AddTransportInboundDispatcher(name, configure)` registers, keyed by `name`, an
`ITransportInboundDispatcher` (`Pump/TransportInboundDispatcher.cs`) for messages a serverless trigger has
already received. It runs each message through the same steps as the pump (`Pump/TransportMessageProcessor.cs`,
shared by both: type, tenant, payload restore, deserialize, dispatch in its own scope, classify) and returns
one `MessageAction` per message, in batch order, for the trigger to apply.

| | Property, falsifiable | How | Evidence |
|---|---|---|---|
| Settlement | Handled, or reported processed by the inbox: `Acknowledge`. Deterministic failure, or a retryable failure at `MaxDeliveryAttempts` counted by the trigger's `DeliveryCount`: `Reject`. In flight elsewhere, a retryable failure below the limit, a timeout or cancellation: `Requeue`. | `DecideAsync`. | `TransportInboundDispatcherShould` (acknowledge, unknown type, below and at the limit). |
| Group order | Messages sharing an ordering key run one at a time in batch order; after one is not acknowledged, every later one with that key is `Requeue` and is not dispatched. Other keys still run. | `RunAsync`. | `…Requeue_without_dispatching_every_later_message_of_a_group_after_one_fails` (with the other group's acknowledgement as its liveness arm), `…Dispatch_a_group_in_batch_order`. Mutant: never block the group, and the first goes RED. |
| Bound | At most `MaxConcurrentMessages` handlers of one batch run at once; the whole batch is still handled. | The permit in `RunAsync`. | `TransportInboundDispatcherShould.Never_run_more_handlers_at_once_than_the_concurrency_limit...`, at a limit of one and of two. Mutant: drop the permit, and it goes RED. |

The trigger adapters live in the serverless hosting packages: `SqsInboundDispatcherExtensions.DispatchAsync`
(AWS Lambda) returns an `SQSBatchResponse` listing every message that was not acknowledged, and
`ServiceBusInboundDispatcherExtensions.DispatchAsync` (Azure Functions, `AutoCompleteMessages = false`)
completes, abandons or dead-letters each message (`TriggerInboundDispatchShould`).

**A CloudEvent that arrives through a trigger is decoded.** The shared processor does not decode; it reads the
event a decoding step attached to the message. On the pull and push paths that step is the receiver decorator
each transport registration applies. A trigger hands over the native message, so each adapter applies the same
step itself, with its transport's binding (AMQP 1.0 for Service Bus, the `ce-` convention for SQS), through
`DecodeCloudEventsAsync`, which a host with its own trigger adapter can call too. A structured or a binary
CloudEvent reaches its handler; a malformed one is marked with its decode error and dead-lettered, and the rest
of the batch is still handled. Evidence: `TriggerInboundDispatchShould.Hand_a_CloudEvent_from_the_Service_Bus_trigger_to_its_handler`
and `…_from_the_SQS_trigger_to_its_handler`, both content modes each; all four fail with the decode step removed.
The event's `correlationid` and `causationid` extension attributes, the names this framework's encoder writes,
become the handler context's correlation and cause on the pump and on both trigger paths
(`Hand_the_handler_the_correlation_and_cause_a_received_CloudEvent_carries`, both content modes; before, the
handler was handed freshly generated identifiers). **Not covered:** the trace parent, tenant apart, and any
other extension attribute are not copied to the context; a publish-then-receive round trip through one real
broker with lineage asserted at the handler; the malformed-event arm
cannot tell a decode refusal from an unknown-type refusal, because the trigger reports one fixed dead-letter
reason; no real trigger host.

## CloudEvents decoding

`CloudEventDecodingTransportReceiver` and `CloudEventDecodingTransportSubscriber` run
`TransportReceivedMessageCloudEventDecoder` over every received message, under the transport's
`CloudEventBinding`:

- **Structured mode** is selected by a content type beginning `application/cloudevents+json`; the body is
  parsed with `JsonDocument`, so decoding needs no reflection and is safe under trimming and Native AOT.
- **Binary mode** is detected on `specversion` alone, read under the binding's attribute spelling (`ce_` for
  Kafka and IBM MQ; `ce-` for Pub/Sub's published binding and for the house convention on RabbitMQ, SQS and Pulsar;
  `cloudEvents_`, `cloudEvents:` and `ce-` for AMQP 1.0; bare names for MQTT). Every other attribute under
  that spelling becomes a string-typed extension. `datacontenttype` falls back to the transport content type,
  as every protocol binding specifies.
- **An unsupported `specversion`** is a decode error, not a 1.0 event.

## CloudEvents encoding

`OutboundCloudEventAttributes` (`OutboundCloudEventAttributes.cs`) is the one writer every message bus uses
for its default envelope. It writes `specversion`, `id`, `type`, `source` and `time` together, under the
binding's spelling, because the decoder refuses a message that declares `specversion` and lacks any of the
required attributes. The bus computes the message id once and passes the same value as the event id and as
the receiver's message id. `datacontenttype` is the transport's own content type where the binding defines
one, and an attribute otherwise. When the payload was protected, the content type is
`application/octet-stream` and the protection marker travels as the `dispatchencryption` extension, which
is what the inbound pump restores the body from. The payload is the body as serialized, so the writer needs
no payload serializer and no reflection.

| Message bus | Binding | Opt out on |
|---|---|---|
| Kafka, Kafka (Confluent wire format) | Kafka | `KafkaOptions` |
| RabbitMQ | house convention (`ce-`) | `RabbitMqOptions` |
| Azure Service Bus | AMQP 1.0 | `AzureServiceBusOptions` |
| Azure Event Hubs | AMQP 1.0 | `AzureEventHubsTransportOptions` |
| Google Pub/Sub | Pub/Sub | `GooglePubSubOptions` |
| Pulsar | house convention (`ce-`); its receiver decodes the same binding | `PulsarOptions` |

**Azure Event Hubs is publish-only in this framework today: it produces conformant CloudEvents and has no
receive path.** Its registration contributes no `ITransportReceiver` and no `ITransportSubscriber`, so the
inbound pump refuses to start over it
(`CloudEventRoundTripShould.Refuse_to_start_an_inbound_pump_over_Event_Hubs_which_registers_no_receiver`).
What it publishes is readable by the shared decoder under the AMQP 1.0 binding, in binary and in structured
mode, with the message's type, correlation and cause
(`CloudEventRoundTripShould.Emit_from_Event_Hubs_an_event_the_AMQP_decoder_reads_with_its_cause_and_correlation`,
and through the registered bus,
`CloudEventRoundTripShould.Publish_the_registered_CloudEvent_encoding_through_the_bus_Event_Hubs_registers`).
Those arms decode with a binding the test names and a mapping the test supplies, because there is no Event
Hubs receiver to ask. Against a real Event Hub the publish path is UNVERIFIED.

**SQS and SNS do not carry it.** Neither has a CloudEvents protocol binding, both allow ten message
attributes, and the context attributes of a traced, correlated publish already approach that limit, so the
default would turn ordinary publishes into failures. EventBridge entries carry their own source and detail
type and are not a CloudEvents binding. On these, CloudEvents is published only through the transport's
CloudEvents registration.

Registering CloudEvents for a transport (`AddCloudEventsFor…`) replaces the default with the full
envelope-to-CloudEvent mapping through that transport's adapter.

## Evidence

- `SqsRejectDeadLetterShould`, `PubSubRejectDeadLetterShould` — the dead-letter outcome on both SQS and
  Pub/Sub surfaces, each with the no-destination liveness arm.
- `AwsSqsTransportReceiverIntegrationShould.Reject_WithoutRequeue_ReachesTheDeadLetterQueue` — against a
  real SQS (LocalStack), a rejected message arrives in the dead-letter queue; it fails against a receiver
  that deletes.
- `TransportReceivedMessageCloudEventDecoderShould`, `BinaryCloudEventExtensionsShould`,
  `PubSubCloudEventBindingShould` — decoding per binding, extensions, and specversion refusal.
- `OutboundCloudEventAttributesShould` — what the writer emits under each binding decodes through the same
  binding; a protected payload is described as ciphertext and carries its marker.
- `DefaultCloudEventEnvelopeShould`, `KafkaMessageBusShould` — each message bus publishes a CloudEvent that
  decodes under its binding, with the message id as the event id, and publishes none when opted out; the
  Pub/Sub arm decodes through the real Pub/Sub receiver.
- `PulsarCloudEventConformanceTests.Round_trip_a_binary_mode_event` — what the Pulsar message bus publishes,
  the receiver resolved from `AddPulsarTransport` decodes.
- `UseReconnectShould.UseReconnect_AddsReconnectingDecorator` — the builder extension actually wraps
  the inner subscriber, rather than returning it unchanged.
- `UseReconnectShould.UseReconnect_WiresBackoffScheduleIntoDecorator` — the caller-supplied schedule
  reaches the decorator and governs the retry pace, so the backoff is the caller's and not a
  hard-coded one.
- `ReconnectingTransportSubscriberShould` — the decorator's own behaviour: retry pacing, zero,
  negative and unbounded delays, and cancellation.

## Known gaps

### Inbound pump

- For a transport without a reliable broker count the durable count is only as durable as the registered
  inbox store; the in-memory store loses it on restart.
- MQTT and gRPC report no dead-letter destination, so the pump refuses to start over them. RabbitMQ reports
  one only when `RabbitMqOptions.DeadLetter` names an exchange.
- The push `KafkaTransportSubscriber` awaits each handler before polling, so a rebalance cannot be observed,
  or a handler cancelled, while a handler runs on it.
- The serverless dispatcher has no in-process backoff: a requeued message returns when the trigger
  redelivers it (the SQS visibility timeout, a Service Bus abandon).
- The SQS-trigger adapter dead-letters through the queue's redrive policy, so a message that fails
  deterministically is redelivered up to `maxReceiveCount` times first, and a queue with no redrive policy
  keeps it until retention ends. It reads plain and base64 bodies; a compressed body is dead-lettered.
- The in-memory light-mode inbox deduplicator is not refused under a serverless host, although it
  deduplicates nothing across instances.
- `ProcessingTimeout` is not checked against a transport's lock duration at startup.
- The pump is verified against real brokers on SQS (LocalStack), Kafka and RabbitMQ (TestContainers):
  `AwsSqsInboundPumpIntegrationShould`, `KafkaInboundPumpIntegrationShould`,
  `RabbitMqInboundPumpIntegrationShould`, none of which skips without Docker. Azure Service Bus, Google
  Pub/Sub, Pulsar and IBM MQ are UNVERIFIED against a real broker.

**The Pub/Sub dead-letter outcome is verified against unit seams only.** No test runs a real Pub/Sub
dead-letter policy. Pulsar's is verified on a real broker by
`PulsarDeadLetterTopicIntegrationTests.Put_a_rejected_message_on_the_dead_letter_topic`, which goes red when
the produce is removed; Kafka's by `KafkaRejectNeverDiscardsShould` against unit seams.

**The reconnection guarantee is UNVERIFIED against a real broker.** Every test above drives a test
double. No test drops a live broker connection mid-subscription and asserts that delivery resumes,
so the guarantee stated at the top of this file is established by construction and by reading the
decorator, not by observation. Treat it accordingly.

**No transport applies the decorator by default, including the two that need it.** The table's
last column records what each transport *should* do; it does not describe current wiring. MQTT and
gRPC ship today with no reconnection at all unless the consumer calls `UseReconnect` themselves —
so for those two the table names a gap, not a feature.

**The IBM MQ row is undecided, not pending.** It stays undecided until its subscription-recovery
behaviour is established against a real queue manager rather than from documentation.

**The per-transport settlement table above is largely UNEVIDENCED, and the Evidence section does not
cover it.** A shared conformance kit supplies six settlement arms — refusal, native failure, repeated
settlement, cancellation, competing settlements, and batch retry — but each transport's suite chooses
which of them to call, and nothing required the full set. Measured 2026-10-19: of the eight transports
with a settlement suite, **one (RabbitMQ) exercises all six; Pulsar exercises one**. Every other row in
that table therefore states redelivery and retryability axes that no arm checks for that transport. The
rows are not known to be wrong — they are read from each provider's implementation rather than observed,
which is the same standing as the reconnection guarantee above. A structural guard now records the
uncovered arms per transport and fails if that set grows, so the gap can shrink but not silently widen.

### Kafka: one lock serves both the poll and the offset commit

**PARTLY MEASURED, and the split matters: the mechanism below is read from the code, the
eviction's behaviour at the end of it was induced against a real broker, and the window's
reachability at production scale is UNVERIFIED.** On Kafka, a single
operation gate serializes the consume loop and the settlement path. A settlement that advances the
commit position performs a synchronous broker round-trip while holding that gate, so the consume
loop cannot run until it returns, and a host that settles from threads other than the one polling
serializes one round-trip per advancing settlement ahead of the next poll. The number of
settlements in flight is the host's, not the framework's: the receiver warns above ten thousand
unsettled deliveries and does not cap them.

**The cost is not only throughput.** The client dispatches its partitions-assigned and
partitions-revoked callbacks only as a side effect of a consume, close or dispose call, and those
callbacks are the only thing that advances this library's local view of which assignment generation
owns a partition. So delaying the poll delays the only mechanism that can learn a partition has
changed hands, and a settlement whose generation check passes during that delay can publish a
position for a partition this process no longer owns. A broker accepts an offset commit on the
strength of the group generation and member id; it does not check that the member still holds the
partition.

**The push subscriber bounds that delay with a handler budget.** `KafkaTransportSubscriber` awaits each
handler on the poll loop, so a handler that runs past `max.poll.interval.ms` gets the consumer evicted
while the revocation that would announce it cannot be delivered until the handler returns. Each invocation
therefore runs against a token cancelled at a budget below that interval (90% of `MaxPollIntervalMs` when
the transport registers the subscriber), and a handler that outlives the budget is treated as lost even if
it returns an acknowledgement: nothing is committed for its record, it is sought back at once without the
redelivery backoff (the handler has used the budget; a backoff on the poll loop would carry the consumer past
the interval), the generation check refuses the seek if the partition has already moved, and the overrun is
logged and counted on
`dispatch.transport.messages.handler_budget_exceeded`. The record may then run twice, so this is at least
once, not a fence. Enforced by `KafkaHandlerBudgetShould` and, on a real broker through `AddKafkaTransport`,
`KafkaSubscriberBudgetIntegrationShould`. The inbound pump runs handlers off the poll loop
and is the path for handlers that can run longer.

**IT DOES NOT LOSE A MESSAGE, AND THE REASON IS ARITHMETIC RATHER THAN A FENCE.** The committable
position is the minimum over the offsets a tenure still has in a handler, the offsets awaiting
replay, and one past the highest it fetched. So every offset below a published position was, *in
the tenure that computed it*, either carried to a terminal state or never fetched at all — a
property that is local, and that does not decay when the commit arrives late or under a later
generation. A stale position therefore cannot be published over work nobody processed.

**What it does instead is rewind.** If the partition's current tenure has already committed past
the stale position, the broker accepts the older one and that tenure redelivers work it had
already settled: duplicates, bounded by the distance between the two positions, and inside the
at-least-once guarantee this document states. Handlers must be idempotent regardless, so a consumer
who honours that obligation is not harmed by this; the failure mode is wasted work, not a wrong
answer.

**So read the trade honestly, because it is the opposite of what it looks like.** The generation
check is a duplicate-suppression heuristic, not a fence — no lock can make a local check and a
remote decision one atomic action, since the two sit on different machines. The stall is paid on
the one thread whose punctuality determines group membership, to suppress a bounded number of
duplicate redeliveries; and when the stall is long enough to cost the member its partitions, the
revoke redelivers *everything* that tenure had not committed. The mitigation can cost more of the
harm than the harm it prevents.

**AND THE SECOND CONSEQUENCE IS THE ONE THAT IS NOT BOUNDED, so do not read the paragraphs above as
the whole cost.** Losing the member's partitions is not a single event with a single redelivery. A
non-graceful eviction publishes no position at all — the partitions are already gone, so the
library records the loss and commits nothing — and the tenure that picks them up resumes from the
last *completed* commit and is handed the whole in-flight tail again. If the host's settlement
concurrency does not fall after an eviction, and nothing in this library signals that it should,
the same conditions reproduce: the poll is starved again, the member is evicted again, and the tail
is redelivered again. The redelivery count for a message at the tail of that window is then bounded
by nothing. Net progress is degraded rather than zero — commits do complete during each stall — so
what a consumer observes is throughput collapsing toward the rate at which single commits complete,
visible as group lag rather than as an error.

This is the same destination as the no-progress cycle described at the commit-on-revoke path for a
tenure that settled nothing, reached from the other direction: that cycle needs handlers slower than
the rebalance cadence, and this one shortens the cadence instead.

**MEASURED against a real broker, 2026-11-09, and it cuts both ways.** This paragraph replaces an
UNVERIFIED label: which path such an eviction takes was the pivot the severity turned on, and it has
now been induced directly rather than reasoned about.

**What holds.** The eviction takes the lost-partitions path, which publishes nothing, so the next
tenure does resume from the last completed commit and the whole in-flight window is redelivered.
That half of the cycle above is confirmed.

**What does not hold, and it was the cycle's load-bearing step.** The eviction is NOT quiet. The
client throws out of the poll — a typed consume fault whose message names the cause and the overshoot
("application maximum poll interval exceeded by …") — and this library lets it propagate to the
caller of a receive, after logging it and after handing back the in-flight deliveries of the batch
that failed. So a host DOES get a signal, at the moment it matters, naming the thing to fix. The
unbounded case therefore requires a host that catches that fault and immediately retries at the same
settlement concurrency; it is not the default outcome of a host that merely has no information.

**What this means for you as a consumer, and the awkward part is WHERE the fault arrives.** It is
raised from the poll, so it reaches whoever called receive -- the party that was *blocked*. The
settlement concurrency that caused the block lives on your other threads, in the acknowledge and
reject calls, and those never see it. **A poll loop that catches a transport exception and retries
the poll is the ordinary resilience shape, and it swallows this fault by default while leaving the
in-flight width untouched.** That is not a careless host; it is the common one.

So the obligation is a wiring one rather than a vigilance one: propagate a consume fault naming the
poll interval to whatever governs your in-flight settlement window, and narrow that window before
polling again. Treating it as a transient and retrying at the same width is what turns one eviction
into a cycle, and it is the one response this library cannot make on your behalf.

**What a consumer can do now.** Settle on the same flow that polls — the subscriber entry point
does this by construction, handing one message to the handler at a time — or keep the number of
in-flight unsettled deliveries small, so that at most a short queue of commits can precede a poll.
A host that polls on one thread and settles from many is the composition this gap is about.

## Consumer obligations

- On MQTT and gRPC, call `UseReconnect(...)` when building the subscriber, or accept that a dropped
  subscription is permanent for the life of the process.
- On the five transports marked **no**, do not call it — their clients already recover, and a second
  retry loop multiplies the reconnect rate rather than adding safety.
- The decorator retries the *subscribe* call. It makes no claim about messages in flight when the
  connection dropped, so handlers must remain idempotent regardless of which column applies.
- On Kafka, prefer settling on the flow that polls, or bound your in-flight unsettled deliveries.
  A settlement performs a synchronous offset commit under the same lock the consume loop needs, so
  a large in-flight window converts settlement latency into poll delay — and poll delay is what
  defers this library's view of a rebalance. An idempotent handler covers the single rewind this
  produces; it does NOT cover the eviction loop, where the same tail is redelivered once per cycle
  and throughput collapses toward the single-commit rate. **A receive that throws a consume fault
  naming the poll interval is your backpressure signal** — measured, the client raises it and this
  library propagates it — but it arrives on the RECEIVE path, while the concurrency that caused it
  lives in your acknowledge and reject calls on other threads. Wire one to the other: narrow the
  in-flight settlement window rather than retrying the poll at the same width. See the Kafka entry
  under Known gaps.

## Internal supplied-channel message pump

The internal `Excalibur.Dispatch.Transport.MessagePump` has one ingress:
its concrete `Reader` and `Writer` expose the supplied `Channel<MessageEnvelope>` that the processing
loop consumes. The caller creates that channel and selects its capacity, full-mode and reader/writer
options. There is no additional ingress buffer or forwarding loop. Retained `Configure` callbacks do
not resize or reconfigure an existing supplied channel. Select full-mode
behavior through the channel's own `BoundedChannelOptions` when creating that channel. This does not
affect the separate public `Excalibur.Dispatch.Channels.MessagePump<T>` event-based contract.

Disposal completes the single supplied ingress; stopping alone leaves it open:

| Operation | Effect on supplied writer | Processing termination |
|---|---|---|
| `StopAsync` | Leaves it open | Cancels, then awaits the processing task |
| `DisposeAsync` | Completes it after `StopAsync` returns | Cancels, then awaits the processing task |
| `Dispose` | Completes it | Cancels without awaiting the processing task |

Awaited cancellation is not graceful draining. Publishing after stopping has no processing guarantee,
even though its writer remains open. Successful disposal refuses subsequent writes through either alias
of the supplied writer. The caller selects capacity/backpressure and grants the pump completion authority
when disposing it; the channel is not a shared ingress that another producer can keep using afterward.
The pump adds no drain, restart or concurrent lifecycle guarantee.

Evidence: the pump tests preload and seal both writers before starting and observe the exact callback
before stopping, so a missing callback is not attributed to shutdown cancellation;
`DisposeAsync_StopsPump_AndCompletesInternalWriter` pins completion on disposal.

## SQS send-attempt telemetry boundary

An SDK operation log is not a physical HTTP request count. In the pinned AWS SDK Core 4.0.3.30 implementation, `client.call.attempts` records retry decisions, excludes the initial attempt on the examined path, and can increment before another HTTP request is sent. Do not add it to logical attempts and label the result a universal wire total. `client.call.attempt_duration` observes the SDK HTTP-handler invocation boundary; it includes the first invocation and records entered error/cancellation paths, but failures before an actual send can also produce a duration observation.

For an explicit opt-in, configure the public AWS SDK `AmazonSQSConfig.TelemetryProvider` before constructing the client, using a provider implementing the SDK's public telemetry interfaces. The named `AddAwsSqsTransport` registration accepts a prior `AddKeyedSingleton<IAmazonSQS>` factory under the same transport name: its `TryAddKeyedSingleton` preserves that client and the bus resolves its logger through normal logging DI. Configure the observer on the actual selected send client; configuring an unrelated unkeyed or receive-only client is insufficient. For owned persisted sends, that client must retain `MaxErrorRetry = 0` and `MaxStaleConnectionRetries = 0`. Enable the SQS debug operation log and an Activity listener for the relevant operation: owned outbox work supplies its existing message activity, while an unowned call needs an application-owned ambient Activity for this opt-in attribution profile. Default unowned attribution is not established. See the [AWS SDK telemetry-provider documentation](https://docs.aws.amazon.com/sdk-for-net/v4/developer-guide/observability-telemetry-providers.html).

Correlate actual callback trace/span context with the actual operation log's trace/span and message identity, and retain a count for each operation rather than only an aggregate. Message identities belong in correlated logs/traces, not metric dimensions. The selected managed controls compare an independent counting HTTP handler with SDK duration observations: owned two-acquisition terminal failure gives two operations and two requests; owned healthy and entered-cancellation paths each give one; an unowned HTTP 500 retry/exhaustion with one SDK retry gives one operation and two requests. These tests use a test-only provider and internal bus construction. The public registration route above is source-verified, not covered by those runtime controls. No turnkey exporter, default unowned correlation, all-failure physical counter, cloud delivery, or NativeAOT guarantee follows from this evidence.

## Retained RabbitMQ options validation

The RabbitMQ live connection input and retained message-consumption options have different validation owners. Removing the dead connection-copy validator does not exempt retained `RabbitMqOptions`. Both named and default registrations retain startup evaluation and explicitly require `Consumption.MaxPayloadBytes` to be null (intentional unbounded input) or positive; zero/negative values are rejected by the options pipeline. Root-only data-annotation validation would not traverse this nested limit. This does not construct a connection factory, open a broker connection, change URI/credential policy, or introduce a global options validator. The named/default options controls and the boundary coverage guard verify it.
