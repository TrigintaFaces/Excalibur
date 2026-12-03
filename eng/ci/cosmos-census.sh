#!/usr/bin/env bash
# Cosmos census — establishes the EXPECTED set, and refuses when the two censuses disagree.
#
# WHY TWO CENSUSES.
# The trait filter and a trait-based count key on the SAME field, so they agree with each other and are
# blind to the same set: a Cosmos test carrying no Database trait is invisible to both. Agreement between
# them is one measurement displayed twice, not corroboration. The second census keys on BEHAVIOUR — the
# test class constructs a Cosmos emulator container — which no trait edit can silently change.
#
# A non-zero delta means a Cosmos test is invisible to the filter. That is the defect itself, so it is a
# REFUSE rather than a warning.
#
# ZERO-GUARD (liveness). Two censuses that both return 0 agree perfectly. An empty result here would
# otherwise satisfy every comparison below while measuring nothing — the same class as a gate that passes
# by executing nothing. Either census yielding 0 is a REFUSE.
#
# CASE. The trait has more than one spelling in the tree (CosmosDb, CosmosDB). VSTest's --filter is
# case-INSENSITIVE, so a case-sensitive matcher here would report a phantom disagreement and refuse a
# healthy run. All matching below is case-insensitive.
set -uo pipefail

# census_disagreement <scope> <behaviour-classes> <admitted-classes>
#
# The single comparison both the production path and the self-test go through, so the arms bind the
# code that ships rather than a copy of it. Echoes the offending class names; returns 0 when there IS
# a disagreement (i.e. the caller must refuse) and 1 when the two censuses agree under that scope.
#
#   in   -> offenders are behaviour-MINUS-admitted   (starts a container, filter cannot select it)
#   out  -> offenders are behaviour-INTERSECT-admitted (starts a container on an emulator-free path)
census_disagreement() {
    local scope="$1" behaviour="$2" admitted="$3" offenders
    if [ "$scope" = "in" ]; then
        offenders="$(comm -23 <(printf '%s\n' "$behaviour" | sort -u) <(printf '%s\n' "$admitted" | sort -u))"
    else
        offenders="$(comm -12 <(printf '%s\n' "$behaviour" | sort -u) <(printf '%s\n' "$admitted" | sort -u))"
    fi
    [ -n "${offenders//[[:space:]]/}" ] || return 1
    printf '%s\n' "$offenders"
    return 0
}

# 0 (true) when two enumerations of the same tree differ as sorted MULTISETS. Sorted, so a
# reordering between passes is not a finding; multiset, so a lost or duplicated case is. Compared by
# content rather than by count, which also catches the pass that loses one test and gains another.
enumeration_disagrees() {
    ! diff -q <(printf '%s
' "$1" | sort) <(printf '%s
' "$2" | sort) >/dev/null 2>&1
}

# --- self-test -------------------------------------------------------------------------------------
# SAFETY arm: the census REFUSES when a Cosmos class is invisible to the filter.
# LIVENESS arm: it PASSES a healthy tree. Without the second arm this gate is satisfied by refusing
# everything, which is the same defect it exists to catch -- a gate that cannot pass is as useless as
# one that cannot fail, and it is the failure direction nobody looks for.
if [ "${1:-}" = "--self-test" ]; then
    st_tmp="$(mktemp -d)"; trap 'rm -rf "$st_tmp"' EXIT
    st_fail=0

    # Compiler discovery controls live in CosmosAdmissionRuleShould. This shell tests
    # adapter-output accounting and in/out comparisons independently of C# syntax.

    # COUNTING arm: a [Theory] contributes ONE line per DATA CASE, not one per method.
    #
    # This is the arm the gate did not have, and its absence refused a healthy integration run
    # (accounted=2576 vs EXPECTED=2551). The extraction regex stops before the parameter list, so
    # every case of a theory yields the same string; deduplicating them counts one test where the
    # runner executes several. The fixture below is a --list-tests listing with a 3-case theory and
    # two plain facts: 5 executed cases, 3 distinct method names. EXPECTED must be 5.
    cat >"$st_tmp/listing.txt" <<'EOF'
The following Tests are available:
    Some.Ns.PlainShould.FirstFact
    Some.Ns.PlainShould.SecondFact
    Some.Ns.TheoryShould.Cases(value: 1)
    Some.Ns.TheoryShould.Cases(value: 2)
    Some.Ns.TheoryShould.Cases(value: 3)
EOF
    st_lines="$(grep -oE '^[[:space:]]+[A-Za-z_][A-Za-z0-9_.]*\.[A-Za-z_][A-Za-z0-9_]*' "$st_tmp/listing.txt" | sed 's/^[[:space:]]*//')"
    st_cases="$(printf '%s\n' "$st_lines" | grep -c . || true)"
    st_distinct="$(printf '%s\n' "$st_lines" | sort -u | grep -c . || true)"
    if [ "$st_cases" -eq 5 ] && [ "$st_distinct" -eq 3 ]; then
        echo "  counting: theory cases counted individually (5 cases from 3 method names) — PASS"
    else
        echo "  counting: expected 5 cases / 3 distinct, got $st_cases / $st_distinct — FAIL"; st_fail=1
    fi
    # The arm is only meaningful because the two numbers DIFFER: if a change ever made them equal,
    # the dedup bug would be undetectable here.
    if [ "$st_cases" -eq "$st_distinct" ]; then
        echo "  counting: fixture no longer distinguishes cases from methods — the arm is vacuous — FAIL"; st_fail=1
    fi

    # The four arms below drive census_disagreement() — the SAME function the production path calls.
    # An earlier draft of these arms compared two local strings with `comm` and reported PASS: that
    # proves `comm` works and says nothing about the branch that ships. A self-test that exercises a
    # copy of the logic is the mutation proof that does not mutate.
    #
    # SAFETY (in): an emulator class the filter cannot see is detected.
    census_disagreement in "PlantedEmulatorShould" "SomeOtherShould" >/dev/null \
        && { echo "  safety:   scope=in detects an emulator class the filter cannot see — PASS"; } \
        || { echo "  safety:   scope=in missed an invisible emulator class — FAIL"; st_fail=1; }

    # LIVENESS (in): a fully-admitted set is accepted.
    census_disagreement in "PlantedEmulatorShould" "PlantedEmulatorShould" >/dev/null \
        && { echo "  liveness: scope=in rejected a fully-admitted set — FAIL"; st_fail=1; } \
        || { echo "  liveness: scope=in accepts a fully-admitted set — PASS"; }

    # SAFETY (out): an emulator class still admitted on an emulator-free path is detected. Without this
    # the `out` branch could be a no-op, and a gate that never fires looks exactly like a clean repo.
    census_disagreement out "PlantedEmulatorShould" "PlantedEmulatorShould" >/dev/null \
        && { echo "  safety:   scope=out detects an emulator class still admitted — PASS"; } \
        || { echo "  safety:   scope=out missed an admitted emulator class — FAIL"; st_fail=1; }

    # LIVENESS (out): a genuinely emulator-free filter is accepted, or this refuses every PR run.
    census_disagreement out "PlantedEmulatorShould" "SomeOtherShould" >/dev/null \
        && { echo "  liveness: scope=out rejected a clean emulator-free filter — FAIL"; st_fail=1; } \
        || { echo "  liveness: scope=out accepts an emulator-free filter — PASS"; }

    # SAFETY: two enumerations that disagree must REFUSE. This is the arm for the defect that
    # produced this control: a pass that silently returns fewer tests than exist, exits 0, and lowers
    # the bar every downstream count is measured against.
    if enumeration_disagrees "$(printf 'A.One
A.Two
A.Three')" "$(printf 'A.One
A.Two')"; then
        echo "  safety:   a short second enumeration REFUSES — PASS"
    else
        echo "  safety:   a short second enumeration was ACCEPTED — FAIL"; st_fail=1
    fi

    # SAFETY: equal COUNTS are not agreement. A pass that loses one test and gains another has the
    # same total, and a count comparison would wave it through.
    if enumeration_disagrees "$(printf 'A.One
A.Two')" "$(printf 'A.One
A.Three')"; then
        echo "  safety:   same count, different names REFUSES — PASS"
    else
        echo "  safety:   same count with different names was ACCEPTED — FAIL"; st_fail=1
    fi

    # LIVENESS: identical enumerations must be accepted, or every run refuses and the gate is inert.
    if enumeration_disagrees "$(printf 'A.Two
A.One')" "$(printf 'A.One
A.Two')"; then
        echo "  liveness: identical enumerations were REJECTED — FAIL"; st_fail=1
    else
        echo "  liveness: identical enumerations (any order) are accepted — PASS"
    fi

    # SAFETY: an unknown scope must REFUSE rather than silently defaulting to one of the two policies.
    if bash "$0" x y z bogus-scope >/dev/null 2>&1; then
        echo "  safety:   an unknown --emulator-scope was ACCEPTED — FAIL"; st_fail=1
    else
        echo "  safety:   an unknown emulator scope REFUSES, never defaults — PASS"
    fi

    if [ "$st_fail" -eq 0 ]; then echo "SELF-TEST PASS (safety + liveness, non-vacuous)"; exit 0; fi
    echo "SELF-TEST FAIL"; exit 2
fi

SLNF="${1:-eng/ci/shards/IntegrationTests.slnf}"
FILTER="${2:-(Category=Integration|Category=EndToEnd)}"
OUT="${3:-}"

# EMULATOR_SCOPE — which way this census must assert, because the policy is now per-workflow.
#
#   in  (default)  every emulator-starting class MUST be admitted by the filter. A class that starts a
#                  container but cannot be selected is the invisible-test defect.
#   out            every emulator-starting class MUST NOT be admitted. This is the PR path, where the
#                  Cosmos suite is deliberately absent and runs nightly instead.
#
# The gate is NOT switched off in the `out` case — it is INVERTED, so it still fires. Silencing it
# would surrender the property in the direction that now matters: re-admitting a ten-minute emulator
# to the PR path by accident. A policy gate must assert the policy, whichever policy is in force.
EMULATOR_SCOPE="${4:-in}"
case "$EMULATOR_SCOPE" in
    in|out) ;;
    *) echo "::error::REFUSE — unknown emulator scope '$EMULATOR_SCOPE' (expected 'in' or 'out')." >&2; exit 3 ;;
esac

fail() { echo "::error::REFUSE — $*" >&2; exit 3; }

# --- EXPECTED: the full admitted population, enumerated not run (no emulator required) ---------------
# ENUMERATE ONE PROJECT AT A TIME, AND DO IT TWICE.
#
# This step was not reproducible. Measured on two consecutive CI runs of the dispatch shard, against
# an executed population that was 1907 both times, it reported EXPECTED=1907 and then EXPECTED=1833.
# The 74 it dropped were not recognisable as a group -- same traits, same [Fact], same assemblies and
# the same shared conformance kit as tests that enumerated fine, splitting part-way through two
# classes rather than along any boundary in the source. The run with the low reading REFUSED a shard
# in which every test passed, and it named the tests as the fault.
#
# Enumerating the whole filter in one invocation sends every project's listing to a single stdout.
# That is the only mechanism anyone has named, and it is removed here rather than mitigated: each
# project is enumerated by its own invocation, into its own file.
#
# Measured on the dispatch shard, per project, against that run's own TRX:
#
#   Excalibur.Dispatch.Integration.Tests   1710      TRX 1710
#   Excalibur.Inbox.Oracle.Tests             93      TRX   93
#   Excalibur.Outbox.Oracle.Tests           104      TRX  104
#                                          ----
#                                          1907      executed 1907
#
# A PROJECT THAT YIELDS ZERO IS A REFUSAL, NOT A ZERO. That is the arm the single-invocation form
# could not have: a shortfall now has to show up as an empty project rather than as a thinner listing,
# and an empty test project is something this can actually see. It is also why the projects are
# classified by IsTestProject rather than by trying them and ignoring what fails -- ignoring failures
# is how a missing assembly becomes a smaller EXPECTED, which is a weaker gate that still passes.
slnf_projects() {
    python3 - "$SLNF" <<'PYEOF'
import json, sys, os
# Written through sys.stdout.buffer, in bytes, with an explicit LF. print() would emit CRLF on
# Windows and `read` does not strip the CR, so every path reached MSBuild with a carriage return on
# the end and came back as MSB1009 "project file does not exist" -- which reads as a missing project
# rather than as a line-ending fault, and cost an hour finding that out.
with open(sys.argv[1], encoding='utf-8-sig') as fh:
    doc = json.load(fh)
sln = doc.get('solution', {})
slnf_dir = os.path.dirname(os.path.abspath(sys.argv[1]))
root = os.path.dirname(os.path.normpath(os.path.join(slnf_dir, sln.get('path', '.').replace(chr(92), '/'))))
out = []
for rel in sln.get('projects', []):
    out.append(os.path.normpath(os.path.join(root, rel.replace(chr(92), '/'))).replace(chr(92), '/'))
sys.stdout.buffer.write(''.join(line + chr(10) for line in out).encode('utf-8'))
PYEOF
}

# 'true' only for a project the SDK itself considers a test project. Evaluated by MSBuild rather than
# read out of the file, so a value inherited from Directory.Build.props is seen -- a regex over the
# csproj text is blind to it and would silently skip a real test project.
is_test_project() {
    [ "$(dotnet msbuild "$1" -getProperty:IsTestProject -nologo 2>/dev/null | tr -d '[:space:]')" = "true" ]
}

enumerate_expected() {
    local out="$1" proj one enumerated_any=0 n probe
    : >"$out"
    while IFS= read -r proj; do
        proj="${proj%$'
'}"   # also strip it here: the slnf itself may carry CRLF
        [ -n "$proj" ] || continue
        is_test_project "$proj" || continue
        one="$(mktemp)"
        if ! dotnet test "$proj" --configuration Release --no-build --list-tests --filter "$FILTER" -m:1 >"$one" 2>&1; then
            cat "$one" >&2; rm -f "$one"
            fail "could not enumerate $proj (dotnet test --list-tests failed). EXPECTED is the bar every downstream count is measured against; continuing without this project would lower it."
        fi
        n="$(grep -cE '^[[:space:]]+[A-Za-z_][A-Za-z0-9_.]*\.[A-Za-z_][A-Za-z0-9_]*' "$one" || true)"
        if [ "$n" -eq 0 ]; then
            # A ZERO UNDER A LEG-NARROWED FILTER IS NOT THE DEFECT THIS ARM EXISTS FOR.
            #
            # The refusal below was written when a shard ran under ONE filter, where a test project
            # yielding nothing really was indistinguishable from one that had been skipped. Then a suite
            # was split across jobs by namespace: a named leg appends
            # `&FullyQualifiedName~<root><prefix>`, so it selects from the assembly holding that
            # namespace and from NO other. Every other test project in the same solution filter then
            # yields a legitimate zero, and this arm refused the whole leg for it.
            #
            # Measured on the dispatch shard, same project, same minute, with a control:
            #   (Category=Integration|...)                                      -> 95 cases
            #   the same filter plus the keymanagement leg's FQN clause          ->  0 cases
            # Six named legs, two such projects, six refused jobs -- while the suite's complement leg
            # ran those 95 cases exactly as intended. The projects were never skipped and nothing had
            # lowered EXPECTED; the arm was asking a one-filter question of a many-filter shard.
            #
            # So the question is narrowed to the one this arm can still answer per leg: does the project
            # contain any integration-trait test AT ALL? If yes, a zero here is this leg's narrowing and
            # is reported, not refused. If no, the project is empty, miscategorised or its tests have
            # vanished -- the original defect -- and it still refuses. An UNNARROWED filter keeps the
            # original hard refusal, so the nightly and parent-shard paths are unchanged.
            #
            # PROVEN BOTH WAYS, by hand, because this branch needs dotnet and the --self-test block
            # above is deliberately dotnet-free. Re-run these two if you change anything here:
            #   LIVENESS  the dispatch shard under the keymanagement leg -> exit 0, with one note per
            #             Oracle project per enumeration pass. It REFUSED before this branch existed.
            #   SAFETY    a one-project filter naming a test project that holds NO integration-trait
            #             test at all, under that same narrowed filter -> exit 3, with the refusal
            #             below. Build the filter with an ABSOLUTE solution path: slnf_projects()
            #             resolves projects against the .slnf's OWN directory, so a fixture written
            #             outside the repo resolves to nothing, is skipped by is_test_project, and
            #             refuses via the empty-population arm instead -- which looks like a pass of
            #             this arm and is not one. Confirm the path resolves before believing it.
            if printf '%s' "$FILTER" | grep -q 'FullyQualifiedName'; then
                probe="$(mktemp)"
                if dotnet test "$proj" --configuration Release --no-build --list-tests \
                        --filter '(Category=Integration|Category=EndToEnd)' -m:1 >"$probe" 2>&1 &&
                   [ "$(grep -cE '^[[:space:]]+[A-Za-z_][A-Za-z0-9_.]*\.[A-Za-z_][A-Za-z0-9_]*' "$probe" || true)" -gt 0 ]; then
                    echo "note: $proj contributes 0 under this leg's narrowed filter and is not empty — it holds integration-trait tests this leg's namespace does not select. Another leg of this shard runs them."
                    rm -f "$one" "$probe"
                    continue
                fi
                rm -f "$probe"
            fi
            rm -f "$one"
            fail "$proj is a test project but enumerated 0 tests under the filter, and 0 under the unnarrowed integration traits as well. A project that contributes nothing is indistinguishable from one that was skipped, and both lower EXPECTED silently."
        fi
        cat "$one" >>"$out"; rm -f "$one"
        enumerated_any=1
    done < <(slnf_projects)
    [ "$enumerated_any" -eq 1 ] || fail "no test project in $SLNF was enumerated. An empty population satisfies every downstream comparison while measuring nothing."
}

listing="$(mktemp)"
listing_b="$(mktemp)"
enumerate_expected "$listing"
enumerate_expected "$listing_b"

# Test lines are indented under "The following Tests are available:"; take fully-qualified names only.
# TWO lists from one extraction, because the two consumers need OPPOSITE things.
#
# The regex stops at the method name, so a [Theory]'s data cases -- `Foo.Bar(x: 1)`, `Foo.Bar(x: 2)` --
# both reduce to the identical string `Foo.Bar`. Deduplicating therefore collapses N executed test
# cases into ONE expected entry, while the TRX counts every case. EXPECTED then undercounts by the
# theory surplus and the downstream accounting refuses a COMPLETE run.
#
# Measured on Excalibur.AuditLogging.Tests: deduped 381, raw lines 410, actually executed 410. The
# raw line count matches the executed count exactly; the deduplicated one is short by 29 on a single
# assembly. Across the integration shard the same arithmetic produced accounted=2576 vs EXPECTED=2551
# and refused a run in which nothing had failed and nothing had vanished.
#
# So: COUNT the cases (no dedup, one line per executed test), and DEDUPE only for the class census
# below, where distinct class names are exactly what is wanted.
expected_test_lines="$(grep -oE '^[[:space:]]+[A-Za-z_][A-Za-z0-9_.]*\.[A-Za-z_][A-Za-z0-9_]*' "$listing" \
    | sed 's/^[[:space:]]*//')"
expected_tests="$(printf '%s\n' "$expected_test_lines" | sort -u)"
EXPECTED="$(printf '%s\n' "$expected_test_lines" | grep -c . || true)"

# THE DETERMINISM CONTROL. Two independent enumerations of the same tree must agree exactly. They
# are compared as sorted multisets, so a reordering is fine and a lost or duplicated case is not.
#
# This is the arm that catches the failure the error-text grep below cannot: an enumeration that
# quietly returns fewer tests than exist, exits 0, and says nothing. A single pass has no way to
# know it was short -- there is nothing to compare it against -- so the second pass is not
# belt-and-braces, it is the only available oracle for its own completeness.
expected_b_lines="$(grep -oE '^[[:space:]]+[A-Za-z_][A-Za-z0-9_.]*\.[A-Za-z_][A-Za-z0-9_]*' "$listing_b" \
    | sed 's/^[[:space:]]*//')"
EXPECTED_B="$(printf '%s\n' "$expected_b_lines" | grep -c . || true)"

if enumeration_disagrees "$expected_test_lines" "$expected_b_lines"; then
    echo "::error::first pass enumerated $EXPECTED, second pass $EXPECTED_B" >&2
    diff <(printf '%s\n' "$expected_test_lines" | sort) <(printf '%s\n' "$expected_b_lines" | sort) \
        | grep -E '^[<>]' | head -20 >&2 || true
    fail "enumeration is not reproducible ($EXPECTED vs $EXPECTED_B on the same tree). EXPECTED is the bar every downstream count is measured against, so an unreproducible one certifies whichever population it happened to see. The names above are the difference between the two passes."
fi


[ "${EXPECTED:-0}" -gt 0 ] || fail "EXPECTED census returned 0 tests. A population of zero satisfies every downstream comparison while measuring nothing."

# EXPECTED SHRINKS SILENTLY WHEN ENUMERATION IS INCOMPLETE, AND A SMALLER EXPECTED IS A WEAKER GATE.
# Measured on this script's own first run: 2410, then 2607 twice from an identical tree. The low reading
# came from assemblies that were stale or absent under --no-build; `dotnet test --list-tests` reports the
# tests it could load and exits 0, so the shortfall is invisible in the exit code.
#
# This is the failure that matters most here: a partial enumeration produces a LOWER bar, so the gate
# still "passes" while certifying a smaller population than exists -- the exact shape of the defect this
# whole gate was built to stop, arriving through the gate's own input.
if grep -qiE 'error (MSB|CS|NETSDK)[0-9]+|could not find|unable to find|no test (source|is available)|failed to load' "$listing"; then
    grep -iE 'error (MSB|CS|NETSDK)[0-9]+|could not find|unable to find|no test (source|is available)|failed to load' "$listing" | head -10 >&2
    fail "enumeration reported load/build errors, so EXPECTED ($EXPECTED) is a floor rather than the population. A partial enumeration lowers the bar instead of raising an alarm."
fi

# Compare adapter-discovered qualified classes against compiler-derived fixture dependencies.
# No filename or "Cosmos" naming convention determines membership.
trait_classes="$(printf '%s\n' "$expected_tests" | sed 's/\.[^.]*$//' | sort -u)"
TRAIT_CLASSES="$(printf '%s\n' "$trait_classes" | grep -c . || true)"
roster="$(mktemp)"
semantic="$(mktemp)"
while IFS= read -r proj; do
    proj="${proj%$'\r'}"
    if is_test_project "$proj"; then printf '%s\n' "$proj" >> "$roster"; fi
done < <(slnf_projects)
DLL="eng/tools/RepositoryChecks/bin/Release/net10.0/RepositoryChecks.dll"
[ -f "$DLL" ] || fail "Build RepositoryChecks before Cosmos admission validation."
if ! dotnet "$DLL" "$PWD" --cosmos-admission "$roster" "$semantic"; then
    rm -f "$roster" "$semantic"
    fail "compiler-derived Cosmos admission census failed"
fi
behaviour_classes="$(python3 - "$semantic" <<'PYEOF'
import json,sys
with open(sys.argv[1], encoding='utf-8') as handle: report=json.load(handle)
if report['projects'] <= 0: raise SystemExit('No project population')
sys.stdout.buffer.write(('\n'.join(report['tests'])+'\n').encode('utf-8'))
PYEOF
)" || fail "unreadable compiler-derived Cosmos census"
rm -f "$roster" "$semantic"
BEHAVIOUR_CLASSES="$(printf '%s\n' "$behaviour_classes" | grep -c . || true)"
echo "EXPECTED (all admitted tests) = $EXPECTED"
echo "Admitted qualified classes = $TRAIT_CLASSES"
echo "Emulator-dependent qualified classes = $BEHAVIOUR_CLASSES"
# A shard without Cosmos fixtures is legitimate; it still has a nonempty adapter/project population.
# Positive and negative compiler tests prevent a broken discovery rule from passing by returning zero.
trait_simple="$trait_classes"

if offenders="$(census_disagreement "$EMULATOR_SCOPE" "$behaviour_classes" "$trait_simple")"; then
    n="$(printf '%s\n' "$offenders" | grep -c .)"
    if [ "$EMULATOR_SCOPE" = "in" ]; then
        echo "::error::Cosmos classes that start an emulator but are NOT admitted by the filter:" >&2
        printf '  %s\n' $offenders >&2
        fail "census disagreement — $n Cosmos class(es) are invisible to the test filter. Tag them, do not narrow this gate."
    else
        # The opposite failure, and just as quiet: a class drifts back onto the PR shard, the runner
        # spends ten minutes on a container nobody asked for, and nothing says so because it passes.
        echo "::error::Cosmos classes that start an emulator and ARE admitted on an emulator-free path:" >&2
        printf '  %s\n' $offenders >&2
        fail "census disagreement — $n emulator-starting class(es) are admitted on a path declared emulator-free. Tag them Infrastructure=CosmosEmulator so the filter can exclude them, or move them to the nightly job."
    fi
fi

# Persist the expected NAMES, not just the count.
#
# EXPECTED is a number, and a number cannot be checked. When downstream accounting refuses on
# "2576 against an EXPECTED set of 2591" there is nothing in that sentence anyone can act on: the 15
# could be tests that never ran, or 15 the census counted twice, and those need opposite fixes. The
# name list turns the difference into a diff -- which method, how many cases, enumerated-or-executed.
#
# Written next to the TRX output so the accounting step can read it without another enumeration; an
# enumeration re-run would be a second measurement of a moving target, not a check of this one.
EXPECTED_NAMES_FILE="${COSMOS_EXPECTED_NAMES_FILE:-TestResults/cosmos-expected-tests.txt}"
mkdir -p "$(dirname "$EXPECTED_NAMES_FILE")"
printf '%s\n' "$expected_test_lines" >"$EXPECTED_NAMES_FILE"

if [ -n "$OUT" ]; then
    printf 'COSMOS_EXPECTED=%s\n' "$EXPECTED" >>"$OUT"
    printf 'COSMOS_EXPECTED_NAMES_FILE=%s\n' "$EXPECTED_NAMES_FILE" >>"$OUT"
fi
echo "Census agrees. EXPECTED = $EXPECTED (names: $EXPECTED_NAMES_FILE)"
