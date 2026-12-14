# Redis inbox preservation NativeAOT probe

This probe executes public lease acquisition, failure and readmission against a real Redis instance. It verifies that existing message content, numeric metadata, arrays and unknown JSON properties survive without reflection-based JSON serialization. Independent steps also exercise public Create/Get, legacy document reads, missing-key ordinary lease acquisition, terminal completion and retry receipts.

```powershell
dotnet publish tests/harnesses/RedisInboxPreservationAotProbe/RedisInboxPreservationAotProbe.csproj -c Release -r win-x64 -p:BuildExamplesAndTests=true -o artifacts/redis-inbox-preservation-aot
./artifacts/redis-inbox-preservation-aot/RedisInboxPreservationAotProbe.exe localhost:6379
```

Use a local Redis instance. The probe tracks its uniquely prefixed keys and deletes them in `finally`. Publish warnings, native execution failures and unavailable Redis are failures. It refuses managed execution and reflection-enabled JSON. Independent steps collect failures so one codec exception does not hide later paths.

The codec steps verify PascalCase fields, included nulls, base64 payloads, case-distinct metadata keys and exact numeric values using the supported scalar and JsonElement metadata types. Unsupported application objects must fail with a type-specific NotSupportedException before creating or changing a stored document. Completion checks the existing terminal-marker behavior; it does not assert content preservation through completion.

The retry-receipt step stages a failed message through public Create and MarkFailed, checks the admitted retry count, rejects a mismatched or replayed receipt without changing stored bytes, and verifies that rightful failure increments the count while preserving content. It also checks missing-key and retry-budget refusal. The probe does not certify arbitrary-object metadata support under NativeAOT, every Redis inbox operation or lease-token uniqueness. Integration tests cover controlled concurrent updates separately.

Recovery steps exercise the new count-unbounded inventory/admission and explicit acknowledgement marker.
They cover a legacy document without a marker at `Int32.MaxValue`, strict retry-floor and live-lease refusal,
exact JSON preservation, stale receipt rejection, expired ownership, ordinary lifecycle restart, input and
cancellation guards, and dominant late success. Expiry controls change only the fixture's existing deadline;
the real Redis Lua operation still decides admission. Existing retry-limit checks remain in place.

These are native storage-protocol checks. They do not execute `InboxProcessor` or establish durable custody
in a dead-letter queue; the managed real-provider tests exercise the processor's handoff ordering.
