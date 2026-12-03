---
title: Conformance kits gained arms, and your suite must wire them
sidebar_label: Conformance kits gained arms
description: Shipped conformance kits gained new arms. Wire the completeness guard and expose the required checks in your test suite.
---

# Conformance kits gained arms, and your suite must wire them

The following shipped conformance kits gained arms in this release:

| Kit | Arms added |
| --- | --- |
| `SagaStoreConformanceTestKit` | 1 |
| `PositionedProjectionStoreConformanceTestKit` | 3 |
| `KeyManagementProviderConformanceTestKit` | 8 |
| `ErasureStoreConformanceTestKit` | 6 |

**This does not look like an API change and it is one.** No signature you call has changed, nothing you
wrote stopped compiling, and the packages you reference are the same ones. What changed is the set of
checks a kit expects your suite to expose — so the effect lands in *your* test project, on the next run
after the upgrade.

If you do not derive from a listed kit, these completeness-guard changes do not apply to you.

## Which of the two populations you are in

Every kit inherits `ConformanceTestKit.ConformanceSuite_ShouldWireEveryArm()`. It reflects over the arms
the kit declares and over the members *your* suite declares, and fails when an arm has no member exposing
it. Whether you wired that guard decides what you see now.

### If you wired the completeness guard, your suite fails — and that is the good case

The guard throws, naming the count and every missing member:

```text
MySagaStoreTests does not expose 1 of the 19 arms in this kit to its test runner, so they never
execute and cannot fail. Declare a member per arm — a wrapper that calls it, or an override — and
attribute it for your runner; mark it skipped there if you have a known gap, so the gap stays
visible. Unwired: ProcessedEventIds_SurviveTheRoundTrip_SoAReplayIsStillRecognised
```

The arm total in that message is the kit's, so the number you see depends on which kit you derive from
and is not quoted here as a fixed value. Add the members named under *Unwired* and the guard passes.

### If you did not wire it, nothing fails — and that is the case to worry about

An arm your suite does not expose is not run by your test runner. It does not fail, it does not error,
and it does not appear as a skip. **Your suite reports green over a check that never executed.** That is
the same shape as the defect these arms were added to catch, one level up: the arm cannot fail because it
was never reached.

So if you derive from a conformance kit and your suite passed this upgrade without changing, you have not
avoided the work — you have not been told about it. Wire the guard:

```csharp
[Fact]
public Task ConformanceSuite_ShouldWireEveryArm_Test() => ConformanceSuite_ShouldWireEveryArm();
```

Then act on what it reports. We recommend this on every derived suite, permanently: it is what makes a
future kit addition visible to you at upgrade time rather than silently absent.

## What to add

The guard matches a member whose name is **exactly** the arm's name, or the arm's name followed by an
underscore and a suffix. A name that merely *contains* the arm's name does not satisfy it — one arm's
wrapper must not be able to satisfy a shorter arm whose name is a prefix of it, because the shorter arm
would then never run while the guard reported green.

So `Refuse_a_row_that_carries_no_position` is satisfied by a member called
`Refuse_a_row_that_carries_no_position` or `Refuse_a_row_that_carries_no_position_Test`, and not by
`Verify_Refuse_a_row_that_carries_no_position`.

### `SagaStoreConformanceTestKit`

```csharp
[Fact]
public Task ProcessedEventIds_SurviveTheRoundTrip_SoAReplayIsStillRecognised_Test() =>
    ProcessedEventIds_SurviveTheRoundTrip_SoAReplayIsStillRecognised();
```

This arm saves a saga and loads it back through your real store, and requires that the set of processed
event ids survives the round trip. It cannot be established by reading your store's code or by
exercising an object that was never serialized: a serializer that does not populate a get-only
collection on deserialize returns an **empty set without failing**, and a store in that state
recognises no replay at all — every redelivery runs the step again.

### `PositionedProjectionStoreConformanceTestKit`

```csharp
[Fact]
public Task Refuse_a_row_that_carries_no_position_Test() =>
    Refuse_a_row_that_carries_no_position();

[Fact]
public Task Rebuild_repairs_a_row_that_carries_no_position_Test() =>
    Rebuild_repairs_a_row_that_carries_no_position();

[Fact]
public Task Report_requires_rebuild_for_a_refold_against_an_unnumbered_row_Test() =>
    Report_requires_rebuild_for_a_refold_against_an_unnumbered_row();
```

- **`Refuse_a_row_that_carries_no_position`** — a row carrying no position number must be **refused**,
  never adopted. A caller that read no position knows nothing about which prefix the stored state
  already covers, so folding onto it and stamping this batch's position produces a row that reads as
  authoritative and is not.
- **`Rebuild_repairs_a_row_that_carries_no_position`** — the refusal must have an exit.
  `RebuildAtPositionAsync` writes state and position together with no expectation to satisfy, for a
  caller that folded the whole stream from an empty seed and can therefore number the row. **This arm is
  what makes the refusal above legitimate:** without it, a store that refuses *every* write satisfies the
  safety arm, which is the cheapest way never to double-apply and the most expensive way to be wrong.
- **`Report_requires_rebuild_for_a_refold_against_an_unnumbered_row`** — a re-fold against a row holding a
  complete fold with no number must report `ProjectionRefoldOutcome.RequiresRebuild`, which is terminal,
  rather than a superseded result. Superseded tells the caller to re-read and retry, and nothing about a
  numberless row changes on its own, so the caller loops forever.

:::note These three arms are annotated for trimming and AOT
Each carries `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`, because projection serialization is
reflective and the kit does not choose your store's serializer. If your test project is analyzed for trim
or AOT warnings, propagate the annotation onto your wrapper — or suppress it there — rather than removing
it from the call.
:::

### `KeyManagementProviderConformanceTestKit`

```csharp
[Fact]
public Task CreateKeyIfAbsentAsync_WhenAbsent_ShouldCreateOneActiveVersion_Test() =>
    CreateKeyIfAbsentAsync_WhenAbsent_ShouldCreateOneActiveVersion();

[Fact]
public Task CreateKeyIfAbsentAsync_WhenPresent_ShouldNotRotateOrDemote_Test() =>
    CreateKeyIfAbsentAsync_WhenPresent_ShouldNotRotateOrDemote();

[Fact]
public Task CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldNotDemoteEachOther_Test() =>
    CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldNotDemoteEachOther();

[Fact]
public Task IsKeyDestroyedAsync_AfterZeroRetentionDelete_ShouldAgreeWithTheReportedOutcome_Test() =>
    IsKeyDestroyedAsync_AfterZeroRetentionDelete_ShouldAgreeWithTheReportedOutcome();

[Fact]
public Task IsKeyDestroyedAsync_ForALiveKey_ShouldReportNotDestroyed_Test() =>
    IsKeyDestroyedAsync_ForALiveKey_ShouldReportNotDestroyed();

[Fact]
public Task IsKeyDestroyedAsync_WhileStillRecoverable_ShouldReportNotDestroyed_Test() =>
    IsKeyDestroyedAsync_WhileStillRecoverable_ShouldReportNotDestroyed();

[Fact]
public Task Generation_ShouldBeStable_AcrossARotation_Test() =>
    Generation_ShouldBeStable_AcrossARotation();

[Fact]
public Task Generation_ShouldChange_WhenAHandleIsReprovisionedAfterDestruction_Test() =>
    Generation_ShouldChange_WhenAHandleIsReprovisionedAfterDestruction();
```

The first three hold your provider to `CreateKeyIfAbsentAsync`, which is new on
`IKeyManagementProvider` — see
[Provisioning a key is no longer a rotation](create-key-if-absent.md) for the member itself.

- **`CreateKeyIfAbsentAsync_WhenAbsent_ShouldCreateOneActiveVersion`** — provisioning an absent key
  produces one version, usable for encryption, and the returned metadata describes a key your provider
  really holds. This is the liveness arm: without it, a provider that creates nothing satisfies the two
  safety arms below.
- **`CreateKeyIfAbsentAsync_WhenPresent_ShouldNotRotateOrDemote`** — provisioning a key that already
  exists must leave the version that was there in place and still `Active`. It asserts no version *count*,
  because a backend whose only create operation also adds a version cannot promise one; it asserts that
  nothing already there was retired, which every backend can.
- **`CreateKeyIfAbsentAsync_ConcurrentFirstWrites_ShouldNotDemoteEachOther`** — four callers provisioning
  the same absent key concurrently must all receive the same handle, a lost race must be a no-op rather
  than an error, and no version may be left fenced out of encryption.

The next three hold your provider to `IKeyDestructionStatusProvider.IsKeyDestroyedAsync` — **the capability
that gates whether an erasure can be certified at all** — at the retentions the erasure actually uses. It is
asked about a key **handle**, at erasure completion; a crypto-shredded **read** never asks it, and resolves
against a destruction record instead (see
[A destroyed key is stated, never inferred](key-destruction-is-stated-not-inferred.md)):

- **`IsKeyDestroyedAsync_AfterZeroRetentionDelete_ShouldAgreeWithTheReportedOutcome`** — the erasure calls
  `DeleteKeyAsync(keyId, 0, ct)`, and providers *branch* on a retention of zero. The arm requires the two
  answers to agree: a destruction reported `Completed` must report the material as destroyed, and one
  reported `ScheduledIrreversible` must not — while a key is scheduled it is still recoverable, and
  certifying that would tell a data subject their data is unreadable when it can still be recovered. It
  does **not** require a fixed `true`, because a backend with a mandatory minimum deletion window clamps a
  zero retention up to that minimum and is correct to answer `false`.
- **`IsKeyDestroyedAsync_ForALiveKey_ShouldReportNotDestroyed`** — a live, never-deleted key must report as
  not destroyed. This is what stops a provider answering `true` to everything, which would certify every
  erasure it was ever asked about, including ones that destroyed nothing.
- **`IsKeyDestroyedAsync_WhileStillRecoverable_ShouldReportNotDestroyed`** — a key deleted with a *positive*
  retention, which on a soft-deleting backend leaves the material recoverable for the whole window, must
  report as **not** destroyed. This is the arm the absence-as-destruction defect fails: a provider deriving
  its answer from a key *lookup* rather than from a statement about recoverability answers `true` here, and
  certifying on that attests an erasure over data the backend can still hand back. The gate is the reported
  outcome, not the retention passed — a backend with no recovery window destroys outright and reports
  `Completed`, for which `true` is honest, so the arm asserts nothing there and says so.

The last two hold your provider to `KeyMetadata.Generation`, the identifier a destruction record is keyed on
— see [Field envelope names its key generation](field-envelope-names-its-key-generation.md). They are twins,
and each fails the defect the other admits:

- **`Generation_ShouldBeStable_AcrossARotation`** — a rotation extends one material lineage, so the
  generation must be the same before and after. **This is the arm that fails a provider reusing a backend
  per-version value**: an opaque key-vault version id and a per-version key ARN both change on rotation while
  looking like perfectly good identifiers, and nothing else in this kit notices. The consequence is permanent
  — every envelope written before that rotation names an identifier no destruction record will ever hold, and
  its read fails forever with no repair available.
- **`Generation_ShouldChange_WhenAHandleIsReprovisionedAfterDestruction`** — a handle re-provisioned after a
  completed destruction must report a **different** generation. If it stayed the same, the destroyed
  generation's record would match the new material and every field written after the erasure would report as
  lawfully erased while being perfectly readable. Without this arm, the stability arm above is satisfied by a
  provider returning one constant for every key it ever holds.

:::warning These arms fail rather than skip when the capability is absent
If your provider does not supply `IKeyDestructionStatusProvider`, the three `IsKeyDestroyedAsync` arms fail
with an explanation instead of passing quietly. That is deliberate: a provider without the capability never
has its erasures certified, and it is better to see that at upgrade time than to discover it when an erasure
cannot be completed. If that is intended for your provider, mark those arms skipped with that reason.
:::

### `ErasureStoreConformanceTestKit`

```csharp
[Fact]
public Task RecordKeyDestroyedAsync_ShouldAppendIdempotentlyAndSurvive_Test() =>
    RecordKeyDestroyedAsync_ShouldAppendIdempotentlyAndSurvive();

[Fact]
public Task RecordKeyDestroyedAsync_NonExistentRequest_ShouldThrowKeyNotFoundException_Test() =>
    RecordKeyDestroyedAsync_NonExistentRequest_ShouldThrowKeyNotFoundException();

[Fact]
public Task RecordKeyDestroyedAsync_ShouldTreatHandlesDifferingOnlyInCaseAsDistinct_Test() =>
    RecordKeyDestroyedAsync_ShouldTreatHandlesDifferingOnlyInCaseAsDistinct();

[Fact]
public Task RecordKeyDestroyedAsync_TwoGenerationsAtOneHandle_ShouldRecordBoth_Test() =>
    RecordKeyDestroyedAsync_TwoGenerationsAtOneHandle_ShouldRecordBoth();

[Fact]
public Task StageKeyDestructionAsync_ShouldNotReportTheGenerationAsDestroyed_Test() =>
    StageKeyDestructionAsync_ShouldNotReportTheGenerationAsDestroyed();

[Fact]
public Task RecordKeyDestroyedAsync_ShouldClearOnlyTheRecordedIntent_Test() =>
    RecordKeyDestroyedAsync_ShouldClearOnlyTheRecordedIntent();

[Fact]
public Task StageKeyDestructionAsync_PresentingASupersededClaim_ShouldBeRefusedAndStageNothing_Test() =>
    StageKeyDestructionAsync_PresentingASupersededClaim_ShouldBeRefusedAndStageNothing();

[Fact]
public Task RecordKeyDestroyedAsync_PresentingASupersededClaim_ShouldRecordOnlyWhatTheRequestStagedAndAnswerClaimLost_Test() =>
    RecordKeyDestroyedAsync_PresentingASupersededClaim_ShouldRecordOnlyWhatTheRequestStagedAndAnswerClaimLost();

[Fact]
public Task KeyJournalWrites_AfterTheClaimWasCleared_ShouldAllBeRefused_Test() =>
    KeyJournalWrites_AfterTheClaimWasCleared_ShouldAllBeRefused();

[Fact]
public Task GetStagedKeyGenerationsAsync_ShouldNotSeeTheSameSubjectUnderAnotherTenant_Test() =>
    GetStagedKeyGenerationsAsync_ShouldNotSeeTheSameSubjectUnderAnotherTenant();

[Fact]
public Task KeyJournalWrites_NamingAMissingRequest_ShouldThrowKeyNotFoundException_Test() =>
    KeyJournalWrites_NamingAMissingRequest_ShouldThrowKeyNotFoundException();

[Fact]
public Task HoldOrderedStaging_ShouldStageOnlyForAnUnheldHolderAndReadTheHoldOnce_Test() =>
    HoldOrderedStaging_ShouldStageOnlyForAnUnheldHolderAndReadTheHoldOnce();

[Fact]
public Task RecordHandleOutcomeAsync_ShouldKeepTheLatestOutcomePerHandleAndRefuseASupersededClaim_Test() =>
    RecordHandleOutcomeAsync_ShouldKeepTheLatestOutcomePerHandleAndRefuseASupersededClaim();

[Fact]
public Task GetStagedKeyGenerationsAsync_ShouldSeeAnEarlierRequestOfTheSameSubjectAndNoOtherSubject_Test() =>
    GetStagedKeyGenerationsAsync_ShouldSeeAnEarlierRequestOfTheSameSubjectAndNoOtherSubject();
```

The kit also gained seven arms for the erasure subject seal. Wire all seven. They pass without doing anything when your store does not present `IErasureSubjectSealStore`; when it does, override `PresentsSubjectSeal` to return `true`, and the arms then hold the store to each step of the seal. A store that presents the capability while the suite leaves `PresentsSubjectSeal` at `false` fails every one of them.

```csharp
protected override bool PresentsSubjectSeal => true;   // only when your store presents the seal

[Fact]
public Task SubjectSeal_ShouldBeGrantedToOneErasureAndRaiseTheEpochOnlyWhenTaken_Test() =>
    SubjectSeal_ShouldBeGrantedToOneErasureAndRaiseTheEpochOnlyWhenTaken();

[Fact]
public Task SubjectSeal_ALapsedSealShouldBeTakenOverAndRefuseItsFormerHolderEverything_Test() =>
    SubjectSeal_ALapsedSealShouldBeTakenOverAndRefuseItsFormerHolderEverything();

[Fact]
public Task SubjectSeal_RecordingAnIntentForASealedSubject_ShouldBeRefusedAndCreateNothing_Test() =>
    SubjectSeal_RecordingAnIntentForASealedSubject_ShouldBeRefusedAndCreateNothing();

[Fact]
public Task SubjectSeal_ValidatingAMint_ShouldRequireTheEpochReadWithTheIntentAndNoSeal_Test() =>
    SubjectSeal_ValidatingAMint_ShouldRequireTheEpochReadWithTheIntentAndNoSeal();

[Fact]
public Task SubjectSeal_ListingUnderTheSeal_ShouldAbandonUnfinishedIntentsAndStillListThem_Test() =>
    SubjectSeal_ListingUnderTheSeal_ShouldAbandonUnfinishedIntentsAndStillListThem();

[Fact]
public Task SubjectSeal_Completion_ShouldBeWithheldOverAnUnresolvedIntentAndReleaseTheSealWhenRecorded_Test() =>
    SubjectSeal_Completion_ShouldBeWithheldOverAnUnresolvedIntentAndReleaseTheSealWhenRecorded();

[Fact]
public Task SubjectSeal_AStatusWriteThatEndsTheRun_ShouldClearTheRequestsOwnSeal_Test() =>
    SubjectSeal_AStatusWriteThatEndsTheRun_ShouldClearTheRequestsOwnSeal();
```

The last one holds `UpdateStatusAsync` to clearing the seal its request holds, in the same transaction as
the status write, and no other request's seal. A store that leaves it lets an erasure that recorded its
outcome and then stopped keep refusing key provisioning for its data subject, with nothing left to release
the seal.

These hold your store to `IErasureStore.StageKeyDestructionAsync` and `RecordKeyDestroyedAsync`, and to
`IKeyDestructionLedger`, which your store must now also implement — see
[Erasure destroyed-key record](erasure-destroyed-key-record.md) for the members and the tables they need.
Three of the arms observe their result **through the ledger predicate** rather than by counting rows, because
that predicate is what consumers actually depend on, so a store that does not supply
`IKeyDestructionLedger` fails them with an explanation.

- **`..._ShouldAppendIdempotentlyAndSurvive`** — recorded handles are readable back, a later record adds to
  what earlier ones wrote rather than replacing it, and recording a handle twice leaves one entry. A store
  that truncated the set would erase the evidence of every earlier pass, which is the defect this record
  exists to prevent arriving by another route.
- **`..._NonExistentRequest_ShouldThrowKeyNotFoundException`** — recording against a request that does not
  exist throws. This is also what stops the arm above being satisfied by a store that accepts every write
  and stores nothing.
- **`..._ShouldTreatHandlesDifferingOnlyInCaseAsDistinct`** — two handles differing only in case are two
  handles. On a SQL store this is decided by the column's **collation**, not by framework code, so a store
  that provisioned the column with a case-insensitive collation folds two subjects' handles into one and
  attests coverage for a key that was never destroyed.
- **`..._TwoGenerationsAtOneHandle_ShouldRecordBoth`** — two generations destroyed at one handle are two
  destructions and must produce two records. This arm is RED against a store whose conflict clause names the
  request and the handle rather than the generation, which silently absorbs the second destruction as a
  duplicate. The failure lands on the catastrophic side: a read of ciphertext produced under the second
  generation finds no record and cannot report the subject's erasure, so a destruction that happened is not
  on file anywhere. The instants are deliberately not asserted to differ — two writes microseconds apart can
  legitimately read the same clock.
- **`StageKeyDestructionAsync_ShouldNotReportTheGenerationAsDestroyed`** — the safety arm for the whole
  two-table design. A staged row is written **before** the destruction, so between the stage and the destroy
  it names **live** material. If the ledger predicate could see it, a live key would report as destroyed and
  the read would tombstone recoverable personal data while reporting a lawful erasure — silent in both
  directions. Its liveness twin is the arm above: a store that never reports anything destroyed satisfies
  this one and fails that one.
- **`RecordKeyDestroyedAsync_ShouldClearOnlyTheRecordedIntent`** — recording a destruction removes its staged
  intent, and **only** its own. Safety and liveness in one arm, because either half alone is satisfied by a
  wrong implementation: a store that deletes nothing passes the second assertion and fails the first, and a
  store that clears every intent for the handle passes the first and fails the second — which is the
  dangerous direction, because the generations it would wipe are destructions **not yet recorded**, and a
  staged intent is the only copy of a generation that survives its own destruction.
- **`StageKeyDestructionAsync_PresentingASupersededClaim_ShouldBeRefusedAndStageNothing`** — the staged row
  is the commit of a decision to destroy a key, so it is written only for the holder of the claim the
  request carries. A store that stages for a superseded claim lets an executor that lost the request go on
  to destroy a key. The refusal must leave nothing staged, and the holder must still be able to stage.
- **`RecordKeyDestroyedAsync_PresentingASupersededClaim_ShouldRecordOnlyWhatTheRequestStagedAndAnswerClaimLost`**
  (renamed from `..._ShouldBeRefusedAndKeepTheIntent`, and the requirement changed) — a superseded claim is
  answered `ClaimLost`, and its record **is written** when the request itself staged that handle and
  generation: the executor that lost the claim may be the only one the key provider answered. For a
  generation the request never staged it writes nothing. The arm then requires the holder's record to
  apply and the intent to clear.
- **`KeyJournalWrites_AfterTheClaimWasCleared_ShouldAllBeRefused`** — a legal-hold block written over a
  claimed request clears the claim. The stage, the record and the outcome presented with the old identity
  must all answer `ClaimLost` and write nothing. A store that refuses only when it finds a *different*
  identity fails this.
- **`GetStagedKeyGenerationsAsync_ShouldNotSeeTheSameSubjectUnderAnotherTenant`** — the staged read is
  scoped to the tenant as well as the subject. Skipped, and reported as skipped, when the suite does not
  override `BeginOwnerScope`.
- **`KeyJournalWrites_NamingAMissingRequest_ShouldThrowKeyNotFoundException`** — all three journal writes
  throw for a request that does not exist. Returning `ClaimLost` for it tells an executor that another
  instance holds a request nobody filed.
- **`HoldOrderedStaging_ShouldStageOnlyForAnUnheldHolderAndReadTheHoldOnce`** — exercises a capability only
  the framework's SQL stores present. For any other store it checks that the capability is absent and does
  nothing else; wrap it and leave `PresentsHoldOrderedStaging` at its default.
- **`RecordHandleOutcomeAsync_ShouldKeepTheLatestOutcomePerHandleAndRefuseASupersededClaim`** — a request's
  per-handle outcomes are kept, the **latest** one stands for each handle, and a superseded claim cannot
  write one. A store that keeps the first outcome leaves a handle awaiting forever after the provider has
  confirmed it. The handle in this arm carries a quote, a backslash and a space on purpose.
- **`GetStagedKeyGenerationsAsync_ShouldSeeAnEarlierRequestOfTheSameSubjectAndNoOtherSubject`** — a later
  request of the same data subject reads the generation an earlier request staged, a request of a different
  subject does not, and recording it clears the intent for the whole subject. Each write in the older arms
  above now presents a claim as well, taken through `ClaimForExecutionAsync`.

## If you have a known gap, mark it skipped rather than leaving it unwired

The two states are not equivalent. An unwired arm is invisible; a skipped one is reported. Declare the
member and skip it in your runner, so the gap stays in your test output where you will see it again:

```csharp
[Fact(Skip = "Our store cannot yet number a rebuilt row; tracked internally.")]
public Task Rebuild_repairs_a_row_that_carries_no_position_Test() =>
    Rebuild_repairs_a_row_that_carries_no_position();
```

## Receiver settlement helpers

`Excalibur.Dispatch.Testing.Transport.TransportReceiverConformanceTests` adds optional helpers for refusal, native failure, repeated settlement, cancellation, competing settlements, and batch retry. Existing derived fixtures keep their two factory and seeding overrides; these helpers add no abstract members.

Wire each applicable helper into a test and declare the provider's expected outcome. A repeated settlement may complete for a stateless provider or refuse a consumed receipt. Cancellation may stop an operation or allow an already-started native operation to complete. The helper checks the selected policy rather than imposing one policy on every transport.

Supply independent effect observers, actual receipt transitions, and passive boundary signals as described in the [consumer conformance toolkit](../testing/conformance-toolkit.md). Verify the observers with a no-op or deliberately incorrect receiver. These optional helpers do not participate in the separate `ConformanceTestKit` completeness guard; inheriting the receiver fixture alone does not attest settlement coverage.

MQTT clean sessions support acknowledgement and drop, while requeue refuses before consuming the receipt. Session-retention eligibility is pinned to the receiver's first connection request, including a failed connection attempt. Create a new receiver when changing that eligibility. See [MQTT transport](../transports/mqtt.md) for configuration and the limits of local verification.

## Related

- [Consumer conformance toolkit](../testing/conformance-toolkit.md) — how a kit is derived from and what a green run covers
- [Projections](../event-sourcing/projections.md) — the positioned-projection contract these three arms hold a store to
- [Sagas](../sagas/index.md) — replay identity and what the saga store must persist
- [Erasure destroyed-key record](erasure-destroyed-key-record.md) — the destruction records the erasure-store arms hold a store to
- [Resolved issues](../resolved-issues.md) — the defects these arms were added to detect
