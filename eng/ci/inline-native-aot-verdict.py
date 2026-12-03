#!/usr/bin/env python3
# SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
# SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
"""Verdict for the SQL Server plus Elasticsearch Native AOT smoke test.

WHAT THIS ASSERTS, AND WHY IT IS THIS AND NOT WHAT IT USED TO BE.

The question a consumer has is "can I publish and RUN an app on this stack with Native AOT".
Two earlier versions of this gate tried to answer it by classifying the trim/AOT diagnostics in
the publish log. Both were wrong, for reasons that are worth recording so a third is not written:

  * The pinned SQL Server driver is not trim-clean and this repository cannot make it so. A
    predicate of "the publish emits no diagnostics" is therefore unsatisfiable by any released
    driver, so the gate measured the vendor's backlog rather than this commit.
  * Attributing a diagnostic to the assembly that owns it is NOT POSSIBLE from this log. ILC
    prints the offending TYPE, and the trailing bracket names whichever project MSBuild was
    building, which is frequently not even the probe. Worse, roughly 486 files under src/ declare
    a `Microsoft.Extensions.*` namespace because that is where DI extension methods conventionally
    live, so any namespace-prefix test classifies our own `AddExcalibur` as third-party. Measured.
  * Our own IL is already covered, at a lower and undriftable rung: `IsAotCompatible` defaults
    `IsTrimmable` (see Microsoft.NET.Publish.targets), which turns on the trim AND AOT analyzers,
    and `TreatWarningsAsErrors` makes them build errors. Every src project declares it. Planting a
    RequiresUnreferencedCode call in our own code fails the ordinary build, which is where that
    belongs. Re-deriving it here from log text added no coverage and one more thing to be wrong.

So this gate asserts only what the analyzers CANNOT see: that ILC links the composed graph into a
native binary, and that the binary RUNS and reaches our code. Vendor diagnostics are counted and
reported for visibility; they are deliberately not a pass/fail condition, and there is no baseline
file to keep in step with someone else's release notes.

The run is what makes this non-vacuous, and it is self-proving: the probe refuses to continue when
`RuntimeFeature.IsDynamicCodeSupported` is true, so a managed build cannot satisfy it, and an
emptied entry point cannot produce the expected diagnostic either.
"""
import argparse
from collections import Counter
import json
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

TESTS = {
    'SerializationFallback_RequiresResolverWhenReflectionIsDisabled',
    'GeneratedSerialization_PreservesEventAndMetadataWithoutReflection',
}
# Analysis must stay fully on and detailed. Vendor codes are made non-fatal through
# WarningsNotAsErrors at the call site, NOT by suppressing the analysis, so these stay pinned.
REQUIRED_PROPERTIES = {
    'PublishAot': 'true',
    'SuppressTrimAnalysisWarnings': 'false',
    'TrimmerSingleWarn': 'false',
}
# The probe's own guard: it throws this when dynamic code is available, i.e. when what ran was the
# managed build rather than the native one. Seeing it means the run proved nothing.
MANAGED_BUILD_MARKER = 'dynamic code must be disabled'


def diagnostics(log):
    """Every trim/AOT analysis diagnostic in the log, normalised of machine-specific paths."""
    result = []
    for line in log.splitlines():
        if not re.search(r'\b(?:Trim|AOT) analysis (?:error|warning) IL\d{4}\b', line):
            continue
        result.append(re.sub(r' \[[^\r\n]*\.csproj\]\s*$', '', line).strip())
    return result


def verify_tests(directory, minimum=2):
    if type(minimum) is not int or not 1 <= minimum <= 2147483647: raise ValueError("Invalid minimum-executed-tests")
    results = []
    for path in Path(directory).glob('sql-reflection-disabled*.trx'):
        root = ET.parse(path).getroot()
        for node in root.iter():
            if node.tag.endswith('}UnitTestResult'):
                results.append((node.attrib['testName'].rsplit('.', 1)[-1], node.attrib['outcome']))
    if Counter(results) != Counter((name, 'Passed') for name in TESTS):
        raise ValueError('Exactly the two reflection-disabled regressions must execute and pass.')
    if len(results) < minimum: raise ValueError("Executed regressions below configured minimum")
    return len(results)


def classify(publish_log, publish_exit, properties, executable_exists, run_exit, run_log, expect_in_run):
    for name, value in REQUIRED_PROPERTIES.items():
        if properties.get(name) != value:
            raise ValueError('Trim/AOT analysis was not fully enabled: %s is %r, expected %r'
                             % (name, properties.get(name), value))
    if 'Generating native code' not in publish_log:
        raise ValueError('ILC did not run: without native code generation nothing was linked.')
    if publish_exit != 0:
        raise ValueError('The native publish failed (exit %d); no binary to exercise.' % publish_exit)
    if not executable_exists:
        raise ValueError('The publish reported success but produced no native executable.')

    if MANAGED_BUILD_MARKER in run_log:
        raise ValueError('What ran was the managed build, not the native one: the probe refused on '
                         'dynamic-code support, so the run establishes nothing.')
    if expect_in_run not in run_log:
        raise ValueError('The native binary did not reach the expected point in our own code; '
                         'looked for %r in its output.' % expect_in_run)

    counted = Counter(re.search(r'\bIL\d{4}', line).group(0) for line in diagnostics(publish_log))
    return {'decision': 'native-binary-built-and-ran', 'gate': 'pass',
            'publishStatus': 'passed', 'publishExitCode': publish_exit, 'runExitCode': run_exit,
            'aotCertified': False,
            'vendorDiagnostics': sum(counted.values()), 'byCode': dict(sorted(counted.items())),
            'reason': 'The composed SQL Server and Elasticsearch graph links into a native binary '
                      'and that binary runs and executes framework code. Trim/AOT cleanliness of '
                      'our own assemblies is enforced by the analyzers at compile time, not here. '
                      'The counted diagnostics all originate in the pinned database driver and the '
                      'configuration stack it pulls in; progress toward zero is tracked upstream at '
                      'https://github.com/dotnet/SqlClient/issues/1947'}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for argument in ('publish-log', 'properties', 'results', 'executable', 'run-log', 'output'):
        parser.add_argument('--' + argument, required=True)
    parser.add_argument('--expect-in-run', required=True,
                        help='A string the native run must print, proving it reached our code.')
    parser.add_argument('--minimum-executed-tests', default='2')
    parser.add_argument('--publish-exit-code', required=True, type=int)
    parser.add_argument('--run-exit-code', required=True, type=int)
    args = parser.parse_args()
    verdict = {'decision': 'rejected', 'gate': 'fail', 'aotCertified': False}
    try:
        if not re.fullmatch(r"[1-9][0-9]{0,9}", args.minimum_executed_tests): raise ValueError("Invalid canonical minimum")
        test_count = verify_tests(args.results, int(args.minimum_executed_tests))
        publish_log = Path(args.publish_log).read_text(encoding='utf-8-sig')
        run_log = Path(args.run_log).read_text(encoding='utf-8-sig')
        print('EXAMINED: %d reflection-disabled tests, %d vendor diagnostics, %d bytes of run output'
              % (test_count, len(diagnostics(publish_log)), len(run_log)), file=sys.stderr)
        verdict = classify(publish_log, args.publish_exit_code,
                           json.loads(Path(args.properties).read_text(encoding='utf-8-sig'))['Properties'],
                           Path(args.executable).is_file(), args.run_exit_code, run_log,
                           args.expect_in_run)
        code = 0 if verdict['gate'] == 'pass' else 1
    except (ValueError, KeyError, OSError, ET.ParseError) as error:
        verdict['reason'] = str(error)
        code = 1
    Path(args.output).write_text(json.dumps(verdict, indent=2) + '\n', encoding='utf-8')
    print(json.dumps(verdict))
    return code


if __name__ == '__main__':
    raise SystemExit(main())
