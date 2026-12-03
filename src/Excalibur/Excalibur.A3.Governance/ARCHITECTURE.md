# Excalibur.A3.Governance — Architecture and Guarantees

This package adds identity governance on top of `Excalibur.A3` authorization: separation of duties
(SoD), access reviews, provisioning, orphaned-access detection and non-human identity management. This
document states the guarantee that separation of duties gives, how it is achieved, the tests that fail
when it is broken, and what it does not cover.

## Guarantee

**With preventive enforcement on (the default), no grant write accepted by the registered grant store
gives a user a combination of grants that a policy forbids at or above
`SoDOptions.MinimumEnforcementSeverity` — including when grant writes for the same user run
concurrently: once every such write has returned, the user's committed grants hold no forbidden pair.**

Concretely, each of these is refused before anything is written, with `SoDViolationException`:

- a direct `IGrantStore.SaveGrantAsync` that completes a forbidden pair;
- an `IActivityGroupGrantStore.InsertActivityGroupGrantAsync` that completes one;
- an atomic activity-group replacement whose snapshot, evaluated as a whole set together with the grants
  the user keeps, contains a forbidden pair. The replacement is refused whole and writes nothing.

**Concurrent writes.** The check before a write reads the grants the user holds at that moment, so two
writes for one user that run at the same time can each pass it. Every write is therefore checked again
after it commits, against the user's committed grants as they stand. When they hold a blocking pair, the
write revokes what it committed and throws `SoDViolationException` saying it revoked the grant. Of any two
racing writes, the one that committed second reads both and revokes itself, so no pair outlives its
writers. That second check ignores the caller's cancellation, because the write has already committed.
If its read fails, the write is revoked and the read's exception is rethrown (it fails closed). For a
replacement, every user the snapshot names is checked, and a conflicting user's replaced entries are
revoked. The replacement has by then removed that user's previous grants of the type, and it stands for
every other user it named, so the refusal says what remains.

The dispatch-time preventive middleware and the provisioning workflow use the same decision, so a policy
change moves all paths together. A conflict below the enforcement severity is reported as a warning and
the write proceeds.

A host whose resolved grant store, or activity-group grant store, bypasses the check refuses to start.

## How it is achieved

| Seam | Location |
|---|---|
| The one decision: evaluate a proposed set against existing grants, split blocking from warning conflicts | `SeparationOfDuties/SoDEnforcingGrantStore.cs:27` (`SoDGrantEnforcement.DecideAsync`) |
| Refuse before writing; off only when `EnablePreventiveEnforcement` is false | `SeparationOfDuties/SoDEnforcingGrantStore.cs:76` (`EnsureAllowedAsync`) |
| After the commit: re-evaluate the committed grants, revoke this write on a blocking pair, fail closed on a faulted read | `SeparationOfDuties/SoDEnforcingGrantStore.cs:127` (`RevokeIfCommittedConflictAsync`) |
| Grant-store decorator: `SaveGrantAsync`, checked before and after the write | `SeparationOfDuties/SoDEnforcingGrantStore.cs:203` |
| Activity-group insert, checked before and after the write | `SeparationOfDuties/SoDEnforcingGrantStore.cs:291` |
| Atomic replacement, evaluated per user as one set, then every named user checked after it commits | `SeparationOfDuties/SoDEnforcingGrantStore.cs:340`, `:350` and `:364` |
| Model of the concurrent write: check, write, verify, revoke | `spec/tla/SoDGrantWrite.tla`, checked by `spec/tla/check-models.sh` |
| The evaluator, a singleton, reads a provider's scoped grant store in a scope of its own per evaluation, so concurrent requests never share one store or connection | `SeparationOfDuties/DefaultSoDEvaluator.cs` (`ReadGrantsAsync`) |
| Dispatch-time middleware, same decision | `SeparationOfDuties/SoDPreventiveMiddleware.cs:61` |
| Startup refusal of a bypassing registration order | `SeparationOfDuties/SoDGrantWriteEnforcementStartupCheck.cs:21` |
| Detective scan of existing grants (opt-in) | `SeparationOfDuties/SoDDetectiveScanService.cs:26` |

## Evidence

The guarantee is exercised by `SoDEnforcedAtTheGrantWriteShould`
(`tests/unit/Excalibur.A3.Governance.Tests/SeparationOfDuties/`), built through the real service
registration:

- `Refuse_a_direct_grant_store_write_that_violates_a_policy_and_admit_one_that_does_not`
- `Move_the_middleware_the_grant_write_and_provisioning_together_when_the_rule_changes`
- `Refuse_a_conflicting_activity_group_grant_on_both_write_paths_and_admit_one_that_does_not`
- `Refuse_a_snapshot_holding_both_sides_of_a_pair_whole_and_write_nothing`
- `Refuse_a_snapshot_completing_a_pair_with_a_kept_grant_and_apply_one_that_replaces_it_away`
- `Apply_a_clean_snapshot`
- `Refuse_to_start_when_the_grant_store_was_registered_after_separation_of_duties`
- `Refuse_to_start_when_the_activity_group_grant_store_was_registered_after_separation_of_duties`
- `Start_and_keep_enforcing_alongside_keyed_grant_store_registrations`

Mutations that turn these red: evaluating snapshot entries one at a time; making the write refuse on any
conflict regardless of severity; letting the activity-group insert skip the check.

The concurrent-write guarantee is exercised three ways:

- **Against a real SQL Server grant store**, by
  `SqlServerSoDConcurrentGrantWriteShould.Never_leave_a_user_holding_a_forbidden_pair_when_both_sides_are_written_concurrently`
  (`tests/integration/Excalibur.Dispatch.Integration.Tests/Authorization/`). Forty users each receive both
  sides of a forbidden pair at once, as concurrent requests through one host built through the production
  registration with scope validation and validation on build. No user is left holding both, every write's
  reported outcome matches the store, at least one write is revoked after committing (so the race really
  happened), and forty unrelated pairs written the same way are both kept. Skipping the check after the
  write turns it red: all forty users keep the pair. Making the evaluator share one captured grant store
  turns it red too: the concurrent decision reads collide on one connection.
- **Service lifetimes**, by `GovernanceServiceLifetimesShould`. The registrations are built over a
  scoped grant store, and a scoped activity-group store, with scope validation and validation on build.
  Any singleton that captures one of them fails the build.
- **Deterministically, through the real registration**, by `SoDConcurrentGrantWriteShould`
  (`tests/unit/Excalibur.A3.Governance.Tests/SeparationOfDuties/`). These tests force the interleaving for
  `SaveGrantAsync`, the activity-group insert and the replacement, and also cover a verify read that fails
  after the commit. Skipping the check after the write turns all four red. Leaving the write in place when
  the read fails turns the fail-closed arm red.
- **By model checking**, in `spec/tla/SoDGrantWrite.tla`, whose SCOPE block states what it abstracts.
  With three writers, three grants and an external revoker, `NoForbiddenPair` and `Attributable` hold:
  while a pair is held, a live writer of one of its sides exists and will remove it. The checker also
  proves that each of these violates `NoForbiddenPair`: deciding and then writing with no check after,
  a check-after read that misses other writers' commits, and a writer that stops between its write and
  its check. A single writer that decides and then writes holds, so the violation needs concurrency.

## Consumer obligations

- Register your grant stores **before** `AddSeparationOfDuties`, or the host refuses to start.
- Turning `EnablePreventiveEnforcement` off disables the middleware **and** the write check together.
  Enable `EnableDetectiveScanning` if you rely on detection instead.
- Policies are evaluated at the severity you configure; conflicts below it are warnings only.
- **Store obligation:** a read of a user's grants that begins after a write has committed must see that
  write. A grant store whose reads can miss committed writes, such as a replica read or an eventually
  consistent query, voids the concurrent-write guarantee. The model shows that such a read lets a pair
  survive.
- A `SoDViolationException` whose message says the grant was **revoked** means a concurrent write won the
  race. Retry once that write has settled; the refused grant is not held.

## Known gaps

- **A pair can be held briefly while racing writes are in flight.** Between a write's commit and its own
  check-after, the user can hold both sides, and an authorization decision made in that window sees them.
  The window is bounded: while it is open, a writer of one of the sides is still running and will revoke
  its grant.
- **Racing writes can all be refused, and an accepted grant can be lost.** Two writes, each allowed on
  its own, can both revoke themselves. While a racing pair is held, an unrelated write for the same user
  is refused too. When two writes save the same grant and one of them revokes on a conflict, it removes
  the grant the other was told it had written, because a revoke addresses the grant by key and cannot
  tell its own write from the row. Every one of these errs toward less access, never toward a pair.
  Writers that retry in lockstep can keep refusing each other.
- **A process that stops between its write and its check-after leaves the write unverified**, and the
  same holds when a host's shutdown timeout cuts the check short. A pair completed that way stays until
  something reports it. The next write for that user is refused while the pair stands, and the detective
  scan (`EnableDetectiveScanning`, on by default) reports it. Keep detective scanning on wherever grant
  writes can run concurrently.
- **Writes that bypass the registered store** — direct SQL, or a store instance constructed outside the
  container — are not checked. Neither are changes that create a pair without any grant write: editing a
  policy, or redefining which activities a role carries. The detective scan is the only control for these.
