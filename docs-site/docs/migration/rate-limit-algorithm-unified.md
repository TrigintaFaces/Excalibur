---
title: One rate-limit algorithm enum, and the numbers moved
sidebar_label: Rate-limit algorithm unified
description: MiddlewareRateLimitAlgorithm and Excalibur.Security.RateLimitAlgorithm were two public enums naming the same four algorithms with different numeric values. They are now one enum, Excalibur.Dispatch.Resilience.RateLimitAlgorithm. If you configured the algorithm by NUMBER rather than by name, read this.
---

# One rate-limit algorithm enum, and the numbers moved

Two public enums named the same four rate-limiting algorithms with **different numeric assignments**.
They are now a single enum, `Excalibur.Dispatch.Resilience.RateLimitAlgorithm`, declared in
`Excalibur.Dispatch.Abstractions` so every layer above names the same value.

## Why this was a defect and not just untidy

```
Excalibur.Dispatch.Middleware.Resilience.MiddlewareRateLimitAlgorithm
    TokenBucket = 0   SlidingWindow = 1   FixedWindow = 2   Concurrency = 3

Excalibur.Security.RateLimitAlgorithm
    Unknown = 0   TokenBucket = 1   SlidingWindow = 2   FixedWindow = 3   Concurrency = 4
```

The same number meant a different algorithm in each place. `1` was *sliding window* to the dispatch
middleware and *token bucket* to the security middleware.

**That mattered because configuration binding accepts a number as readily as a name.** If your
`appsettings.json` said `"Algorithm": 1`, the two subsystems were rate-limiting your traffic by different
algorithms, with no error anywhere. Nothing logged it, because from each side the value was perfectly
valid.

A previous attempt at this resolved only half of it: one enum was *renamed* so the two no longer collided
at compile time. That bought a clean build and left the numeric divergence exactly as it was.

## What to change

| Before | Now |
| --- | --- |
| `Excalibur.Dispatch.Middleware.Resilience.MiddlewareRateLimitAlgorithm` | `Excalibur.Dispatch.Resilience.RateLimitAlgorithm` |
| `Excalibur.Security.RateLimitAlgorithm` | `Excalibur.Dispatch.Resilience.RateLimitAlgorithm` |

Add `using Excalibur.Dispatch.Resilience;` where you reference it. Member **names** are unchanged, so if
you configure by name or reference the members in code, that is the whole change.

## If you configured the algorithm by NUMBER, your value changed meaning

**The surviving numbering is the one the security subsystem already used**, so if you set the algorithm
numerically against `Excalibur.Security`, nothing changes for you.

If you set it numerically against the **dispatch middleware**, every value shifts up by one:

| Your old number | Meant | Now write |
| --- | --- | --- |
| `0` | TokenBucket | `1` — or better, `"TokenBucket"` |
| `1` | SlidingWindow | `2` — or `"SlidingWindow"` |
| `2` | FixedWindow | `3` — or `"FixedWindow"` |
| `3` | Concurrency | `4` — or `"Concurrency"` |

**Leaving a stale number in place is the one case that fails quietly**, because the old value is still a
valid member — it just names a different algorithm. There is no error to catch. Prefer the **name** in
configuration: names did not move and cannot drift this way again.

## `Unknown = 0` is new to the dispatch side, and it is deliberate

A shared value type needs a state meaning *nobody chose*, so a default-constructed options object cannot
silently assert an algorithm its owner never selected. Previously `default` on the dispatch side was
`TokenBucket` — a real algorithm, asserted by a value nobody set.

The BCL does the same thing for the same reason: `ActivityStatusCode` reserves `Unset = 0`.

A limiter is never built from `Unknown`. Options types still default to `TokenBucket` **explicitly**, so
behaviour is unchanged unless you were relying on `default`.

## Why now

The published API freezes at `10.0.0-rc.1`, and after that the numeric values cannot move without a new
major line. Unifying them was available only before the freeze.
