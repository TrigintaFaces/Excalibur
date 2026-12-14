#!/usr/bin/env bash
# Run every TLA+ model, CHECK THE ANSWER, and report what the check is worth.
#
# Three states, and REFUSE is not a pass:
#   0  PASS    every arm gave the answer it must give
#   1  FAIL    an arm gave the wrong answer -- a model regressed, or stopped being able to fail
#   2  REFUSE  the toolchain is absent, so NOTHING was measured. Do not read this as clean.
#
# WHY THERE ARE ARMS THAT MUST FAIL. A model that only ever passes has not been shown capable of
# failing, and our ladder names "a TLA+ model whose invariant is implied by its own type constraints"
# as an artifact that discharges nothing. So the harness fails if a red arm turns green.
#
# WHY THE FOUR-WAY DECOMPOSITION. The event-store model has two INDEPENDENT mechanisms -- whether the
# counter row's lock is held to commit, and whether the increment rolls back with the transaction. An
# earlier version folded both into one flag, so no arm isolated either, and the counterexample it
# produced was about a different mechanism than the design document argues for. Each arm below fails
# for its own reason, and the (FALSE, TRUE) arm is the one that justifies InvUnique existing at all:
# InvariantJ reports that design CLEAN while two writers commit the same position.
#
# NOT WIRED TO CI, deliberately, and said out loud so nobody reads it as protection we have. CI has no
# Java runtime; wiring this would advertise a check that cannot run. Manual / pre-alpha instrument. If
# Java is added to CI, wire it in the same commit.
set -u

SRC="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

JAVA="${TLA_JAVA:-}"
if [ -z "$JAVA" ]; then
    JAVA="$(find /c/Users/*/tools/tla -name java.exe -type f 2>/dev/null | head -1)"
fi
JAR="${TLA_JAR:-$(ls /c/Users/*/tools/tla/tla2tools.jar 2>/dev/null | head -1)}"

if [ -z "$JAVA" ] || [ ! -x "$JAVA" ] || [ -z "$JAR" ] || [ ! -f "$JAR" ]; then
    echo "REFUSE: no TLA+ toolchain found (java='$JAVA' jar='$JAR')."
    echo "        NOTHING WAS CHECKED. This is not a pass."
    exit 2
fi

ARTIFACT_ROOT="${TLA_RUN_ARTIFACTS:-${TMPDIR:-/tmp}}"
if [ ! -d "$ARTIFACT_ROOT" ]; then
    echo "REFUSE: TLC artifact root is not an existing directory: '$ARTIFACT_ROOT'."
    exit 2
fi

# Every arm this runner generates is written into a PER-RUN COPY of the models, never into the checkout.
# Two runs in one checkout used to delete each other's generated arms mid-run, and TLC's "File not found"
# then read like a model failure. HERE is the copy; SRC is the checkout and is only read.
HERE="$(mktemp -d "$ARTIFACT_ROOT/tla-run.XXXXXX")" || { echo "REFUSE: cannot create a per-run model directory."; exit 2; }
if ! cp -R "$SRC"/. "$HERE"/; then
    rm -rf "$HERE"
    echo "REFUSE: cannot copy the models into '$HERE'."
    exit 2
fi
# Stands in for a concurrent run's generated arm. Runner self-test 2 requires this run to leave it alone.
OTHER_RUN_ARM="$SRC/_Arm_OtherRun_$$.cfg"
: > "$OTHER_RUN_ARM"
trap 'rm -rf "$HERE" "$OTHER_RUN_ARM"' EXIT

TLC() {
    local metadir rc
    metadir="$(mktemp -d "$ARTIFACT_ROOT/tlc-arm.XXXXXX")" || return 2
    # TLC's default directory uses second-resolution timestamps. Independent fast arms can
    # otherwise collide and fail before checking an invariant. Retain each invocation's evidence.
    "$JAVA" -XX:+UseParallelGC -cp "$JAR" tlc2.TLC -deadlock -workers auto -metadir "$metadir" "$@" 2>&1
    rc=$?
    printf 'TLC artifacts retained: %s\n' "$metadir" >&2
    return "$rc"
}

# TLC's own error paragraphs, then the tail. An unexpected exit (an evaluation error, a run that outgrew
# its resources) prints the cause FIRST and a long state trace after it, so the tail alone shows the
# trace and hides the reason.
tlc_error_report() { # captured TLC output
    printf '%s\n' "$1" | awk '/^Error:|Exception|OutOfMemoryError/ { p = 1 } /^State [0-9]+:/ { p = 0 } p' | head -40
    printf '      ... last lines of TLC output:\n'
    printf '%s\n' "$1" | tail -6
}

# Build a configured arm of the event-store model. Keeping the arms generated rather than committed
# means the four cannot drift apart from the module they are meant to be configurations of.
mkarm() { # name serialised rollsback writers
    cp "$HERE/EventStoreGlobalPosition.tla" "$HERE/$1.tla"
    sed -i "s/MODULE EventStoreGlobalPosition/MODULE $1/" "$HERE/$1.tla"
    cat > "$HERE/$1.cfg" <<EOF
SPECIFICATION Spec
CONSTANTS
    Writers = $4
    MaxAppends = 4
    SerialisedToCommit = $2
    CounterRollsBack = $3
INVARIANT TypeOK
INVARIANT InvariantJ
INVARIANT InvUnique
INVARIANT InvA
EOF
}

# expect: "hold" | an invariant name that must be violated
# THE TALLY, and it exists because this script's own PASS line used to lie about it. That line was a
# hardcoded literal claiming "7 obligation-partition arms" while eleven were declared and eleven ran --
# a count with a denominator nobody had measured, in the one artifact whose whole job is to establish
# that each arm gave its required answer. A battery that goes green by DROPPING an arm reports exactly
# what a healthy one reports, so the summary now counts what it evaluated rather than asserting it.
arms_run=0

run_arm() {
    local module="$1" expect="$2" label="$3" out rc viol
    arms_run=$((arms_run+1))
    out="$(TLC "$HERE/$module.tla")"; rc=$?

    # 13 is TLC's exit for a violated temporal property. An arm whose required answer is a
    # liveness violation names the expected answer "Liveness".
    case "$rc" in
        0|12|13) ;;
        *)  echo "FAIL  $label -- TLC exited $rc (neither 'no error' nor 'violated')."
            tlc_error_report "$out"; return 1 ;;
    esac

    # [A-Za-z0-9_]+, not [A-Za-z]+. The narrower class cannot match an invariant whose name contains
    # a digit -- InvS1 came back as "no violation" while TLC had exited 12 (violated), so a HEALTHY
    # red arm reported FAIL with a misleading reason. It failed in the safe direction, which is why it
    # went unnoticed: every invariant that existed when this was written happened to be letters only.
    viol="$(echo "$out" | grep -oE 'Invariant [A-Za-z0-9_]+ is violated' | head -1 | awk '{print $2}')"
    if [ -z "$viol" ] && echo "$out" | grep -q 'Temporal properties were violated'; then viol="Liveness"; fi

    if [ "$expect" = "hold" ]; then
        if [ "$rc" -eq 0 ]; then echo "  ok  $label -- all invariants HOLD"; return 0; fi
        echo "FAIL  $label -- expected HOLD, TLC found a violation of ${viol:-?}:"
        echo "$out" | sed -n '/is violated/,$p' | head -20; return 1
    fi

    if [ "$viol" = "$expect" ]; then
        echo "  ok  $label -- $expect VIOLATED, as required"; return 0
    fi
    echo "FAIL  $label -- expected $expect to be violated; got '${viol:-no violation}' (exit $rc)."
    echo "      An arm that can no longer fail proves nothing, and every green result that leans on"
    echo "      it is now unsupported. Do not 'fix' this by deleting the arm."
    return 1
}

echo "TLA+ model check -- $(TLC 2>&1 | head -1)"
echo

fails=0
refused=0

# ---------------------------------------------------------------------------
# LEADER-ELECTION FENCE TOKENS
#
# The manifest declares leader-election blast_radius catastrophic and says why:
# "Split brain. Two holders each believe they are sole leader; fencing tokens are the only
# thing between that and double-processing." Three of the seven providers shipped a fence
# that admitted EVERY token, so the thing standing between us and double-processing was
# absent in three substrates at once.
#
# The four arms below are those shipped defects, as configurations rather than as prose.
# They are the model's non-vacuity proof and they are stronger than a self-test: one
# invariant set, four independently-written defects, four different substrates, each
# caught and each naming which invariant it broke.
#
# The first version of this model could not fail on two of them -- it let a candidate
# write only its own PINNED token, so neither the fabricated-token path nor the
# never-minted state was reachable. Both arms reported "no violation" against code known
# to be broken. That is the generator-cannot-produce-the-failing-shape defect, found by
# running the arms rather than by trusting the model, and it is why these four exist.
mkfence() { # name shared zeroIsToken canRewind unsetReportsStart
    cp "$HERE/LeaderFenceTokens.tla" "$HERE/$1.tla"
    sed -i "s/MODULE LeaderFenceTokens/MODULE $1/" "$HERE/$1.tla"
    cat > "$HERE/$1.cfg" <<EOF
SPECIFICATION Spec
CONSTANTS
    Candidates = {cA, cB}
    MaxTenures = 3
    SharedMark = $2
    ZeroIsToken = $3
    MarkCanRewind = $4
    UnsetReportsStart = $5
INVARIANT TypeOK
INVARIANT InvNoSupersededWrite
INVARIANT InvTokensUniquePerTenure
INVARIANT InvUnsetRefusesEverything
EOF
}

echo "-- leader-election fence: the shipped relation, and the four shipped defects"
mkfence _F_Unshared   FALSE FALSE FALSE FALSE
mkfence _F_ZeroToken  TRUE  TRUE  FALSE FALSE
mkfence _F_Rewind     TRUE  FALSE TRUE  FALSE
mkfence _F_UnsetStart TRUE  FALSE FALSE TRUE

run_arm LeaderFenceTokens hold                       "(fence: shipped at-or-above relation) <- SHIPS"           || fails=$((fails+1))
run_arm _F_Unshared   InvTokensUniquePerTenure       "(fence: per-process mark)   <- in-memory provider shape"  || fails=$((fails+1))
run_arm _F_Rewind      InvTokensUniquePerTenure      "(fence: mark rewinds to 0)  <- Consul unreadable payload" || fails=$((fails+1))
run_arm _F_ZeroToken   InvUnsetRefusesEverything     "(fence: 0 counts as a mark) <- Kubernetes zero Lease"      || fails=$((fails+1))
run_arm _F_UnsetStart  InvUnsetRefusesEverything     "(fence: unset reports 1)    <- SqlServer never-drawn"      || fails=$((fails+1))
echo

# The erasure status-transition authority. BOTH defects fixed in this subsystem were
# SEQUENCE-shaped and no single step in either was illegal on its own:
#
#     Completed --Failed--> Failed --Scheduled--> Scheduled
#
# Relabelling a completed request Failed is legitimate. Re-offering a Failed request is
# legitimate. The composition re-executes a finished erasure and signs a second certificate
# over one erasure. A one-step conformance enumeration cannot reach it, because every cell it
# visits starts from a freshly inserted row where both history marks are absent -- so the guard
# that forbids the composition is satisfied by the same states whether present or absent.
# That is why this is modelled rather than tested, and the HistoryGuard=FALSE arm is what
# establishes the invariant is not vacuous.
mkerasure() { # name historyGuard
    cp "$HERE/ErasureStatusTransitions.tla" "$HERE/$1.tla"
    sed -i "s/MODULE ErasureStatusTransitions/MODULE $1/" "$HERE/$1.tla"
    cat > "$HERE/$1.cfg" <<EOF
SPECIFICATION Spec
CONSTANTS
    HistoryGuard = $2
INVARIANT TypeOK
INVARIANT NeverReOfferATerminatedRequest
INVARIANT MarksAreMonotone
INVARIANT HoldReachableWhileUnfinished
EOF
}

echo "-- erasure status transitions: the shipped authority, and the pair-only predicate it replaced"
mkerasure _E_NoHistory FALSE

run_arm ErasureStatusTransitions hold                     "(erasure: target-keyed authority with the history guard) <- SHIPS" || fails=$((fails+1))
run_arm _E_NoHistory NeverReOfferATerminatedRequest       "(erasure: legality from the status PAIR alone)  <- the shipped defect" || fails=$((fails+1))
echo

# ---------------------------------------------------------------------------
# SAGA TIMEOUT SCOPE PRUNING
#
# The durable saga timeout stores keep one document per saga scope, and that document's
# receiver authority (Known timers, cancellation fences, retired fence tokens) would only grow.
# The engine prunes entries the recovery fence dominates. The property is that pruning is
# INVISIBLE: every delivery-current answer on the pruned document equals the never-pruned
# receiver's, in both directions, and no cancelled Schedule is admitted.
#
# Each red arm prunes something the shipped rule keeps, and must break its own invariant:
#   noPrune       -> InvBounded        (the bound is not vacuous)
#   pruneRetired  -> InvNoLostTimer    (a retired timer still queued for its handler is current)
#   pruneOnWrite  -> InvNoResurrection (a cancellation a retained entry depends on is dropped)
#   noConsume     -> InvRunsOnce       (the handler commits without a consumed mark: a redelivery
#                                       runs it again)
#   pruneConsumedMark -> InvNoResurrection (the consumed mark is dropped before the entry it
#                                       consumes, so the redelivery reads current and runs again)
# Two reachability controls must be VIOLATED, or the shipped HOLD says nothing about consumption:
#   NeverHandled         a handler runs at all
#   NeverConsumedPruned  a handled timer's authority is actually pruned
mkprune() { # name mode
    cp "$HERE/SagaTimeoutScopePruning.tla" "$HERE/$1.tla"
    sed -i "s/MODULE SagaTimeoutScopePruning/MODULE $1/" "$HERE/$1.tla"
    sed "s/Mode = \"shipped\"/Mode = \"$2\"/" "$HERE/SagaTimeoutScopePruning.cfg" > "$HERE/$1.cfg"
}
mkreach() { # name invariant
    cp "$HERE/SagaTimeoutScopePruning.tla" "$HERE/$1.tla"
    sed -i "s/MODULE SagaTimeoutScopePruning/MODULE $1/" "$HERE/$1.tla"
    grep -v '^INVARIANT' "$HERE/SagaTimeoutScopePruning.cfg" > "$HERE/$1.cfg"
    echo "INVARIANT $2" >> "$HERE/$1.cfg"
}

echo "-- saga timeout scope pruning: the shipped rule, five undominated prunes, two reach controls"
mkprune _PS_NoPrune          noPrune
mkprune _PS_PruneRetired     pruneRetired
mkprune _PS_PruneOnWrite     pruneOnWrite
mkprune _PS_NoConsume        noConsume
mkprune _PS_PruneConsumed    pruneConsumedMark
mkreach _PS_ReachHandled     NeverHandled
mkreach _PS_ReachPruned      NeverConsumedPruned

run_arm SagaTimeoutScopePruning hold            "(pruning: dominated entries only)           <- SHIPS"                || fails=$((fails+1))
run_arm _PS_NoPrune      InvBounded             "(pruning: nothing pruned)                   <- the unbounded document" || fails=$((fails+1))
run_arm _PS_PruneRetired InvNoLostTimer         "(pruning: a retired, still-current timer)   <- loses a queued timer"  || fails=$((fails+1))
run_arm _PS_PruneOnWrite InvNoResurrection      "(pruning: a depended-on cancellation)       <- resurrects a timer"    || fails=$((fails+1))
run_arm _PS_NoConsume    InvRunsOnce            "(pruning: handler commits, no consumed mark) <- runs again"           || fails=$((fails+1))
run_arm _PS_PruneConsumed InvNoResurrection     "(pruning: consumed mark pruned first)       <- runs again"            || fails=$((fails+1))
run_arm _PS_ReachHandled NeverHandled           "(pruning: reach control, a handler runs)"                             || fails=$((fails+1))
run_arm _PS_ReachPruned  NeverConsumedPruned    "(pruning: reach control, consumed authority pruned)"                  || fails=$((fails+1))
echo

echo "-- control: can this TLC invocation report a violation at all?"
# ---------------------------------------------------------------------------
# DATA-SUBJECT TOKEN FINGERPRINT LEDGER
#
# The manifest declares compliance-erasure blast_radius catastrophic. The defect this
# models shipped and was fixed at 7ce9400aca: a changed data-subject hashing key silently
# orphaned every token-keyed compliance record, and -- the consequence a regulator cares
# about most -- every legal-hold lookup too, so an erasure proceeded over data the law
# required kept.
#
# BOTH SWITCHES ARE REGRESSION LOCKS, NOT DESCRIPTIONS OF PRESENT CODE. Each is ON in
# exactly one pair of arms and OFF in the shipped configuration, so an arm going green
# would mean the fix regressed.
#
# The two defects are the two rulings adversarial review REVERSED, and each arm pair
# separates the MECHANISM from the HARM, because an arm that catches only the mechanism
# cannot say what it costs a consumer:
#
#   UpdateAllowed               mechanism -> InvRecordedNeverChanges   (write-once breaks)
#                               harm      -> InvProceedersAgreeOnBehaviour (two token
#                                            functions wrote into one store)
#   FingerprintIsConfiguration  harm      -> InvProceedersAgreeOnBehaviour (a check that
#                                            PASSES while the invariant is violated)
#                               harm      -> InvNoFalseRefusal         (and it refuses a
#                                            CORRECTLY configured deployment, which is the
#                                            second, opposite harm of the same design)
#
# Each defect cfg checks exactly ONE invariant beyond TypeOK, deliberately. The fence
# generator above lists every invariant in every arm, which works only while the defects
# happen to violate distinct ones in a stable order -- so an arm there could silently start
# passing for the wrong reason. These cannot.
mkfp() { # name updateAllowed fingerprintIsConfiguration invariant
    cp "$HERE/TokenFingerprintLedger.tla" "$HERE/$1.tla"
    sed -i "s/MODULE TokenFingerprintLedger/MODULE $1/" "$HERE/$1.tla"
    cat > "$HERE/$1.cfg" <<EOF
SPECIFICATION Spec
CONSTANTS
    Processes = {p1, p2}
    Fingerprints = {f1, f2}
    UpdateAllowed = $2
    FingerprintIsConfiguration = $3
INVARIANT TypeOK
INVARIANT $4
EOF
}

echo "-- data-subject token fingerprint: the shipped claim, and the two reversed rulings"
mkfp _T_UpdateMech  TRUE  FALSE InvRecordedNeverChanges
mkfp _T_UpdateHarm  TRUE  FALSE InvProceedersAgreeOnBehaviour
mkfp _T_ConfigHarm  FALSE TRUE  InvProceedersAgreeOnBehaviour
mkfp _T_ConfigRefus FALSE TRUE  InvNoFalseRefusal

run_arm TokenFingerprintLedger hold                            "(token fp: write-once claim over the hasher's OUTPUT) <- SHIPS"   || fails=$((fails+1))
run_arm _T_UpdateMech  InvRecordedNeverChanges                  "(token fp: claim may overwrite)   <- write-once breaks"           || fails=$((fails+1))
run_arm _T_UpdateHarm  InvProceedersAgreeOnBehaviour            "(token fp: claim may overwrite)   <- two functions, one store"    || fails=$((fails+1))
run_arm _T_ConfigHarm  InvProceedersAgreeOnBehaviour            "(token fp: fingerprint the CONFIG) <- passes while violated"      || fails=$((fails+1))
run_arm _T_ConfigRefus InvNoFalseRefusal                        "(token fp: fingerprint the CONFIG) <- refuses a CORRECT deploy"   || fails=$((fails+1))

run_arm _SelfTest NeverThree "_SelfTest (not a model of anything)" || fails=$((fails+1))

# RUNNER SELF-TEST 1: an unexpected TLC exit must report TLC's own error. This module fails evaluation
# after 30 steps, so TLC exits 75 with the cause ABOVE a 31-state trace; a report built from the tail
# alone shows the trace and not the cause. The arm is required to FAIL, and to name the cause.
printf '%s\n' '---- MODULE _Arm_EvalError ----' 'EXTENDS Naturals' 'VARIABLE x' 'Init == x = 0' \
    'Next == x'"'"' = IF x = 30 THEN CHOOSE y \in {} : TRUE ELSE x + 1' 'Spec == Init /\ [][Next]_x' '====' \
    > "$HERE/_Arm_EvalError.tla"
printf 'SPECIFICATION Spec\n' > "$HERE/_Arm_EvalError.cfg"
arms_run=$((arms_run+1))
selftest_out="$(run_arm _Arm_EvalError hold "(runner self-test: evaluation error)" 2>/dev/null)"; selftest_rc=$?
if [ "$selftest_rc" -ne 0 ] && printf '%s\n' "$selftest_out" | grep -q 'Attempted to compute the value'; then
    echo "  ok  (runner self-test) an unexpected TLC exit reports TLC's error, not only the trace tail"
else
    echo "FAIL  (runner self-test) an unexpected TLC exit did not report TLC's error line:"
    printf '%s\n' "$selftest_out" | sed 's/^/      /'
    fails=$((fails+1))
fi

echo
echo "-- event store, global position: 2x2 over the two independent mechanisms"
mkarm _Arm_Ser_Roll     TRUE  TRUE  "{w1, w2, w3}"
mkarm _Arm_Ser_NoRoll   TRUE  FALSE "{w1, w2, w3}"
mkarm _Arm_NoSer_Roll   FALSE TRUE  "{w1, w2, w3}"
mkarm _Arm_NoSer_NoRoll FALSE FALSE "{w1, w2, w3}"

run_arm _Arm_Ser_Roll     hold       "(serialised, rolls back)  <- SHIPS"                || fails=$((fails+1))
run_arm _Arm_Ser_NoRoll   InvariantJ "(serialised, burns value) <- hole from an abort"   || fails=$((fails+1))
run_arm _Arm_NoSer_Roll   InvUnique  "(racing,     rolls back)  <- DUPLICATE position"   || fails=$((fails+1))
run_arm _Arm_NoSer_NoRoll InvariantJ "(racing,     burns value) <- hole from interleave" || fails=$((fails+1))

# ---------------------------------------------------------------------------
# ADEQUACY INSTRUMENT, not a pass/fail arm.
#
# A model in which the process count does not change the diameter has not modelled concurrency
# BETWEEN the processes -- the extra states are name permutations of the same behaviour. That is a
# mechanical tell for a whole class of near-vacuous models, and it is cheap, so it runs every time
# rather than living in a comment somebody stops reading.
# ---------------------------------------------------------------------------
echo
echo "-- adequacy: does the shipped arm actually exercise concurrency?"
diam_for() {
    local out rc diameter
    mkarm _Arm_Diam TRUE TRUE "$1"
    out="$(TLC "$HERE/_Arm_Diam.tla")"; rc=$?
    if [ "$rc" -ne 0 ]; then
        printf 'Diameter probe unavailable: TLC exited %s.\n%s\n' "$rc" "$out" >&2
        return 1
    fi
    diameter="$(printf '%s\n' "$out" | grep -oE 'depth of the complete state graph search is [0-9]+' | grep -oE '[0-9]+$')"
    if [ -z "$diameter" ]; then
        printf 'Diameter probe unavailable: TLC reported no diameter.\n%s\n' "$out" >&2
        return 1
    fi
    printf '%s\n' "$diameter"
}
d1="$(diam_for '{w1}')"; d1_rc=$?
d3="$(diam_for '{w1, w2, w3}')"; d3_rc=$?
echo "     diameter with 1 writer:  ${d1:-?}"
echo "     diameter with 3 writers: ${d3:-?}"
if [ "$d1_rc" -ne 0 ] || [ "$d3_rc" -ne 0 ]; then
    echo "     >> UNAVAILABLE. A failed probe is not evidence that concurrency was exercised."
    fails=$((fails+1))
elif [ "$d1" = "$d3" ]; then
    echo "     >> UNCHANGED. The shipped arm does NOT exercise concurrency between writers:"
    echo "        serialisation is GRANTED by the model, so three writers behave as one and the"
    echo "        extra states are name permutations. What this arm establishes is the implication"
    echo "        'given mutual exclusion, advancing the counter only at commit yields a prefix'."
    echo "        The premise does the work, and the premise is what the code could get wrong."
    echo "        DO NOT cite this arm as concurrency evidence, and do not claim R4 on it."
else
    echo "     >> diameter moved with the writer count; concurrency is being exercised."
fi

# ---------------------------------------------------------------------------
# KEY-DESTRUCTION LEDGER. Written at DESIGN time, before the implementation exists, which is the
# phase the ladder makes load-bearing: a model written during TEST restates the code.
#
# Each red arm below is a design the architect actually proposed and adversarial review broke. They
# are kept as arms rather than as prose because a design that was refuted once gets re-proposed, and
# an arm refuses it mechanically.
# ---------------------------------------------------------------------------
mklarm() { # name stagefirst recordall recordbeforedestroy
    cp "$HERE/KeyDestructionLedger.tla" "$HERE/$1.tla"
    sed -i "s/MODULE KeyDestructionLedger/MODULE $1/" "$HERE/$1.tla"
    cat > "$HERE/$1.cfg" <<EOF
SPECIFICATION Spec
CONSTANTS
    Gens = {g1, g2}
    Current = g2
    StageFirst = $2
    RecordAll = $3
    RecordBeforeDestroy = $4
INVARIANT TypeOK
INVARIANT InvS1
INVARIANT InvJ
INVARIANT InvRepairable
EOF
}

echo
echo "-- key-destruction ledger: the shipped design, and the three refuted ones"
mklarm _L_Ships       TRUE  TRUE  FALSE
mklarm _L_NoStage     FALSE TRUE  FALSE
mklarm _L_OnlyCurrent TRUE  FALSE FALSE
mklarm _L_RecordFirst TRUE  TRUE  TRUE

run_arm _L_Ships       hold           "(stage, destroy, record)   <- SHIPS"                      || fails=$((fails+1))
run_arm _L_NoStage     InvRepairable  "(destroy, record)          <- subject lost PERMANENTLY"    || fails=$((fails+1))
run_arm _L_OnlyCurrent InvRepairable  "(stage only current gen)   <- pre-rotation envelope lost"  || fails=$((fails+1))
run_arm _L_RecordFirst InvS1          "(record, destroy)          <- TOMBSTONE OVER LIVE MATERIAL" || fails=$((fails+1))

# ---------------------------------------------------------------------------
# ERASURE CONFIRM FENCE. The step the ledger model does not have: what happens between the
# destruction and the CONFIRMATION, when the handle is re-provisioned.
#
# The confirm gates a MONOTONE past-tense claim -- generation g is irrecoverable -- on a
# NON-MONOTONE present-tense proxy, because the proxy is the only question the shipped
# contract can be asked: IKeyDestructionStatusProvider has ONE member, keyed on keyId, with
# no generation parameter. The contract disclaims that inference in its own remarks.
#
# The two arms are the two contracts, and only one of them admits the stuck state. Written at
# DESIGN time: no implementation of the widened contract exists, which is the point.
# ---------------------------------------------------------------------------
mkcarm() { # name handlescoped
    cp "$HERE/ErasureConfirmFence.tla" "$HERE/$1.tla"
    sed -i "s/MODULE ErasureConfirmFence/MODULE $1/" "$HERE/$1.tla"
    cat > "$HERE/$1.cfg" <<EOF
SPECIFICATION Spec
CONSTANTS
    Gens = {g1, g2}
    Staged = {g1}
    Reprovisions = TRUE
    HandleScoped = $2
INVARIANT TypeOK
INVARIANT InvNeverConfirmWithLiveStagedMaterial
INVARIANT InvConfirmableOnceStagedMaterialIsGone
EOF
}

echo
echo "-- erasure confirm fence: the shipped handle-scoped question, and the generation-scoped one"
mkcarm _C_HandleScoped     TRUE
mkcarm _C_GenerationScoped FALSE

run_arm _C_HandleScoped InvConfirmableOnceStagedMaterialIsGone "(confirm asks the HANDLE)     <- SHIPPED: stuck after re-provision" || fails=$((fails+1))
run_arm _C_GenerationScoped hold                               "(confirm asks the GENERATION) <- the widening this justifies"      || fails=$((fails+1))

# ---------------------------------------------------------------------------
# COMPLIANCE ERASURE OWNER. Two tenants hold the same data-subject identifier. The
# questions are whether ONE tenant's erasure can reach ANOTHER tenant's key material,
# and whether a read can be served to a caller that does not own what it is reading.
#
# THIS MODEL EXISTED AND WAS INVOKED BY NOTHING. The rung manifest cited it as
# covering this seam's bounded safety obligations, so a reader of the manifest
# inherited confidence in an artifact no checker ever ran -- the shape this runner's
# own self-test exists to prevent, arriving one level up, in the manifest instead of
# in a model. Wired here with its refutation arms. Only the shipped configuration is
# required to hold; each red arm is a design that loses consumer data, and the first
# of them is the one that reached published packages.
#
# READ ComplianceErasureOwner.tla's SCOPE BLOCK BEFORE CITING ANY ARM BELOW. It is
# bounded greenfield safety: two tenants, one subject, one erased handle. It models
# no provider implementation effects, no parallel caches, no crash recovery and no
# legacy deployment ordering, and a green here carries none of those.
# ---------------------------------------------------------------------------
# Renamed from mkcarm: a generator of that name is defined earlier in this file for the
# handle-vs-generation scoping arms. Both call groups used to resolve correctly ONLY because the second
# definition sat between them -- a shell function takes effect when it is executed, so moving either the
# definition or a call group would have silently generated arms with the wrong constants. The generator
# sed-substitutes into a copied module, so a missing argument is an empty substitution rather than an
# error, and the runner would have reported those arms EVALUATED with whatever the malformed config gave.
mkowner() { # name tenantqualified enforceowner pairledger
    cp "$HERE/ComplianceErasureOwner.tla" "$HERE/$1.tla"
    sed -i "s/MODULE ComplianceErasureOwner/MODULE $1/" "$HERE/$1.tla"
    cat > "$HERE/$1.cfg" <<EOF
SPECIFICATION Spec
CONSTANTS
    Tenants = {tenantA, tenantB}
    A = tenantA
    B = tenantB
    TenantQualified = $2
    EnforceOwner = $3
    PairLedger = $4
INVARIANT TypeOK
INVARIANT InvOtherOwner
INVARIANT InvRetained
INVARIANT InvReadOwner
INVARIANT InvNoFalseTombstone
INVARIANT InvLedgerSound
INVARIANT InvRepairable
INVARIANT InvRecordedOldRead
EOF
}

echo
echo "-- compliance erasure owner: the shipped design, and three that lose consumer data"
mkowner _C_Ships        TRUE  TRUE  TRUE
mkowner _C_SharedKey    FALSE TRUE  TRUE
mkowner _C_NoOwnerCheck TRUE  FALSE TRUE
mkowner _C_HandleLedger TRUE  TRUE  FALSE

run_arm _C_Ships        hold                "(tenant handle, owner enforced, pair ledger) <- SHIPS"        || fails=$((fails+1))
run_arm _C_SharedKey    InvOtherOwner       "(handle omits the tenant)  <- A's erasure DESTROYS B's key"   || fails=$((fails+1))
run_arm _C_NoOwnerCheck InvReadOwner        "(owner not enforced)       <- read served to a NON-OWNER"     || fails=$((fails+1))
run_arm _C_HandleLedger InvNoFalseTombstone "(ledger keyed by handle)   <- TOMBSTONE over live material"   || fails=$((fails+1))

# ---------------------------------------------------------------------------
# DISPATCH CONTEXT FLOW. How code acting for one dispatch reads per-message state, and how a dispatch
# it issues gets its parent, when the context reaches a handler as an epoch-checked HANDLE, contexts
# are pooled, and the ambient accessor exists only on a host that registers one.
#
# WRITTEN AT DESIGN TIME: no handler signature had changed when these arms first ran.
#
# ---- message context passed BY REFERENCE (the design ruled 2026-11-27; replaces the handle below) ----
# SECOND DRAFT, RE-REVIEWED: body sound, citable only for the narrow statement in the module header. READ DispatchContextByReference.tla's SCOPE AND LIMITS BEFORE CITING ANY ARM. A pass here says
# each arm gave its required answer; it does not say the model is adequate, and it has not been reviewed
# unless the module header says so. The defaults below ARE the design: no mark on the context, and nobody
# attempts to share one (a consumer obligation). The mark survives only as the DECLINED VARIANT arm.
mkcr() { # name "Constant=value ..." "invariants"
    local name="$1" overrides="$2" invariants="$3" kv key
    cp "$HERE/DispatchContextByReference.tla" "$HERE/$name.tla"
    sed -i "s/MODULE DispatchContextByReference/MODULE $name/" "$HERE/$name.tla"
    {
        echo "SPECIFICATION Spec"
        echo "CONSTANTS"
        echo "    D = {d1, d2, d3}"
        echo "    C = {c1, c2, c3}"
        for key in AccessorRegistered=FALSE PublishAll=TRUE 'InUse="ambient"' DisposedCheck=TRUE Revoke=TRUE \
                   PoolExclusive=TRUE SharedCell=FALSE AttemptSharedContext=FALSE AllowAccessorSet=FALSE \
                   AllowDetachedWrite=FALSE; do
            kv="$key"
            for o in $overrides; do
                [ "${o%%=*}" = "${key%%=*}" ] && kv="$o"
            done
            echo "    ${kv%%=*} = ${kv#*=}"
        done
        for inv in $invariants; do echo "INVARIANT $inv"; done
    } > "$HERE/$name.cfg"
}
CR_CLAIMED="TypeOK InvAwaitedReadOwn InvNoSpuriousRefusal InvAwaitedChild InvInactiveNeverUsed InvOneDispatchPerContext"
CR_CLAIMED_OPTIN="$CR_CLAIMED InvIntactFlowChild InvEndedAmbientNull"
echo "-- message context by reference (second draft, re-reviewed): claimed, mechanism-off, accepted gaps, declined variant, reachability"
mkcr _CR_Ships                       "" "$CR_CLAIMED"
mkcr _CR_OptIn                       "AccessorRegistered=TRUE" "$CR_CLAIMED_OPTIN"
mkcr _CR_OptInAttempt                "AccessorRegistered=TRUE AttemptSharedContext=TRUE" "TypeOK InvNoAwaitedOwnReuse InvEndedAmbientNull"
mkcr _CR_PoolNotExclusive            "PoolExclusive=FALSE" "TypeOK InvAwaitedReadOwn"
mkcr _CR_PoolTwoTenants              "PoolExclusive=FALSE" "TypeOK InvOneDispatchPerContext"
mkcr _CR_SharedCell                  "SharedCell=TRUE" "TypeOK InvAwaitedReadOwn"
mkcr _CR_NoDisposedCheck             "DisposedCheck=FALSE" "TypeOK InvInactiveNeverUsed"
mkcr _CR_NoRefusalAwaitedReuse       'AccessorRegistered=TRUE AttemptSharedContext=TRUE InUse="none"' "TypeOK InvNoAwaitedOwnReuse"
mkcr _CR_NoRevoke                    "AccessorRegistered=TRUE Revoke=FALSE" "TypeOK InvEndedAmbientNull"
mkcr _CR_SomeUnpublished             "AccessorRegistered=TRUE PublishAll=FALSE" "TypeOK InvIntactFlowChild"
mkcr _CR_SomeUnpublishedReuse        "AccessorRegistered=TRUE AttemptSharedContext=TRUE PublishAll=FALSE" "TypeOK InvNoAwaitedOwnReuse"
mkcr _CR_GapSharedTwoTenants         "AttemptSharedContext=TRUE" "TypeOK InvOneDispatchPerContext"
mkcr _CR_GapSharedRead               "AttemptSharedContext=TRUE" "TypeOK InvAwaitedReadOwn"
mkcr _CR_GapSharedAwaitedNoAccessor  "AttemptSharedContext=TRUE" "TypeOK InvNoAwaitedOwnReuse"
mkcr _CR_GapSharedOptIn              "AccessorRegistered=TRUE AttemptSharedContext=TRUE" "TypeOK InvOneDispatchPerContext"
mkcr _CR_GapAncestorShare            "AccessorRegistered=TRUE AttemptSharedContext=TRUE" "TypeOK InvNoAwaitedReuse"
mkcr _CR_GapSetterReuse              "AccessorRegistered=TRUE AttemptSharedContext=TRUE AllowAccessorSet=TRUE" "TypeOK InvNoAwaitedOwnReuse"
mkcr _CR_GapSetter                   "AccessorRegistered=TRUE AllowAccessorSet=TRUE" "TypeOK InvAwaitedReadOwn"
mkcr _CR_GapDetachedRead             "" "TypeOK InvDetachedNeverReadsOther"
mkcr _CR_GapDetachedIssue            "" "TypeOK InvNoWrongParent"
mkcr _CR_GapNoAccessor               "" "TypeOK InvNoUndeclaredRoot"
mkcr _CR_GapDetachedWrite            "AllowDetachedWrite=TRUE" "TypeOK InvAwaitedReadOwn"
mkcr _CR_DeclinedMarkClearedAtEnd    'AttemptSharedContext=TRUE InUse="mark"' "TypeOK InvOneDispatchPerContext"
mkcr _CR_R_OwnRead                   "" "TypeOK InvNoOwnRead"
mkcr _CR_R_Refusal                   "" "TypeOK InvNoRefusal"
mkcr _CR_R_InUseRefusal              "AccessorRegistered=TRUE AttemptSharedContext=TRUE" "TypeOK InvNoInUseRefusal"
mkcr _CR_R_Reuse                     "AccessorRegistered=TRUE AttemptSharedContext=TRUE" "TypeOK InvNoReuse"
mkcr _CR_R_RefChild                  "" "TypeOK InvNoRefChild"
mkcr _CR_R_Detached                  "" "TypeOK InvNoDetachedLive"
mkcr _CR_R_IntactFree                "AccessorRegistered=TRUE" "TypeOK InvNoIntactFree"
run_arm _CR_Ships                       hold                        "(context-by-reference CLAIMED: no accessor; one dispatch per context is the consumer's obligation   <- THE DESIGN AS RULED)" || fails=$((fails+1))
run_arm _CR_OptIn                       hold                        "(context-by-reference CLAIMED: accessor registered)" || fails=$((fails+1))
run_arm _CR_OptInAttempt                hold                        "(context-by-reference CLAIMED: accessor registered, sharing ATTEMPTED   <- an awaited issuer is refused its OWN context)" || fails=$((fails+1))
run_arm _CR_PoolNotExclusive            InvAwaitedReadOwn           "(context-by-reference MECHANISM OFF: pool hands out an active context   <- awaited code reads ANOTHER dispatch)" || fails=$((fails+1))
run_arm _CR_PoolTwoTenants              InvOneDispatchPerContext    "(context-by-reference MECHANISM OFF: pool hands out an active context   <- two dispatches on one context)" || fails=$((fails+1))
run_arm _CR_SharedCell                  InvAwaitedReadOwn           "(context-by-reference MECHANISM OFF: written into a shared handler)" || fails=$((fails+1))
run_arm _CR_NoDisposedCheck             InvInactiveNeverUsed        "(context-by-reference MECHANISM OFF: no disposed check   <- a returned context is USED)" || fails=$((fails+1))
run_arm _CR_NoRefusalAwaitedReuse       InvNoAwaitedOwnReuse        "(context-by-reference MECHANISM OFF: no in-use refusal, accessor on   <- an awaited issuer shares its own context)" || fails=$((fails+1))
run_arm _CR_NoRevoke                    InvEndedAmbientNull         "(context-by-reference MECHANISM OFF: accessor never revoked)" || fails=$((fails+1))
run_arm _CR_SomeUnpublished             InvIntactFlowChild          "(context-by-reference MECHANISM OFF: one dispatch not published   <- the 2026-11-26 regression)" || fails=$((fails+1))
run_arm _CR_SomeUnpublishedReuse        InvNoAwaitedOwnReuse        "(context-by-reference MECHANISM OFF: one dispatch not published   <- the refusal has no input)" || fails=$((fails+1))
run_arm _CR_GapSharedTwoTenants         InvOneDispatchPerContext    "(context-by-reference ACCEPTED GAP: sharing attempted, no accessor   <- two dispatches on one context, nothing refuses)" || fails=$((fails+1))
run_arm _CR_GapSharedRead               InvAwaitedReadOwn           "(context-by-reference ACCEPTED GAP: sharing attempted, no accessor   <- awaited code reads ANOTHER dispatch)" || fails=$((fails+1))
run_arm _CR_GapSharedAwaitedNoAccessor  InvNoAwaitedOwnReuse        "(context-by-reference ACCEPTED GAP: sharing attempted, no accessor   <- even an AWAITED issuer is not refused its own context)" || fails=$((fails+1))
run_arm _CR_GapSharedOptIn              InvOneDispatchPerContext    "(context-by-reference ACCEPTED GAP: sharing attempted, accessor on   <- the refusal does not cover it)" || fails=$((fails+1))
run_arm _CR_GapAncestorShare            InvNoAwaitedReuse           "(context-by-reference ACCEPTED GAP: an awaited issuer shares a context it holds that is not its own)" || fails=$((fails+1))
run_arm _CR_GapSetterReuse              InvNoAwaitedOwnReuse        "(context-by-reference ACCEPTED GAP: the accessor's public setter   <- the refusal loses its input)" || fails=$((fails+1))
run_arm _CR_GapSetter                   InvAwaitedReadOwn           "(context-by-reference ACCEPTED GAP: the accessor's public setter)" || fails=$((fails+1))
run_arm _CR_GapDetachedRead             InvDetachedNeverReadsOther  "(context-by-reference ACCEPTED GAP: un-awaited work reads a re-rented context)" || fails=$((fails+1))
run_arm _CR_GapDetachedIssue            InvNoWrongParent            "(context-by-reference ACCEPTED GAP: un-awaited work issues through a re-rented context   <- WRONG parent)" || fails=$((fails+1))
run_arm _CR_GapNoAccessor               InvNoUndeclaredRoot         "(context-by-reference ACCEPTED GAP: context-free with no ambient   <- undeclared root)" || fails=$((fails+1))
run_arm _CR_GapDetachedWrite            InvAwaitedReadOwn           "(context-by-reference ACCEPTED GAP: un-awaited work WRITES after its dispatch ended   <- corrupts the next dispatch)" || fails=$((fails+1))
run_arm _CR_DeclinedMarkClearedAtEnd    InvOneDispatchPerContext    "(context-by-reference DECLINED VARIANT: a mark cleared when the dispatch ENDS   <- does not hold either; it would have to be cleared by the return)" || fails=$((fails+1))
run_arm _CR_R_OwnRead                   InvNoOwnRead                "(context-by-reference REACHABLE: a read observes its own dispatch)" || fails=$((fails+1))
run_arm _CR_R_Refusal                   InvNoRefusal                "(context-by-reference REACHABLE: a use of a returned context is refused)" || fails=$((fails+1))
run_arm _CR_R_InUseRefusal              InvNoInUseRefusal           "(context-by-reference REACHABLE, opt-in: a dispatch on the calling flow's own context is refused)" || fails=$((fails+1))
run_arm _CR_R_Reuse                     InvNoReuse                  "(context-by-reference REACHABLE, opt-in: a dispatch on a held context that is NOT refused)" || fails=$((fails+1))
run_arm _CR_R_RefChild                  InvNoRefChild               "(context-by-reference REACHABLE: a child through the context)" || fails=$((fails+1))
run_arm _CR_R_Detached                  InvNoDetachedLive           "(context-by-reference REACHABLE: un-awaited work outlives its dispatch)" || fails=$((fails+1))
run_arm _CR_R_IntactFree                InvNoIntactFree             "(context-by-reference REACHABLE, opt-in: context-free from a running flow)" || fails=$((fails+1))

# THE DESIGN THESE ARMS MODEL WAS WITHDRAWN ON 2026-11-27 (the epoch-checked handle). They still run and
# still give their required answers, which says the MODEL is internally consistent and nothing about the
# handler contract. Do not cite them for it. No model of the replacement design exists yet.
#
# The lines below describe the drafts as they were written: this is now the THIRD draft, not the second.
#
# THIS IS THE SECOND DRAFT. The first was reviewed the day it was written and its HOLD arms were
# found vacuous: with the checked handle selected its read actions recorded a literal answer rather
# than resolving through the context's owner, so they held with the epoch bump, the revocation, the
# handle guard and the read check all removed. In this draft every read resolves through the owner,
# and each mechanism is a constant. The arms are grouped so that property is visible:
#
#   CLAIMED       the two configurations the design ships, against the invariants it claims
#   MECHANISM OFF one mechanism disabled per arm; each must turn a claimed invariant red, or the
#                 corresponding HOLD above is vacuous again
#   ATOMIC        what a one-step handle read would additionally give, and the mechanisms THAT needs
#   ACCEPTED GAP  invariants the design as ruled violates, carried as results rather than left out
#   REACHABLE     each claimed invariant's antecedent is reachable in the arm that claims it
#
# READ DispatchContextFlow.tla's SCOPE AND LIMITS BEFORE CITING ANY ARM BELOW. THE SECOND DRAFT HAS
# NOT BEEN REVIEWED.
mkdc() { # name "Constant=value ..." "invariants"
    local name="$1" overrides="$2" invariants="$3" kv key
    cp "$HERE/DispatchContextFlow.tla" "$HERE/$name.tla"
    sed -i "s/MODULE DispatchContextFlow/MODULE $name/" "$HERE/$name.tla"
    {
        echo "SPECIFICATION Spec"
        echo "CONSTANTS"
        echo "    D = {d1, d2, d3}"
        echo "    C = {c1, c2, c3}"
        for key in AccessorRegistered=FALSE 'PublishMode="all"' HandleChecked=TRUE AtomicRead=FALSE \
                   EpochBumped=TRUE Revoke=TRUE PoolExclusive=TRUE SharedCell=FALSE \
                   AllowSharedContext=FALSE AllowAccessorSet=FALSE; do
            kv="$key"
            for o in $overrides; do
                [ "${o%%=*}" = "${key%%=*}" ] && kv="$o"
            done
            echo "    ${kv%%=*} = ${kv#*=}"
        done
        for inv in $invariants; do echo "INVARIANT $inv"; done
    } > "$HERE/$name.cfg"
}

# InvIntactFlowChild is claimed only with the accessor registered: without one no flow is ever
# intact and it holds vacuously, which is the defect the review of the second draft found.
DC_CLAIMED="TypeOK InvAwaitedReadOwn InvNoSpuriousRefusal InvHandleChild InvLateCheckRefused InvNoWrongParent"
DC_CLAIMED_OPTIN="$DC_CLAIMED InvIntactFlowChild InvEndedAmbientNull"

echo
echo "-- dispatch context flow (WITHDRAWN DESIGN: the epoch-checked handle; third draft, kept as a record): claimed, mechanism-off, atomic, accepted gaps, reachability"
mkdc _DC_Ships                  ""                                             "$DC_CLAIMED"
mkdc _DC_OptIn                  "AccessorRegistered=TRUE"                      "$DC_CLAIMED_OPTIN"
mkdc _DC_PoolNotExclusive       "PoolExclusive=FALSE"                          "TypeOK InvAwaitedReadOwn"
mkdc _DC_SharedCell             "SharedCell=TRUE"                              "TypeOK InvAwaitedReadOwn"
mkdc _DC_SomeUnpublished        'AccessorRegistered=TRUE PublishMode="some"'   "TypeOK InvAwaitedReadOwn"
mkdc _DC_SomeUnpublishedLineage 'AccessorRegistered=TRUE PublishMode="some"'   "TypeOK InvIntactFlowChild"
mkdc _DC_RawParent              "HandleChecked=FALSE"                          "TypeOK InvHandleChild"
mkdc _DC_NoBumpParent           "EpochBumped=FALSE"                            "TypeOK InvHandleChild"
mkdc _DC_LateNoBump             "EpochBumped=FALSE"                            "TypeOK InvLateCheckRefused"
mkdc _DC_LateRaw                "HandleChecked=FALSE"                          "TypeOK InvLateCheckRefused"
mkdc _DC_NoRevokeAmbient        "AccessorRegistered=TRUE Revoke=FALSE"         "TypeOK InvEndedAmbientNull"
mkdc _DC_NoRevokeParent         "AccessorRegistered=TRUE Revoke=FALSE"         "TypeOK InvNoWrongParent"
mkdc _DC_SpuriousPool           "PoolExclusive=FALSE"                          "TypeOK InvNoSpuriousRefusal"
mkdc _DC_GapSharedRefusal       "AllowSharedContext=TRUE"                      "TypeOK InvNoSpuriousRefusal"
mkdc _DC_GapSetterLineage       "AccessorRegistered=TRUE AllowAccessorSet=TRUE" "TypeOK InvIntactFlowChild"
mkdc _DC_Atomic                 "AtomicRead=TRUE"                              "$DC_CLAIMED InvDetachedReadRefused"
mkdc _DC_AtomicOptIn            "AtomicRead=TRUE AccessorRegistered=TRUE"      "$DC_CLAIMED_OPTIN InvDetachedReadRefused"
mkdc _DC_AtomicNoBump           "AtomicRead=TRUE EpochBumped=FALSE"            "TypeOK InvDetachedReadRefused"
mkdc _DC_AtomicRaw              "AtomicRead=TRUE HandleChecked=FALSE"          "TypeOK InvDetachedReadRefused"
mkdc _DC_AtomicNoRevoke         "AtomicRead=TRUE AccessorRegistered=TRUE Revoke=FALSE" "TypeOK InvDetachedReadRefused"
mkdc _DC_GapRace                ""                                             "TypeOK InvDetachedReadRefused"
mkdc _DC_GapNoAccessor          ""                                             "TypeOK InvNoUndeclaredRoot"
mkdc _DC_GapDetached            "AccessorRegistered=TRUE"                      "TypeOK InvNoUndeclaredRoot"
mkdc _DC_GapSetter              "AccessorRegistered=TRUE AllowAccessorSet=TRUE" "TypeOK InvAwaitedReadOwn"
mkdc _DC_GapSharedContext       "AllowSharedContext=TRUE"                      "TypeOK InvAwaitedReadOwn"
mkdc _DC_R_OwnRead              ""                                             "TypeOK InvNoOwnRead"
mkdc _DC_R_Refusal              ""                                             "TypeOK InvNoRefusal"
mkdc _DC_R_HandleChild          ""                                             "TypeOK InvNoHandleChild"
mkdc _DC_R_Detached             ""                                             "TypeOK InvNoDetachedLive"
mkdc _DC_R_IntactFree           "AccessorRegistered=TRUE"                      "TypeOK InvNoIntactFree"
mkdc _DC_R_OptInOwnRead         "AccessorRegistered=TRUE"                      "TypeOK InvNoOwnRead"
mkdc _DC_R_OptInChild           "AccessorRegistered=TRUE"                      "TypeOK InvNoChild"

run_arm _DC_Ships                  hold                    "(context CLAIMED: no accessor, two-step checked handle)  <- THE DESIGN AS RULED"        || fails=$((fails+1))
run_arm _DC_OptIn                  hold                    "(context CLAIMED: accessor registered, all publish)      <- a host that opted in"       || fails=$((fails+1))
run_arm _DC_PoolNotExclusive       InvAwaitedReadOwn       "(context MECHANISM OFF: pool hands out a context in use)"                                || fails=$((fails+1))
run_arm _DC_SharedCell             InvAwaitedReadOwn       "(context MECHANISM OFF: written into a shared handler)   <- the Scoped property handler" || fails=$((fails+1))
run_arm _DC_SomeUnpublished        InvAwaitedReadOwn       "(context MECHANISM OFF: one dispatch not published)      <- reads its ISSUER's context"  || fails=$((fails+1))
run_arm _DC_SomeUnpublishedLineage InvIntactFlowChild      "(context MECHANISM OFF: one dispatch not published)      <- the 2026-11-26 regression"   || fails=$((fails+1))
run_arm _DC_RawParent              InvHandleChild          "(context MECHANISM OFF: child via an unchecked reference) <- WRONG parent"               || fails=$((fails+1))
run_arm _DC_NoBumpParent           InvHandleChild          "(context MECHANISM OFF: epoch never bumped)               <- stale handle dispatches"     || fails=$((fails+1))
run_arm _DC_LateNoBump             InvLateCheckRefused     "(context MECHANISM OFF: epoch never bumped)               <- a LATE check passes"        || fails=$((fails+1))
run_arm _DC_LateRaw                InvLateCheckRefused     "(context MECHANISM OFF: raw reference)                    <- a LATE check passes"        || fails=$((fails+1))
run_arm _DC_NoRevokeAmbient        InvEndedAmbientNull     "(context MECHANISM OFF: accessor never revoked)           <- ended dispatch still ambient" || fails=$((fails+1))
run_arm _DC_NoRevokeParent         InvNoWrongParent        "(context MECHANISM OFF: accessor never revoked)           <- WRONG parent"               || fails=$((fails+1))
run_arm _DC_SpuriousPool           InvNoSpuriousRefusal    "(context MECHANISM OFF: pool hands out a context in use)  <- awaited code REFUSED"       || fails=$((fails+1))
run_arm _DC_GapSharedRefusal       InvNoSpuriousRefusal    "(context ACCEPTED GAP: second dispatch ON a context in use) <- awaited code REFUSED"     || fails=$((fails+1))
run_arm _DC_GapSetterLineage       InvIntactFlowChild      "(context ACCEPTED GAP: the accessor's public setter)       <- child of the WRONG dispatch" || fails=$((fails+1))
run_arm _DC_Atomic                 hold                    "(context ATOMIC: one-step handle read)                    <- the declined stricter handle" || fails=$((fails+1))
run_arm _DC_AtomicOptIn            hold                    "(context ATOMIC: one-step read, accessor registered)"                                     || fails=$((fails+1))
run_arm _DC_AtomicNoBump           InvDetachedReadRefused  "(context ATOMIC, epoch never bumped)                      <- reads ANOTHER dispatch"      || fails=$((fails+1))
run_arm _DC_AtomicRaw              InvDetachedReadRefused  "(context ATOMIC, raw reference)                           <- reads ANOTHER dispatch"      || fails=$((fails+1))
run_arm _DC_AtomicNoRevoke         InvDetachedReadRefused  "(context ATOMIC, accessor never revoked)                  <- reads ANOTHER dispatch"      || fails=$((fails+1))
run_arm _DC_GapRace                InvDetachedReadRefused  "(context ACCEPTED GAP: check passes, context returned, use reads another)"                || fails=$((fails+1))
run_arm _DC_GapNoAccessor          InvNoUndeclaredRoot     "(context ACCEPTED GAP: context-free with no ambient)      <- undeclared root"             || fails=$((fails+1))
run_arm _DC_GapDetached            InvNoUndeclaredRoot     "(context ACCEPTED GAP: context-free from un-awaited work) <- undeclared root"             || fails=$((fails+1))
run_arm _DC_GapSetter              InvAwaitedReadOwn       "(context ACCEPTED GAP: the accessor's public setter)"                                     || fails=$((fails+1))
run_arm _DC_GapSharedContext       InvAwaitedReadOwn       "(context ACCEPTED GAP: a second dispatch ON a context in use)"                            || fails=$((fails+1))
run_arm _DC_R_OwnRead              InvNoOwnRead            "(context REACHABLE: a read observes its own dispatch)"                                    || fails=$((fails+1))
run_arm _DC_R_Refusal              InvNoRefusal            "(context REACHABLE: a stale handle is refused)"                                           || fails=$((fails+1))
run_arm _DC_R_HandleChild          InvNoHandleChild        "(context REACHABLE: a child through a handle)"                                            || fails=$((fails+1))
run_arm _DC_R_Detached             InvNoDetachedLive       "(context REACHABLE: un-awaited work outlives its dispatch)"                               || fails=$((fails+1))
run_arm _DC_R_IntactFree           InvNoIntactFree         "(context REACHABLE, opt-in: context-free from a running flow)"                            || fails=$((fails+1))
run_arm _DC_R_OptInOwnRead         InvNoOwnRead            "(context REACHABLE, opt-in: a read observes its own dispatch)"                            || fails=$((fails+1))
run_arm _DC_R_OptInChild           InvNoChild              "(context REACHABLE, opt-in: a child exists)"                                              || fails=$((fails+1))

# ---------------------------------------------------------------------------
# RETENTION DECLARATION VIEW. Retention declarations live in each instance's own CODE,
# so during a rolling deploy that ADDS one, an instance on the previous version believes
# nothing is retained and destroys key material the deploy declares kept -- then
# certifies it Completed, because by its own view it was right. A deployment-wide record
# plus a comparison immediately before the destruction is what lets a stale instance
# discover it is behind and withhold the irreversible act.
#
# WRITTEN AT DESIGN TIME, WHICH IS WHAT MAKES IT WORTH ANYTHING: the predicate it checks
# was RULED WRONG ONCE already and corrected by a counterexample found by hand. The
# _R_Subset arm is that counterexample, mechanised, so the refuted predicate cannot come
# back quietly. One arm per mechanism, because they fail for different reasons.
#
# READ RetentionDeclarationView.tla's SCOPE AND LIMITS BEFORE CITING ANY ARM BELOW. It
# models one deploy generation reaching a fleet, not a sequence of deploys, and it models
# the destruction as ATOMIC with its own gate check -- the split check-then-act across N
# keys is refuted separately by _P_LoopPerKey above and a green here does not cover it.
mkrdv() { # name strictsubset latchonprefix invariant [spareonunion, default FALSE = shipped]
    cp "$HERE/RetentionDeclarationView.tla" "$HERE/$1.tla"
    sed -i "s/MODULE RetentionDeclarationView/MODULE $1/" "$HERE/$1.tla"
    cat > "$HERE/$1.cfg" <<EOF
SPECIFICATION Spec
CONSTANTS
    Types = {tA, tB, tC}
    Instances = {i1, i2}
    UseStrictSubset = $2
    LatchOnPrefix = $3
    SpareOnUnion = ${5:-FALSE}
INVARIANT TypeOK
INVARIANT $4
EOF
}

echo
echo "-- retention declaration view: the shipped predicate, the refuted one, and the latch"
mkrdv _R_Ships    FALSE FALSE InvNoRetainedDestroyed
mkrdv _R_Subset   TRUE  FALSE InvNoRetainedDestroyed
mkrdv _R_Prefix   FALSE TRUE  InvNoRetainedDestroyed
mkrdv _R_Witness  FALSE FALSE InvNothingIsEverDestroyed
mkrdv _R_AllDecl  FALSE FALSE InvNoDeclaredTypeDestroyed
mkrdv _R_Union    FALSE FALSE InvNoDeclaredTypeDestroyed TRUE
mkrdv _R_UnionKnown FALSE FALSE InvNoRetainedDestroyed   TRUE

run_arm _R_Ships   hold                       "(containment, latch on full success) <- SHIPS"                   || fails=$((fails+1))
run_arm _R_Subset  InvNoRetainedDestroyed     "(local set a STRICT SUBSET of the record) <- REFUTED: destroys it" || fails=$((fails+1))
run_arm _R_Prefix  InvNoRetainedDestroyed     "(latch closes on a PREFIX) <- an unrecorded pair has NO TELL"     || fails=$((fails+1))
run_arm _R_Witness InvNothingIsEverDestroyed  "(an erasure is still REACHABLE -- non-vacuity)"                   || fails=$((fails+1))
# THIS ARM IS A MECHANISED DEFECT, NOT A REGRESSION GUARD, and the distinction is the whole
# point of it. Its required answer is a VIOLATION against the SHIPPED predicate: when nothing
# ever advances, the record stays empty, containment holds trivially, and a type another
# instance declares retained is destroyed -- while InvNoRetainedDestroyed still HOLDS, because
# breach only accumulates once some instance has advanced. The narrower invariant is blind to
# this by construction. When the ruled spare-on-union predicate lands, THIS arm flips to `hold`
# and becomes the guard; until then a green run here includes an arm whose required answer
# records an open catastrophic defect.
run_arm _R_AllDecl InvNoDeclaredTypeDestroyed "(nothing ever advances) <- OPEN DEFECT: destroys a declared type" || fails=$((fails+1))

# A REFUTED GRANULARITY, KEPT SO IT CANNOT COME BACK QUIETLY. Per-type key sparing is NOT the
# shipped direction and must not be implemented: the requirements owner withdrew it the same day,
# because the WHOLE-REQUEST gate is what makes the key decision and the row decision incapable of
# disagreeing, and that coupling is a safety property rather than a simplification. A per-type
# predicate spares the key while the contributors tombstone the rows -- measured, the event-store
# contributor skips the snapshot delete, the tombstone and the read-model clear together keyed on
# the LOCAL registry -- so the spared key protects data that has already been deleted.
#
# SUPERSEDED COMMENT, quoted so anyone who absorbed it recognises it: "THE RULED FIX, MODELLED AT
# DESIGN TIME ... which is why the startup refusal is a SEPARATE and NECESSARY piece of work ...
# this bead must not be closed on spare-on-union alone", closing with the claim that this arm
# "flips to `hold` and becomes the guard" once the predicate lands. IT WILL NOT. The predicate is
# withdrawn, so this arm stays a violation permanently and is evidence about a REFUTED option, in
# the same role as the _R_Subset arm beside it.
#
# WHAT IT STILL ESTABLISHES, and the reason it is worth its runtime: the predicate change alone
# never closed the never-advanced case. With an empty record every type falls outside the spare
# set, so the catastrophic deployment stayed catastrophic. That is why the startup refusal was a
# separate and necessary piece of work rather than a stopgap, and it remains the arm that stops
# this seam being closed on a predicate swap.
run_arm _R_Union   InvNoDeclaredTypeDestroyed "(per-type spare, nothing advanced) <- REFUTED GRANULARITY: still violates" || fails=$((fails+1))

# WHAT SPARE-ON-UNION DOES BUY, stated as the arm that HOLDS: it never destroys a type the
# record was carrying, so it is at least as safe as containment-refusal exactly where
# containment-refusal was doing work -- while deciding PER TYPE instead of refusing the whole
# erasure, which is the liveness defect that makes a rollback withhold forever. Safety kept,
# liveness recovered, residual hole narrowed to what no process ever wrote.
run_arm _R_UnionKnown hold                    "(per-type spare) <- REFUTED GRANULARITY: safe only where the record KNEW"        || fails=$((fails+1))

# ---------------------------------------------------------------------------
# SUBJECT KEY OBLIGATION PARTITION. A key handle must determine the OBLIGATION
# CLASS of everything encrypted under it, because an erasure decides per handle
# while the law binds per class. The shipped derivation widens onto a per-type
# handle only for a type declared AT WRITE TIME, so every undeclared type and
# every non-aggregate field share one handle -- and once a retention is declared
# later, that one handle must be both destroyed and spared.
#
# EACH REFUTED ARM CHECKS ONLY THE INVARIANT IT MUST VIOLATE. The shipped
# derivation breaks more than one property at once, and an arm that could report
# either of two violations would flap between them; naming one invariant per arm
# makes each claim precise and each failure attributable.
# ---------------------------------------------------------------------------
mkparm() { # name tenants widen writeahead enumledger claim refusespare fence tworow atomicattest  invariant...
    local name="$1" tn="$2" widen="$3" wa="$4" enum="$5" claim="$6" rsd="$7" fence="$8"
    local tworow="$9"; shift 9
    local atomic="$1" whole="$2"; shift 2
    cp "$HERE/SubjectKeyObligationPartition.tla" "$HERE/$name.tla"
    sed -i "s/MODULE SubjectKeyObligationPartition/MODULE $name/" "$HERE/$name.tla"
    {
        echo "SPECIFICATION Spec"
        echo "CONSTANTS"
        echo "    Tenants = $tn"
        # An arm variable for the same reason ARM_REQUESTS is one: the per-subject-claim arms
        # need ONE type to stay tractable at two requests, and every other arm needs two.
        echo "    Types = ${ARM_TYPES:-{typeT, typeU\}}"
        echo "    Bot = classNone"
        echo "    Owner = tenantA"
        echo "    Requests = $ARM_REQUESTS"
        echo "    WidenAlways = $widen"
        echo "    WriteAhead = $wa"
        echo "    EnumerateFromLedger = $enum"
        echo "    SubjectClaim = $claim"
        echo "    RefuseSpareOfDestroyed = $rsd"
        echo "    RegistryFence = $fence"
        echo "    TwoStateRow = $tworow"
        echo "    AtomicAttestation = $atomic"
        echo "    AttestWholeLedger = $whole"
        # Defaults to the GRANT, so every arm written before the destruction was splittable keeps
        # its exact meaning. Only the two per-key arms turn it off.
        echo "    AtomicDestruction = ${ARM_ATOMIC_DESTROY:-TRUE}"
        echo "INVARIANT TypeOK"
        for inv in "$@"; do echo "INVARIANT $inv"; done
    } > "$HERE/$name.cfg"
}

echo
echo "-- subject key obligation partition: the proposed design, and six that lose consumer data"
#        name                tenants              widen wa    enum  claim rsd     invariants
# Requests per arm. Two concurrent requests by default; the two-tenant arms narrow it to one,
# because two tenants x two requests x the history variables does not terminate (see below).
ARM_REQUESTS='{e1, e2}'

# THE DESIGN, NOT WHAT SHIPS: all SIX mechanisms on, every safety invariant checked, exhaustive.
# The arm keeps the name _P_Ships for history. Mechanisms 4 and 5 (the per-class claim and the
# destroyed check) are NOT in the shipped code, which claims per REQUEST; the configuration that
# ships is _P_NoClaimNoCheck below, and its required answer is a VIOLATION. Citing this arm as
# evidence about shipped behaviour is wrong.
# NOTE ON InvNoRetainedLoss WHEREVER IT APPEARS BELOW: it is ENTAILED by mechanism 5's Certify
# guard (see the retired-arm note further down), so its presence in a HOLD arm's invariant list
# adds nothing. It is kept only because it still DISCRIMINATES when mechanism 5 is off, which is
# what _P_NoClaimNoCheck and _P_NoDestroyedCheck use it for. Do not read it as evidence in a
# green arm.
mkparm _P_Ships             "{tenantA}"           TRUE  TRUE  TRUE  TRUE  TRUE  TRUE    TRUE  TRUE    TRUE    InvPartition InvNoFalseErasure InvNoRetainedLoss InvEnumComplete InvNoSpareDestroyed InvNoRetainedDestruction
# Each arm below turns exactly ONE mechanism off and names the invariant that must then FAIL.
# An arm that cannot refute the design without its mechanism is not evidence the mechanism is needed.
mkparm _P_HeadAlgo          "{tenantA, tenantB}"  FALSE FALSE FALSE TRUE  TRUE  TRUE    TRUE  TRUE    TRUE    InvPartition
# MECHANISM 1 ALONE off, every other mechanism ON, checked against SAFETY-2'. This arm did not
# exist, and its absence is why the shipped derivation was refuted only on InvPartition -- which
# needs TWO classes to share the plain handle. With ONE declared class under the plain handle,
# nothing fired at all. This is the arm that refutes the shipped algorithm on the property the
# guarantee actually makes.
mkparm _P_NoWiden           "{tenantA}"           FALSE TRUE  TRUE  TRUE  TRUE  TRUE    TRUE  TRUE    TRUE    InvNoRetainedDestruction
mkparm _P_MintFirst         "{tenantA}"           TRUE  FALSE TRUE  TRUE  TRUE  TRUE    TRUE  TRUE    TRUE    InvEnumComplete
# MECHANISM 8 IS OFF HERE TOO, AND THAT IS A FINDING RATHER THAN A CONVENIENCE. With it on, this arm
# HOLDS: the whole-ledger attestation catches an omitted handle even when the enumeration never had it,
# so mechanism 3's necessity for THIS invariant stops being demonstrable. Mechanism 8 subsumes mechanism
# 3 for false-erasure safety -- it does not subsume it for COMPLETENESS, because an omitted handle is
# still never destroyed, only detected, and no invariant here separates destroyed from detected. So the
# arm turns both off and attributes the violation to the pair, which is the honest claim. Leaving it with
# 8 on and flipping it to expect a hold would have recorded the rescue and lost the refutation.
mkparm _P_NoLedger          "{tenantA}"           TRUE  TRUE  FALSE TRUE  TRUE  TRUE    TRUE  TRUE    FALSE   InvNoFalseErasure
mkparm _P_NoDestroyedCheck  "{tenantA}"           TRUE  TRUE  TRUE  TRUE  FALSE TRUE    TRUE  TRUE    TRUE    InvNoSpareDestroyed
# MECHANISM 6. The registry is not versioned, so a stale instance cannot know it is stale.
# This is what EVERY shipped version does, and what every earlier revision of this design did.
mkparm _P_NoFence           "{tenantA}"           TRUE  TRUE  TRUE  TRUE  TRUE  FALSE   TRUE  TRUE    TRUE    InvNoRetainedDestruction
# _P_NoClaimOnly WAS HERE AND IS RETIRED AS UNSATISFIABLE. Recorded rather than deleted
# silently, because the next person will want to add it back.
#
# It set mechanism 4 off with 5 and 6 on and expected InvNoRetainedLoss to be VIOLATED. That
# invariant CANNOT be violated under any setting of claim, fence, widening or ledger: Certify is
# guarded by `spared[r] \cap destroyed = {}` and the SAME action sets dac'[r] = destroyed from the
# same unprimed state, so spared[r] \cap dac[r] = {} in the successor and neither changes again for
# a certified request. The invariant is ENTAILED BY THE ENABLING CONDITION of the only action that
# can make its antecedent true -- the "invariant implied by its own constraints" case, one level
# over from a type constraint.
#
# The arm was briefly flipped to expect `hold`. That was WRONG and is the error this comment
# exists to prevent: an arm expecting a hold on an entailed invariant is a permanent false green.
# A correct FAIL is worth more than a green that cannot fail.
#
# MECHANISM 4'S SAFETY NECESSITY IS NOW MEASURED, AND THE ANSWER IS THAT IT IS NOT NECESSARY --
# see the _P_ClaimTwoReq* arms below. This paragraph previously read "UNMEASURED, not disproved. The
# arm that can settle it is the TWO-REQUEST per-key destruction arm (_P_LoopTwoReq below)", and that
# forward reference was to an arm THAT DOES NOT EXIST ANYWHERE IN THIS FILE -- a promise a reader
# would go looking for and not find.
#
# It also named the wrong experiment. A two-request arm with the destruction SPLIT violates
# InvNoRetainedDestructionPerKey, which is the N=1 check-then-act the one-request arms already
# attribute to the split; TLC reports the first violated invariant, so that violation MASKS anything
# the arm could say about the claim. Measured: with the split and two requests the arm goes red at
# depth 8 regardless of the claim setting. The claim question is therefore asked with the destruction
# ATOMIC, which excludes the known defect and leaves the cross-request interference as the only
# hazard left in the arm.
#
# ---------------------------------------------------------------------------
# THE PER-KEY ARM EXISTS NOW. ITS FIRST WRITE-UP ATTRIBUTED THE FINDING TO THE FENCE AND THAT WAS
# WRONG -- CORRECTED BY MEASUREMENT, AND THE CORRECTION IS THE INTERESTING PART.
#
# Superseded, quoted so anyone who absorbed it recognises it: "_P_LoopPerKey answers the FENCE
# question ... and the answer is NO", and "a retention declared mid-loop is invisible to the keys
# that have not gone yet".
#
# BOTH ARE WRONG, FOR THE SAME REASON. Measured: RegistryFence = FALSE with the split violates
# IDENTICALLY, at the same trace length. The fence excludes a declaration arriving between
# ReadRegistry and BeginDestroy and excludes nothing arriving after BeginDestroy, and the violation
# uses the second window. So the fence is IRRELEVANT to this property, and the first write-up could
# not have known either way -- NEITHER of its arms varied the fence. An arm set that holds a
# variable fixed measures nothing about it, however confident the prose.
#
# THE DISCRIMINATOR IS THE ATOMICITY OF THE DESTRUCTION, and _P_LoopNoFence below measures the
# fence's irrelevance rather than asserting it.
#
# AND THE VIOLATION IS A CHECK-THEN-ACT AT N=1. The counterexample contains ONE key: the window is
# between the fence check in BeginDestroy and the FIRST DestroyOne, not between two keys. The defect
# does not scale with N; only the window does. That distinction decides the fix, which is why it is
# laboured here.
#
# MECHANISM 4's SAFETY NECESSITY IS STILL UNMEASURED and this arm does not measure it: SubjectClaim
# enters only through Enumerate's guard SubjectClaim => ActiveRequests = {}, and with one request
# that guard holds on both settings, so it cannot affect any one-request trace. Independence by
# construction. Do not read a red _P_LoopPerKey as evidence about the per-subject claim.
#
# NO FENCE-SHAPED FIX EXISTS, and this was measured BEFORE anyone built one. Re-checking the
# registry inside DestroyOne's own GUARD holds over ~200,000 states -- and it is a GRANT, the same
# one AtomicDestruction exists to prevent: a TLA+ guard is evaluated atomically with its action, so
# it makes the in-process registry read and the external key destruction one indivisible step,
# which the implementation cannot do. Written honestly, as its own action before the destruction,
# it VIOLATES again one step later. The obligation read and the irreversible destruction are two
# actions in any faithful model, so a declaration arriving between them is reachable at N=1.
#
# WHAT THE DESIGN OWES IS THEREFORE A BOUND AND AN OUTCOME, NOT AN INVARIANT: detect the conflict at
# the next key, stop the loop, keep a Completed certificate unreachable, and record how many keys
# had already gone. The implementation already says exactly this, in prose, for LEGAL HOLDS --
# Erasure/ErasureService.cs:1194-1201, "some window is irreducible ... bound the window to a SINGLE
# key ... and make the conflict LOUD". The retention obligation has the same shape and is read once
# from a frozen snapshot OUTSIDE the loop. One obligation bounded and loud, its sibling unbounded
# and silent.
#
# REACHABILITY. The weakest sufficient premise is that an operator declared a retention while an
# erasure was in flight: `decl` is the WORLD's obligation state, not the destroying process's view
# of it, and a compliance property conditioned on what the actor happened to believe is
# self-certifying -- which is the objection this model's own SCOPE raises against spared[r]. The
# shipped registry being frozen from IOptions means a stale process cannot OBSERVE the change,
# which is why the rolling-deploy case is an illustration here and not the load-bearing clause.
# ---------------------------------------------------------------------------

# Mechanisms 4 AND 5 both off -- the configuration that ships today.
mkparm _P_NoClaimNoCheck    "{tenantA}"           TRUE  TRUE  TRUE  FALSE FALSE TRUE    TRUE  TRUE    TRUE    InvNoRetainedLoss
# Requirement #2 of the spec demands two tenants and two types; before this, only _P_HeadAlgo
# honoured it, so the shipped arm never reached a declaration held by a NON-OWNING tenant.
#
# SCOPED TO ONE REQUEST, DELIBERATELY. Two tenants x two requests x the writtenAtDestroy history
# variable does not terminate -- and an arm that cannot finish makes this whole suite unusable,
# which is worse than not having it. Nothing needs the cross-product: the tenant-blind axis is
# about whether a declaration held by a NON-OWNING tenant moves the handle, which one request
# exercises fully, and concurrency between requests is exercised by the one-tenant arms above.
# Measured: HOLDS, 333,567 distinct states, depth 14.
ARM_REQUESTS='{e1}'
mkparm _P_TwoTenants1Req    "{tenantA, tenantB}"  TRUE  TRUE  TRUE  TRUE  TRUE  TRUE    TRUE  TRUE    TRUE    InvPartition InvNoFalseErasure InvNoRetainedLoss InvEnumComplete InvNoSpareDestroyed InvNoRetainedDestruction
# Its refuting partner at two tenants: a declaration held by the OTHER tenant must not be what
# decides this subject's handle. Measured: VIOLATED, depth 7, 6,912 states.
mkparm _P_NoWiden2Ten       "{tenantA, tenantB}"  FALSE TRUE  TRUE  TRUE  TRUE  TRUE    TRUE  TRUE    TRUE    InvNoRetainedDestruction
ARM_REQUESTS='{e1, e2}'
# Required VIOLATED: without it every safety invariant is satisfied by a design that always
# reports a concurrent write and erases nothing -- safe, useless, and green.
mkparm _P_Witness           "{tenantA}"           TRUE  TRUE  TRUE  TRUE  TRUE  TRUE    TRUE  TRUE    TRUE    InvNeverUsefulCertify

# PER-KEY DESTRUCTION. Set and restored explicitly, following this file's own idiom for
# ARM_REQUESTS rather than an inline `VAR=x mkparm`, whose scoping across a function call is a
# bash version question nobody should have to answer while reading an arm set.
#
# ALL THREE HOLD THE REQUEST SET AT ONE. The first version of this pair compared a one-request
# split against a TWO-request atomic arm, so it varied the grant AND the request count and
# attributed the hold to neither. Corrected after a reviewer ran the one-variable version.
ARM_REQUESTS='{e1}'
ARM_ATOMIC_DESTROY=FALSE
mkparm _P_LoopPerKey        "{tenantA}"           TRUE  TRUE  TRUE  TRUE  TRUE  TRUE    TRUE  TRUE    TRUE    InvNoRetainedDestructionPerKey
# The fence OFF, everything else identical to the arm above. It exists to MEASURE that the fence is
# irrelevant to this property rather than to leave that as a sentence: both arms violate, so no
# reader can attribute the violation to the fence, and no future edit can quietly make the fence
# load-bearing without one of these two changing answer.
mkparm _P_LoopNoFence       "{tenantA}"           TRUE  TRUE  TRUE  TRUE  TRUE  FALSE   TRUE  TRUE    TRUE    InvNoRetainedDestructionPerKey
ARM_ATOMIC_DESTROY=TRUE
mkparm _P_LoopAtomicGrant   "{tenantA}"           TRUE  TRUE  TRUE  TRUE  TRUE  TRUE    TRUE  TRUE    TRUE    InvNoRetainedDestructionPerKey
unset ARM_ATOMIC_DESTROY
ARM_REQUESTS='{e1, e2}'

# ---------------------------------------------------------------------------
# THE PER-SUBJECT CLAIM (mechanism 4). Two requests on one subject, destruction ATOMIC so the
# split's own defect cannot mask the answer, and ONE type so the arm terminates: at two types the
# claim-off arm reaches 12,866,388 distinct states, which is tractable but too slow to put in front
# of every reader. Both bounds were measured and AGREE, which is why the cheap one is wired.
#
# THE ANSWER IS THAT THE CLAIM IS NOT WHAT PROTECTS THIS PROPERTY. Both settings HOLD; the claim
# prunes the state space about 2.8x and changes no answer. What protects it is mechanism 5, and the
# CONTROL arm is what establishes that rather than asserting it: with mechanism 5 off and the claim
# still off, the same invariant is VIOLATED. Without that arm the two holds would be a green that
# cannot fail, which is the artifact the rigor rule refuses.
#
# So an implementer must NOT treat the per-subject claim as a safety mechanism for a spared handle.
# Whatever else it buys -- duplicate work, certificate clarity, liveness -- is not measured here.
ARM_TYPES='{typeT}'
#        name                  tenants      widen wa   enum claim rsd   fence tworow atomic whole
mkparm _P_ClaimTwoReqOn     "{tenantA}"     TRUE  TRUE TRUE TRUE  TRUE  TRUE  TRUE   TRUE   TRUE   InvNoSpareDestroyed
mkparm _P_ClaimTwoReqOff    "{tenantA}"     TRUE  TRUE TRUE FALSE TRUE  TRUE  TRUE   TRUE   TRUE   InvNoSpareDestroyed
mkparm _P_ClaimTwoReqCtl    "{tenantA}"     TRUE  TRUE TRUE FALSE FALSE TRUE  TRUE   TRUE   TRUE   InvNoSpareDestroyed
unset ARM_TYPES

# THE THREE ARMS THIS MODULE OWED, and the first of them is the one that was asked for by name.
#
# _P_WriteDuringErasure -- every mechanism 1-6 ON and mechanism 7 OFF, which is the shipped shape
# before the two-state row. It MUST VIOLATE InvNoFalseErasure: Step1 writes the row, the erasure
# enumerates and destroys, Step2 then mints the key, and the certificate attests an erasure over
# live material. This is the arm the two removed grants were suppressing -- grant 1 re-read the
# ledger at Certify so the late row was inside the coverage check, and grant 2 barred certification
# while any write was mid-flight. Neither is something the code does. If this arm ever comes back
# GREEN, the model has reacquired a grant and the arm is the evidence, not the defect.
mkparm _P_WriteDuringErasure "{tenantA}"          TRUE  TRUE  TRUE  TRUE  TRUE  TRUE    FALSE TRUE    TRUE    InvNoFalseErasure

# _P_SplitAttest -- mechanism 7 ON, but the attestation re-read and the certificate are TWO actions,
# which is what the implementation actually does (two awaited calls with nothing between them).
# It MUST VIOLATE InvNoFalseErasure: a row written between the re-read and the write is observed by
# neither. So mechanism 7 DETECTS a concurrent write and does not EXCLUDE one, and the gap is this
# arm rather than a sentence. The shipped arm holds only under AtomicAttestation = TRUE, and that
# constant exists so the grant is visible instead of being built into Certify's shape.
mkparm _P_SplitAttest       "{tenantA}"           TRUE  TRUE  TRUE  TRUE  TRUE  TRUE    TRUE  FALSE   TRUE    InvNoFalseErasure

# _P_PendingLiveness -- the liveness partner, and without it the two arms above are satisfied by a
# design that reports a concurrent write for every request and erases nothing: safe, useless, green.
# Mechanism 7 ON, atomicity ON, and InvNeverUsefulCertify REQUIRED VIOLATED, which means a USEFUL
# certificate is still reachable once no write is pending. A pending row must block certification;
# it must not make certification unreachable.
mkparm _P_PendingLiveness   "{tenantA}"           TRUE  TRUE  TRUE  TRUE  TRUE  TRUE    TRUE  TRUE    TRUE    InvNeverUsefulCertify

# MECHANISM 8 OFF, every other mechanism ON. THIS WAS THE SHIPPED CONFIGURATION AND NO LONGER IS -- the
# attestation now probes the ledger -- so read it as the refutation of the design WITHOUT mechanism 8,
# which is what it has always measured, and not as a description of the current code. It MUST
# VIOLATE InvNoFalseErasure: a write whose row and mint BOTH land between the enumeration and the
# attestation is in no set the implementation examines -- not enumerated, so the coverage check misses
# it; not destroyed, so the re-mint probe misses it; not pending, because its mint completed, so the
# two-state row misses it too. This arm is what the two removed grants were suppressing, and it is the
# reason the shipped-design arms went red the moment they came off.
mkparm _P_AttestEnumOnly    "{tenantA}"           TRUE  TRUE  TRUE  TRUE  TRUE  TRUE    TRUE  TRUE    FALSE   InvNoFalseErasure

run_arm _P_Ships            hold                   "(per-class, write-ahead, ledger, claim, check) <- THE DESIGN, NOT SHIPPED" || fails=$((fails+1))
run_arm _P_HeadAlgo         InvPartition           "(widen only when declared)  <- PROPOSED/REFUTED: ONE HANDLE, TWO OBLIGATIONS" || fails=$((fails+1))
run_arm _P_NoWiden          InvNoRetainedDestruction "(widen only when declared) <- PROPOSED/REFUTED: RETAINED DATA DESTROYED"   || fails=$((fails+1))
run_arm _P_MintFirst        InvEnumComplete        "(mint, then record)         <- a key NOTHING ENUMERATES"           || fails=$((fails+1))
run_arm _P_NoLedger         InvNoFalseErasure      "(re-derive from inventory)  <- an omitted handle CERTIFIED ERASED" || fails=$((fails+1))
run_arm _P_NoClaimNoCheck   InvNoRetainedLoss      "(per-REQUEST claim)         <- SHIPS: RETAINED DATA DESTROYED"     || fails=$((fails+1))
run_arm _P_NoDestroyedCheck InvNoSpareDestroyed    "(spare without checking)    <- SPARES WHAT IS ALREADY GONE"        || fails=$((fails+1))
run_arm _P_NoFence          InvNoRetainedDestruction "(registry not versioned)  <- SHIPS: A STALE INSTANCE DESTROYS IT" || fails=$((fails+1))
run_arm _P_TwoTenants1Req   hold                   "(the design, TWO tenants)   <- requirement #2, 1 request (scoped)" || fails=$((fails+1))
run_arm _P_NoWiden2Ten      InvNoRetainedDestruction "(widen when declared, 2 ten) <- a FOREIGN declaration decides it"  || fails=$((fails+1))
run_arm _P_Witness          InvNeverUsefulCertify  "(a USEFUL certificate is reachable -- non-vacuity)"                || fails=$((fails+1))
run_arm _P_WriteDuringErasure InvNoFalseErasure   "(no two-state row)         <- WRITE AFTER THE ENUMERATION, CERTIFIED" || fails=$((fails+1))
run_arm _P_SplitAttest      InvNoFalseErasure      "(re-read and write split)  <- SHIPS: DETECTS, DOES NOT EXCLUDE"     || fails=$((fails+1))
run_arm _P_PendingLiveness  InvNeverUsefulCertify  "(a pending row blocks, and does not DEADLOCK -- liveness)"          || fails=$((fails+1))
run_arm _P_AttestEnumOnly   InvNoFalseErasure      "(attest only what was enumerated) <- A WHOLE WRITE MISSED"       || fails=$((fails+1))
run_arm _P_LoopPerKey       InvNoRetainedDestructionPerKey "(split destruction, fence ON)  <- CHECK-THEN-ACT, AT ONE KEY"   || fails=$((fails+1))
run_arm _P_LoopNoFence      InvNoRetainedDestructionPerKey "(split destruction, fence OFF) <- IDENTICAL: the fence is irrelevant" || fails=$((fails+1))
# NOT a non-vacuity control, and it must not be read as one: retainedKill is written only by
# DestroyOne, which is guarded ~AtomicDestruction, so under the grant the set is empty BY
# CONSTRUCTION and this arm is a green that cannot fail. It is the differential partner that
# isolates the split -- one variable apart from _P_LoopPerKey. The non-vacuity evidence for the
# property is that _P_LoopPerKey goes RED; nothing else is needed, and claiming more of this arm
# than it can carry is the artifact the rigor rule refuses.
run_arm _P_LoopAtomicGrant  hold                   "(destruction atomic) <- vacuous by construction; isolates the split" || fails=$((fails+1))
run_arm _P_ClaimTwoReqOn    hold                   "(per-subject claim ON,  2 requests)  <- holds"                        || fails=$((fails+1))
run_arm _P_ClaimTwoReqOff   hold                   "(per-subject claim OFF, 2 requests)  <- ALSO holds: not safety-bearing" || fails=$((fails+1))
run_arm _P_ClaimTwoReqCtl   InvNoSpareDestroyed    "(claim OFF, mechanism 5 OFF) <- CONTROL: the two holds above can fail"  || fails=$((fails+1))

# ---------------------------------------------------------------------------
# SUBSCRIPTION ROSTER. The seam binds ONE roster row per PROJECTION, and the
# attestation "every member of this subscription is caught up" is honest only while
# the quantifier's domain is the roster read from the DURABLE STORE.
#
# WHY THE ARMS ARE SHAPED THIS WAY. Two hosts here INTERLEAVE at the grain the store
# actually provides: the per-member claim is one atomic statement (ON CONFLICT DO
# NOTHING on the composite key), but the read-back is a SECOND statement in no
# transaction, and the attestation is a whole page fold later still. None of that is
# granted -- which is why the arm modelling what SHIPS violates the strongest
# invariant in that module rather than printing a green over an assumed premise.
#
# READ SubscriptionRoster.tla's SCOPE AND LIMITS BLOCKS BEFORE CITING ANY ARM BELOW.
# Two of these arms are configurations the shipped code does NOT have.
# ---------------------------------------------------------------------------
mkrarm() { # name numhosts topology divergent local upsert relclr atomic reread token [invariants...]
    local name="$1" dir="$HERE/subscription-roster"
    cp "$dir/SubscriptionRoster.tla" "$dir/$name.tla"
    sed -i "s/MODULE SubscriptionRoster/MODULE $name/" "$dir/$name.tla"
    cat > "$dir/$name.cfg" <<EOF
SPECIFICATION Spec
CONSTANTS
    NumHosts = $2
    Topology = "$3"
    DivergentVersions = $4
    MaxPos = 2
    LocalQuantifier = $5
    UpsertBinding = $6
    ReleaseClearsSubscription = $7
    AtomicRosterRead = $8
    AllowReRead = $9
    TokenMode = "${10}"
    NoCursor = NoCursor
INVARIANT TypeOK
EOF
    shift 10
    local inv
    for inv in "$@"; do echo "INVARIANT $inv" >> "$dir/$name.cfg"; done
}

# WHY EACH ARM DECLARES ONLY THE INVARIANT IT ISOLATES. TLC reports the FIRST
# invariant violated in the first violating state, so declaring a weaker invariant
# alongside a stronger one lets the weaker one's shorter counterexample mask the arm's
# whole purpose. Measured: the local-quantifier arm with both attestation invariants
# declared reported InvNoFalseFresh, because the shortest path to a false attestation
# is the stale-read window and not the quantifier -- so the arm said nothing about the
# defect it exists to refute. The arms below are therefore one-variable-apart PAIRS,
# and the pairing is what makes each non-vacuous.
echo
echo "-- subscription roster: the quantifier, the claim, and the attestation window"
#      name                  NH topo    Div   Local Upsrt RelClr Atom  ReRd Token
mkrarm _SR_Ships         3 subset FALSE FALSE FALSE FALSE FALSE FALSE none \
       InvNoBlindFresh InvRosterStable InvSiblingProgress
mkrarm _SR_LocalQuant    3 subset FALSE TRUE  FALSE FALSE FALSE FALSE none \
       InvNoBlindFresh
mkrarm _SR_StaleWindow   3 subset FALSE FALSE FALSE FALSE FALSE FALSE none \
       InvNoFalseFresh
mkrarm _SR_ReReadNoHelp  3 subset FALSE FALSE FALSE FALSE FALSE TRUE  none \
       InvNoFalseFresh
mkrarm _SR_AtomicRead    3 subset FALSE FALSE FALSE FALSE TRUE  FALSE none \
       InvNoFalseFresh InvNoBlindFresh InvNoSilentFalseFresh InvRosterStable InvSiblingProgress
mkrarm _SR_NoToken       3 subset FALSE FALSE FALSE FALSE FALSE FALSE none \
       InvNoSilentFalseFresh
mkrarm _SR_Token         3 subset FALSE FALSE FALSE FALSE FALSE FALSE membership \
       InvNoSilentFalseFresh
mkrarm _SR_TokenLocal    3 subset FALSE TRUE  FALSE FALSE FALSE FALSE membership \
       InvNoSilentFalseFresh
mkrarm _SR_Upsert        3 subset TRUE  FALSE TRUE  FALSE FALSE FALSE none \
       InvRosterStable
mkrarm _SR_ReleaseClears 3 subset FALSE FALSE FALSE TRUE  FALSE FALSE none \
       InvSiblingProgress

run_arm subscription-roster/_SR_Ships hold \
  "(store-sourced domain)        <- HISTORICAL baseline guarantee"            || fails=$((fails+1))
run_arm subscription-roster/_SR_LocalQuant InvNoBlindFresh \
  "(LOCAL domain)                <- read the member, ignored it. THE DEFECT"      || fails=$((fails+1))
run_arm subscription-roster/_SR_StaleWindow InvNoFalseFresh \
  "(store-sourced, stale read)   <- HISTORICAL shape: overtaken between read+attest" || fails=$((fails+1))
run_arm subscription-roster/_SR_ReReadNoHelp InvNoFalseFresh \
  "(re-read before attesting)    <- a FRESHER read MOVES the window, not closes"  || fails=$((fails+1))
run_arm subscription-roster/_SR_AtomicRead hold \
  "(read ATOMIC with attest)     <- the premise the code does NOT have"           || fails=$((fails+1))
run_arm subscription-roster/_SR_NoToken InvNoSilentFalseFresh \
  "(no roster token)             <- the false attestation is SILENT"              || fails=$((fails+1))
run_arm subscription-roster/_SR_Token hold \
  "(roster snapshot carried)     <- staleness always WITNESSED. The lead."        || fails=$((fails+1))
run_arm subscription-roster/_SR_TokenLocal InvNoSilentFalseFresh \
  "(token + LOCAL domain)        <- a token does NOT rescue the quantifier"       || fails=$((fails+1))
run_arm subscription-roster/_SR_Upsert InvRosterStable \
  "(bind UPSERTS)                <- roster describes the LAST WRITER"             || fails=$((fails+1))
run_arm subscription-roster/_SR_ReleaseClears InvSiblingProgress \
  "(release clears SUBSCRIPTION) <- every sibling's progress destroyed"           || fails=$((fails+1))

# ---------------------------------------------------------------------------
# ADEQUACY INSTRUMENT for the roster model. Same question the event-store probe asks,
# plus the confound that probe cannot control for: there, adding a writer adds nothing
# but name permutations. Here, adding a HOST would also add KEYS it is the only host
# able to bind, so a diameter change could be bought by coverage rather than by
# concurrency.
#
# So the primary probe holds KEY COVERAGE CONSTANT (Topology = "all", every host hosts
# every key) and varies only the host count. A diameter that moves there is
# attributable to interleaving between hosts and nothing else. The shipped topology is
# reported second, labelled confounded, because it is what the arms above actually run.
# ---------------------------------------------------------------------------
echo
echo "-- adequacy: do the roster arms exercise concurrency BETWEEN hosts?"
rdiam_for() { # numhosts topology
    local out rc diameter
    mkrarm _SR_Diam "$1" "$2" FALSE FALSE FALSE FALSE FALSE FALSE none InvNoBlindFresh
    out="$(TLC "$HERE/subscription-roster/_SR_Diam.tla")"; rc=$?
    if [ "$rc" -ne 0 ]; then
        printf 'Roster diameter probe unavailable: TLC exited %s.\n%s\n' "$rc" "$out" >&2
        return 1
    fi
    diameter="$(printf '%s\n' "$out" | grep -oE 'depth of the complete state graph search is [0-9]+' | grep -oE '[0-9]+$')"
    if [ -z "$diameter" ]; then
        printf 'Roster diameter probe unavailable: TLC reported no diameter.\n%s\n' "$out" >&2
        return 1
    fi
    printf '%s\n' "$diameter"
}
ra1="$(rdiam_for 1 all)";    ra1_rc=$?
ra3="$(rdiam_for 3 all)";    ra3_rc=$?
rs1="$(rdiam_for 1 subset)"; rs1_rc=$?
rs3="$(rdiam_for 3 subset)"; rs3_rc=$?
echo "     COVERAGE-CONTROLLED (every host hosts every key; only the host count varies)"
echo "       diameter with 1 host:  ${ra1:-?}"
echo "       diameter with 3 hosts: ${ra3:-?}"
echo "     SHIPPED TOPOLOGY (overlapping worksets -- CONFOUNDED by key coverage, stated)"
echo "       diameter with 1 host:  ${rs1:-?}"
echo "       diameter with 3 hosts: ${rs3:-?}"
if [ "$ra1_rc" -ne 0 ] || [ "$ra3_rc" -ne 0 ] || [ "$rs1_rc" -ne 0 ] || [ "$rs3_rc" -ne 0 ]; then
    echo "     >> UNAVAILABLE. A failed probe is not evidence that concurrency was exercised."
    fails=$((fails+1))
elif [ "$ra1" = "$ra3" ]; then
    echo "     >> UNCHANGED under the COVERAGE-CONTROLLED probe. The roster arms do NOT"
    echo "        exercise concurrency between hosts: the extra states would be name"
    echo "        permutations, so some premise in the model is GRANTING the mutual"
    echo "        exclusion these arms were written to test. Treat every roster arm"
    echo "        above as unsupported and do not claim R4 on any of them."
    fails=$((fails+1))
else
    echo "     >> diameter moved with the host count under the COVERAGE-CONTROLLED probe;"
    echo "        interleaving between hosts is being exercised."
fi

# Adequacy for this model is not a diameter question -- there is one process, so concurrency is not
# what it establishes. What it establishes is that the SET semantics and the post-destruction
# unreadability of the generation together make two proposed designs unrepairable. The premise doing
# the work is Record's `ledger' = ledger \cup intents`, stated in the module's SCOPE block. If that
# equation is wrong about any provider, this model is wrong for that provider.

# Check the current bounded lifetime/read protocol independently of the historical models.
# The PowerShell runner retains model/configuration hashes and all expected counterexamples.
if ! command -v pwsh >/dev/null 2>&1; then
    echo "REFUSE: pwsh unavailable for current binding-lifetime checks."
    refused=$((refused+1))
elif ! pwsh -NoProfile -File "$SRC/subscription-roster/Check-BindingLifetime.ps1" -Java "$JAVA" -Jar "$JAR"; then
    fails=$((fails+1))
fi
# Historical page/visibility protocol: the manifest binder correspondence is withdrawn.
# Keep its checker in the canonical entry point without turning timeout into a pass or failure.
echo
echo "-- historical cooperative page/visibility protocol (not current roster admission)"
PYTHON="${TLA_PYTHON:-python}"
if ! command -v "$PYTHON" >/dev/null 2>&1; then
    echo "REFUSE: Python unavailable for cooperative projection checks."
    refused=$((refused+1))
else
    cooperative_root="$(mktemp -d "$ARTIFACT_ROOT/cooperative-projection.XXXXXX")"
    java_python="$JAVA"; jar_python="$JAR"
    if command -v cygpath >/dev/null 2>&1; then
        java_python="$(cygpath -w "$JAVA")"; jar_python="$(cygpath -w "$JAR")"
    fi
    "$PYTHON" "$HERE/cooperative-projection/check-cooperative-projection.py" \
        --java "$java_python" --jar "$jar_python" --output "$cooperative_root/evidence" \
        --timeout "${TLA_COOPERATIVE_TIMEOUT:-1800}" \
        --heap-mb "${TLA_COOPERATIVE_HEAP_MB:-4096}"
    cooperative_rc=$?
    case "$cooperative_rc" in
        0) ;;
        2) refused=$((refused+1)) ;;
        *) fails=$((fails+1)) ;;
    esac
fi


# ---------------------------------------------------------------------------
# TRANSPORT INBOUND PUMP. Written at design time, before the pump exists.
#
# The properties are about MESSAGES, not deliveries: one message has many deliveries, and an
# acknowledgement through any one of them removes it. Each red arm is a design that was proposed or
# shipped, and each breaks a different property for its own reason:
#   light-mode duplicate   -- an in-flight claim answered "duplicate" acks a message nobody completed
#   Kafka commits acked    -- committing the acknowledged offset declares a lower in-flight one done
#   constant DeliveryCount -- attempts never reach the terminal policy, so a poison message loops
#   non-expiring claim     -- a crashed holder's claim blocks every later delivery forever
#   reject without a DLQ   -- the terminal outcome discards a message no handler completed
#   KeyOrder (variant a)   -- releasing the key on requeue cannot also promise order under failure
# ---------------------------------------------------------------------------
mktp() { # name pumps kafka lightdup commitacked brokercounts fromBroker claimexpires dlq keyrelease faults invariants...
    local name="$1" pumps="$2"; shift 2
    cp "$HERE/TransportInboundPump.tla" "$HERE/$name.tla"
    sed -i "s/MODULE TransportInboundPump/MODULE $name/" "$HERE/$name.tla"
    {
        echo "SPECIFICATION Spec"
        echo "CONSTANTS"
        echo "    Pumps = $pumps"
        echo "    N = 2"
        echo "    None = None"
        echo "    MaxAttempts = 2"
        echo "    MaxFaults = $9"
        echo "    Kafka = $1"
        echo "    LightAnswersDuplicate = $2"
        echo "    KafkaCommitsAcked = $3"
        echo "    BrokerCounts = $4"
        echo "    AttemptsFromBroker = $5"
        echo "    ClaimExpires = $6"
        echo "    HasDeadLetter = $7"
        echo "    KeyReleasedOnRequeue = $8"
        echo "    HandlerCanFail = ${TP_CANFAIL:-TRUE}"
        echo "INVARIANT TypeOK"
        [ -n "${TP_SYM:-}" ] && echo "SYMMETRY PumpSymmetry"
        shift 9
        for inv in "$@"; do
            case "$inv" in
                Leaves) echo "PROPERTY Leaves" ;;
                *) echo "INVARIANT $inv" ;;
            esac
        done
    } > "$HERE/$name.cfg"
}

echo
echo "-- transport inbound pump: the design, and the designs it refuses"
#                          kafka lightdup commitacked brokercounts fromBroker claimexpires dlq   keyrel faults
mktp _TP_Ships        "{p1, p2}" FALSE FALSE FALSE FALSE FALSE TRUE  TRUE  TRUE  2 NoLoss Leaves
mktp _TP_BrokerCount  "{p1, p2}" FALSE FALSE FALSE TRUE  TRUE  TRUE  TRUE  TRUE  2 NoLoss Leaves
mktp _TP_KafkaShips   "{p1}"     TRUE  FALSE FALSE FALSE FALSE TRUE  TRUE  TRUE  2 CommitBelowOwed
mktp _TP_LightDup     "{p1, p2}" FALSE TRUE  FALSE FALSE FALSE TRUE  TRUE  TRUE  2 NoLoss
mktp _TP_KafkaAcked   "{p1}"     TRUE  FALSE TRUE  FALSE FALSE TRUE  TRUE  TRUE  2 CommitBelowOwed
mktp _TP_CountConst   "{p1, p2}" FALSE FALSE FALSE FALSE TRUE  TRUE  TRUE  TRUE  2 NoLoss Leaves
mktp _TP_NoExpiry     "{p1, p2}" FALSE FALSE FALSE FALSE FALSE FALSE TRUE  TRUE  2 NoLoss Leaves
mktp _TP_NoDLQ        "{p1, p2}" FALSE FALSE FALSE FALSE FALSE TRUE  FALSE TRUE  2 NoLoss
mktp _TP_KeyOrder     "{p1, p2}" FALSE FALSE FALSE FALSE FALSE TRUE  TRUE  TRUE  2 KeyOrder
TP_CANFAIL=FALSE mktp _TP_OrderNoFault "{p1, p2}" FALSE FALSE FALSE FALSE FALSE TRUE  TRUE  TRUE  0 KeyOrder

run_arm TransportInboundPump hold        "(pump: committed shipped config)                <- SHIPS"                      || fails=$((fails+1))
run_arm _TP_Ships        hold            "(pump: durable count, leased claim, DLQ)        <- SHIPS"                      || fails=$((fails+1))
run_arm _TP_BrokerCount  hold            "(pump: reliable broker count)                   <- SHIPS (ASB shape)"          || fails=$((fails+1))
run_arm _TP_KafkaShips   hold            "(pump: Kafka commits min(owed))                 <- SHIPS"                      || fails=$((fails+1))
run_arm _TP_LightDup     NoLoss          "(pump: light inbox answers in-flight Duplicate) <- acks an uncompleted message" || fails=$((fails+1))
run_arm _TP_KafkaAcked   CommitBelowOwed "(pump: Kafka commits the acked offset)          <- skips an owed record"       || fails=$((fails+1))
run_arm _TP_CountConst   Liveness        "(pump: DeliveryCount constant, no durable count) <- poison loops forever"     || fails=$((fails+1))
run_arm _TP_NoExpiry     Liveness        "(pump: claim never expires, holder crashes)     <- message wedged forever"     || fails=$((fails+1))
run_arm _TP_NoDLQ        NoLoss          "(pump: Reject with no dead-letter destination)  <- discards the message"      || fails=$((fails+1))
run_arm _TP_KeyOrder     KeyOrder        "(pump: key released on requeue)                 <- REFUTES order under failure" || fails=$((fails+1))
run_arm _TP_OrderNoFault hold            "(pump: key order, no faults or failures)        <- order holds absent faults"  || fails=$((fails+1))

# Adequacy: concurrency between pumps must be MODELLED, not granted. If two pumps reach exactly the
# states one pump reaches, the second pump is a name permutation and nothing above concerns
# concurrent redelivery.
tp_states() {
    local out
    TP_SYM=1 mktp _TP_Adequacy "$1" FALSE FALSE FALSE FALSE FALSE TRUE TRUE TRUE 2 NoLoss
    out="$(TLC "$HERE/_TP_Adequacy.tla")" || { tlc_error_report "$out" >&2; echo "?"; return 1; }
    printf '%s\n' "$out" | grep -oE "[0-9]+ distinct states found" | tail -1 | grep -oE "^[0-9]+"
}
echo "-- adequacy: does the pump model exercise concurrency between pumps?"
tp1="$(tp_states '{p1}')"; tp1_rc=$?
tp2="$(tp_states '{p1, p2}')"; tp2_rc=$?
echo "     distinct states, 1 pump, up to pump renaming:  ${tp1:-?}"
echo "     distinct states, 2 pumps, up to pump renaming: ${tp2:-?}"
if [ "$tp1_rc" -ne 0 ] || [ "$tp2_rc" -ne 0 ] || [ -z "$tp1" ] || [ -z "$tp2" ]; then
    echo "     >> UNAVAILABLE. A failed probe is not evidence that concurrency was exercised."
    fails=$((fails+1))
elif [ "$tp1" = "$tp2" ]; then
    echo "     >> UNCHANGED. The second pump adds nothing: concurrency is granted, not modelled."
    fails=$((fails+1))
else
    echo "     >> the state graph moved with the pump count; concurrent deliveries are modelled."
fi

# ---------------------------------------------------------------------------
# DURABLE WORKFLOW DRIVER. Written at design time from the driver spec, before the code.
#
# The design's claim is that SAFETY RESTS ON THE JOURNAL, NOT THE LEASE: every journal append is
# conditional on the observed version and an activity's schedule/attempt is journaled before the
# activity runs, so the journal stays a prefix of one execution (S-J) and effects stay bounded by
# journaled attempts (S-E) with no lease at all. _W_NoLease is that claim as an arm, and it is a
# MUST-PASS. _W_NoCas is its control: delete the journal CAS instead and S-J breaks, so the green
# NoLease arm is about the CAS and not about a grammar that cannot fail.
#
# Each red arm is one design the adversarial review refuted, or one this model found:
#   _W_UncondRelease  release not conditional on (owner, token) -> two live leases (LeaseExclusive).
#                     The spec first said this arm breaks I1. It does NOT: _W_UncondI1e pins that
#                     I1 HOLDS without the condition, because the WakeSeq rule alone protects the
#                     wake. What the condition protects is lease exclusivity, i.e. efficiency.
#   _W_Upsert         create-and-claim as an upsert that resets the token        -> TokenUnique
#   _W_NoWakeSeq      a release overwrites a wake admitted during the episode   -> I1e
#   _W_InvokeFirst    the activity runs before its schedule is journaled        -> EffectsBounded
#   _W_TerminalFirst  continue-as-new releases the old entry before the successor exists -> SuccessorExists
#   _W_EngineFails    an engine condition journaled as WorkflowFailed           -> NoEngineErrorTerminal
#   _W_Orphan         an orphan released terminal with no tombstone in its journal -> I1e
#                     FOUND BY THIS MODEL: the spec's "released as gone" let a slow starter append
#                     WorkflowStarted under an entry already terminal, so the instance never ran.
#   _W_TenantBlind    journal/inbox/index keyed by instance id alone            -> TenantIsolation
#   _W_NoExpiry       an expired lease cannot be claimed                        -> liveness LC
#   _W_PruneEarly     a signal deleted from the inbox before its SignalReceived is journaled -> I1e
#                     (the episode sees no signal and parks with no wake; the signal is gone)
#   _W_NoHeadCheck    an episode that finds no signal parks on a view another episode overtook -> I1e
#                     FOUND BY THIS MODEL when pruning was added: a superseded episode consumes the
#                     signal and dies; the signal is pruned; the current episode, replaying an older
#                     prefix, finds no signal and parks with no wake. Before pruning, that episode
#                     found the signal and lost its journal CAS instead.
#   _W_IgnoreSuspend  an episode runs the body of a suspended instance          -> NoProgressWhileSuspended
#   _W_ResumeNoWake   a resumption journaled with no lift of the entry's suspension -> I1e
#   _W_ClaimSuspended the pump claims an entry released Suspended              -> SuspendedNeverClaimed
#   _W_ChildFirst     an ended child is released terminal before it wakes its parent -> I1e
#   _W_ParentFirst    an ended parent is released terminal before it terminates its open child -> ParentCloseHolds
#
# Each arm checks exactly ONE property beyond TypeOK, so an arm cannot start passing for a
# different reason than the one stated. Bodies are split per concern ("a" activity with retry,
# "t" timer, "s" signal, "ac" activity then continue-as-new) to keep every arm in minutes.
# ---------------------------------------------------------------------------
mkwf() { # name "KEY=VAL ..." "cfg check lines"   (underscores in VAL stand for spaces)
    local name="$1" over="$2" checks="$3" kv k v
    cp "$HERE/WorkflowDriver.tla" "$HERE/$name.tla"
    sed -i "s/MODULE WorkflowDriver/MODULE $name/" "$HERE/$name.tla"
    cat > "$HERE/$name.cfg" <<EOF
CONSTANTS
    Executors = {e1, e2}
    Tenants = {"tA"}
    BodyName = "a"
    WithSuccessor = FALSE
    MaxTime = 3
    Lease = 2
    Skew = 1
    TimerDelay = 1
    Backoff = 1
    MaxAttempts = 2
    MaxSignals = 0
    MaxFaults = 1
    MaxTok = 4
    AllowTerminate = FALSE
    ConditionalRelease = TRUE
    CreateIsInsert = TRUE
    UseWakeSeq = TRUE
    AppendBeforeInvoke = TRUE
    SuccessorBeforeTerminal = TRUE
    EngineErrorIsRetry = TRUE
    LeaseExcludes = TRUE
    JournalCas = TRUE
    OrphanTombstone = TRUE
    TenantKeyed = TRUE
    ClaimOnExpiry = TRUE
    PruneAfterJournal = TRUE
    HeadCheckBeforeSignalPark = TRUE
    AllowSuspend = FALSE
    EpisodeHonoursSuspension = TRUE
    ResumeWakes = TRUE
    ClaimHonoursStatus = TRUE
    ChildWakesParentFirst = TRUE
    CloseChildrenFirst = TRUE
EOF
    for kv in $over; do
        k="${kv%%=*}"; v="${kv#*=}"; v="${v//_/ }"
        sed -i "s/^    $k = .*/    $k = $v/" "$HERE/$name.cfg"
    done
    printf '%b\n' "$checks" >> "$HERE/$name.cfg"
}

# A liveness arm: TLC exits 13 and names no property, so each must-fail liveness arm checks ONE.
run_live_arm() { # module expect(hold|violated) label
    local module="$1" expect="$2" label="$3" out rc
    arms_run=$((arms_run+1))
    out="$(TLC "$HERE/$module.tla")"; rc=$?
    if [ "$expect" = "hold" ] && [ "$rc" -eq 0 ]; then echo "  ok  $label -- liveness HOLDS"; return 0; fi
    if [ "$expect" = "violated" ] && [ "$rc" -eq 13 ] && echo "$out" | grep -q 'Temporal properties were violated'; then
        echo "  ok  $label -- liveness VIOLATED, as required"; return 0
    fi
    echo "FAIL  $label -- expected liveness $expect, TLC exited $rc."
    tlc_error_report "$out"
    return 1
}

WF_SAFE='SPECIFICATION Spec\nSYMMETRY ExecutorSymmetry\nINVARIANT TypeOK'
WF_ALL="$WF_SAFE"'\nINVARIANT JournalWellFormed\nINVARIANT EffectsBounded\nINVARIANT TokenUnique\nINVARIANT TenantIsolation\nINVARIANT I1e\nINVARIANT SuccessorExists\nINVARIANT BackoffRespected\nINVARIANT NoEngineErrorTerminal\nINVARIANT LeaseExclusive\nINVARIANT NoProgressWhileSuspended\nINVARIANT ParentCloseHolds\nINVARIANT SuspendedNeverClaimed\nPROPERTY TokenMonotone'
WF_LIVE='SPECIFICATION FairSpec\nINVARIANT TypeOK\nPROPERTY LW\nPROPERTY LS\nPROPERTY LC'

echo
echo "-- durable workflow driver: the specified design per body, and the refuted designs"
mkwf _W_HAct        ''                                                      "$WF_ALL"
mkwf _W_HTimer      'BodyName="t"'                                          "$WF_ALL"
mkwf _W_HSignal     'BodyName="s" MaxSignals=1 AllowTerminate=TRUE'          "$WF_ALL"
mkwf _W_HCan        'BodyName="ac" WithSuccessor=TRUE MaxAttempts=1'         "$WF_ALL"
mkwf _W_HTenants    'BodyName="s" MaxSignals=1 Tenants={"tA",_"tB"} MaxFaults=0' "$WF_ALL"
mkwf _W_NoLease     'LeaseExcludes=FALSE MaxTok=3'                           "$WF_SAFE"'\nINVARIANT JournalWellFormed\nINVARIANT EffectsBounded'
mkwf _W_NoCas       'JournalCas=FALSE'                                       "$WF_SAFE"'\nINVARIANT JournalWellFormed'
mkwf _W_UncondI1e   'ConditionalRelease=FALSE BodyName="s" MaxSignals=1'      "$WF_SAFE"'\nINVARIANT I1e'
mkwf _W_UncondRelease 'ConditionalRelease=FALSE BodyName="s" MaxSignals=1'    "$WF_SAFE"'\nINVARIANT LeaseExclusive'
mkwf _W_Upsert      'CreateIsInsert=FALSE'                                   "$WF_SAFE"'\nINVARIANT TokenUnique'
mkwf _W_NoWakeSeq   'UseWakeSeq=FALSE BodyName="s" MaxSignals=1'              "$WF_SAFE"'\nINVARIANT I1e'
mkwf _W_InvokeFirst 'AppendBeforeInvoke=FALSE'                               "$WF_SAFE"'\nINVARIANT EffectsBounded'
mkwf _W_TerminalFirst 'BodyName="ac" WithSuccessor=TRUE MaxAttempts=1 SuccessorBeforeTerminal=FALSE' "$WF_SAFE"'\nINVARIANT SuccessorExists'
mkwf _W_EngineFails 'EngineErrorIsRetry=FALSE'                               "$WF_SAFE"'\nINVARIANT NoEngineErrorTerminal'
mkwf _W_Orphan      'OrphanTombstone=FALSE'                                  "$WF_SAFE"'\nINVARIANT I1e'
mkwf _W_TenantBlind 'BodyName="s" MaxSignals=1 Tenants={"tA",_"tB"} MaxFaults=0 TenantKeyed=FALSE' "$WF_SAFE"'\nINVARIANT TenantIsolation'
mkwf _W_PruneEarly  'BodyName="s" MaxSignals=1 PruneAfterJournal=FALSE'      "$WF_SAFE"'\nINVARIANT I1e'
mkwf _W_NoHeadCheck 'BodyName="s" MaxSignals=1 HeadCheckBeforeSignalPark=FALSE' "$WF_SAFE"'\nINVARIANT I1e'
mkwf _W_HSuspend    'BodyName="s" MaxSignals=1 AllowSuspend=TRUE'           "$WF_ALL"
mkwf _W_HChild      'BodyName="ch" WithSuccessor=TRUE MaxAttempts=1 AllowTerminate=TRUE' "$WF_ALL"
mkwf _W_IgnoreSuspend 'AllowSuspend=TRUE EpisodeHonoursSuspension=FALSE'    "$WF_SAFE"'\nINVARIANT NoProgressWhileSuspended'
mkwf _W_ResumeNoWake 'AllowSuspend=TRUE ResumeWakes=FALSE'                  "$WF_SAFE"'\nINVARIANT I1e'
mkwf _W_ClaimSuspended 'BodyName="s" MaxSignals=1 AllowSuspend=TRUE ClaimHonoursStatus=FALSE'          "$WF_SAFE"'\nINVARIANT SuspendedNeverClaimed'
mkwf _W_LiveSusp    'BodyName="t" AllowSuspend=TRUE MaxTok=8'                "$WF_LIVE"
mkwf _W_ChildFirst  'BodyName="ch" WithSuccessor=TRUE MaxAttempts=1 ChildWakesParentFirst=FALSE' "$WF_SAFE"'\nINVARIANT I1e'
mkwf _W_ParentFirst 'BodyName="ch" WithSuccessor=TRUE MaxAttempts=1 AllowTerminate=TRUE CloseChildrenFirst=FALSE' "$WF_SAFE"'\nINVARIANT ParentCloseHolds'
mkwf _W_LiveCh      'BodyName="ch" WithSuccessor=TRUE MaxAttempts=1 MaxTok=10' "$WF_LIVE"
mkwf _W_LiveA       'MaxTok=10'                                              'SPECIFICATION FairSpec\nINVARIANT TypeOK\nPROPERTY LW\nPROPERTY LC'
mkwf _W_LiveT       'BodyName="t" MaxTok=10'                                 "$WF_LIVE"
mkwf _W_LiveS       'BodyName="s" MaxSignals=1 MaxTok=10'                    "$WF_LIVE"
mkwf _W_NoExpiry    'BodyName="s" MaxSignals=1 ClaimOnExpiry=FALSE'          'SPECIFICATION FairSpec\nINVARIANT TypeOK\nPROPERTY LC'

run_arm WorkflowDriver   hold                    "(driver: shipped cfg, activity + retry)       <- SHIPS"                       || fails=$((fails+1))
run_arm _W_HAct          hold                    "(driver: activity + retry, every invariant)   <- SHIPS"                       || fails=$((fails+1))
run_arm _W_HTimer        hold                    "(driver: durable timer, every invariant)      <- SHIPS"                       || fails=$((fails+1))
run_arm _W_HSignal       hold                    "(driver: signal + terminate, every invariant) <- SHIPS"                       || fails=$((fails+1))
run_arm _W_HCan          hold                    "(driver: continue-as-new, every invariant)    <- SHIPS"                       || fails=$((fails+1))
run_arm _W_HTenants      hold                    "(driver: two tenants, one instance id)        <- SHIPS"                       || fails=$((fails+1))
run_arm _W_NoLease       hold                    "(driver: LEASE DELETED, S-J and S-E)          <- must HOLD: safety is the journal's" || fails=$((fails+1))
run_arm _W_NoCas         JournalWellFormed       "(driver: journal CAS deleted)                 <- control for the arm above"   || fails=$((fails+1))
run_arm _W_UncondI1e     hold                    "(driver: unconditional release, I1)           <- HOLDS: WakeSeq protects I1"  || fails=$((fails+1))
run_arm _W_UncondRelease LeaseExclusive          "(driver: unconditional release)               <- TWO LIVE LEASES"             || fails=$((fails+1))
run_arm _W_Upsert        TokenUnique             "(driver: create-and-claim as upsert)          <- TOKEN REUSED"                || fails=$((fails+1))
run_arm _W_NoWakeSeq     I1e                     "(driver: no WakeSeq)                          <- A SIGNAL'S WAKE LOST"        || fails=$((fails+1))
run_arm _W_InvokeFirst   EffectsBounded          "(driver: invoke before append)                <- AN EFFECT NOTHING RECORDS"   || fails=$((fails+1))
run_arm _W_TerminalFirst SuccessorExists         "(driver: old entry terminal first)            <- SUCCESSOR LOST"              || fails=$((fails+1))
run_arm _W_EngineFails   NoEngineErrorTerminal   "(driver: engine error journaled as failure)   <- A DEPLOY FIX CANNOT RESUME"  || fails=$((fails+1))
run_arm _W_Orphan        I1e                     "(driver: orphan released with no tombstone)   <- FOUND HERE: NEVER RUNS"      || fails=$((fails+1))
run_arm _W_TenantBlind   TenantIsolation         "(driver: keyed by instance id alone)          <- A SIGNAL CROSSES TENANTS"    || fails=$((fails+1))
run_arm _W_PruneEarly    I1e                     "(driver: inbox pruned before the journal)     <- A SIGNAL DELETED UNCONSUMED" || fails=$((fails+1))
run_arm _W_NoHeadCheck   I1e                     "(driver: signal park on an overtaken view)    <- FOUND HERE: PARKED FOREVER" || fails=$((fails+1))
run_arm _W_HSuspend      hold                    "(driver: suspend + resume, every invariant)   <- SHIPS"                       || fails=$((fails+1))
run_arm _W_HChild        hold                    "(driver: child workflow + terminate, every invariant) <- SHIPS"               || fails=$((fails+1))
run_arm _W_IgnoreSuspend NoProgressWhileSuspended "(driver: episode ignores a suspension)       <- THE BODY RUNS SUSPENDED"     || fails=$((fails+1))
run_arm _W_ResumeNoWake  I1e                     "(driver: resume with no wake)                 <- RESUMED, NEVER RUN"          || fails=$((fails+1))
run_arm _W_ClaimSuspended SuspendedNeverClaimed  "(driver: claim ignores the Suspended status)  <- A SUSPENDED ENTRY CLAIMED"    || fails=$((fails+1))
run_arm _W_ChildFirst    I1e                     "(driver: child released before waking parent) <- PARENT WAITS FOREVER"        || fails=$((fails+1))
run_arm _W_ParentFirst   ParentCloseHolds        "(driver: parent released before closing child) <- CHILD OUTLIVES ITS POLICY"  || fails=$((fails+1))
run_live_arm _W_LiveA    hold                    "(driver: liveness L-W L-C, activity + retry)"                                 || fails=$((fails+1))
run_live_arm _W_LiveT    hold                    "(driver: liveness L-W L-S L-C, timer)"                                        || fails=$((fails+1))
run_live_arm _W_LiveS    hold                    "(driver: liveness L-W L-S L-C, signal)"                                       || fails=$((fails+1))
run_live_arm _W_LiveSusp hold                    "(driver: liveness L-W L-S L-C, timer + suspend/resume)"                                 || fails=$((fails+1))
run_live_arm _W_LiveCh   hold                    "(driver: liveness L-W L-S L-C, child workflow)"                               || fails=$((fails+1))
run_live_arm _W_NoExpiry violated                "(driver: an expired lease cannot be claimed)  <- L-C: A DEAD CLAIM BLOCKS FOREVER" || fails=$((fails+1))

# Adequacy, not pass/fail on its own: if one executor reaches the same diameter as two, the
# second executor adds only name permutations and concurrency is granted, not modelled.
wf_diam() {
    local out
    mkwf _W_Diam "$1" 'SPECIFICATION Spec\nINVARIANT TypeOK'
    out="$(TLC "$HERE/_W_Diam.tla")" || { tlc_error_report "$out" >&2; return 1; }
    printf '%s\n' "$out" | grep -oE 'depth of the complete state graph search is [0-9]+' | grep -oE '[0-9]+$'
}
wd1="$(wf_diam 'Executors={e1}')"; wd1_rc=$?
wd2="$(wf_diam '')"; wd2_rc=$?
echo "-- adequacy: does the driver model exercise concurrency between executors?"
echo "     diameter with 1 executor:  ${wd1:-?}"
echo "     diameter with 2 executors: ${wd2:-?}"
if [ "$wd1_rc" -ne 0 ] || [ "$wd2_rc" -ne 0 ] || [ -z "$wd1" ] || [ -z "$wd2" ]; then
    echo "     >> UNAVAILABLE. A failed probe is not evidence that concurrency was exercised."
    fails=$((fails+1))
elif [ "$wd1" = "$wd2" ]; then
    echo "     >> UNCHANGED. The second executor adds only permutations; do not cite these arms as"
    echo "        concurrency evidence."
    fails=$((fails+1))
else
    echo "     >> diameter moved with the executor count; concurrency is modelled, not granted."
fi

# ---------------------------------------------------------------------------
# IN-PLACE PROJECTION REBUILD FENCE. A rebuild clears its destination and replays into it while
# a superseded holder may still be running. The shipped arm is the design this model SUPPORTS:
# fenced clear, page writes and completion each presenting the progress member's EPOCH (the
# token its creator cleared with), and a resumer refused by the fence -- at a write OR at
# completion -- releases that member by binding and restarts once with clear-then-bind. Read the
# SCOPE block before citing it as the code.
#
#   _RF_Unfenced    page writes carry no fence                  -> a row missing its prefix
#   _RF_TokenWrites writes present the WRITER's lease token     -> a clear from under a live member
#                   instead of the member's epoch                  survives a larger-token resumer
#   _RF_NoComplete  completion is release-by-binding only       -> Completed over a re-cleared store
#   _RF_NoClearFnc  the clear neither refuses nor records       -> a row missing its prefix
#   _RF_Live        liveness: a rebuild started after the stalls stop completes, every key whole
#   _RF_LiveNoRecov the same with no lazy recovery              -> a stale member blocks it forever
mkrf() { # name procs fencedClear fencedWrites writeByEpoch fencedCompletion lazyRecovery [live]
    cp "$HERE/ProjectionRebuildFence.tla" "$HERE/$1.tla"
    sed -i "s/MODULE ProjectionRebuildFence/MODULE $1/" "$HERE/$1.tla"
    local spec="SPECIFICATION Spec
INVARIANT InvNoGap
INVARIANT InvCompletedOk" solo=none
    if [ -n "${8:-}" ]; then spec="SPECIFICATION FairSpec
PROPERTY LiveSoloCompletes"; solo=pC; fi
    cat > "$HERE/$1.cfg" <<EOF
$spec
CONSTANTS
    Procs = $2
    N = 3
    FencedClear = $3
    FencedWrites = $4
    WriteByEpoch = $5
    FencedCompletion = $6
    LazyRecovery = $7
    Solo = $solo
INVARIANT TypeOK
EOF
}

echo
echo "-- in-place projection rebuild fence: the supported design, four refuted ones, and liveness"
mkrf _RF_Unfenced    "{pA, pB, pC}" TRUE  FALSE TRUE  TRUE  TRUE
mkrf _RF_TokenWrites "{pA, pB, pC}" TRUE  TRUE  FALSE TRUE  TRUE
mkrf _RF_NoComplete  "{pA, pB, pC}" TRUE  TRUE  TRUE  FALSE TRUE
mkrf _RF_NoClearFnc  "{pA, pB, pC}" FALSE TRUE  TRUE  TRUE  TRUE
mkrf _RF_Live        "{pA, pB, pC}" TRUE  TRUE  TRUE  TRUE  TRUE  live
mkrf _RF_LiveNoRecov "{pA, pB, pC}" TRUE  TRUE  TRUE  TRUE  FALSE live
run_arm ProjectionRebuildFence hold           "(rebuild: epoch fence on clear, writes, completion + recovery) <- SUPPORTED" || fails=$((fails+1))
run_arm _RF_Unfenced    InvNoGap              "(rebuild: page writes unfenced)     <- PREFIX LOST"            || fails=$((fails+1))
run_arm _RF_TokenWrites InvNoGap              "(rebuild: writer's token, not epoch) <- PREFIX LOST"           || fails=$((fails+1))
run_arm _RF_NoComplete  InvCompletedOk        "(rebuild: completion unfenced)      <- FALSE Completed"        || fails=$((fails+1))
run_arm _RF_NoClearFnc  InvNoGap              "(rebuild: clear unfenced)           <- PREFIX LOST"            || fails=$((fails+1))
run_live_arm _RF_Live        hold             "(rebuild: liveness, a rebuild after the stalls completes)"     || fails=$((fails+1))
run_live_arm _RF_LiveNoRecov violated         "(rebuild: no lazy recovery)         <- STALE MEMBER BLOCKS"    || fails=$((fails+1))

rf_diam() {
    local out
    mkrf _RF_Diam "$1" TRUE TRUE TRUE TRUE TRUE
    out="$(TLC "$HERE/_RF_Diam.tla")" || { tlc_error_report "$out" >&2; return 1; }
    printf '%s\n' "$out" | grep -oE 'depth of the complete state graph search is [0-9]+' | grep -oE '[0-9]+$'
}
rd1="$(rf_diam '{pA}')"; rd1_rc=$?
rd3="$(rf_diam '{pA, pB, pC}')"; rd3_rc=$?
echo "-- adequacy: does the rebuild-fence model exercise concurrency between rebuilds?"
echo "     diameter with 1 rebuild:  ${rd1:-?}"
echo "     diameter with 3 rebuilds: ${rd3:-?}"
if [ "$rd1_rc" -ne 0 ] || [ "$rd3_rc" -ne 0 ] || [ -z "$rd1" ] || [ -z "$rd3" ]; then
    echo "     >> UNAVAILABLE. A failed probe is not evidence that concurrency was exercised."
    fails=$((fails+1))
elif [ "$rd1" = "$rd3" ]; then
    echo "     >> UNCHANGED. Extra rebuilds add only permutations; do not cite these arms as concurrency evidence."
    fails=$((fails+1))
else
    echo "     >> diameter moved with the rebuild count; concurrency is modelled, not granted."
fi

# ---------------------------------------------------------------------------
# SEPARATION-OF-DUTIES GRANT WRITE. Two concurrent grant writes for one user can each pass the
# decision and together complete a forbidden pair. The shipped arm is write-then-verify with
# self-revocation in the decorator; every other arm must give its own named answer. Read the
# SCOPE block in SoDGrantWrite.tla before citing any of this as the code.
#
#   _SD_DecideThen   check then write, nothing after           -> a forbidden pair survives
#   _SD_Solo         the same with ONE writer                  -> holds: the violation needs concurrency
#   _SD_StaleRead    the verify read misses others' commits    -> a pair survives (the store obligation)
#   _SD_Crash        a writer stops between write and verify   -> a pair survives (the residual gap)
#   _SD_BothRefused  LIVENESS COST: two writers each allowed alone can BOTH be refused
#   _SD_AcceptedLost COST: an accepted grant can be revoked by a concurrent duplicate's self-revocation
mksd() { # name writers verify readSeesCommitted crash revoker invariant
    cp "$HERE/SoDGrantWrite.tla" "$HERE/$1.tla"
    sed -i "s/MODULE SoDGrantWrite/MODULE $1/" "$HERE/$1.tla"
    cat > "$HERE/$1.cfg" <<CFG
SPECIFICATION Spec
CONSTANTS
    Writers = $2
    Grants = {a, b, c}
    Forbidden = {{a, b}}
    Verify = $3
    ReadSeesCommitted = $4
    CrashAfterWrite = $5
    Revoker = $6
INVARIANT TypeOK
INVARIANT $7
CFG
}

echo
echo "-- separation-of-duties grant write: the supported design, its refutations, and its costs"
mksd _SD_DecideThen   "{w1, w2, w3}" FALSE TRUE  FALSE TRUE  NoForbiddenPair
mksd _SD_Solo         "{w1}"         FALSE TRUE  FALSE TRUE  NoForbiddenPair
mksd _SD_StaleRead    "{w1, w2, w3}" TRUE  FALSE FALSE TRUE  NoForbiddenPair
mksd _SD_Crash        "{w1, w2, w3}" TRUE  TRUE  TRUE  TRUE  NoForbiddenPair
mksd _SD_BothRefused  "{w1, w2}"     TRUE  TRUE  FALSE FALSE InvSomeAccepted
mksd _SD_AcceptedLost "{w1, w2, w3}" TRUE  TRUE  FALSE FALSE AcceptedKept
run_arm SoDGrantWrite    hold            "(SoD: write-then-verify, self-revocation, 3 writers) <- SUPPORTED"   || fails=$((fails+1))
run_arm _SD_DecideThen   NoForbiddenPair "(SoD: decide-then-write)             <- FORBIDDEN PAIR SURVIVES"   || fails=$((fails+1))
run_arm _SD_Solo         hold            "(SoD: decide-then-write, one writer) <- sequential writes are safe" || fails=$((fails+1))
run_arm _SD_StaleRead    NoForbiddenPair "(SoD: verify read misses commits)    <- STORE OBLIGATION"          || fails=$((fails+1))
run_arm _SD_Crash        NoForbiddenPair "(SoD: stop between write and verify) <- RESIDUAL GAP, STATED"      || fails=$((fails+1))
run_arm _SD_BothRefused  InvSomeAccepted "(SoD: two racing writers)            <- BOTH REFUSED, reachable"   || fails=$((fails+1))
run_arm _SD_AcceptedLost AcceptedKept    "(SoD: duplicate racing write)        <- ACCEPTED GRANT REVOKED"    || fails=$((fails+1))

# Generated arms, TLC trace files and states/ directories live in the per-run copy, which the EXIT trap
# removes, so nothing a run writes is left in the checkout and nothing another run wrote is deleted.

# RUNNER SELF-TEST 2: this run must neither delete a concurrent run's generated arm in the checkout nor
# write generated files there. OTHER_RUN_ARM stands in for the concurrent run's file.
arms_run=$((arms_run+1))
leaked="$(find "$SRC" \( -name '_*.tla' -o -name '_*.cfg' -o -name '*_TTrace_*' -o -name states \) \
    -newer "$OTHER_RUN_ARM" -not -name '_Arm_OtherRun_*' -not -path '*/evidence-*' 2>/dev/null)"
if [ ! -f "$OTHER_RUN_ARM" ]; then
    echo "FAIL  (runner self-test) this run deleted another run's generated arm in the checkout: $OTHER_RUN_ARM"
    fails=$((fails+1))
elif [ -n "$leaked" ]; then
    echo "FAIL  (runner self-test) this run wrote generated files into the checkout instead of its own copy:"
    printf '%s\n' "$leaked" | sed 's/^/      /'
    fails=$((fails+1))
else
    echo "  ok  (runner self-test) generated arms stayed in this run's own copy ($HERE)"
fi

# ---------------------------------------------------------------------------
# ORPHAN-MODEL CHECK. A model this runner never invokes is indistinguishable from
# protection we have -- it sits in the tree, it is cited by the rung manifest, and
# nothing ever asks it a question. That happened: a model of the compliance erasure
# owner lived here for weeks, was named in the manifest's justification for that
# seam's safety coverage, and was referenced by no arm at all. A reader of the
# manifest inherited confidence in an artifact no checker ran.
#
# So this runner now refuses to report PASS while any committed model is unreferenced.
# It is deliberately a NAME check and not a semantic one: it cannot tell whether an
# arm asks a model the RIGHT question, only that something asks it one. That is the
# judgement, and it stays with the architect.
# ---------------------------------------------------------------------------
orphans=""
# The runner surface is NOT just this script: check-models.sh DELEGATES the cooperative protocol
# arms to a python runner inside that model's own directory, so a name check greping only "$0"
# reports those models as orphans. It did, on its first run -- correct that nothing in THIS file
# names them, wrong about what counts as being invoked.
orphan_runners="$(find "$HERE" -type f \( -name 'check-*.sh' -o -name 'check-*.py' \) -not -path '*/evidence-*/*' | tr '\n' ' ')"
while IFS= read -r model; do
    # evidence-*/ holds ARCHIVED COPIES a previous run wrote out. They are output, not models, and
    # they owe no reference -- counting them reported one real model three times over.
    case "$model" in */evidence-*/*|*/states/*) continue ;; esac
    base="$(basename "$model" .tla)"
    case "$base" in _F_*|_Arm_*|_L_*|_C_*|_P_*|_PS_*|_R_*|_T_*|_W_*|_TP_*|_RF_*|_SD_*|_SR_*|*_TTrace_*) continue ;; esac
    # shellcheck disable=SC2086 -- the word splitting is deliberate: several runner files.
    grep -qF "$base" $orphan_runners 2>/dev/null || orphans="$orphans $base"
done <<EOF
$(find "$HERE" -name '*.tla' -type f | sort)
EOF

if [ -n "$orphans" ]; then
    echo
    echo "FAIL  orphan model(s) --$orphans"
    echo "      Each is a .tla that no runner under spec/tla names. An unchecked model is not"
    echo "      evidence, and the rung manifest may already cite it as though it were. Wire it"
    echo "      with its refutation arms, or delete it AND the manifest sentence citing it."
    fails=$((fails+1))
fi

echo
# ---------------------------------------------------------------------------
# Subject seal for erasure attestation. A DESIGN-TIME model: the mechanism is NOT BUILT, and the arm
# labelled DESIGN says nothing about shipped behaviour. Read the SCOPE and LIMITS block of
# ErasureSubjectSeal.tla before citing it.
#
# The design arm is checked against every property. A refuted arm is checked against the ONE
# property its name claims, because a weakened design usually breaks more than one and TLC reports
# whichever it reaches first: three of these arms first gave their "required" violation through a
# different invariant than the one they were written for.
mkseal() { # name mode certifyConditional unsealAny enumerateSealed adopt expect [firstPassSealed] [destroySealed]
    cp "$HERE/ErasureSubjectSeal.tla" "$HERE/$1.tla"
    sed -i "s/MODULE ErasureSubjectSeal/MODULE $1/" "$HERE/$1.tla"
    cat > "$HERE/$1.cfg" <<EOF
SPECIFICATION Spec
CONSTANTS
    Mode = "$2"
    CertifyConditional = $3
    UnsealAny = $4
    EnumerateSealed = $5
    FirstPassSealed = ${8:-TRUE}
    DestroySealed = ${9:-TRUE}
    Adopt = $6
INVARIANT TypeOK
EOF
    case "$7" in
        hold)     printf '%s\n' 'INVARIANT CertifiedOverNothingLive' 'INVARIANT ValidatedIsLive' \
                                'INVARIANT CipherOnlyUnderValidated' 'PROPERTY Completes' >> "$HERE/$1.cfg" ;;
        Liveness) printf '%s\n' 'PROPERTY Completes' >> "$HERE/$1.cfg" ;;
        *)        printf '%s\n' "INVARIANT $7" >> "$HERE/$1.cfg" ;;
    esac
}

echo "-- erasure subject seal (design, not built): the design, eight weakened forms it refuses, and one check shown redundant"
mkseal _S_Design       epoch      TRUE  FALSE TRUE  TRUE  hold
mkseal _S_NoValidate   none       TRUE  FALSE TRUE  TRUE  CertifiedOverNothingLive
mkseal _S_InsertBump   insertBump TRUE  FALSE TRUE  FALSE CertifiedOverNothingLive
mkseal _S_NoEpoch      sealOnly   TRUE  FALSE TRUE  TRUE  ValidatedIsLive
mkseal _S_OpenEnum     epoch      TRUE  FALSE FALSE TRUE  hold
mkseal _S_StaleCert    epoch      FALSE FALSE TRUE  TRUE  CertifiedOverNothingLive
mkseal _S_RogueUnseal  epoch      FALSE TRUE  TRUE  TRUE  CertifiedOverNothingLive
mkseal _S_NoAdopt      epoch      TRUE  FALSE TRUE  FALSE Liveness
mkseal _S_FirstUnsealed epoch     TRUE  FALSE TRUE  TRUE  ValidatedIsLive FALSE
mkseal _S_OpenDestroy  epoch      TRUE  FALSE TRUE  TRUE  ValidatedIsLive TRUE FALSE

run_arm _S_Design      hold                     "(seal: epoch validate, sealed enumerate, conditional certify, adopt) <- DESIGN, NOT BUILT" || fails=$((fails+1))
run_arm _S_NoValidate  CertifiedOverNothingLive "(seal: writer does not validate)         <- certificate over a key in use"        || fails=$((fails+1))
run_arm _S_InsertBump  CertifiedOverNothingLive "(seal: counter moved by row changes only) <- the fence ruled earlier; a re-used handle moves nothing" || fails=$((fails+1))
run_arm _S_NoEpoch     ValidatedIsLive          "(seal: validate tests the seal, not the epoch) <- a writer is handed a destroyed key" || fails=$((fails+1))
run_arm _S_OpenEnum    hold                     "(seal: enumerate does not present the seal)    <- HOLDS: redundant here once the delete re-reads the seal; kept so nobody credits it" || fails=$((fails+1))
run_arm _S_StaleCert   CertifiedOverNothingLive "(seal: completion without the seal)       <- a superseded eraser certifies"        || fails=$((fails+1))
run_arm _S_RogueUnseal CertifiedOverNothingLive "(seal: completion clears any seal)        <- it releases the live holder's seal"   || fails=$((fails+1))
run_arm _S_NoAdopt     Liveness                 "(seal: a dead writer's intent is never adopted) <- the erasure never completes"    || fails=$((fails+1))
run_arm _S_FirstUnsealed ValidatedIsLive        "(seal: first destruction pass takes no seal)   <- SHIPS: a writer is handed a destroyed key" || fails=$((fails+1))
run_arm _S_OpenDestroy ValidatedIsLive          "(seal: the delete does not re-read the seal)   <- a superseded eraser destroys after its successor stopped early" || fails=$((fails+1))
echo

# ---------------------------------------------------------------------------
# Snapshot erasure fence. A DESIGN-TIME model: the fence is NOT BUILT. Read the SCOPE block of
# SnapshotErasureFence.tla before citing it. Its design arm is close to true by construction (the
# fenced state has two exits and the design closes both), so what this battery establishes is the
# list of implementation shortcuts that are refuted, and the assumptions the SCOPE forces into the
# open. It does NOT establish that the erasure and a writer compute the same key: the invariant is
# stated on the key named "erased", so that assumption is true here by naming.
mkfencesnap() { # name mode saveConditional testsMarker versionedBlind reportsOutcome retentionKeeps insertsOnAbsent readHides expect
    cp "$HERE/SnapshotErasureFence.tla" "$HERE/$1.tla"
    sed -i "s/MODULE SnapshotErasureFence/MODULE $1/" "$HERE/$1.tla"
    cat > "$HERE/$1.cfg" <<EOF
SPECIFICATION Spec
CONSTANTS
    Mode = "$2"
    SaveConditional = $3
    ConditionTestsMarker = $4
    VersionedWriteBlind = $5
    SaveReportsOutcome = $6
    RetentionKeepsFence = $7
    FenceInsertsOnAbsent = $8
    ReadHidesFence = $9
INVARIANT TypeOK
EOF
    case "${10}" in
        hold) printf '%s\n' 'INVARIANT NoPayloadAfterFence' 'INVARIANT ReadNeverReturnsFence' \
                            'INVARIANT SavedMeansStored' >> "$HERE/$1.cfg" ;;
        *)    printf '%s\n' "INVARIANT ${10}" >> "$HERE/$1.cfg" ;;
    esac
}

echo "-- snapshot erasure fence (design, not built): the design, eight refuted forms, one reachability witness"
mkfencesnap _SF_Design         blind     TRUE  TRUE  FALSE TRUE  TRUE  TRUE  TRUE  hold
mkfencesnap _SF_VersionedLoses versioned TRUE  TRUE  FALSE TRUE  TRUE  TRUE  TRUE  NoPayloadAfterFence
mkfencesnap _SF_VersionedLate  versioned TRUE  TRUE  TRUE  TRUE  TRUE  TRUE  TRUE  NoPayloadAfterFence
mkfencesnap _SF_VersionGuard   blind     TRUE  FALSE FALSE TRUE  TRUE  TRUE  TRUE  NoPayloadAfterFence
mkfencesnap _SF_NoCondition    blind     FALSE TRUE  FALSE TRUE  TRUE  TRUE  TRUE  NoPayloadAfterFence
mkfencesnap _SF_RetentionEats  blind     TRUE  TRUE  FALSE TRUE  FALSE TRUE  TRUE  NoPayloadAfterFence
mkfencesnap _SF_UpdateOnly     blind     TRUE  TRUE  FALSE TRUE  TRUE  FALSE TRUE  NoPayloadAfterFence
mkfencesnap _SF_ReadShows      blind     TRUE  TRUE  FALSE TRUE  TRUE  TRUE  FALSE ReadNeverReturnsFence
mkfencesnap _SF_SilentRefusal  blind     TRUE  TRUE  FALSE FALSE TRUE  TRUE  TRUE  SavedMeansStored
mkfencesnap _SF_OtherKeyLives  blind     TRUE  TRUE  FALSE TRUE  TRUE  TRUE  TRUE  OtherKeyNeverSaved

run_arm _SF_Design         hold                  "(snapshot fence: blind payload-less marker, save tests the marker) <- DESIGN, NOT BUILT" || fails=$((fails+1))
run_arm _SF_VersionedLoses NoPayloadAfterFence   "(snapshot fence: version tombstone through the contended save) <- loses to a higher stored version" || fails=$((fails+1))
run_arm _SF_VersionedLate  NoPayloadAfterFence   "(snapshot fence: version tombstone written blind)   <- a later save above it lands"  || fails=$((fails+1))
run_arm _SF_VersionGuard   NoPayloadAfterFence   "(snapshot fence: save reuses its version guard)     <- a marker at version 0 blocks nothing" || fails=$((fails+1))
run_arm _SF_NoCondition    NoPayloadAfterFence   "(snapshot fence: save ignores the marker)           <- a held payload lands"         || fails=$((fails+1))
run_arm _SF_RetentionEats  NoPayloadAfterFence   "(snapshot fence: retention or expiry removes it)    <- a held payload lands"         || fails=$((fails+1))
run_arm _SF_UpdateOnly     NoPayloadAfterFence   "(snapshot fence: no insert on an absent row)        <- an empty store is unfenced"   || fails=$((fails+1))
run_arm _SF_ReadShows      ReadNeverReturnsFence "(snapshot fence: the read returns the marker row)   <- a reader receives it"         || fails=$((fails+1))
run_arm _SF_SilentRefusal  SavedMeansStored      "(snapshot fence: save returns normally when refused) <- SHIPS: the contract today"   || fails=$((fails+1))
run_arm _SF_OtherKeyLives  OtherKeyNeverSaved    "(snapshot fence: an unerased key)                   <- it still saves: REACHABLE, as required" || fails=$((fails+1))
echo

# ---------------------------------------------------------------------------
# OUTBOX: APPEND, STAGE, AND THE OBLIGATION BETWEEN THEM
#
# The outbox seam is declared catastrophic, and this is the hole the preparer spec rules
# OPEN BEFORE ANY COPY: the repository appends, then stages, and between those two durable
# writes there is nothing durable recording that a message is owed. A crash there leaves the
# event in the event store with no outbox row and no exception delivered to anybody -- the
# silent class, reachable with one connection fault after the append.
#
# The design under check does NOT add a durable owed-record. The event store already IS the
# obligation, so a sweeper reconciles from it. That needs no atomic unit spanning two stores,
# which is what makes it available to the providers that cannot transact, and it adds nothing
# to the per-dispatch path.
#
# Reconcile=TRUE models a sweeper that DOES NOT EXIST YET. The holding arm therefore describes
# a design, not the shipped system; _O_NoSweeper is the shipped system.
#
mkoutbox() { # name reconcile sweeperUsesFreshDeadline invariants properties
    cp "$HERE/OutboxAppendStageReconcile.tla" "$HERE/$1.tla"
    sed -i "s/MODULE OutboxAppendStageReconcile/MODULE $1/" "$HERE/$1.tla"
    { echo "SPECIFICATION Spec"
      echo "CONSTANTS"
      echo "    Reconcile = $2"
      echo "    SweeperUsesFreshDeadline = $3"
      for inv in $4; do echo "INVARIANT $inv"; done
      for prop in $5; do echo "PROPERTY $prop"; done
    } > "$HERE/$1.cfg"
}

echo "-- outbox append/stage: the obligation between two stores with no shared atomic unit"
mkoutbox _O_NoSweeper     FALSE TRUE  "TypeOK" "EventuallyStaged"
mkoutbox _O_StaleDeadline TRUE  FALSE "TypeOK" "EventuallyStaged"
mkoutbox _O_Reach         TRUE  TRUE  "NeverStaged" ""
run_arm OutboxAppendStageReconcile hold   "(outbox: sweeper over the event store, checkpoint advanced only on acceptance) <- SHIPPED: OutboxReconciliationService, opt-in via AddOutboxReconciliation()" || fails=$((fails+1))
run_arm _O_NoSweeper     Liveness         "(outbox: no reconciliation at all)              <- a host that does NOT opt in, which is the default: loses the message" || fails=$((fails+1))
run_arm _O_StaleDeadline Liveness         "(outbox: sweeper derives its deadline from the EVENT) <- arrives expired, refused forever" || fails=$((fails+1))
run_arm _O_Reach         NeverStaged      "(outbox: reach control, something is actually staged)"              || fails=$((fails+1))
echo

# A SECOND outbox model, with a NARROWER subject, because the one above cannot represent this state:
# its Sweep requires phase = "dead" and nothing moves "done" to "dead", so the sweeper never runs after
# a SUCCESSFUL stage; and its Stage adds to a set with no uniqueness constraint, so a refused insert has
# no representation. Both established by case analysis over its actions and recorded in its SCOPE block.
mkwitness() { # name primaryKey invariants properties
    cp "$HERE/OutboxRowWithoutWitness.tla" "$HERE/$1.tla"
    sed -i "s/MODULE OutboxRowWithoutWitness/MODULE $1/" "$HERE/$1.tla"
    { echo "SPECIFICATION Spec"
      echo "CONSTANTS"
      echo "    Window = 2"
      echo "    MaxClock = 4"
      echo "    PrimaryKey = $2"
      for inv in $3; do echo "INVARIANT $inv"; done
      for prop in $4; do echo "PROPERTY $prop"; done
    } > "$HERE/$1.cfg"
}
echo "-- outbox row without witness: an unsent row outlives the receipt that proves it was accepted"
mkwitness _W_Reach TRUE  "TypeOK NeverRowWithoutWitness" ""
mkwitness _W_NoPk  FALSE "TypeOK InvNoWitnessWithoutRow" "EventuallySettled"
run_arm OutboxRowWithoutWitness Liveness "(witness: retention cleanup removes an unsent row's receipt, the reconciler's INSERT then hits the primary key) <- THE DEFECT, reproduced as a behaviour" || fails=$((fails+1))
run_arm _W_Reach NeverRowWithoutWitness   "(witness: reach control, a row really does outlive its receipt)" || fails=$((fails+1))
run_arm _W_NoPk  hold                     "(witness: same model with NO primary key) <- settles, so the stall is ATTRIBUTABLE to the key and not to stuttering" || fails=$((fails+1))
echo

# ---------------------------------------------------------------------------
# CDC CHECKPOINT DURABILITY
#
# The manifest declares SEVEN cdc-* seams, every one blast_radius catastrophic with
# R3 and R4 unmet, and cdc-core's `why` is "the shared fault decision is the only
# thing between a handler throw and a checkpoint advanced past the change; a wrong
# answer drops the change silently in every provider at once."
#
# The model asserts THREE predicates, and the order they fire in is the finding:
# the CAUSE (the source no longer retains what the checkpoint points at) is violated
# first with no restart at all; the LOSS (the read floor stands past an unhandled
# change) follows at the next restart; the EVIDENCE (the checkpoint stands past an
# unhandled change) is destroyed several states later. An earlier version of the
# model asserted only the last of the three and reported HOLD on a system that had
# already lost data -- and a version before that deleted the LOSS predicate as
# "implied by" the EVIDENCE one, which it is not: it is the induction hypothesis the
# gate's own correctness argument needs.
mkcdc() { # name shape gate saveBefore readsOutcome acks recovery outcomes invariants
    cp "$HERE/CdcCheckpointDurability.tla" "$HERE/$1.tla"
    sed -i "s/MODULE CdcCheckpointDurability/MODULE $1/" "$HERE/$1.tla"
    { echo "SPECIFICATION Spec"
      echo "CONSTANTS"
      echo "    N = 3"
      echo "    BatchSize = 2"
      echo "    Shape = \"$2\""
      echo "    GateOnDecision = $3"
      echo "    SaveBeforeHandler = $4"
      echo "    ReadsOutcome = $5"
      echo "    AcksSource = $6"
      echo "    Recovery = \"$7\""
      echo "    StoreOutcomes = $8"
      echo "    MaxRestarts = 1"
      for inv in $9; do echo "INVARIANT $inv"; done
    } > "$HERE/$1.cfg"
}
ALL4='{"Advanced", "RefusedAsStale", "Contended", "Unknown"}'
# What a LONE processor over a monotonic store can see from an empty checkpoint. Not
# "the decided answers" -- Unknown is the UNDECIDED one and it is in this set. The two
# excluded answers each presuppose something the lone-processor arm does not have:
# RefusedAsStale means a later position is already stored, Contended means a second
# writer. The arm using this set shows the finding does not rest on either.
LONE_WRITER='{"Advanced", "Unknown"}'

#     name                shape      gate  saveB reads acks recovery  outcomes     invariants
mkcdc _C_NoGate          pollbatch  FALSE FALSE FALSE FALSE earliest "$ALL4"    "TypeOK InvCheckpointNeverPastUnhandled"
mkcdc _C_SaveFirst       streaming  TRUE  TRUE  FALSE FALSE earliest "$ALL4"    "TypeOK InvCheckpointNeverPastUnhandled"
mkcdc _C_Streaming       streaming  TRUE  FALSE FALSE FALSE earliest "$ALL4"    "TypeOK InvCheckpointNeverPastUnhandled InvNoSilentSkip InvRetentionCoversCheckpoint"
mkcdc _C_AckDefault      streaming  TRUE  FALSE FALSE TRUE  earliest "$ALL4"    "TypeOK InvRetentionCoversCheckpoint"
mkcdc _C_AckDefaultFixed streaming  TRUE  FALSE TRUE  TRUE  earliest "$ALL4"    "TypeOK InvCheckpointNeverPastUnhandled InvNoSilentSkip InvRetentionCoversCheckpoint"
mkcdc _C_LoneWriter      streaming  TRUE  FALSE FALSE TRUE  earliest "$LONE_WRITER" "TypeOK InvRetentionCoversCheckpoint"
mkcdc _C_AckLatestSkip   streaming  TRUE  FALSE FALSE TRUE  latest   "$ALL4"    "TypeOK InvNoSilentSkip"
mkcdc _C_AckLatestEvid   streaming  TRUE  FALSE FALSE TRUE  latest   "$ALL4"    "TypeOK InvCheckpointNeverPastUnhandled"
mkcdc _C_PollAckDefault  pollbatch  TRUE  FALSE FALSE TRUE  earliest "$ALL4"    "TypeOK InvRetentionCoversCheckpoint"
mkcdc _C_Reach           pollbatch  TRUE  FALSE FALSE FALSE earliest "$ALL4"    "NeverUnknown"
mkcdc _C_ReachDiscard    streaming  TRUE  FALSE FALSE TRUE  earliest "$ALL4"    "NeverDiscarded"
mkcdc _C_ReachStale      streaming  TRUE  FALSE FALSE TRUE  latest   "$ALL4"    "NeverStalePosition"

echo "-- cdc checkpoint durability: the checkpoint and the source's retained suffix are two independent durable facts"
run_arm CdcCheckpointDurability hold "(cdc: poll-batch, gate on decision, outcome discarded, no source ack) <- SHIPPED Cosmos/DynamoDB: all three predicates HOLD" || fails=$((fails+1))
run_arm _C_Streaming       hold                           "(cdc: streaming, save placed after the handler, no source ack) <- SHIPPED Mongo/Firestore: all three HOLD" || fails=$((fails+1))
run_arm _C_NoGate          InvCheckpointNeverPastUnhandled "(cdc: the \`if (true)\` mutant of the poll-batch gate)        <- the gate is load-bearing" || fails=$((fails+1))
run_arm _C_SaveFirst       InvCheckpointNeverPastUnhandled "(cdc: streaming save placed BEFORE the handler)              <- the placement is load-bearing" || fails=$((fails+1))
run_arm _C_AckDefault      InvRetentionCoversCheckpoint    "(cdc: source ack on an answer never read, DEFAULT recovery)  <- THE FINDING: 6 states, no restart, shipped Postgres" || fails=$((fails+1))
run_arm _C_AckDefaultFixed hold                            "(cdc: the same arm with the answer READ)                     <- the fix, and the differential is ONLY ReadsOutcome" || fails=$((fails+1))
run_arm _C_LoneWriter      InvRetentionCoversCheckpoint    "(cdc: same finding for a LONE writer over a monotonic store)  <- it rests on no second writer and no already-later position" || fails=$((fails+1))
run_arm _C_PollAckDefault  InvRetentionCoversCheckpoint    "(cdc: the same cause in the POLL-BATCH shape)                <- the gate does not protect retention" || fails=$((fails+1))
run_arm _C_AckLatestSkip   InvNoSilentSkip                 "(cdc: stale jump past an unhandled change, FallbackToLatest) <- THE LOSS, while the checkpoint is still behind it" || fails=$((fails+1))
run_arm _C_AckLatestEvid   InvCheckpointNeverPastUnhandled "(cdc: the later save that checkpoints OVER the skipped change)<- THE EVIDENCE destroyed, 3 states after the loss" || fails=$((fails+1))
run_arm _C_Reach           NeverUnknown                    "(cdc: reach control, the undecided save really happens)" || fails=$((fails+1))
run_arm _C_ReachDiscard    NeverDiscarded                  "(cdc: reach control, the source really discards what was acked)" || fails=$((fails+1))
run_arm _C_ReachStale      NeverStalePosition              "(cdc: reach control, a restart really finds its checkpoint unservable) <- and it HOLDS when the answer is read, so it licenses only this arm" || fails=$((fails+1))
echo

if [ "$fails" -eq 0 ] && [ "$refused" -eq 0 ]; then
    echo "PASS -- $arms_run arms EVALUATED, each giving the answer it was required to give, and no"
    echo "        committed model is unreferenced. The number is counted by the runner, not stated by"
    echo "        it: a dropped arm lowers it rather than hiding behind a literal."
    echo
    echo "  A pass means each arm gave the answer it was required to give. It does NOT mean a model"
    echo "  is ADEQUATE, and no exit code can carry that judgement. R4 for the event-sourcing seam"
    echo "  is UNVERIFIED in eng/governance/rigor-ladder.yaml; read the LIMITS block in"
    echo "  EventStoreGlobalPosition.tla before citing any of this."
    echo
    echo "  AND READ subscription-roster/SubscriptionRoster.tla's LIMITS BLOCK. Two of its arms are"
    echo "  historical configurations; the old no-witness shape violates"
    echo "  the strongest invariant in that module BY DESIGN. A green here therefore includes an arm"
    echo "  whose required answer preserves a historical finding. Current lifetime scope is in BindingLifetime.tla."
    exit 0
fi
if [ "$fails" -eq 0 ] && [ "$refused" -gt 0 ]; then
    echo "REFUSE -- $refused checker(s) could not complete; this is not a pass."
    exit 2
fi
echo "FAIL -- $fails arm(s) gave the wrong answer."
exit 1
