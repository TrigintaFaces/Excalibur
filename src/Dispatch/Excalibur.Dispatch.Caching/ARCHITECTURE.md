# Excalibur.Dispatch.Caching — Architecture and Guarantees

Result caching for dispatch actions, built on `HybridCache`. `CachingMiddleware` serves and stores results;
`CacheInvalidationMiddleware` removes them when an `ICacheInvalidator` message is dispatched.

## Guarantee

1. **Only a successful result is cached.** A result whose `IMessageResult.Succeeded` is `false` is returned
   to its caller unchanged and is never stored, on both the `ICacheable<T>` path and the `[CacheResult]`
   path. The next call for the same key runs the handler. A cache hit therefore always replays a result
   that succeeded when it was computed.
2. **An entry is served only to the identity and action that stored it.** The storage key combines the
   logical key with the tenant and user of the reading dispatch, and the entry records the action type that
   stored it; an entry stored by a different action under the same key is not served.
3. **Invalidation scope.** A tag invalidation reaches every entry that declared the tag, for every tenant
   and user. A direct key invalidation (`ICacheInvalidator.GetCacheKeysToInvalidate`) is combined with the
   tenant and user of the INVALIDATING dispatch, so it removes that one reader's entry and no other.
4. **Caching fails open.** A key that cannot be derived, a cache read or write fault, or an invalidation
   fault skips caching and runs the handler; it never fails the dispatch.

## How it is achieved

- Success-only: `CachingMiddleware.CreateCacheValueAsync` and `CreateAttributeCacheValueAsync` compute
  `shouldCache` as `messageResult is { Succeeded: true }` conjoined with the policy checks. A value created
  with `ShouldCache = false` is not written.
- Identity: `DefaultCacheKeyBuilder.CreateKey` hashes `{tenant}:{user}:{logical key}`; the stored
  `CachedValue.ActionTypeName` is compared on every hit (`HandleCachedResultAsync`).
- Invalidation: `CacheInvalidationMiddleware.BuildStorageKeys` folds each direct key with the invalidating
  context's tenant and user; tags go to `HybridCache.RemoveByTagAsync` and the tag tracker's stamp bump.

## Evidence

- Guarantee 1: `CachingMiddlewareFailedResultShould` plants `MessageResult.Failed<int>` under the cache stage
  on both paths and asserts the next call runs the handler; a successful result still served from cache is
  its liveness arm. Each path's `Succeeded` term was removed in turn and its own arm went red.
- Guarantee 2: `CachingMiddlewareCrossTypeKeyCollisionShould`, `CachingMiddlewareTenantIsolationShould`,
  `CacheKeyIdentityShould`.
- Guarantee 3: `CacheInvalidationScopeShould` (tag reaches both users; key reaches only the invalidator's
  entry); dropping the tags from the invalidation turns the tag arm red.
- Guarantee 4: `CachingMiddlewareFailOpenShould`, `CacheInvalidationFailOpenShould`.

## Consumer obligations

- Use a tag to invalidate data that changed for everyone. A direct key reaches only the entry of the user
  who dispatched the invalidation.
- A handler that reports failure must return a failed result (or throw). A successful result carrying an
  error value is indistinguishable from a real value and is cached like one.

## Known gaps

- **The guarantees above constrain WHAT is cached; none of them promises that caching happens.** A message
  that is never cached satisfies all four, so a green guarantee suite says nothing about hit rate. The one
  thing stated here: a result cache policy (`IResultCachePolicy`, `IResultCachePolicy<TMessage>`) is asked
  only after the handler has produced a result, with that result, and is never asked beforehand, so a policy
  that depends on the result cannot switch caching off for the message. Evidence:
  `CachingMiddlewareResultPolicyShould`. Consequence: the cache is always consulted for a cacheable message,
  including one whose policy refuses every result; such a message simply never has an entry to hit.
- A direct key invalidation cannot reach other users' entries, because the stored key is a one-way hash
  that includes the user; there is no index from a logical key to its per-user entries.
