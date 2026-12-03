---
title: A hypothetical SoD evaluation names its tenant
description: ISoDEvaluator.EvaluateHypotheticalAsync takes the proposed grant's tenant, so a first grant to a user with no existing grants is actually evaluated instead of being reported as safe.
---

# A hypothetical SoD evaluation names its tenant

**This is a compile error on upgrade, and that is deliberate.** An overload keeping the old shape would
have let every existing call site keep compiling and keep receiving the answer "no conflicts" for the one
case the control exists to catch.

## What changed

| Member | Before | After |
|---|---|---|
| `ISoDEvaluator.EvaluateHypotheticalAsync` | `(string userId, string proposedScope, string proposedGrantType, CancellationToken)` | `(string userId, string proposedScope, string proposedGrantType, string? proposedTenantId, CancellationToken)` |

Pass the tenant the proposed grant belongs to. Pass `null` only when you genuinely do not have one.

## Why the evaluator could not work it out

A role name identifies one role **within a tenant**, so expanding a proposed Role grant into the
activities it confers requires a tenant to resolve it in. With no tenant on the contract, the only source
available was the tenants the user **already holds grants in** — and that is empty for a user who holds
none yet.

So on a first grant the expansion ran against no tenant at all, the activity set stayed empty, and a role
conferring both sides of an Activity-scoped separation pair was reported as **no conflict**. A single
grant conferring both halves of a separation of duties is exactly the conflict the control exists to
prevent, and provisioning a brand-new user is the most likely moment for it.

## What to pass

**If you have the tenant, pass it.** The expansion is then exact rather than an approximation:

```csharp
var conflicts = await evaluator.EvaluateHypotheticalAsync(
    request.UserId,
    request.GrantScope,
    request.GrantType,
    request.TenantId,
    cancellationToken);
```

**If you genuinely have no tenant, pass `null`** and the documented fallback applies: the proposal is
expanded in every tenant the user already holds a grant in, and the results are unioned. That
over-approximates on purpose — separation of duties is a *detective* control, so a conflict reported that
a narrower reading would not raise costs a review, while a conflict missed is the failure the control
exists to prevent.

**Do not pass the ambient tenant term when no scope is established.** A helper that never answers `null`
will hand you the untenanted partition on a tenanted host, and the role is then expanded in the wrong
partition — missing conflicts while appearing to have evaluated. `null` is the honest value there.

## It now declines instead of reporting safety

When **no tenant is supplied and the user holds no grants**, there is no tenant in which to resolve the
proposed role, so `EvaluateHypotheticalAsync` throws `InvalidOperationException` naming what is missing.

This is deliberate, and the alternative is worse. An empty conflict list means *no conflicts* by this
contract, so returning one would report the proposal as safe without having evaluated it — to a caller
who is about to approve access, on the first grant to a new subject. **"No conflicts found" and "I could
not evaluate" are different claims and only one of them is safe to act on.**

Supplying the tenant removes this path entirely. If you cannot, handle the exception by **refusing the
grant**, not by allowing it: a preventive control that could not evaluate must not let the grant through.
The shipped preventive middleware does exactly that — it refuses the command with the reason rather than
letting the exception escape.

## What you need to do

1. Add the tenant argument at every `EvaluateHypotheticalAsync` call site. The compiler finds them all.
2. Where a tenant is in scope, pass it. Check especially any call that runs straight after an existence
   or idempotency check, because that is a first-grant path by construction.
3. Where no tenant is available, decide what your caller does with a refusal — and make it refuse.
