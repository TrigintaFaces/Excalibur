# Dispatch pipeline — architecture and guarantees

## Which event-driven pattern this is

NONE OF THE FOUR, AND THAT IS DELIBERATE RATHER THAN A GAP. This package is in-process message dispatch --
a handler pipeline over `IDispatchAction` and `IActionHandler` -- and it is agnostic to what the messages
MEAN. It routes; it does not interpret.

THE FRAMEWORK DOES PROVIDE CQRS, ONE LAYER UP, and this contract is beneath it on purpose.
`Excalibur.Application` supplies the vocabulary -- `ICommand`, `ICommand<TResult>`,
`ICommandHandler<TCommand>`, `ICommandHandler<TCommand, TResult>`, `IQuery<TResult>`,
`IQueryHandler<TQuery, TResult>`, with `CommandBase`, `CommandBase<TResponse>` and `QueryBase<TResponse>`
as the base classes a consumer derives from -- and every one of them is defined in terms of this package's
`IDispatchAction` and `IActionHandler`. So the command/query split is built ON dispatch, never into it.

**The dependency runs one way and that is what keeps this contract agnostic:** `Excalibur.Application`
references `Excalibur.Dispatch`, and `Excalibur.Dispatch` references nothing from `Excalibur.*`. A
consumer who wants plain message dispatch takes this package and never meets a command or a query; a
consumer who wants CQRS takes `Excalibur.Application` and gets both halves. Collapsing the vocabulary down
into this package would force the first consumer to carry the second's model.

> **Corrected. An earlier revision of this section asserted that the framework provides no CQRS at all**,
> saying *"there is no `ICommand`, `IQuery`, `ICommandHandler` or `IQueryHandler` anywhere in this package
> family"* and *"it is specifically NOT CQRS, and that is measured rather than assumed."* **Both sentences
> were false.** The measurement behind them searched for those four exact INTERFACE names inside
> `src/Dispatch/` only, so it was structurally blind to a base CLASS and to the entire package where the
> contracts actually live. The claim denied a capability this framework ships, which is the worse direction
> for a reader to be misled in: it would have sent a consumer building their own command abstraction over
> one that already exists.

The CQRS READ SIDE is a third place again -- the projection and search contract, `Excalibur.Data.ElasticSearch`
-- and it is eventually consistent with the write model.


## Guarantee

**Stated so it can be falsified.**

> **Stage decides across stages. You decide within a stage.**

A middleware declaring a lower `DispatchMiddlewareStage` executes before one declaring a higher stage,
**regardless of the order you added them**. Within one stage, middleware execute in the order you added
them. A middleware declaring no stage is treated as `End`.

**Both halves matter and the second is the one that surprises people.** Across stages, registration
order is explicitly **not** preserved — that is the feature, not an accident. Stating only "registration
order is preserved" would describe a contract stronger than the one you get.

**Why the split.** `Use()`-order-is-the-order ties two decisions together: *what runs* and *when it runs
relative to everything else*. It then hands both to the caller, who has the information for only one of
them. The middleware author knows which phase their work belongs to; the application author knows which
middleware they want. Stage ordering gives each decision to whoever holds the facts.

---

## Guarantees, and what actually enforces each

| # | Guarantee | Seam | RED-detecting arm |
|---|---|---|---|
| 1 | Two middleware with equal effective stage execute in the order they were added | `MiddlewareChainBuilder.cs:152` — `while (j >= 0 && (middlewares[j].Stage ?? End) > currentStage)`. The **strict `>`** means equal keys never swap, so the insertion sort is stable by construction | `MiddlewareChainBuilderShould.ChainExecutor_WithMiddleware_ExecutesChainInOrder`, `DispatchMiddlewareInvokerShould.InvokeAsync_WithMultipleMiddleware_ExecutesInOrder`. **Mutant: `>` → `>=`** reverses equal runs and reddens both |
| 2 | A lower stage executes before a higher one, regardless of registration order | `Delivery/Pipeline/MiddlewareChainBuilder.cs:144-160` — `SortByStageInPlace`, a stable insertion sort keyed on `Stage ?? End` | `MiddlewareChainBuilderShould.ChainExecutor_RunsALowerStageFirst_WhateverOrderTheyWereAddedIn` (five stages added in exactly reverse order) and `…RunsAnUnstagedMiddlewareLast_EvenWhenItWasAddedFirst`. **Mutant: make `SortByStageInPlace` a no-op** — both go RED |
| 3 | A pipeline in which an `IRequiresTenantContext` middleware would run before the last `IEstablishesTenantContext` middleware is **refused when the resolved middleware list is published**, with `InvalidOperationException` naming both concrete types, rather than starting and silently observing no tenant. **Also refused: a composition in which message-kind filtering removes every establisher from a kind the reader still runs for** — execution filters by `ApplicableMessageKinds`, and filtering cannot reorder a verified pair but it can delete the establisher out from under a surviving reader | `Delivery/Pipeline/TenantOrderingRule.cs`, called at `PipelineBuilder.cs:456` as the expression assigned to the resolved-middleware field, so the list cannot be published unverified. Keyed on capability markers read at TYPE level through `MiddlewareIdentity.TypeOf`, so a consumer gets the guarantee by implementing the interface and keeps it when their middleware is registered `Scoped` or wrapped. The kind check runs once per reachable `MessageKinds` value, derived from the enum rather than written out, and asks the REGISTERED `IMiddlewareApplicabilityStrategy` so the verified population is the executed one | `TenantContextOrderingThroughRealContainerShould` (4 arms, through a real container) and `TenantContextOrderingShould` (9 unit arms). **Mutant: read the capability off the entry (`m is TCapability`) instead of off the type it stands for** — the two scoped-establisher arms go RED, and the unit arms stay GREEN. **Mutant: iterate the three single kind flags instead of every combination** — only `RefuseAReaderUnsafeOnlyForACompositeMessageKind` goes RED, which is what proves a message type implementing two of the message interfaces is reachable |
| 4 | `AddDispatch()` seats **no** middleware. A host that configures nothing dispatches and does nothing else | `DefaultPipelineProfiles.CreateDefaultProfile()` declares an empty list | `DefaultPipelineProfilesShould.CreateDefaultProfileThatSeatsNoMiddleware` asserts `MiddlewareEntries.ShouldBeEmpty`, paired with `…CreateStrictProfileWithSecurityMiddleware` as its liveness twin so "empty" cannot be satisfied by a profile builder that seats nothing at all |
| 5 | Every configuration registered for a pipeline name is **invoked**, in call order. "The same name" is matched **case-insensitively**, the same way the dispatcher matches it, so `"Default"` and `"default"` are one pipeline and their configurations compose. *(Superseded, recorded so a reader who absorbed it recognises the change: this sentence previously said the match was exact and case-sensitive, and that two spellings produced two compositions of which one was discarded. That was true and is now fixed; the arm that reddens on its return is in the Evidence table.)* A second `ConfigurePipeline` for a name does not replace the first; the delegates compose. **This is a guarantee about INVOCATION, not about the resulting middleware set** — a callback may still call `Clear()`, so "both were invoked" does not mean "both contributed middleware". Selecting a profile does not do that: see *Selecting a profile keeps explicit middleware* below | `Configuration/DispatchBuilder.cs` — `ConfigurePipeline` **composes** the delegates (`existing + configure`) rather than assigning over them. That dictionary is shared by every builder over one service collection, and the framework's own convenience registrations configure the name `"Default"`, so an assignment discarded whichever configuration was written first — with no exception, no log, and no return value able to report it | `DispatchBuilderBuildMaterializationShould.ApplyBothConfigurationsWhenOnePipelineNameIsConfiguredTwice`, paired with `ApplyASingleConfigurationExactlyOnce` as its liveness twin, so "both apply" cannot be satisfied by a fix that composes a delegate with itself and doubles every consumer's middleware. **Mutant: restore `_pipelineConfigurations[name] = configure;`** — the safety arm goes RED

### Guarantee 2 is now bound on the executing path — and the measurement that got it there

**Until these arms existed, deleting the entire stage sort left every test in the file green.** That is
measured, not inferred: with `SortByStageInPlace` stubbed to return immediately, the suite reported
**22 passed, 2 failed** — and the 2 were the arms added for this guarantee. All 21 pre-existing tests
passed with the sort disabled.

The cause was fixture shape rather than missing tests. Every fixture driving the live sort declared
`Stage => null`, so every element keyed to the same value and the comparison was never handed two
different keys. Tests elsewhere *do* assert cross-stage ordering, but they construct `DispatchPipeline`
directly — and no dispatched message reaches that object (see below), so those assertions were aimed at
a type the dispatcher does not use.

**The two guarantees are bound independently**, which is what stops one arm standing in for the other:

| mutant | guarantee 1 (order within a stage) | guarantee 2 (order across stages) |
|---|---|---|
| `SortByStageInPlace` returns immediately | green | **RED** (2 arms) |
| the strict `>` at `MiddlewareChainBuilder.cs:152` becomes `>=` | **RED** (3 arms) | green |

Each mutant reddens exactly one guarantee and leaves the other alone. A single mutant reddening
everything would only have shown that the chain runs at all.

---

## Which ordering a dispatched message actually experiences

**Not the one most of the tests assert against.**

```
PipelineBuilder.cs:397   _resolvedMiddleware = resolvedMiddleware      UNSORTED, UNVERIFIED
PipelineBuilder.cs:400   new DispatchPipeline(resolvedMiddleware, …)   its ctor computes a SORTED,
                                                                       tenant-VERIFIED order…
DispatchPipeline.cs:22   _ordered = TenantOrderingRule.OrderAndVerify(…)  …which never escapes the type
DispatchBuilder.cs:368   new DispatchMiddlewareInvoker(…ResolvedMiddleware…)   the UNSORTED list,
                                                                       re-sorted independently by
                                                                       MiddlewareChainBuilder
Dispatcher.cs:838, :929  middlewareInvoker.InvokeAsync(…)              the only sites that run middleware
```

**So there are two sorts.** `DispatchPipeline`'s is computed and discarded; `MiddlewareChainBuilder`'s is
the one that runs. Both are stable and keyed on `Stage ?? End`, so they agree today — but only one of
them is reachable, and the tests are mostly aimed at the other.

**`DispatchPipeline` is no longer load-bearing for the tenant-ordering refusal, and that is the point.** The refusal used to run only because this object was still being constructed — a side effect of an allocation rather than a named act. It now runs at `PipelineBuilder.cs:397`, where the resolved list is published to both consumers, so a host that resolves only the invoker is covered and the check no longer depends on anyone wanting a pipeline object. `DispatchPipeline` still verifies, through the same rule, for the direct-construction path at `DispatchServiceCollectionExtensions.cs:103`.

---

### Selecting a profile keeps explicit middleware

A profile is a baseline. `UseProfile` removes the registrations an earlier `UseProfile` seated and adds its
own; a registration made by an explicit call (`Use…`, `UseMiddleware`, `UseDeferred`) is kept, whichever
ran first. `Clear()` removes everything. How it is achieved: each registration records whether a profile
seated it (`PipelineBuilder.UseProfile`).

Evidence: `ContractVersionDefaultPipelinesShould`. A host built with the framework's default pipelines and
an explicit `UseContractVersioning()` refuses an event whose attribute names an unsupported version, in
both registration orders, and still handles an unversioned event. Restoring the old clear-everything
behaviour reddens both orders.

*(Superseded, recorded so a reader who absorbed it recognises the change: this section was a known gap. It
said `UseProfile` cleared the middleware list, that configuring **after** a convenience registration
appended as expected, and told consumers to add their middleware afterwards. Measured, the second half was
false for a `Use…` call on the dispatch builder: it was discarded in either order.)*

**The default profile seats nothing.** `AddDefaultDispatchPipelines` alone therefore runs no contract
versioning, validation or authorization; `ContractVersionDefaultPipelinesShould` pins that too, so seating
one there later is a decision and not an accident.

---

### The default pipeline is selected by NAME

The pipeline named `"Default"` is the default pipeline. Where no configured pipeline carries that name,
the single configured pipeline is used instead, so a consumer may name their one pipeline whatever they
like.

*Superseded, recorded so a reader who absorbed it recognises the change: this section previously
described a known gap in which the default was chosen by enumeration position, so configuring any
pipeline under another name before `"Default"` meant every dispatched message silently ran that one.
That was reachable and is now fixed; the arm that reddens on its return is named in the Evidence table.*

---

## Evidence (conformance)

Every guarantee above is bound by an arm on the path a dispatched message actually takes, and each arm is
mutant-proven — a green suite is not evidence that an arm exists, so the mutant is named beside it.

| guarantee | arm | mutant that reddens it |
|---|---|---|
| 1 — order within a stage | `MiddlewareChainBuilderShould.ChainExecutor_WithMiddleware_ExecutesChainInOrder`, `…ChainExecutor_KeepsRegistrationOrder_WithinASingleStage`, `DispatchMiddlewareInvokerShould.InvokeAsync_WithMultipleMiddleware_ExecutesInOrder` | the strict `>` in `SortByStageInPlace` becomes `>=`, so the insertion sort swaps equal keys — **3 arms RED** |
| 2 — order across stages | `MiddlewareChainBuilderShould.ChainExecutor_RunsALowerStageFirst_WhateverOrderTheyWereAddedIn`, `…ChainExecutor_RunsAnUnstagedMiddlewareLast_EvenWhenItWasAddedFirst` | `SortByStageInPlace` returns immediately, leaving registration order intact — **2 arms RED** |
| 3 — a tenant-ordering violation is refused | `TenantContextOrderingThroughRealContainerShould` — 4 arms through a REAL container, including one that resolves only the invoker and never constructs a pipeline; plus `TenantContextOrderingShould` — 9 unit arms | read the capability off the pipeline ENTRY (`m is TCapability`) rather than off the type it stands for — **2 arms RED**. The unit arms stay GREEN under that mutant, which is why they were not sufficient on their own |
| 3 — an establisher filtered away from a kind the reader runs for is refused | `TenantContextOrderingShould` — 2 safety arms and 3 liveness arms, one of which is unsafe only at a COMPOSITE kind value under a consumer-supplied applicability strategy | make the per-kind loop iterate zero times — **both safety arms RED**; iterate the three single flags instead of all seven reachable values — **only the composite arm RED**. An arm written for the all-kinds early-out was DELETED after its mutant came back green: the strategy sees only an entry's applicable kinds and the dispatch's kinds, so when every entry reports `All` no strategy can admit one entry and refuse another, which makes that property unobservable and any arm for it vacuous |
| 4 — `AddDispatch()` seats no middleware | `DefaultPipelineProfilesShould.CreateDefaultProfileThatSeatsNoMiddleware`, with `…CreateStrictProfileWithSecurityMiddleware` as the liveness twin | add any entry to `CreateDefaultProfile` — the first arm goes RED while the twin stays green |
| 5 — every configuration of a pipeline name is invoked, in call order | `DispatchBuilderBuildMaterializationShould.ApplyBothConfigurationsWhenOnePipelineNameIsConfiguredTwice` (safety: records a sequence, not two flags, so ORDER is bound), `ApplyASingleConfigurationExactlyOnce` (liveness) | two, and both redden the safety arm: restore `_pipelineConfigurations[name] = configure;` and only the second configuration is recorded; or compose as `configure + existing` and the sequence inverts. Both run before landing — 1 failed, 1 passed |
| the default pipeline is the one named `"Default"` | `DefaultPipelineSelectionShould.RunThePipelineNamedDefaultWhateverOrderThePipelinesWereConfiguredIn` — configures another pipeline FIRST, dispatches, and asserts which middleware ran | restore the bare `pipelines.Values.First()`: the earlier-configured pipeline is selected and the arm goes RED. Run in that direction first — it reported `["events"]` where `"default"` was required |

**The two mutants are disjoint, and that is the point.** Each reddens exactly one guarantee and leaves the
other green, so neither arm is standing in for the other. A single mutant that reddened everything would
only establish that the chain runs at all.

**What this does NOT cover**, stated so the table is not read as more than it is: these are
sampling-class arms (R2). They execute the orderings we thought to write down. Rungs R3 and R4 — a
property suite over generated registration orders and stage assignments, and a model of the ordering and
verification seam — remain UNVERIFIED for this subsystem.

## Message upcasting — version-chain coherence

The upcasting pipeline had no written specification until the design was reviewed adversarially. The
absence was prior to the defect below: nothing stated what the seam owed, so nothing could say it was
broken. The properties are recorded here first, then what enforces each.

**State.** A set of edges `(messageType m, from f, to t, transform)` with `f < t`. Both `latest(m)` --
the highest `t` registered for `m` -- and the chain between two versions are DERIVED from that set, not
stored. `Register` adds one edge or refuses; the four read operations derive from it.

| # | Guarantee (falsifiable) | Seam | RED-detecting arm |
|---|---|---|---|
| 5 | **Chain coherence.** A returned message is the ordered composition of a chain that was shortest in **one** edge-set and executed against **that same** edge-set. Never a target version chosen against one set with a chain resolved against another | `Versioning/UpcastingPipeline.cs` — every public operation takes its registry snapshot with a single `Volatile.Read` and passes the resolved per-type graph down. `Traverse` is `private static`, takes the graph as a parameter and has no `this`, so re-reading the field is **not available to it**. The violation is inexpressible rather than merely avoided | Bound structurally, not by an arm. See *the interleaving this closed* below — the previous design admitted it and no test detected it |
| 6 | **Registry reads do not acquire the registration lock.** Cache population may synchronize internally. The pipeline does not hold its registration or cache-population locks across consumer transformation callbacks. A message already at the latest version resolves no chain and acquires nothing | `Versioning/UpcastingPipeline.cs` — registered edges live in an immutable registry published by `Volatile.Write` under a registration-only lock; readers only ever read it. There is no invalidation sweep: a new registry replaces the previous one wholesale, so a stale chain cache cannot be swept incorrectly | `UpcastingTraversalPerformanceShould.Admit_a_registration_while_an_upcaster_callback_is_still_running` — blocks inside an upcaster, then registers from another thread under a bounded wait, and asserts the in-flight traversal still completes correctly. **Mutant: wrap the traversal in the registration lock** — that one arm goes RED on a timeout and **all 45 others stay green**, which is what establishes nothing else in the suite covers it |
| 7 | **Forward only, and a gap fails loud.** No edge with `f >= t` is accepted. A requested version with no chain throws naming the type and both versions; it never returns a half-upgraded message | `Versioning/UpcastingPipeline.cs` — the `f >= t` check precedes any mutation; the resolver returns `null` for "no chain" and an empty chain for "already there", so the two are distinguishable and the absent case throws | The registration and no-path arms in `UpcastingPipelineShould` |

### The interleaving guarantee 5 closed

The previous design observed the state **twice** per `Upcast` — once to choose the target version, once to
resolve the chain. Three published states are enough to break it, with single-edge registration and no
batch API:

```
E0 = {1->2, 2->3, 3->4}          latest = 4
A: reads latest(E0) = 4, target := 4                      [A preempted]
B: Register(4->5)  ->  E1, latest = 5
C: Register(1->4)  ->  E2, the shortest 1->4 is now the direct edge
A: resumes, resolves the chain against E2  ->  one direct edge
```

Ask which edge-set explains the outcome. `latest = 4` holds only at `E0`, and `E0` contains no `1->4`
edge; the set `{1->2, 2->3, 3->4, 1->4}` with `latest = 4` never existed, because `4->5` was published
first. **No sequential execution produces this result.** The consumer receives a message at version 4
while the latest is 5, with one transform applied instead of three — and nothing throws, nothing logs,
and nothing downstream can detect it. That silence, not the severity, is what places this seam in the
highest blast-radius class.

Taking the snapshot once removes it. The single read is the whole fix, and it is why `Traverse` takes the
graph as a parameter instead of reading the field itself.

### A message context the pool has taken back refuses access

**Guarantee, in falsifiable terms: from the moment a pool takes a message context back until it rents that
instance out again, reading `Items` or `Features` on it throws `ObjectDisposedException`.** This is the same
detection a finished request's `HttpContext` gives, and it is the only detection there is.

**How.** `MessageContext.MarkReturned` is called by each of the three pools when it takes an instance back
(`MessageContextFactory.Return`, `MessageContextPool.ReturnToPool` and its pooled-object policy,
`MessageContextPoolAdapter`'s pooled-object policy) and `MarkRented` when it hands one out. `EnsureItems` and
`EnsureFeatures` check the mark. A caller resetting a context it owns does not end its lifetime.

**Enforced by** `AReturnedMessageContextShould`: refusal after return and access after re-rent, on each of the
three pools; a caller-owned context that is reset is not refused; a reference a handler kept is refused after
its dispatch completed. Removing the mark from a pool fails that pool's arm.

**Returning twice is safe; returning early is not.** A second return of an instance the pool already holds is
ignored in all three pools; before that, the default pool and the pool adapter each handed the one instance
to two renters (`AReturnedMessageContextShould.NotHandOneInstanceToTwoRentersAfterADoubleReturn`). A context
returned while a dispatch is still running on it cannot be detected: the pool takes it and gives it to
another message. `IMessageContextFactory.Return` is public, so this is an obligation on any caller that rents
a context itself.

**Consumer obligations and known gaps.**

- **Return a context you rented only after everything dispatched on it has finished.**
- **Do not keep a message context beyond the handler's awaited work.** Once the instance has been rented to
  another message, a kept reference reads and writes THAT message, which may belong to another tenant.
  Nothing detects this and nothing can: the instance is live and valid for its new owner.
- The check covers `Items` and `Features`. The scalar members (`MessageId`, `CorrelationId`, `CausationId`,
  `Message`, `RequestServices`) are not checked; on a returned instance they read cleared values.
- The framework's own internal fast accessors do not check the mark.
- A child context is never pooled, so it is never refused.

### A message context carries one dispatch at a time

**Guarantee, in falsifiable terms: on a host that registered `IMessageContextAccessor`
(`services.AddMessageContextAccessor()`), a dispatch started on the context the calling flow is already
being dispatched with is refused with `InvalidOperationException` before the context is touched; the
context still holds the message the handler is handling.** Before this refusal existed the second dispatch
ran and left the outer handler's context holding the inner message, with nothing reporting it.

**On a host that has not registered the accessor there is no refusal.** The calling flow's dispatch is
known only through the ambient context, and such a host publishes none. A second dispatch on a context
that is in use runs there and replaces the message the first is handling.

**How.** Each of the six public dispatch entry points on `Dispatcher` that take a context compares it with
the ambient context of the calling flow (`Dispatcher.ThrowIfContextIsInUse`) before any initialisation. The
ambient context is published only when the accessor is registered, so on any other host the comparison
never matches.

**Enforced by** `ADispatchOnAContextInUseShould`, on a host with the accessor registered: the nested
dispatch is refused and the outer context is unchanged, on the direct path and the pipeline path; a caller
reusing its own context for one dispatch after another is not refused; a handler dispatching on
`CreateChildContext()` is not refused. No arm asserts the absence of the refusal on a default host:
UNVERIFIED there.

**Consumer obligations and known gaps.**

- **On a default host, one dispatch per context is the consumer's obligation.** Do not pass the context a
  handler is running with to `DispatchAsync(message, context, cancellationToken)`; pass
  `context.CreateChildContext()`. Nothing detects a violation.
- Where the refusal is in force it sees only the calling flow. Work a handler started and did not await
  runs on a flow whose ambient context may differ, and a dispatch it starts on the handler's context is not
  refused.
- A host that assigns `IMessageContextAccessor.MessageContext` to a context and then dispatches on that
  same context is refused.
- The streaming entry points carry the same guard but no arm exercises it there: UNVERIFIED on those four.

### A message dispatched from inside a handler through its context is a child of the message being handled

**Guarantee, in falsifiable terms, in two cases.**

1. **On every host:** a `DispatchAsync(message, context.CreateChildContext(), cancellationToken)` call made
   by a handler, where `context` is the parameter of `HandleAsync`, produces a message whose
   `CorrelationId`, tenant and user are the parent's, whose `CausationId` is the parent's `MessageId`, and
   whose `MessageId` differs from the parent's. This holds whatever the handler's kind, return type or
   lifetime, and with or without middleware.
2. **A `DispatchAsync(message, cancellationToken)` call made while a handler is running** depends on the
   host. On a host that registered `IMessageContextAccessor` it produces the same child as case 1, for every
   handler kind including a streamed handler that has already yielded items. On a
   host that did not (the default), it produces a **new root**: its `CorrelationId` is not the parent's,
   its `CausationId` is not the parent's `MessageId`, and it carries no tenant and no user.

**Why the first case is a guarantee and not a convenience.** A child that silently becomes a root runs with
no correlation, causation, user or tenant taken from its parent, and nothing reports it: no exception, no
log line, a well-formed message with the wrong identity. A handler cannot be expected to know that
returning a value, or being registered `Singleton`, changes this.

**How it is achieved.** Every handler is handed the context of its message as a parameter, and
`CreateChildContext` (`MessageContextFeatureExtensions`, namespace `Excalibur.Dispatch.Features`) derives
the child from it; nothing ambient is consulted. Separately, a dispatcher constructed on a host that
registered the accessor (`Dispatcher._publishAmbientContext`, decided once at construction) publishes the
current context for the duration of the handler on every terminal dispatch path
(`Dispatcher.PushAmbientContext`), and a context-free dispatch reads it to find its parent.
`IMessageContextAccessor` reads the same value, so a service the handler depends on observes it too. On a
host without the accessor nothing is published and a context-free dispatch has no parent to find.

**Conformance (RED-detecting).** `ANestedDispatchInheritsItsParentOnEveryHandlerShapeShould`:

- `GiveTheChildItsParentsLineage`, 24 cases, on a host with **no** accessor (the arm asserts the accessor
  does not resolve): four outer shapes (action with a response, the same action dispatched through the
  overload that does not name its response type, action without a response, event) by three lifetimes
  (Transient, Scoped, Singleton) by pipeline (no middleware, one middleware). The handler dispatches on
  `context.CreateChildContext()`. Each case asserts that the nested handler ran, then asserts the child's
  correlation, causation (the parent's message id), a message id different from the parent's, tenant and
  user.
- `GiveAContextFreeNestedDispatchItsParentsLineageWhenTheAccessorIsRegistered`, 8 cases (the four shapes by
  pipeline, Transient): the handler names no context, the accessor is registered, and the same five
  assertions hold.
- `StartANewRootForAContextFreeNestedDispatchWithoutTheAccessor`, 8 cases: the handler names no context on
  a default host. The nested handler ran, its correlation is not the parent's, its causation is not the
  parent's message id, and its tenant and user are null.

An earlier version of the first theory dispatched context-free on a host that always published, and
removing the publication from one terminal path at a time turned exactly that path's cases red. That
per-path attribution has not been re-measured against the accessor theory, which covers one lifetime:
which terminal paths its 8 cases reach is UNVERIFIED.

**What it costs.** Nothing on a default host; one `AsyncLocal` write pair per dispatch with the accessor.

- **Default host:** 0 B per dispatch. Enforced by
  `ADispatchOnADefaultHostAllocatesNothingShould.AllocateNothingPerDispatchWithoutTheAccessor`: a command
  and a typed query, each on a context the caller supplies and with no context passed, bounded at 4 B per
  dispatch averaged over 1000 dispatches after warm-up. Its liveness partner `RunTheHandlerOnTheMeasuredPath`
  asserts the handler ran on each of the four measured arms, since a dispatcher that ran no handler would
  also allocate nothing.
- **Accessor registered:** `ExecutionContext` is immutable, so each write allocates and copies the map of
  live `AsyncLocal` values: 160 B (on a caller's context) or 184 B (no context passed) per dispatch across the four arms, measured under the
  unit-test host, and more in an application that keeps more `AsyncLocal` values live.
  `AllocateForThePublicationOnceTheAccessorIsRegistered` asserts the allocation is above the 4 B bound, so
  an accessor that was registered and inert would fail.
- **Conditions of both measurements:** Release build, unit-test host, singleton handlers that complete
  synchronously. Tenant and authorization middleware and scoped handlers add their own allocations and
  were not measured.

`NotRegisterTheAccessorUnlessAsked` asserts that `AddDispatch()` alone leaves the accessor unresolvable, and
`ExposeTheDispatchContextThroughTheAccessorWhenRegistered` that with it registered the accessor returns the
dispatch's context inside the handler and null after the dispatch ends.

**Consumer obligations.**

- **Dispatch a follow-up message with `context.CreateChildContext()`.** The three-argument overload
  dispatches ON the context it is given; passing the parent context itself reuses the parent's message id,
  does not create a child, and on a default host is not refused (see the section above).
- **Register the accessor if code that is not handed the context must read it or must dispatch children
  without naming one.** Resolving `IMessageContextAccessor` on a host that has not called
  `services.AddMessageContextAccessor()` fails.

**Known gaps.**

- **A service called by a handler that dispatches without a context on a default host starts a new root,
  and nothing reports it.** The build-time diagnostic DISP009 reports a context-free `DispatchAsync` written
  lexically inside a `HandleAsync` that has an `IMessageContext` parameter, including inside a lambda or a
  local function; it does not see a call made by a method the handler calls. Pass the context down.
- For the accessor route, one terminal path has no case that reaches it, so for it the lineage of a
  context-free dispatch is UNVERIFIED: `TryDispatchUltraLocalTypedFast` (removing its publication failed
  nothing when last measured; which registration reaches it is not known). The four document and streaming
  paths are each reached by
  `ANestedDispatchCarriesEveryLineageFieldOnEveryHandlerKindShould.GiveAContextFreeNestedDispatchEveryLineageFieldWhenTheAccessorIsRegistered`:
  removing the publication from any one of the four streaming entry points turns exactly that kind's case red.
- **A streaming-document or stream-transform handler that dispatched context-free after yielding its first
  item used to start a new root on an accessor host**, with no correlation, tenant or user from its parent and
  nothing reporting it. The dispatcher published the ambient context once before the loop, and the runtime
  restores the caller's execution context each time an iterator hands back an item. It now publishes again
  after each item. This costs one `AsyncLocal` write per streamed item on a host that registered the
  accessor and nothing on a default host. The two cases above were red before the fix.
- With the accessor registered, a context-free dispatch started from work the handler did not await, after
  the handler's dispatch has ended, finds no parent and starts a new root. Lineage through the ambient
  route is guaranteed while the handler's own execution flow is intact.
- A context reference retained by work the handler started and did not await can be read after the
  dispatch completes and the pooled context has been reused. The ambient route returns nothing in that
  case; a retained direct reference does not.
- A typed query and a command allocate the same per dispatch on a default host, checked by
  `TypedDispatchAllocationShould.AllocateNoMoreForATypedQueryThanForACommand`. That arm reported a 16 B gap
  for a time; the gap was in the arm's own `async` helpers, which the compiler turns into heap objects of
  different sizes in an unoptimised build, and not in the dispatcher.

## Handler activation decides which provider to use by asking, never by throwing

**Guarantee, in falsifiable terms: a dispatch on a context that was built without a service provider throws
NO exception while choosing where to activate its handler. Zero, not few. And a context that carries a
provider of its own always has that provider attempted first.** The measurable claims are an exception
count of zero over N dispatches, asserted as a count rather than a byte count (a byte count cannot
distinguish "we stopped throwing" from "the exception got cheaper"), and a handler that only the context's
provider can supply being the one that runs.

**How it is achieved.** `LocalMessageBus.ActivateHandler` activates from the root in exactly three cases,
each a reference comparison: the context carries no provider, it carries the root, or it carries
`MessageContext.SharedEmptyServiceProvider`, the single placeholder instance every context built without a
provider is given. Every other provider is attempted first and the root is the fallback; that is the one
remaining path able to throw. The placeholder is recognised by identity and no provider is asked anything
about itself: what a container answers to `IServiceProviderIsService` is its own business, and one that
answers `false` for `IServiceProvider` can still hold the handler.

**Why it is a guarantee and not a tuning note.** The parameterless `MessageContext` constructor supplies a
shared provider that resolves nothing, so the *default* shape used to attempt a resolution that was expected
to miss, and read the miss off a thrown exception. Measured: **100 dispatches threw exactly 100
`InvalidOperationException`**, costing an exception object, an interpolated message naming the handler type,
and a stack-trace capture **per message** — **1016 B of a 1200 B dispatch**. An exception on a path whose
outcome is known in advance is not error handling; it is control flow, and a framework that charges it to
every message cannot claim a per-dispatch allocation budget.

**Conformance (RED-detecting).** `HandlerActivationThrowsNothingPerMessageShould` — six arms:
- `ThrowNothingWhenTheContextProviderHoldsNoHandlers` — the safety arm, a `FirstChanceException` counter
  over 100 dispatches on the placeholder, which sees a throw even when a filter catches it. **Mutant: stop
  recognising the placeholder** turns it red.
- `StillDispatchCorrectlyWhileThrowingNothing` — the liveness arm. An activation path that refused
  everything would also throw nothing.
- `ActivateFromTheContextProviderWhenItIsTheOneHoldingTheHandler` — non-interference. A **Scoped** handler
  on a container built with scope validation, which makes the root refuse it, and its scoped dependency must
  be the instance the context's scope hands out. **Mutant: always activate from the root** turns it red.
- `ActivateFromAProviderThatSaysServiceProviderIsNotAService` — a hand-written provider that owns the
  handler instance and answers `false` for `IServiceProvider`; the response shows which provider activated
  it. **Mutants: always activate from the root, or divert a provider on its `IServiceProviderIsService`
  answer** turn it red.
- `ThrowNothingWhenARealScopeHoldsTheHandler` — the exception count is also zero on a real scope that holds
  the handler.
- `FallBackToTheRootForAProviderThatCannotBeAsked` — the preserved fallback still resolves.

**The arms use a TRANSIENT handler deliberately, and a behaviour is registered deliberately.** A Singleton
handler is activated once and cached, so it never reaches this path and the arms would pass against the
defect; Transient is also the discovery default. A dispatch with no behaviour reaches the handler slot with a
**null** context, takes the no-context route, and asks no provider anything — the first version of these arms
omitted the behaviour and passed against the live defect for exactly that reason.

**Known gaps.** A hand-written provider on the context that does not hold the handler pays
attempt-and-fall-back on every dispatch: 100 dispatches throw and catch 100 `InvalidOperationException`s.
That is so whether or not the provider implements `IServiceProviderIsService`. Such a provider that
answered `false` for everything used to be sent to the root without an attempt; that saving was given up,
because the same answer comes from a provider that does hold the handler and the two cannot be told apart
by asking. A handler whose dependencies include a scoped service is not
activated from a context provider that is not an `IServiceScope`; it runs in a scope the framework creates,
so the choice described here is not reached for it.

## The lifetime the dispatch path observes is the lifetime the consumer named

**Guarantee, in falsifiable terms: for a handler type `H`, the lifetime of the CONCRETE service descriptor
for `H` — which is the descriptor the dispatch path reads — equals the lifetime the consumer last named for
`H`, independently of the order in which `AddDispatch` and `AddActionHandler` were called. A registration of
`H` made by anyone other than the framework's own assembly scan is never displaced.**

**How it is achieved.** The scan registers each discovered handler as a `ScannedHandlerServiceDescriptor`
(`Delivery/Handlers/ScannedHandlerServiceDescriptor.cs`), a marked subclass, still via `TryAdd`.
`AddTypedHandler` removes a descriptor of that marked type for `H` and then `TryAdd`s the named lifetime, so
a consumer's own registration — type, factory or configured instance — is found by that `TryAdd` and yielded
to exactly as before.

**Why provenance and not explicitness.** Both registrations used `TryAdd`, so whichever ran first won, and
the documented order puts the scan first: the framework's default silently beat the lifetime the consumer
asked for, surviving only on the interface descriptor while the dispatch path reads the concrete one
(`LocalMessageBus.cs` resolves the concrete type). Keying the decision on *whether the caller named a
lifetime* was tried and is wrong — it discards a consumer's configured instance in favour of type
activation, which the conformance arm below pins against. `TryAdd` is the right primitive for a default; the
defect was that our default was indistinguishable from a consumer's registration.

**Conformance (RED-detecting).** `AnExplicitHandlerLifetimeIsHonouredShould` — four arms, asserting the
CONCRETE descriptor, never the interface one (the interface descriptor already reports the requested
lifetime against the defect, so an arm reading it passes either way):
- `HonourAnExplicitLifetimeWhenTheScanRegisteredTheHandlerFirst` — the documented order, and the one that
  used to lose.
- `HonourAnExplicitLifetimeWhenTheHandlerWasRegisteredBeforeTheScan` — the same outcome from the other
  order; order-independence is the contract, since order-dependence was the defect's signature.
- `LeaveAConsumersOwnRegistrationAlone` — non-interference, and what stops the fix overreaching.
- `StillResolveAHandlerTheConsumerNeverNamed` — liveness. A fix that stopped the scan registering would
  satisfy every arm above while breaking discovery.
Plus `TypedHandlerRegistrationShould.HonorAnExistingConcreteRegistrationForDispatch`, which pins the
configured-instance case.

**Known gap — ONE remains.** The singleton fast path decides by resolving the handler twice from the root
and comparing references, so a transient factory returning one shared object is treated as a singleton
regardless of its declared lifetime. It is reachable and it is not closed.

*(A second reader was listed here and is now FIXED, in the section below: the shared-context refusal read
the interface descriptor and therefore could not see a handler shared by its concrete registration. Recorded
as closed rather than deleted, because a gap left in the present tense after its fix is a standing argument
against that fix.)*

## A handler shared across dispatches never also receives the message context

**Guarantee, in falsifiable terms, AND READ ITS SCOPE — it is narrower than it first reads: registration
REFUSES a composition in which one handler instance serves every dispatch AND the message context is written
into that instance per dispatch, FOR THE REGISTRATIONS WHOSE DESCRIPTOR DETERMINES THAT SHARING** — a
`Singleton` or `Scoped` registration of any shape, or a registration supplying a ready-made instance,
non-keyed. Refusal happens when the handler index is built, at host start-up or first use of the
dispatcher, and names the handler type. Only `Transient` gives each dispatch a handler of its own.

**It does NOT hold for every way sharing can be arranged, and the reason is structural rather than a missing
case.** The check is a predicate over `ServiceDescriptor.Lifetime`; the property is over OBJECT IDENTITY AT
RESOLUTION. A descriptor fixes that identity only on the sub-domain above. Outside it:

| arrangement | why the descriptor cannot decide it | status |
|---|---|---|
| `AddScoped<THandler>()`, or a handler helper called with `ServiceLifetime.Scoped` | a scope OUTLIVES a dispatch, so how many dispatches share one is a property of the host, not the registration | **REFUSED, conservatively.** Two dispatches that overlap in one caller-supplied scope read each other's context (reproduced). The refusal also fires for a host in which every dispatch gets a scope of its own, where the instance would not have been shared; that case is loud and has a one-line remedy. |
| `AddTransient<THandler>(_ => shared)` | a factory's return value is its own choice, unknowable without invoking it | **UNREFUSED — reachable leak** |
| `AddSingleton<IActionHandler<T>, THandler>()` | with no concrete self-registration, activation builds a FRESH handler per dispatch — measured at 5 constructions across 2 dispatches | **REFUSED SPURIOUSLY** |

So this guarantee is **UNVERIFIED as a general statement about sharing** and verified only on the stated
sub-domain. Closing it means deciding identity where the answer exists — resolving twice at first dispatch
and comparing references, which is what the singleton fast path already does for its own purposes — rather
than extending the disjunction a fourth time.

**The specification is also narrower than the hazard.** It quantifies over *the context being written in*,
not over *per-message state*. A shared handler that copies its `context` parameter (or, on a host that
registered it, `IMessageContextAccessor`'s current value) into its own field reaches the same bad state and
is deliberately invisible here, because reading per call IS safe — it is the copy that is not. `HandlerLifetimeAnalyzer.CanBePromotedToSingleton` already applies the stronger
predicate (`ReceivesContextPerDispatch(h) || HasInstanceState(h)`) when deciding whether the framework may
SHARE a handler, so the framework refuses to create what it will accept from a consumer.

**Why it is a guarantee and not a nicety.** The context is per-message state. One shared instance holds
whichever dispatch wrote last, so concurrent dispatches read **each other's tenant and correlation id**.
There is no exception, no log line and no failed assertion — the wrong tenant's data simply arrives, which
makes it the silent class rather than the severe-but-loud one.

**How it is achieved.** Two collections feed the refusal, and it needs both because sharing can be arranged
on either descriptor: the walk over handler-INTERFACE descriptors, and `CollectConcretelySharedHandlers`,
which reads the CONCRETE registrations. The concrete pass is what the dispatch path's own resolution makes
necessary, since activation resolves the concrete type.

**Sharing is a property of the LIFETIME, not of how the instance is produced**, and all four of these are
one instance for the container, so all four are refused in combination with context injection:

| registration | why it is shared |
|---|---|
| `AddSingleton<THandler>()` | a singleton self-registration |
| `AddSingleton(instance)` | a ready-made instance |
| `AddSingleton<THandler>(sp => …)` | a singleton factory — **no implementation type at all** |
| `AddSingleton<THandler, TDerived>()` | a singleton whose implementation type differs from its service type |

The last two were missed by a first version of this check that also required the implementation type to BE
the service type. Both are ordinary registration shapes and both were left unrefused, in the direction that
leaks. Keyed registrations are excluded, because the dispatch path resolves the handler type unkeyed.

**What counts as receiving the context.** Implementing `IMessageContextAware`, or declaring any instance
property of type `IMessageContext` that has a setter. The discovery reads the property's `SetMethod` and not
its accessibility, so `{ get; private set; }` declares the handler as context-receiving just as a public
setter does. A handler that wants to RECORD the context without being injected into should expose it
without a setter. A handler that only reads the `context` parameter of `HandleAsync` does not count, and
neither does a constructor dependency on `IMessageContextAccessor` (which resolves only on a host that
registered it) — reading per call is what makes sharing safe.

**Two constraints keep it from over-refusing**, and they are the reason a legitimate deployment still
starts: only handler types already present in the index are considered, so a type the dispatcher never
activates cannot be refused; and registrations the framework's own scan made are skipped, being transient by
construction.

**Conformance (RED-detecting).** `TheSharedContextRefusalSeesTheConcreteRegistrationShould` — four arms, two
safety and two liveness:
- `RefuseAHandlerSharedByItsConcreteRegistration` — `AddSingleton<THandler>()` plus an ordinary
  `AddActionHandler`. RED before the concrete pass existed: the interface descriptor keeps its default
  transient lifetime, so the guard saw nothing while the instance was shared in fact.
- `RefuseAHandlerSharedByItsInterfaceRegistration` — the arrangement already covered, kept so a fix that
  moved the check to the concrete descriptor cannot quietly stop covering it.
- `StartNormallyForAContextAwareHandlerThatIsNotShared` — liveness; transient is the discovery default, so
  this is the ordinary case.
- `StartNormallyForASharedHandlerThatNeverReceivesTheContext` — liveness; sharing is unsafe only in
  combination with receiving the context, and sharing a stateless handler is what promotion exists to do.

**Consumer-visible behaviour change.** A composition that previously started and leaked now refuses at
start-up. That is the intended correction — the alternative is continuing to serve one tenant's context to
another — and the remedy is in the message: register the handler transient, or use the `context`
parameter of `HandleAsync` instead of holding one.

## Consumer obligations specific to upcasting

- **An upcaster must be a pure function of its input.** The pipeline invokes it without holding its registration or cache-population locks; it may run
  on any thread, and a chain may be resolved once and applied many times.
- **An upcaster may register from inside itself.** The pipeline does not refuse registration merely
  because it occurs inside a callback. Invalid metadata, duplicate edges and disposal still reject it. The registration applies to subsequent calls; the traversal already running finishes
  against the edge-set it started with.
- **Register during startup where you can.** Registration is correct at any time, but a registration
  concurrent with dispatch means some in-flight messages resolve against the previous edge-set, which is
  permitted by guarantee 5 and is not an error.

### Where a message is upcast

When message upcasting is registered, the local bus upcasts a versioned event or action to its latest
registered version at the point it chooses the handler, on every dispatch path: in-process, through
middleware, and received from a transport. A host that does not register upcasting pays one field test per
dispatch. Middleware that runs before the bus, the inbox included, sees the message at the version it was
dispatched or received at. Evidence is listed in the transport abstractions guarantee document, under the
inbound pump.

### Known gaps — upcasting

- **Property-based and model-checked verification remain UNVERIFIED for this seam.** Guarantee 5 rests on
  a structural argument and an adversarial review, not on a checked model of the publication protocol,
  and guarantee 6 rests on one mutation-proven arm. The arms that exist sample the input space; they say
  nothing about the whole state space.
- **No arm detects a regression of guarantee 5.** It is enforced by the shape of the code — a static
  helper that cannot reach the field — so re-introducing a second read would require changing that
  signature. A reviewer should treat any change that gives `Traverse` access to the registry, or that
  reads the registry more than once in one operation, as reopening the defect above.
- **Each resolver memo admits only registered endpoint pairs.** Checking only the highest version
  did not bound caller-controlled negative or missing intermediate endpoints. The resolver now keys
  memos by immutable registration-list identity and rejects unregistered endpoints before caching.
  A memo contains at most `V²` pairs for its `V` registered vertices; this is not a fixed byte limit
  or a global bound on concurrently live memos. Invalidation can leave old memos alive until their
  readers finish. `UpgradePathSnapshotShould` tests cache population after arbitrary missing endpoints
  and caller labels, with gated generation and collection tests. The original implementation failed
  these tests, which is what establishes that they detect the defect.
- **Type-associated state is weakly keyed, deliberately, and this is a host-compatibility property
  rather than a memory one.** The derived message-type names hang off a weak-keyed table. A static
  dictionary holding strong references to types would root their assemblies, so a collectible load
  context that registered an upcaster could never unload — which breaks plugin and some serverless
  hosts. Replacing the weak table with a dictionary to speed up lookup would trade a supported
  deployment scenario for a saving on the registration path, which is not a hot path.
- **Performance observations are scoped to their recorded workload and configuration.**
  Allocation reproducibility must be verified rather than assumed. The November 1
  upcasting observations followed a job change and have no matched pre-change run;
  they do not prove a speedup.

## Consumer obligations

- **`AddDispatch()` seats no middleware.** Name what you want. All the built-in middleware remain
  registered, so naming any of them resolves without extra work.
- **Order within a stage is yours.** If two of your middleware must run in a particular order and share a
  stage, add them in that order.
- **Order across stages is not yours.** Declaring a stage is how you influence it.
- **A tenant-reading middleware should implement `IRequiresTenantContext`**, and one that establishes
  tenancy `IEstablishesTenantContext`. That is what makes guarantee 3 cover your middleware rather than
  only ours.
- **The core `AuthorizationMiddleware` authorizes only an authenticated `ClaimsPrincipal`.** It reads the
  principal an authentication step stored in the context and never the `UserId`, `Roles` or `claim:*` items,
  because inbound metadata is copied into the context as items (`AuthorizationMiddlewareIdentitySourceShould`).
  The framework ships no `IAuthorizationService` or `IAuthenticationService`: `UseAuthorization()` or
  `UseAuthentication()` without one registered refuses startup (`UseAuthorizationRequiresServicesShould`).

---

## Known gaps

- **The refusal fires at first resolve, not at host startup.** It runs inside a DI singleton factory, so a misconfiguration surfaces the first time the pipeline is resolved. If that first resolve happens while handling a message rather than during startup, the consumer meets it as a runtime fault on a live message. Forcing the resolve from a hosted service at startup would make it a startup failure; that is not done today.
- **A reader with NO establisher registered anywhere is accepted, deliberately.** This is a permitted
  composition, not an undetected one: the rule sees it and lets it through, because accepting it was a
  considered prior choice and refusing it now would reject compositions that run today. It is the same
  reachable state as the case below — the reader runs, nothing establishes tenant context, and it observes
  no tenant — so read this as a guarantee we do not make, not as a risk that cannot arise. A consumer who
  registers an `IRequiresTenantContext` middleware and no `IEstablishesTenantContext` middleware is
  responsible for that pairing themselves.

  *(Superseded, quoted so a reader who inherited it recognises it: "The rule is evaluated over the FULL
  middleware set, while execution filters by message kind … Whether a reader with no establisher in the
  applicable subsequence should itself be refused is a contract question and is deliberately not decided."
  The per-message-kind half of that gap is now CLOSED — see guarantee 3 — and only the no-establisher-
  anywhere case above remains accepted.)*
- **`IDispatchPipeline` is public and states no contract.** A consumer may implement and register their own, and it will carry none of these guarantees. Nothing detects that, because the published abstraction never promised them.
- **Two implementations of one stable sort** (`DispatchPipeline.cs:52` LINQ, `MiddlewareChainBuilder.cs:144`
  insertion). They agree today. Nothing enforces that they continue to.
- **`DispatchOptions.EnablePipelineSynthesis` controls nothing.** The profile registry registers its
  profiles unconditionally, so the condition it guards is never reached.

---

## Rigor

> Blast radius: **catastrophic**. The discriminator is silence, not severity — a middleware that is
> silently skipped or reordered produces no error, and an authorization middleware that does not run
> looks exactly like one that ran and permitted.

- **R1** — compiler, nullable reference types, analyzers. Met.
- **R2** — this document plus a RED-detecting arm per guarantee. **Met.** Each of the four guarantees has an arm on the path a dispatched message takes, and each is mutant-proven to go RED independently.
- **R3** — property-based tests over registration orders and stage assignments. **UNVERIFIED**; none exist.
- **R4** — a model of the ordering and verification seam. **UNVERIFIED**.

The arms that exist are sampling-class. Do not describe this seam as covered.

## Profile materialization diagnostics

`PipelineBuilder.Build()` reports each Optional entry it cannot materialize with existing Warning
event10024, naming the actual selected profile, middleware type and reason. It emits once per unresolved
entry per Build call, not once per dispatch; registered/resolvable entries remain quiet. Required
entries still refuse construction. This does not auto-register dependencies or change ordering,
activation, middleware membership or scope ownership.

The private diagnostic profile follows `UseProfile` and resets on `Clear`; direct composition uses the
builder Name as fallback. Selecting another profile replaces prior entries; named pipeline configuration
is not automatic endpoint/message routing. `ProfileCriticalityReachabilityShould` distinguishes the
profile name from pipeline Name, missing/registered cases, two actual dispatches, another Build and
Required refusal. These are bounded composition observations, not universal activation-race coverage.

A successful build probe does not certify later factory results. Existing `ScopeResolvedMiddleware`
can still receive a null Optional factory during dispatch and continue, or a null Required one and
refuse. Build diagnostics do not certify that later dynamic boundary. See the
[consumer guide](../../../docs-site/docs/pipeline/profiles.md).

## What a message envelope carries through a CloudEvent

**Where this lives.** The CloudEvents encoding is a separate package, not part of this assembly, and a
consumer who never publishes a CloudEvent carries none of it. The guarantees below are stated here
because the envelope and the message context they are about are this package's, and the attribute names
are an interoperability contract that a reader of this document needs; the types implementing them are
in the CloudEvents package and the transports that offer `UseCloudEvents()` depend on it.

`CloudEventEnvelopeConverter` round-trips correlation id, causation id, tenant id and user id as extension
attributes named with the configured `DispatchExtensionPrefix`, and the trace context as `traceparent`,
unprefixed, as the CloudEvents distributed-tracing extension defines it. A message with no cause writes no
causation attribute. Enforced by `ACloudEventCarriesTheMessageLineageShould` (unit, converter only).

On receive, `CloudEventMiddleware` restores correlation id and causation id into the message context from
either the bare extension name (written by the direct `ToCloudEvent` conversion) or the prefixed one (written
by the envelope converter). It deliberately does not restore tenant or user from the event: a tenant named
by a message is a claim by its sender, and the one place that decides whether to believe it is the receive
pump (`TransportMessageProcessor.TryResolveTenant`), which applies the endpoint's tenant policy and refuses a
message that names a tenant the endpoint does not serve. A second site restoring it would bypass that
policy. Nothing restores a user id from a received event; an id on the wire is not an authentication. Enforced by
`CloudEventMiddlewareShould`.

**Attribute names, and one known deviation.** Attributes this framework owns (correlation, causation, tenant,
user, retry count, message type) are written with the configured `DispatchExtensionPrefix`; that prefixed
spelling is the canonical one. Attributes the CloudEvents specification defines (`traceparent`) are written
exactly as it names them, with no prefix. Readers accept the bare spelling of a framework attribute as well,
because the direct `ToCloudEvent` conversion writes it. With the default prefix, `dispatchcorrelationid` is 21
characters; CloudEvents v1.0.2 says an attribute name SHOULD NOT exceed 20. The CloudEvents SDK accepts it and
every arm here round-trips it, so nothing is refused, but a strict consumer may flag it.

**Across a transport, measured for one and UNVERIFIED for the rest.** On Amazon SQS the whole live receive
path carries both: an envelope's correlation and causation, written by the converter, emitted by the SQS
adapter in binary and in structured mode, decoded by the receiver the SQS registration builds, and restored
by the converter (`CloudEventRoundTripShould.Carry_the_cause_and_correlation_of_a_message_across_Sqs`;
removing the converter's causation write fails both modes). No other transport has this arm, so for Kafka,
RabbitMQ, Azure Service Bus, Google Pub/Sub, SNS, EventBridge and MQTT it is UNVERIFIED. Azure Event Hubs
is publish-only in this framework today: it produces conformant CloudEvents and has no receive path, so
only its publish half is measured (what its adapter and its registered bus emit, the shared AMQP 1.0
decoder reads back with both; same file, removing the causation write fails those arms too). The
adapters also copy a fixed list of identity attributes (correlation, tenant, user) into transport-native
headers; that list does not include causation. `tracestate` is not carried by this converter.

## Owned JSON metadata composition

`SystemTextJsonSerializer.CreateWithMetadata(options)` uses the existing codec under one owned frozen
wire policy. It copies caller options and resolver/converter membership, composes consumer-first
metadata with the generated core envelope fallback, and validates finite promised root metadata
before returning. BCL checks refuse missing/incompatible metadata; no reflection resolver is installed.

**This package composes no CloudEvents metadata, and the change is deliberate.** This chain previously
also composed a source-generated CloudEvents context and probed it for `CloudEvent`, `Uri` and
`Dictionary<string, object>`. A source-generated context roots every type it covers, so the CloudEvents
SDK could not be trimmed out of ANY consumer of this package — including one using the framework only as
an in-process mediator, who also paid the metadata build on first use, which is startup cost an edge
instance pays on every scale-out. The encoding and its metadata now live in the CloudEvents package,
which a consumer installs alongside the transport they publish through.

**The metadata-presence guarantee is RETIRED at runtime and asserted at build time instead**, and the
reason is measured rather than stylistic: the generated context is a process-wide singleton whose
type-info cache is shared, so probing it attaches `object`'s metadata to that context's own options
rather than to the caller's — which `CloudEventMetadataFormatterConformanceShould` asserts against
directly, and which copying the options does not avoid. What replaces it is
`CloudEventEnvelopeMetadataIsPresentShould`, which fails if the envelope context stops being composed
into either CloudEvents serialization path. A consumer therefore finds out at our build rather than at
their first publish, and pays nothing at startup for an encoding they may not use.
Resolver/converter objects remain borrowed, not deep-cloned or disposed. Later changes to the original JsonSerializerOptions scalar values or
membership lists do not replace captured selections; borrowed resolver/converter objects still own
their internal state.

Advanced `Create(context)` keeps that context metadata's effective options; it is not rebound to a fresh
policy. Converter behavior and effective writer formatting, including indent/newline settings, remain
observable. Generic/runtime/buffer paths share the declared policy. Canonical CloudEvents formatting and
persisted `AotJsonEventSerializer` each retain their separate policy contracts.

The former two AOT codecs and four helper registrations are withdrawn. Register the actual codec through
the existing serialization builder or `AddPluggableSerializer`; duplicate IDs refuse. Registry/payload
selection does not implicitly promise direct ISerializer injection. Framing remains serializer-ID byte
plus actual codec bytes, and failures retain the existing SerializationException/inner-error contract.

`AotSerializationRegistrationContractShould` covers registration order/isolation, nested graph/direct
bytes, missing child, caller snapshot, formatting, ID conflict and malformed metadata. The scoped Native
JSON probe retains35 behaviors and adds4 owned-policy/framing checks; this is not whole-framework,
provider or transport Native certification or a new throughput/allocation guarantee. See the
[consumer migration](../../../docs-site/docs/advanced/native-aot.md).

## Scheduled delivery

Scheduled and recurring delivery has its own guarantee document:
[Delivery/Scheduling/ARCHITECTURE.md](Delivery/Scheduling/ARCHITECTURE.md).

### Poison first-attempt evidence and producer metadata

Poison processing uses `context.GetOrCreateProcessingFeature().FirstAttemptTime` for
internal first-attempt evidence. Original string metadata named `FirstAttemptTime`
remains application data and is never parsed as that evidence. Reapplying it on the
same context cannot restart the poison age. Existing programmatic `DateTimeOffset`
values in `Items` initialize the feature only when its timestamp is absent; afterwards
the feature wins. Restore trusted timestamps through the typed feature when carrying
processing state to another context. This local rule does not provide durable
first-attempt retention across independently reconstructed broker deliveries.

### Dispatcher construction and remote connection lifetime

Resolving `IDispatcher` and dispatching only local work do not force the single remote
message-bus factory. `FinalDispatchHandler` captures the sole remote name and retry-policy
choice during construction, then resolves that bus on a matching remote dispatch. Only a
successful bus is cached; an absent bus or a custom-provider resolution fault is not retained
by this optimization. Both ordinary and retry-owned dispatch use the same successful cache.
Named/keyed selection and resource disposal remain the provider's responsibility.

This boundary does not make every DI resolution I/O-free: explicitly resolving a remote bus,
channel or connection can connect, and hosted receivers can connect during startup. Remote
resolution failures surface on actual remote use under the existing dispatch error policy.
The controlled `RabbitMqDispatcherLazinessShould` and
`FinalDispatchHandlerSingleTransportLazinessShould` cases lock the resolution/local/remote
boundary and successful versus absent/faulted resolution behavior; they are not broker or
NativeAOT execution evidence.

### Handler invocation plan, JIT and Native AOT

`HandlerInvokerRegistry` is the single authority for complete invocation records, keyed by handler and
message contract. Generated action, event and document bridges publish compiled adapters; explicit
`RegisterInvoker` overloads support `Task`, `Task<T>`, `ValueTask` and `ValueTask<T>`. Managed and native
execution use these registrations without expression compilation or runtime generic method construction.
Generation covers declared framework interfaces, including accessible record classes and inherited
interfaces; it does not discover arbitrary methods merely because they return one of those task shapes.

A stable cell holds one immutable record: adapter, declared response contract, origin/version and optional
closed typed plan. Registration publishes the whole record. Manual replacement of the same pair and
response contract wins over generated initialization and clears any obsolete typed plan. Equivalent
generated descriptors are no-ops. Conflicting response contracts fail before publication. Distinct generated
contracts sharing a pair are omitted from generated module initialization, even when one method implements
both action and event interfaces. The diagnostic names the pair/contracts so application composition can
register an explicit manual choice. The supported escape composes the chosen closed DI contract too.
Automatic discovery keeps its existing descriptor-selection policy, and preflight validates the surviving
entry against the canonical record. Publishing a different response contract for an existing invocation
pair still fails before precedence. Without an invocation plan, preflight fails before handler effects.

Each dispatch captures one record before handler activation or behaviors and retains it through invocation,
await and result construction. A replacement affects subsequent selections, never half of an invocation
already in progress. No registration lock crosses user callbacks or awaits. Freezing retains cell identity;
internal resets invalidate caches by epoch. Local dispatch uses the selected `HandlerRegistryEntry` key,
including a base/interface event contract. Direct compatibility invokers require exact handler identity and
choose the exact message key or a unique most-specific assignable key; incomparable keys fail before effects.

Result wrapping uses the declared response contract, never the runtime class of the returned value. A
subclass returned for an interface response retains its identity inside that interface's result. Full and
lean factories share null/type validation; null is invalid for a non-nullable value response. No declared
typed response means null is ordinary success and a non-null raw result is preserved as an object result.
Actual `IInvocableHandler` instances retain invocation precedence. An opaque DI factory can use an explicit
closed service-interface bridge without being activated to discover its implementation type.

At ordinary `LocalMessageBus` construction, the actual resolved invoker establishes ownership. Known
framework invokers preflight registry metadata before handler activation. A missing plan is a configuration
error naming its remedy, not evidence that an envelope has no handler. This is a guarantee at first ordinary
framework-bus resolution or explicit preflight, not every `BuildServiceProvider` or host-start call. A mutable
captured service collection cannot certify an existing provider's selected descriptors. Custom invokers are
not activated solely for classification and retain their supported paths. Their provider-scoped adapter
metadata yields to a later canonical registration; generated/manual plans remain authoritative even when a
custom raw invoker is registered.

Every terminal invocation consumes its own `ValueTask` once. The original `TypedDispatchAotProbe` keeps a
throwing raw invoker to detect accidental fallback across typed actions, events and scoped handlers. Its
seven measurement inputs are held identical for the before/after fresh-process comparison; native functional
coverage added for unification lives separately. Verification receipts are under
`artifacts/verification/invoker-unification-20261208/`.

### Typed response mismatch

A typed dispatch (`DispatchAsync<TMessage, TResponse>`) whose produced response is non-null and not a
`TResponse` throws `InvalidOperationException` naming both types, on the direct-local path and on the
middleware pipeline path alike (`ResponseTypeMismatch`, used by `Dispatcher.CastUltraLocalResponse`,
`Dispatcher.ResolveResponseValue` and `LocalMessageBus.CastTypedResponse`). No path reports `Succeeded`
with `default(TResponse)` for a mismatched value. A handler returning `null` yields a `null` `ReturnValue`
even when an explicitly reused context still holds an earlier result. `ResponseTypeMismatchShould` covers each
path with a correctly typed liveness partner.

### Typed dispatch result

`IDispatcher.DispatchAsync` returns a `ValueTask`; a typed dispatch returns the value type
`MessageResult<TResponse>` (`Excalibur.Dispatch.Abstractions/MessageResultOfT.cs`), which carries the response
typed and an optional `IMessageResult<TResponse>` for failure, cache and validation details that is `null` on
the plain success path. A typed dispatch that bypasses the middleware pipeline and completes synchronously
therefore allocates no result object and no task (`Dispatcher.CreateDirectLocalTypedSuccessResult`).
`IMessageContext` has no result property: the response travels only on results. On the pipeline path the
terminal handler returns a result carrying it (`FinalDispatchHandler.CreateTypedResult`), each middleware sees it
on the result its next delegate returns, and the dispatcher converts that result to the struct once, at the end
(`Dispatcher.ConvertResult`); a pipeline result that is already an `IMessageResult<TResponse>` becomes the
struct's details unchanged, so its disposition and validation details survive. An untyped dispatch of an action
with a response returns the response on its result on the direct path too (`SimpleMessageResult.FromResponse`).
A bus reports its outcome on the result its `PublishAsync` returns (`ValueTask<IMessageResult>`); for an action that
result carries the response, and a failed result becomes the dispatch result (`FinalDispatchHandler.SendActionAsync`
and `SuccessOrFailure`; a fan-out to several buses records it as that route's fault). The terminal handler takes the
in-process bus's response straight from `LocalMessageBus.SendAsync` (`ValueTask<object?>`), so the pipeline path
allocates no extra result for it. Nothing carries a response on the context; the only response read from the
context is a caller-staged cache hit (the typed cache-hit feature; see *Reused context and cache hits*).
`HandlerResultReturnValueShould` asserts the contract has no result property, that middleware and the caller see
the same response on the direct and the pipeline path, and that an untyped dispatch returns it on both;
`TypedDispatchPreservesResultDispositionShould` covers the pipeline conversion; the native allocation figure is
printed by `tests/harnesses/TypedDispatchAotProbe --measure-only`.

### Handler slots

The declared result contract constructs a closed `HandlerSlot<TResponse>` without reflected generic method
construction; response-less actions use a command slot. Generated records can carry a
`TypedActionInvoker<TResponse>` that preserves the typed value throughout invocation. A manual record without
a typed plan uses its compiled erased adapter and the same declared result contract. The bus caches the slot
and its stable cell, but captures the cell's current record for each dispatch before activation. The
dispatcher resolves the slot once
per action type (`LocalMessageBus.TryGetDirectLocalSlot`, which offers no slot to a scoped handler or one that
needs a context) and keeps it in the per-type dispatch info; that slot is the only invoker the direct-local path
holds. A dispatch eligible for that path (no middleware applies, no routing decision, a root-resolvable handler
that needs no context, rechecked on every dispatch so a context setter registered later takes effect) runs it: a
typed dispatch through `Dispatcher.DispatchThroughSlot` (the response typed from the handler to
`MessageResult<TResponse>`, no box), a command through `CommandSlot.Invoke`, and an untyped dispatch through
`HandlerSlot.InvokeObject`. `HandlerSlotTableShould` asserts the table holds a slot for a command and a query and
none for an action without a handler, and that each dispatch shape runs; `LateContextSetterDispatchShould` covers
the slot being refused once a setter exists. The slot is the only per-type dispatch entry the bus keeps: it carries
the handler type and the facts every path reads (`HandlerSlot.ExpectsResponse`, and `RequiresContext`, which also
turns true when a context setter is registered later), and the context-carrying action paths
(`LocalMessageBus.TryInvokeDirect`, `TryInvokeDirectNoResponse`) and the ultra-local paths run it with or without
the dispatch context. An event's entry in the same table is its handlers' invokers in delivery order
(`LocalMessageBus.EventSlot`). The table (`LocalMessageBus.GetDispatchSlot`) is built once, on first use, for every
type the registry names; a type it does not name (a derived event with only base-type handlers) gets its slot on
first use. No thread-static shortcut sits in front of it. Documents still resolve their handler per dispatch, and
routing is still a dispatcher path choice rather than a property of the slot.
`TypedDispatchAllocationShould` asserts that a typed query costs no more per dispatch than a command through the
same container and context; with the slot branch removed it fails by the 24 B response box.

### A warmed middleware chain allocates nothing per hop

**Guarantee, in falsifiable terms: once a `ChainExecutor` has bound its continuations for a given terminal
delegate, dispatching through that chain allocates ZERO bytes per hop.** The binding is cached per terminal
in a `ConditionalWeakTable` keyed on the delegate, so a caller that passes a stable terminal reuses the bound
chain; a caller that passes a freshly-created delegate each time legitimately rebinds, and that is a property
of the caller, not of the chain.

**How it is achieved.** `MiddlewareChainBuilder.cs` wraps each hop in `InvokeMiddlewareCaptured` and the
terminal in `InvokeTerminalCaptured`. Both are deliberately **not** `async`: they `try`/`catch` only the
*synchronous* portion of the callee and otherwise return the callee's `ValueTask` unwrapped. An `async`
wrapper would build a state machine on every hop of every dispatch purely to convert a synchronous throw into
a faulted `ValueTask` — a cost the success path pays for the failure path's benefit. Measured on a warmed
three-middleware chain before this shape: **440 B per dispatch, ~110 B per hop.** After: **0.**

**Consumer obligation: none.** The behaviour a consumer can observe is unchanged — see below.

**What is preserved, and why the failure path still allocates.** A synchronous throw anywhere downstream must
still surface as an *already-completed* `ValueTask` in the CANCELED or FAULTED state, because a middleware may
inspect `pending.IsCanceled` / `pending.IsFaulted` on the value it received before returning it.
`FailedAsync` remains `async` for exactly that reason: the async builder maps a thrown
`OperationCanceledException` to CANCELED and anything else to FAULTED, and it preserves the caller's own
exception instance. `ValueTask.FromException` would report a cancellation as faulted, and
`ValueTask.FromCanceled` throws when the token is not actually cancelled — which a bare
`OperationCanceledException` never is.

**Evidence.** `DispatchPipelineContinuationShould.ReuseStableTerminalWithoutAllocatingPerMiddlewareHop`
asserts zero allocated bytes over 1,000 dispatches of a warmed three-middleware chain and RED-detects a
regression directly: it reported 440,000 B against this shape's predecessor.
`ReturnSynchronousDownstreamFailuresAsCompletedValueTasks` covers all four combinations of
throwing-terminal and cancellation and asserts the mid-chain `IsCanceled`/`IsFaulted` states, so a change
that bought the allocation back by dropping the capture would redden it.

### Contract version sources on a host without dynamic code

`ContractVersionCheckMiddleware` reads an event's version from, in order: the version header on the context,
`IVersionedMessage.Version`, `ContractVersionAttribute`, a reader declared with
`ContractVersionCheckOptions.ReadVersionFrom<TMessage>`, and last a reflection lookup for a public property
named `Version` or `ContractVersion` (`ContractVersionCheckMiddleware.ExtractVersionContext`).

**Guarantee.** In a published Native AOT executable, an event whose version comes from the interface, the
attribute or a declared reader, and whose version the registered `IContractVersionService` reports incompatible,
does not reach its handler while `FailOnIncompatibleVersions` is `true`; the same event with a compatible version
does. The first four sources use no reflection over the message type's members.

**Not guaranteed.** The property lookup is a best-effort fallback. A trimmed or Native AOT publish keeps a
message type's property metadata only when something else roots it, so the lookup can find nothing; that is
treated as "no such property" and, with `RequireExplicitVersions` at `false`, the event reaches its handler
unchecked. On a host where `RuntimeFeature.IsDynamicCodeSupported` is `false` the middleware logs a warning with
event id 31304 once per process, the first time an event yields no version and no such property is visible. It
is not repeated per message or per type, so it names only the first type observed.

**Cost per event.** With no reader declared, one null check. With readers declared, one dictionary lookup by the
event's runtime type, made only when the header, the interface and the attribute gave no version. Nothing is
allocated per event; the reader delegate is created once when it is declared.

**Evidence.** `tests/harnesses/ContractVersionAotProbe` builds a real host in a published native executable and
dispatches an unsupported and a supported version through each of the three trim-safe message-borne sources,
asserting refused and handled respectively, then dispatches five unsupported events of two types that rely on
the property convention and asserts exactly one warning. `ContractVersionHostAdmissionShould` runs the same host
configuration on a reflection host, where the property convention is refused and no warning is logged;
`ContractVersionDeclaredReaderShould` fixes the order of the sources.

### Dispatch behaviours

`IDispatchBehavior<TMessage, TResponse>` registrations (`AddDispatchBehavior`, recorded as
`DispatchBehaviorRegistration` descriptors) are composed into the action's closed slot: first registered
outermost, behaviors resolved once per container. Each invocation binds continuations to its captured
invocation record. The closure has a cost; this path no longer promises zero allocation. A short-circuiting
behavior does not start the handler, and each call to `next` starts a fresh invocation using the same record,
rather than reusing an already-created `ValueTask`. The slot's invoker runs the composed chain, so the typed direct-local path runs
the behaviours; on every other path the typed object invoker (`LocalMessageBus.InvokeTypedWithResponse`) routes
through the slot whenever the container has any behaviour, and the bus's direct typed shortcut
(`TryInvokeUltraLocalTyped`) stands aside. A behaviour for an
action with no usable slot makes slot building throw instead of being skipped. A custom invoker can supply
the terminal for an otherwise supported slot when its declared result metadata is prebound. It does not
replace a canonical generated/manual plan or create a second global registry.
**Guarantee: a behaviour registered for an action runs exactly once on every dispatch of that action**, whatever
the handler's lifetime, whether or not a generated invoker exists, whether the dispatch is typed or untyped, and
whether or not it travels a middleware pipeline. The three places that reach an action handler outside the typed
direct-local path (`LocalMessageBus.SendAsync`, the scoped body of `InvokeInScopeAsync`, and the fallback in
`InvokeScopedObjectAsync`) go through the action's slot when behaviours are registered for it.
`ADispatchBehaviourRunsExactlyOnceOnEveryPathShould.RunTheBehaviourOnceAndTheHandlerOnce` enforces it over 24
cases (generated invoker or not, Singleton / Scoped / Transient, typed or untyped, pipeline or none): each asserts
the handler ran once, the behaviour ran once, the response is the handler's, and both were handed the dispatch's
own context. Restoring any one of the three direct handler calls turns 8, 4 and 2 of those cases red respectively.
The upper bound (never twice) is asserted and has no mutation that exercises it.

*This sentence used to read "no path runs the handler without its behaviours". That was false when written: on a
host with any middleware, and for a scoped handler with no generated invoker, the handler was called directly and
the behaviour was skipped without an error; 14 of the 24 cases above failed. It was corrected before dispatch
behaviours appeared in a published package.*

`DispatchBehaviorShould` covers wrapping, order, the untyped path, short-circuit, scoping to the action,
idempotent registration and refusal; the native probe dispatches a typed and an
untyped query through a behaviour without reaching the untyped invoker.

### Pooled context lifetime

**Guarantee.** A root context the dispatcher rents from the pool belongs to one message. When that
message's dispatch returns, the context is reset and handed to the next message. On a host that registered
`IMessageContextAccessor`, a flow that captured it as the ambient context (work a handler started and did
not await) gets no context from any read of the ambient context that **begins after the reset**: the
accessor returns `null`, and a context-free dispatch from that flow starts a new root rather than a child
carrying the next message's tenant, user and correlation. This holds however many dispatches the flow makes
and whatever order they finish in: the dispatcher saves the flow's ambient value before each dispatch and
puts back that same value afterwards, so a dispatch that returns after the instance has been rented again
does not hand the flow the new renter's context.

**What the guarantee does not cover.** Three things, on every host, with or without the accessor:

1. **A read already in progress when the context is reset.** Revoking is not atomic with a reader: a flow
   that obtained the context a moment before the reset and is still copying identity from it can observe the
   next message's values. `HttpContextAccessor` has the same window.
2. **A reference to the context object itself.** The handler's `IMessageContext` parameter, or a context read
   from the accessor and stored in a field, a closure or a local, is the pooled instance. Between its return
   and its next rent it refuses access to its items and features; once it is rented again it **reads and
   writes the next message's context, and nothing detects it**. The ambient holder cannot help, because the
   flow is no longer asking the holder.
3. **An ambient value the application writes itself.** Assigning `IMessageContextAccessor.MessageContext`
   publishes whatever lifetime the assigned instance is in at that moment.

**How.** `MessageContextHolder` does not store a recycled context itself. It stores an
`AmbientMessageContextSlot` that stands for one lifetime of the instance (`MessageContext.AmbientValue`),
and `MessageContext.Reset` revokes it before clearing any field. The dispatcher's save and restore
(`Dispatcher.PushAmbientContext` / `PopAmbientContext`, and the same pair in `BackgroundExecutionMiddleware`)
go through `MessageContextHolder.Publish` and `Restore`, which carry the stored value itself, slot included,
and never a context that would have to be turned back into a slot. A context is recycled from the first
time it is reset; the framework's pools reset each instance when they create it, so every lifetime of a
pooled instance is covered. A context that is never reset (one you construct and pass yourself, or a child)
is stored directly.

**Cost, accepted deliberately.** One 24-byte slot per message on a path that publishes a pooled context,
which is every pooled dispatch on a host that registered `IMessageContextAccessor`; nothing on a host
that did not, where no context is published and the slot is never created; nothing for a context that is
never reset. Measured with
`MediatRLocalHotPathBenchmarks` (in-process, `MemoryDiagnoser`), allocated per operation before and after
the slot:

| Path | Before | After |
|---|---|---|
| command | 96 B | 120 B |
| query | 152 B | 176 B |
| typed query | 96 B | 120 B |
| context-less command | 96 B | 120 B |
| context-less query | 96 B | 120 B |

Mean times did not move outside the run-to-run noise of the two runs.

**Why no cheaper design exists.** A stale flow and the current one read the same async-local value, so the
value itself must differ between two lifetimes of one reused instance; the async-local holds exactly one
object, so that object has to be new each lifetime. The alternatives fail: a value-type wrapper (context
plus generation) is boxed into the execution context's value map, costing the same allocation; a slot taken
from a pool would be handed to a later lifetime while an old flow still holds it, which is the original
leak; a fixed ring of slots per instance only detects reuse within the ring's length. A silent
cross-tenant dispatch outranks 24 bytes, and ASP.NET Core's `HttpContextAccessor` pays the same allocation
per request for the same reason.

**Evidence.** Two test types, both through `AddDispatch()` and both forcing every step with a gate.

- `PooledContextReuseShould`: handler A (tenant `acme`) starts work and returns, B (tenant `globex`) rents
  the same instance (asserted), and the leftover work dispatches a child. The child's handler must have run
  and must not have seen `globex`. Its liveness partner requires a nested dispatch inside a live handler to
  remain a child carrying `acme`. **Mutant: drop the revoke in `Reset`** turns the safety arm red.
- `AFlowThatOutlivedItsMessageShould`: the leftover work dispatches **twice**. Its first dispatch starts
  while A is alive and is still inside its handler when A returns and B rents the same instance (asserted)
  and is held in its own handler; the first dispatch then returns, and the second must run with no tenant.
  The arm runs once on the default pool and once on a registered `MessageContextPoolAdapter`. Its liveness
  partner requires that, inside a live handler, the ambient context after one nested dispatch is the parent
  again and the next nested dispatch is the parent's child. **Mutants: restore the ambient value by writing
  the saved context back through `MessageContextHolder.Current`** turns both safety cases red (the second
  dispatch runs as `globex`); **restore nothing** turns the liveness arm red; **drop the reset in
  `MessageContextPoolAdapter`'s pooled-object policy `Create`** turns the adapter case red.

**Consumer obligation.** Work a handler starts and does not await runs without the handler's context, and
must not keep the handler's context object. Before the handler returns, either capture what the work needs
(tenant, correlation) into locals, or create a child with `context.CreateChildContext()` and give the work
that child. A child is not pooled and is never handed to another message. Creating the child later, from a
context reference the work kept, is the case in item 2 above: by then the reference may be another message's
context.

**Known gaps.** A custom `IMessageContextPool` that recycles its own `MessageContext` subclass is covered
only from the first time it resets an instance; one that hands out an instance before ever resetting it
leaves that first lifetime unprotected. The check that ignores a second return of the same instance reads
and then sets an unsynchronised flag, so two returns of one instance racing on two threads can both be
accepted; a single owner returning twice is refused.

### Reused context and cache hits

A result left on a context by an earlier dispatch never stops the next dispatch's handler from running, on
the direct and the pipeline path alike. The terminal handler skips the handler only when the context carries
the typed cache-hit feature (`context.SetCacheHit(response)`, `Features/CacheHitFeature.cs` in the
abstractions, read through `Delivery/StagedCacheHit.cs`) with a non-null staged response
(`FinalDispatchHandler.IsServedFromCache`, the same test `LocalMessageBus.SendAsync` applies); the feature alone
also sets the `ServedFromCache` disposition. No string item stages a cache hit. The in-box caching middleware does
not use the feature: on a hit it returns the cached result without calling the rest of the pipeline.
`ReusedContextDispatchShould` dispatches twice over one context on both paths, with a staged cache hit as the
liveness partner and the retired `Dispatch:Result`/`Dispatch:CacheHit` string items as an arm that must not
short-circuit the handler; `CachingReusedContextShould` covers a genuine hit through `UseCaching()`.

### Handlers registered as instances or factories

A handler registered as an instance (`AddSingleton<IActionHandler<M>>(instance)`, or the same for
`IEventHandler<E>`) is the object dispatch invokes: the descriptor walk records it
(`HandlerRegistry.RegisterService`) and `LocalMessageBus.BuildNoContextResolver` / `BuildContextResolver`
return it. An instance is one object shared by every dispatch, so an instance that receives the context per
dispatch is refused when the index is built (see the next section). An action handler
registered by a factory is indexed under its service interface and resolved through
`GetRequiredService(serviceType)`, so the factory and its lifetime run; it is kept on the context-carrying
paths (`HandlerActivator.RequiresContextInjection` is true for an interface) because its concrete type is
unknown until resolved. Two instances of one handler type for the same event are refused when the index is built; an event-handler factory stays refused. No reflection is added: resolution is a dictionary lookup at
resolver build and a non-generic `GetRequiredService`. `RegisteredHandlerInstanceDispatchShould` covers the
action instance (with and without a competing concrete registration), the action factory, event instances, the
refusal, and a type registration as the liveness arm.

### Handler lifetime: what may be shared between dispatches

A handler gets the lifetime it was registered with. Dispatch changes it only when the consumer opts in with
`PerformanceOptions.AutoPromoteStatelessHandlersToSingleton`, which is `false` by default.

- **Opted in, a `Transient` handler may be shared only when it provably holds no per-message state.** The
  descriptor rewrite (`HandlerLifetimeAnalyzer.CanBePromotedToSingleton`) requires that the handler does not
  receive the context per dispatch, that every constructor dependency is registered `Singleton` (a dependency
  registered more than once is read at its shortest-lived registration), and that every instance field in the
  whole class hierarchy is `readonly` and typed as an immutable scalar, `string`, or a service registered
  `Singleton` (`HasInstanceState`). The runtime substitution in `LocalMessageBus` additionally requires that
  `HandlerScopeResolver.MayPromoteToSharedInstance` agrees, which refuses any handler with a base class other
  than `object`, because the field probe on that path reads the handler type alone.
- **Which publish modes the proof is valid in.** The proof reads field metadata, so it is valid exactly where
  that metadata is complete for every field that can carry state. *Just-in-time and untrimmed:* all metadata
  is present. *Trimmed, not ahead-of-time compiled:* valid. The IL trimmer removes a field only when no
  instruction reads or writes it, and a field nothing reads or writes cannot hold per-message state; a field
  the handler uses keeps its definition, its `readonly` flag and its type, which are the three things the
  proof reads. *Native AOT:* not valid, and neither path shares anything there. Reflection metadata is kept
  separately from compiled code, so a field the handler uses can still be absent from what reflection
  reports, and the proof is not attempted (`RuntimeFeature.IsDynamicCodeSupported` is tested in
  `HandlerLifetimeAnalyzer.PromoteEligibleHandlers` and `HandlerScopeResolver.MayPromoteToSharedInstance`).
- **A handler that receives the context per dispatch is never shared.** A handler implementing
  `IMessageContextAware`, or with a settable `IMessageContext` property or a generated context setter
  (`HandlerActivator.ReceivesContextPerDispatch`), holds the context as state. Registered `Singleton` or as an
  instance, the composition is refused when the handler index is first built
  (`DispatchServiceCollectionExtensions.RefuseSharedContextReceivingHandlers`), which happens at host start or on
  the first dispatch, whichever comes first. A handler that only reads the `context` parameter of
  `HandleAsync` holds nothing and may be `Singleton`.

Evidence: `PromotionNeverSharesPerMessageStateShould` runs two concurrent dispatches held at a rendezvous on a
base-class auto-property and on a `readonly List<T>`, through both promotion paths, opted in and by default,
with a stateless handler as the liveness arm; `HandlerLifetimeAnalyzerShould` covers each refusal rule and a
handler holding singleton dependencies in readonly fields as the liveness arm;
`SingletonContextAwareHandlerShould` covers the refusal, the `Transient` registration as its liveness arm, and
the accessor-based `Singleton` that must still be admitted. For the trimmed publish mode,
`tests/harnesses/HandlerPromotionTrimProbe` is published trimmed and not ahead-of-time compiled and then run:
handlers holding a mutable field, an auto-property, a `readonly List<T>` and a base-class property each keep
one instance per dispatch through both promotion paths, each reports its field to reflection, and a
stateless handler is shared. The probe names no handler type in a field lookup, so it roots nothing, and it
refuses to report from an untrimmed run. Making either field probe report no state turns seven of its ten
arms red.

Known gap: a context-receiving handler registered through a factory (`AddSingleton<IActionHandler<M>>(sp =>
...)`) names no type at registration, so the refusal cannot see it.

### Which handlers receive an event

An event is delivered to every registered event handler whose event type the published runtime type is
assignable to: handlers for the type itself, its base classes and its interfaces
(`LocalMessageBus.ResolveEventHandlers`). Handlers for more-derived event types precede handlers for their
supertypes; at equal depth a base class precedes an interface and ties are broken by the type's full name, so
the order does not depend on how the registry enumerates. Handlers for one event type keep registration order,
and that is the order the fan-out below runs them in. A handler for a derived type never receives its base type. The set is resolved
once per event type (eagerly for every type a handler names, on first publish otherwise) and cached, so a
publish costs one dictionary lookup. `PolymorphicEventDispatchShould` covers base-class and interface delivery,
the ordering, and the two liveness arms (no base event reaches a derived handler; an unrelated event reaches
only its own handler) on the direct and the pipeline path.

### Event fan-out over a shared scope

The in-process handlers of one event share the dispatch's service scope (the context's `RequestServices`,
or the one scope `LocalMessageBus.PublishInScopeAsync` opens for the event). By default
`LocalMessageBus.PublishSequentiallyAsync` runs them one after another in registration order, so no two
handlers of one event execute at the same time and a scoped service they share is never used concurrently.
`DispatchFeatureOptions.RunEventHandlersConcurrently = true` restores the concurrent fan-out (every handler
started before any is awaited), and the consumer then owns the thread safety of the shared scoped
services. Both modes run every handler regardless of earlier faults, rethrow a single fault as itself and
several as an `AggregateException` (`ThrowFaults`). `EventFanOutScopedServiceShould` covers no overlap by
default, real overlap when opted in, and fault independence when sequential.
