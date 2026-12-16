---
title: Six AWS SQS channel types removed
sidebar_label: SQS channel types removed
description: ISqsChannelProcessor, four SqsChannel options types and SecurityRateLimitOptions no longer exist. Five were withdrawn because no public registration could reach them; the sixth moved into the core throttling middleware. What to use instead, per type.
---

# Six AWS SQS channel types removed

If your project does not name any of the types below, nothing in it changes. If it does, you get a
compile error — and these names appeared in no release note, so there was nothing to search for. That is
what this page fixes.

| removed type | what to use instead |
|---|---|
| `ISqsChannelProcessor` | nothing — **withdrawn**. Receive through the SQS transport receiver. |
| `SqsChannelAdapterSubOptions` | nothing — **withdrawn** with the processor. |
| `SqsChannelBatchSubOptions` | nothing — **withdrawn** with the processor. |
| `SqsChannelInfrastructureOptions` | nothing — **withdrawn** with the processor. |
| `SqsChannelProcessingSubOptions` | nothing — **withdrawn** with the processor. |
| `SecurityRateLimitOptions` | **`RateLimitingOptions`** on the core throttling middleware — see below. |

## The five channel-processor types: withdrawn, not replaced

`ISqsChannelProcessor` was public and shipped, **and no consumer could run it.** It had no
implementation in the framework. The hosted service that resolved it was registered only by an
`internal` method, which registered a concrete processor *as itself* rather than as the interface, and
which was in turn called only by another `internal` method that nothing called. So a consumer who
implemented the interface got nothing, and a consumer who hoped to use the built-in one had no public
registration to reach it.

Two defects in that unreachable processor are worth stating, because they are the reason it was deleted
rather than finished: it flushed its final delete batch on an already-cancelled token, and its delete
loop exited on shutdown without draining queued deletes — so handled messages would have been
redelivered on every shutdown.

The four `SqsChannel*` options types configured only that processor. Once it was gone they set nothing,
so they were removed too.

**What to use:** the ordinary SQS transport receiver. That is the consumer-facing path for receiving
from SQS and always was; the channel processor was a second, parallel path that never became reachable.

## `SecurityRateLimitOptions`: consolidated into core throttling

This one **was** replaced, and the replacement is a real improvement rather than a rename.

Two middlewares used to rate-limit messages — the core `ThrottlingMiddleware` and a separate
`RateLimitingMiddleware` in the security package — each with its own options and its own partition key.
**A host that registered both charged every message twice.** There is now one limiter with a pluggable
partitioner, which is the shape ASP.NET Core uses.

```csharp
using Excalibur.Dispatch.Middleware.Resilience;
using Excalibur.Dispatch.Options.Middleware;
using Excalibur.Dispatch.Resilience;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
// Before — the security package's own limiter
// services.AddRateLimiting(options => { /* SecurityRateLimitOptions */ });

// Now — one limiter, on the core middleware
services.AddDispatch(builder => builder.UseThrottling());

services.Configure<RateLimitingOptions>(options =>
{
    options.PartitionKeySelector = RateLimitPartitionKeys.Tenant;

    options.PartitionLimits["acme"] = new RateLimitOptions
    {
        Algorithm = RateLimitAlgorithm.TokenBucket,
        TokenLimit = 500,
        ReplenishmentPeriod = TimeSpan.FromSeconds(1),
        TokensPerPeriod = 500,
    };
});
```

`RateLimitPartitionKeys` supplies `Tenant`, `User`, `ApiKey` (SHA-256 hashed), `ClientIp`, and `FirstOf`
for falling back across several. A selected partition is the whole key and takes
`PartitionLimits[key]` if present, otherwise `DefaultLimit`. **Leaving `PartitionKeySelector` null keeps
the previous behaviour** — partitioning by tenant and message type — so you do not need a selector just
to preserve what you had. Message type needs no selector at all: the default partition is already keyed
by it.

Removed alongside it: `RateLimitExceededResult`, `RateLimitKeyPrefixes`, the security package's own
`RateLimitingOptions` and its validator, `RateLimits`, `SecurityOptions.RateLimiting`, both
`AddRateLimiting` overloads, and the `Security:RateLimiting` configuration branch.

:::note `TierLimits` had no replacement because it never worked

`SecurityRateLimitOptions.TierLimits` was unreachable: nothing in the framework ever produced a tier
key, so no tier limit was ever applied. If you set it, you were not being rate-limited by tier — you
were being rate-limited by the default partition. Use `PartitionKeySelector` with
`PartitionLimits` to get the behaviour `TierLimits` appeared to offer.

:::
