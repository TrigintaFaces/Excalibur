# Formal models (R4)

These are TLA+ models of seams whose blast radius is **catastrophic** — where a defect silently loses,
duplicates or cross-tenant-leaks consumer data and the consumer cannot detect it from outside.

A test samples the input space. A model check searches the whole modelled state space and either
establishes the property or returns a concrete trace that violates it. They are different classes of
guarantee, not two strengths of the same one, which is why the ladder has a rung for each.

## Run them

```bash
bash spec/tla/check-models.sh
```

```
exit 0   PASS     every arm gave the answer it must give
exit 1   FAIL     an arm gave the wrong answer -- a model regressed, or stopped being able to fail
exit 2   REFUSE   no toolchain, so NOTHING was measured. This is not a pass.
```

**Read the output, not just the exit code.** A PASS means each arm answered as required. It does **not**
mean a model is *adequate*, and no exit code can carry that judgement — the harness prints what its
current arms are and are not worth.

## Install the toolchain

Not a system install: a **pinned portable JDK**, so the version is reproducible, nothing on the machine's
`PATH` decides the result, and removing it is deleting one directory. No administrator rights needed.

```bash
mkdir -p ~/tools/tla && cd ~/tools/tla

# Temurin JRE 21 LTS
curl -L -o jre.zip \
  "https://api.adoptium.net/v3/binary/latest/21/ga/windows/x64/jre/hotspot/normal/eclipse"
unzip -q jre.zip

# TLA+ tools v1.8.0
curl -L -o tla2tools.jar \
  "https://github.com/tlaplus/tlaplus/releases/download/v1.8.0/tla2tools.jar"

# RECORD PROVENANCE -- print it and compare against the log below
sha1sum tla2tools.jar
```

**THE PINNED HASH CANNOT BE OBTAINED ANY MORE, AND THAT IS THE FINDING.** This section used to say the
hash "must print exactly `2b8c20402dc740fed5b03f9d39f652e85d70b17c`", warning that the asset "has been
replaced upstream at least once". Measured 2026-10-01: it has been replaced **again**, and the URL now
serves different bytes. So the documented install is not reproducible and a fresh machine cannot satisfy
the pin. The warning was right; the remedy of pinning one hash was not enough.

**The `v1.8.0` tag is a ROLLING BUILD, not a release.** TLC prints its own build id, and that is the
number that identifies the artifact:

| observed | sha1 of tla2tools.jar | TLC build id |
|---|---|---|
| when this file was written | `2b8c20402dc740fed5b03f9d39f652e85d70b17c` | `2026.09.25.163503` |
| 2026-10-01 | `e30c956628cf22ffafd00639ff761742c7da0655` | `2026.10.01.024053` |

Six days apart, same tag, different software. **Do not treat a hash mismatch here as evidence of tampering** --
it is the expected consequence of a mutable asset. Record what you got; never silently accept it.

### So what establishes that the checker is trustworthy?

**The harness does, behaviourally, and this is why its control arms matter more than the hash.** A wrong,
broken or substituted TLC cannot satisfy five known-answer arms, four of which MUST report a violation:
`_SelfTest` must violate `NeverThree`, and three of the four event-store arms must violate `InvariantJ` or
`InvUnique`. A checker that silently answers "no error" to everything fails four arms immediately.

That is **behavioural provenance, not byte provenance**, and the two are not interchangeable: behavioural
evidence cannot detect a checker that is correct on these five problems and wrong elsewhere. State which
one you have when you cite a result. As of 2026-10-01 we have behavioural, and not byte.

**The durable fix is to stop depending on a mutable asset** -- vendor the jar in an internal artifact store,
or build it from a pinned source commit. Both are decisions with a cost (a 4.5 MB binary, and `eng/**` is
world-visible), so neither is taken here unilaterally. Tracked separately.

`check-models.sh` discovers the toolchain under `~/tools/tla`; override with `TLA_JAVA` and `TLA_JAR`.

**Verified actually running, 2026-10-01:** TLC2 `2026.10.01.024053` on **Microsoft Build of OpenJDK**
`21.0.12.1+1-LTS`, PASS with 5 arms and 4 must-fails. Note the JDK is Microsoft's build, not the Temurin
JRE this file installs above -- same OpenJDK version, different vendor. It is recorded rather than hidden;
TLC is pure Java and all five arms agreed, but it is a deviation from the documented install.

*(Superseded: "Verified working: TLC2 `2026.09.25.163503`, Temurin `21.0.12.1+1`." That build id is no
longer downloadable from the URL above.)*

## Not wired to CI, on purpose

CI has no Java runtime. Wiring this there would advertise a check that cannot run, which is the exact
defect most of this repository's tooling exists to hunt. It is a manual / pre-alpha instrument. **If Java
is added to CI, wire it in the same commit that adds it.**

## What is here

| file | what it is |
|---|---|
| `EventStoreGlobalPosition.tla` | Invariant J — committed global positions form a contiguous prefix — under four combinations of two independent allocation mechanisms |
| `WorkflowDriver.tla` | the durable workflow driver: episodes over a CAS journal, the instance index (lease, fencing token, WakeSeq), timers, signals, retries, terminate, continue-as-new, orphans. Safety per body, ten refuted designs, a lease-deleted must-pass, liveness L-W/L-S/L-C, and an executor-count diameter probe |
| `ProjectionRebuildFence.tla` | the in-place projection rebuild: fenced clear, page writes and completion against a superseded holder still running. The supported arm presents the progress member's epoch (the token its creator cleared with) at the clear, every page write and completion, and a resumer refused by the fence releases that member and restarts once. Four refuted designs (writes unfenced, writes fenced by the writer's own lease token, completion by release-by-binding alone, clear unfenced), a liveness pair (a rebuild started after the stalls stop completes; without recovery it does not), and a rebuild-count diameter probe |
| `DispatchContextByReference.tla` | how code acting for one dispatch reads per-message state through a reference to the context itself, how a dispatch it issues gets its parent, and what stops two dispatches running on one context: a pooled context, a disposed check for the returned-and-not-rented window, an in-use refusal, and an opt-in ambient accessor. **Design-time: no handler signature had changed when it was written. Second draft, re-reviewed: the first was reviewed adversarially (do not cite as drafted); the re-review found this draft's body sound and required the header to state three further conditions, which it now does. Citable only for the narrow statement in its header, with every condition listed there. It does not discharge R4.** |
| `DispatchContextFlow.tla` | how code acting for one dispatch reads per-message state and how a dispatch it issues gets its parent, when the context reaches a handler as an epoch-checked handle, contexts are pooled, and the ambient accessor is opt-in. **Design-time: the handler contract it constrains had not changed when it was written. WITHDRAWN DESIGN, 2026-11-27: this module models the epoch-checked handle, which was withdrawn after three drafts failed review. Do not cite it for the handler contract; no model of the replacement (context passed by reference) exists yet. Kept as a record. Third draft: the first was vacuous, and the second's claimed arms held with the epoch check, bump and revocation removed, so they never checked that a late handle check is refused. This draft adds `InvLateCheckRefused`, `InvEndedAmbientNull` and `InvNoWrongParent`, each with a mutant arm that reddens it. Four review findings are NOT fixed and are listed in the module's LIMITS (handle-issued child is claimed for awaited issuers only; the epoch bump point is not a constant; a caller-owned reused context cannot be expressed). It does not discharge R4.** |
| `_SelfTest.tla` | not a model of anything. It exists to be violated, proving the TLC invocation can report a violation at all |
| `check-models.sh` | runs every arm, checks each answer, and measures whether the shipped arm exercises concurrency |

## Writing a model here

**Four things, and the last two are the ones that get skipped.**

1. **A `SCOPE` comment naming what is modelled, what is abstracted away, and which implementation seam
   (`file:line`) the model claims to correspond to.** A proof is valid only inside what you modelled.
   Ariane 5's code was correct against a specification written for the previous trajectory.

2. **Arms that MUST fail, wired into the harness.** An invariant implied by the model's own type
   constraints discharges nothing. Prefer arms that fail for *different reasons* — if two mutations
   redden the same arm, that arm is doing two jobs and either regression masks the other.

3. **One variable per arm.** A single constant that switches two mechanisms at once means no arm isolates
   either, and the counterexample you get may be evidence about a mechanism other than the one your design
   document argues for. That happened here: the first version of `EventStoreGlobalPosition` folded
   serialisation and rollback into one flag, and its SCOPE block claimed evidence the model did not
   produce.

4. **Check the diameter against the process count.** If the diameter does not move when you add processes,
   the extra states are name permutations and **the model is not exercising concurrency between them** —
   whatever the state count says. The harness measures this and prints it.

## An AI-written model is a DRAFT

The checker has the final word. Published benchmarks put LLM TLA+ generation near 8.6% semantic
correctness, so an unchecked generated specification transfers risk into production wearing the costume of
rigor. Every model here must be checked, every arm's expected answer pinned in the harness, and every
model reviewed by someone who did not write it.

**That review is not a formality.** The first model in this directory passed its checker, passed its
non-vacuity arm, and was still rejected on review: its reachable state space turned out to be exactly what
its invariants enumerate.

## Explicit field ownership

`ComplianceErasureOwner.tla` and its configuration model two tenants sharing a subject, retained
and unretained handles, staged destruction, separate ledger recording, a crash and key re-creation.
The read is chosen nondeterministically across ownership, retention and generation combinations.
Reads have no shared writes in this abstraction; parallel caches and provider effects are excluded.

Require the shipped configuration to pass. Three separate controls must fail with the named invariant:
tenant-blind handles (`InvOtherOwner`), no expected-owner guard (`InvReadOwner`), and a generation-only
ledger (`InvNoFalseTombstone`). A nonzero tool exit alone does not establish a counterexample.
Inspect state coverage for live/rejected reads, retained data, crash after destruction and an old
envelope read after key re-creation. This safety slice does not establish durable recovery, legacy
deployment ordering, provider implementation refinement or the complete compliance rigor rung.

For `check-models.sh`, an optional `TLA_RUN_ARTIFACTS` must name an existing directory. Each TLC
invocation retains its own unique state directory there; otherwise the runner uses the temporary
directory. Failed diameter probes fail verification and report unavailable evidence.

## Cooperative asynchronous projection processing

[`cooperative-projection/README.md`](cooperative-projection/README.md) documents the nine-arm
historical page/visibility checker. `check-models.sh` now invokes it with the same discovered Java and
TLC toolchain as the other models. Python must also be available (`TLA_PYTHON` overrides the command).
Each arm has a 1,800-second default timeout and a 4,096 MiB Java heap;
`TLA_COOPERATIVE_TIMEOUT` and `TLA_COOPERATIVE_HEAP_MB` override those resource limits. Timeout,
exhausted heap or an unavailable checker returns **REFUSE (2)**, never PASS. An observed unexpected
invariant or temporal violation remains FAIL (1), even if that arm later times out or exhausts memory.
Evidence is retained under `TLA_RUN_ARTIFACTS` or the temporary directory.

The manifest binder in this model is historical and its production correspondence is withdrawn.
Passing these arms does not validate current roster admission; current lifetime checks remain separate
in the same canonical runner. The independent Python command remains available for focused diagnosis,
but release verification uses the canonical runner so this model cannot silently be omitted.

This model was checked before restructuring production coordination. It supports replacing ambient
projection leadership and the proposed checkpoint leadership-token fence with immutable subscription
binding, mandatory positioned writes, per-page checkpoint CAS and a FIFO local gate. It does not prove
external side effects exactly once, unbounded liveness, erasure/rebuild interleavings, or provider-code
refinement. It therefore does not by itself discharge the complete R4 rigor rung.

Resource settings do not change model bounds or invariants.

## What W1's atomicity still owes, and exactly where the current model grants it

Added 2026-12-10, after establishing that W1's atomicity clause has **no rung at all** — no type
expresses it, no arm can detect its violation, and both outbox models abstract concurrency away in
their own words. The rung assignment and that reasoning are recorded in
`eng/governance/rigor-ladder.yaml` on the outbox seam. This note is the design step that precedes the
model, placed here because this is where a modeller looks.

### The grant, at the line

`OutboxAppendStageReconcile.tla`'s `Stage(d)` writes the message row and its receipt in **one action**:

```tla
Stage(d) ==
    IF receipts # {}
        THEN UNCHANGED <<staged, receipts>>
        ELSE IF d > clock /\ floor < d
            THEN /\ staged'   = staged   \cup {d}
                 /\ receipts' = receipts \cup {d}
            ELSE UNCHANGED <<staged, receipts>>
```

TLA+ actions are atomic by construction, so this **assumes** the row and the receipt land together.
That is precisely the property a real provider has to achieve — with a conditional write, a key-range
lock, or an optimistic retry — and the model never represents the mechanism. The scope statement is
honest about it (`no concurrent savers`), so the model is sound within its scope; what follows is what a
model would need in order to carry the clause rather than assume it.

### Why no test can substitute, which is what makes this R4 and not R3

Established by an adversarial review and confirmed at the code:

- Removing the serialization changes only **which refusing outcome a loser is told** — `Conflict` vs
  `Unknown` vs `AlreadyStaged` — and the contract leaves that mapping unassigned, so a conformance kit
  must not assert it.
- The property a kit *can* assert, row cardinality, is enforced by **primary keys outside the
  preparation seam** (`001_CreateOutboxSchema.sql:55` and `:459`; zero primary keys in the preparation
  file). So the arm measures the schema, not the serialization.
- Measured: two independent removals of mutual exclusion — an in-memory `lock (new object())`, and
  `UPDLOCK, HOLDLOCK` replaced with `READUNCOMMITTED` against a live container — both left the
  concurrency arm green at 9/9.
- Falsifying atomicity requires observing a **partial state**, and the contract's surface closes both
  routes: there is no read point inside the window, and `receipt(K)` is not on `IOutboxStore` at all, so
  the only probe is staging again and reading the outcome — the one value the kit may not assert.

### What a model carrying the clause needs

1. **Split the action.** `StageInsertRow` and `StageInsertReceipt` as separate actions with a real
   interleaving point between them. One atomic action cannot express the hazard.
2. **Model the exclusion mechanism as state**, not as a constant. A `holder` variable, or a lock set,
   that an action must acquire before either step and release after — so exclusion is **derived from
   modelled state** rather than granted by action atomicity.
3. **Two or more concurrent stagers that genuinely interleave.** The present model has a repository and
   a sweeper, and they are phase-sequenced (`phase = "appended"` gates the repository step), so they
   never race. Phase sequencing is the second grant, and it is easy to miss because it looks like
   ordinary control flow rather than an assumption.
4. **A reach control proving the interleaving is reachable.** A model whose hazard is unreachable
   reports success for the same reason a vacuous arm does. The existing suite already has the shape for
   this — `_SelfTest.tla` with a deliberately violated invariant, and a `NeverStaged` reach control in
   the outbox model — so copy it rather than inventing one.
5. **An adequacy probe.** `EventStoreGlobalPosition.tla` prints its diameter at one and three writers
   and reports `UNCHANGED`, which is how the grant in *that* model was found. A model claiming to
   exercise concurrency should report something that changes when a writer is added; if the diameter is
   flat, the writers are behaving as one.

### A trap specific to this clause

`InvNoDuplicate == Cardinality(staged) <= 1` **reads** like W1's at-most-one and is not. With no
concurrent savers in scope it guards the **crash-and-retry** duplicate — a different hazard, correctly
modelled, that happens to have the same invariant text. Do not reuse that invariant name for the
exclusion property; a reader who sees it satisfied will conclude the clause is covered.

### What this note does not do

It does not discharge anything, and no rung changes because it exists. An unchecked model is refused at
review, including one generated from this note — published benchmarks put LLM TLA+ generation near 8.6%
semantic correctness, so the checker has the final word and the synthesis-check-repair loop is the method
rather than the generator's accuracy. Run `check-models.sh` and read what it prints.
