# Envelope admission NativeAOT probe

This local executable exercises the actual `TransportInboundPump` and shared processor through the standard outer `PayloadRestoringTransportReceiver`. Its admission cases use the ordinary `AddDispatch` dispatcher, source-generated handler registrations and typed invocation plans, and a source-generated JSON context. An untyped invoker trap makes fallback visible in the generated-handler cases. The transport queue is an in-process test receiver; its acknowledgement and rejection calls record the pump's decisions.

The probe requires dynamic code and reflection JSON to be disabled. Its project treats compiler and IL diagnostics as errors without adding warning suppressions. A successful compilation alone is not a passing result: execute the native binary and retain its exit status and case counters.

```powershell
dotnet publish tests/harnesses/EnvelopeAdmissionAotProbe/EnvelopeAdmissionAotProbe.csproj -c Release -r win-x64 -p:BuildExamplesAndTests=true -o artifacts/envelope-admission-aot
./artifacts/envelope-admission-aot/EnvelopeAdmissionAotProbe.exe
```

The harness assembly needs `InternalsVisibleTo` from `Excalibur.Dispatch.Transport.Abstractions` for the pump and standard protected-receiver registration. It needs no shipping public API or custom dispatcher wrapper. It uses local AES-GCM with a fresh random key; it needs no broker, external keys, containers, or network service.

Each case runs in an independent provider. Pump scenarios report restoration, deserialization, handler and settlement counts. Cases cover accepted protected traffic; invalid types and wrong tenants with unavailable bodies; sealed unhandled messages with protected, unavailable or malformed bodies under the existing acknowledgement/dead-letter policy; a nonsealed base declaration whose generated JSON deserializer returns a derived event with the only handler; continuing malformed and protection-failed deliveries; default inbox unhandled and duplicate paths; direct receiver restoration; and an opaque outer decorator that retains its restoration behavior. Case failures are collected so one failure cannot hide later controls.

The late-registration case keeps one provider, dispatcher and registry across three deliveries of the same sealed type. A concrete handler instance and generated invocation metadata exist from startup, while the registry is initially empty. Two unavailable-body deliveries must be refused unopened. After explicit registry registration completes, a protected third delivery must restore, deserialize and invoke the generated handler exactly once, then acknowledge. Final counts are inspected only after successful pump drain; this binds invalidation of repeated absence as well as continued use of the same service instances.

Two missing-invocation-plan cases manually register a sealed message and a plain handler in the real registry and DI, keeping its valid HandleAsync method but providing no generated or manual invocation delegate. Only these cases use the standard native invoker instead of the trap. An initial registration must fail ordinary dispatcher construction before restoration or deserialization, leaving ciphertext unchanged. The late case first resolves the actual standard dispatcher and verifies receive-scope service identity, then registers the handler key without a plan. That delivery must restore and deserialize once before reporting the missing-plan error. Both cases enable acknowledgement of unhandled messages yet require exactly one dead-letter settlement, a configuration error naming the handler/message pair, and zero handler effects. A registered handler with missing invocation metadata must never be acknowledged as absent.

Accepted-path controls bind the original received message's restored Body and provider-data marker. The protected CloudEvent case attaches an already decoded envelope at the fake transport boundary, with ciphertext in Data and an unusable transport Body. It verifies that restoration mutates the same CloudEvent object, that its handler-time Data is plaintext, and that the protector still receives the original tenant property (absent in this case) while the handler receives the endpoint tenant. This covers the post-decoding receive path, not a transport-specific CloudEvents decoder.

The scheduling case uses the same actual pump and standard protected-receiver wrapper with a scoped
dispatcher observer. It holds first-scope construction while the second delivery finishes decryption,
then requires the first and second dispatches and acknowledgements to execute in admitted order. Held
settlements retain the two-delivery buffer bound; a third delivery enters only after space opens and
prepares without invoking its dispatcher. Shutdown while the second acknowledgement is held must wait,
then drain the third delivery's ordered requeue. Exact dispatch/settlement sequences, preparation counts,
maximum outstanding deliveries, scope disposal and successful execution-task completion are checked.
The observer isolates pump scheduling; the ordinary cases above retain the standard dispatcher and
generated-invocation trap. Managed scheduling tests cover the wider cancellation, keyed and parallel matrix.

The intended admission assertions are expected to fail against the pre-change implementation. The no-opening assertion measures calls to payload restoration and deserialization, not arbitrary reads of broker bytes or CloudEvents envelope parsing. Default inbox coverage uses its in-memory deduplicator; it does not certify durable provider ownership. This harness is correctness evidence, not a performance benchmark or proof of all possible middleware, routing, serializer, or dispatcher compositions. See the [transport admission contract](../../../src/Dispatch/Excalibur.Dispatch.Transport.Abstractions/ARCHITECTURE.md#envelope-admission-and-payload-restoration) for the supported behavior and its limits.
