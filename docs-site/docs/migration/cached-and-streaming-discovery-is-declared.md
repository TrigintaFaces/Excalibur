---
title: Cached-value and streaming-handler discovery is declared, not ambient
sidebar_label: Discovery is declared, not ambient
description: The caching middleware reconstructs a cached value as the response type your message declares, the cached-value converter resolves only declared types, and the streaming-handler health check reports registrations it resolved. Each keeps the loaded-assembly scan as an explicit opt-in, off by default.
---

# Cached-value and streaming-handler discovery is declared, not ambient

Three paths used to answer a question by scanning every assembly loaded in the host process. They now
answer it from something you declared, and each keeps the scan available as an opt-in that is off by
default.

**If you cache values whose type your message declares, and you read health as "a handler is
registered", there is nothing to change.** The defaults do what you already expected.

## The caching middleware reconstructs the value as your declared response type

A distributed cache entry carries the type name it was stored under. Resolving that name against the
loaded assemblies lets the entry name any type in the process and have the serializer construct it,
which is the deserialization gadget-chain vector. The entry is attacker-influenceable wherever the cache
is shared.

The reconstruction target is now the response type your message declares through
`IDispatchAction<TResponse>` — which `ICacheable<T>` derives from, so both cacheable paths supply it. No
scan, no reflection, and nothing for trimming to remove.

A stored type name that is **not** the declared response type is no longer resolved. The entry is
unservable, so the dispatch falls through to the handler and returns a freshly computed result — the same
fail-open behaviour a cache-key collision already produces. **The case this affects is a polymorphic
response**: a value stored as a concrete type under an `IDispatchAction<ISomeInterface>` or an abstract
base. If you rely on that, opt in:

```csharp
services.Configure<CacheOptions>(o => o.AllowCachedTypeAssemblyScan = true);
```

Enable it only where the cache contents are trusted — it restores resolution of the stored name against
every loaded assembly.

## The cache entry's stored type name is never resolved by the serializer

`CachedValueJsonConverter` and `AotCachedValueJsonConverter` are removed. The caching registration stores each
entry through its own HybridCache serializer, which reads the cached value back as a `JsonElement` and never
resolves the type name carried on the entry; the middleware then reads it as your declared response type, with the
metadata in `CacheOptions.SerializerOptions`. If you constructed either converter yourself, delete that code. A
trimmed or Native AOT host adds its source-generated context to `CacheOptions.SerializerOptions` instead, as
described in [Serialization, trimming and Native AOT](../performance/caching.md#serialization-trimming-and-native-aot).

## The streaming-handler health check reports registrations

`AddStreamingHandlerHealthCheck` documented **Healthy** as "at least one streaming handler is registered
and resolvable". It reported on handler *types compiled into a loaded assembly*, which is not the same
claim: a deployment that referenced the assembly and registered nothing reported Healthy, and a trimmed
deployment that registered handlers correctly could report none.

Healthy now means the check resolved at least one registered
`IStreamingDocumentHandler<TDocument, TOutput>` through the service provider. Registration order does not
matter — handlers registered after the health check are still counted.

**If you register your streaming handlers, this reports Healthy as before.** If you did not, it now
reports **Degraded**, which is the honest answer and was previously unreachable whenever any handler type
happened to be compiled in.

To also report types that are present but unregistered, opt in:

```csharp
builder.Services.AddHealthChecks()
    .AddStreamingHandlerHealthCheck(allowAssemblyScan: true);
```

That reports **Degraded** with a `discovered_handler_count` entry naming how many were found — present
but unresolvable is not healthy. The parameter is appended to the existing ones, so a call that passes
`name`, `failureStatus` or `tags` is unaffected.

## Related

- [Caching middleware](../middleware/built-in.md#caching-middleware) — how a cacheable message declares its response type
- [Health checks](../observability/health-checks.md) — the registered core checks and their names
- [Version Upgrades](version-upgrades.md) — the versioning policy and what each release stage promises
