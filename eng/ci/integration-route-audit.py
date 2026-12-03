"""Resolve supported scheduled integration routes; compare independent adapter identities.

This verifies routing, not execution. Unsupported workflow shapes refuse evidence.
"""
import argparse
import hashlib
import json
from pathlib import Path
import re
import sys


def require(value, message):
    if not value:
        raise ValueError(message)


def routes(repo):
    workflow = repo / '.github/workflows/ci.yml'
    text = workflow.read_text(encoding='utf-8-sig')
    match = re.search(r'^  integration-tests:\n(.*?)(?=^  [a-zA-Z0-9_-]+:|\Z)', text, re.M | re.S)
    require(match, 'Missing integration job')
    body = match[1]
    require(not re.search(r'^    if:', body, re.M), 'Conditional integration job is unsupported')
    require('    needs: smoke-tests\n' in body, 'Integration prerequisites changed')
    matrix = body.split('        shard:\n', 1)[1].split('    needs:', 1)[0]
    matrix = '\n'.join(line for line in matrix.splitlines() if line.strip() and not line.lstrip().startswith('#')) + '\n'
    # A leg name may contain a hyphen. It was [a-z]+ while every leg happened to be one word; the
    # dispatch suite then split into seven legs, two of them 'compliance-sqlserver' and
    # 'compliance-postgres', and this pattern stopped matching those rows. Because the check below
    # requires the matched rows to account for the WHOLE matrix, two unmatched rows failed the audit
    # for the entire matrix -- which is why the error named a 'shape' and not a leg. The sibling
    # 'name' group has always allowed a hyphen; only this one did not, and the asymmetry was the bug.
    pattern = (r'          - name: ([a-z0-9-]+)\n'
               r"            leg: (''|[a-z][a-z0-9-]*)\n"
               # CAPTURED, and the positional unpack below accounts for it. This was deliberately
               # non-capturing while the audit discarded every legged row -- a capture would have
               # shifted (name, leg, source, probe) for no gain. Now that a legged row IS audited the
               # suite is load-bearing, because get-integration-test-filter.ps1 pairs a leg with its
               # suite's ROOT namespace and its own comment records what happens when they are paired
               # wrongly: "a dispatch leg narrowed with the excalibur root -- matches nothing, and
               # `dotnet test` reports a run of zero tests as a SUCCESS." Its -Suite also DEFAULTS to
               # 'excalibur', so omitting it does not fail loudly; it silently composes a filter that
               # admits nothing and makes every case look unrouted. Hence an absent suite on a legged
               # row is refused below rather than defaulted.
               r'(?:            suite: ([a-z]+)\n)?'
               r'            filter: (eng/ci/shards/IntegrationTests-[A-Za-z]+\.slnf)\n'
               r'            probe: ([A-Za-z0-9_./-]+\.csproj)\n')
    rows = list(re.finditer(pattern, matrix))
    joined = ''.join(row[0] for row in rows)
    # The message NAMES THE DIVERGENCE. It used to say only 'Unsupported integration matrix shape',
    # which is the shape of the whole matrix and says nothing about which row broke -- and because the
    # equality below requires the matched rows to account for the WHOLE matrix, ONE unrecognised field
    # fails the audit for all fourteen rows. Measured: this fired across ten unit-test shards when a
    # 'suite:' field was added to thirteen rows, and locating it took three passes because the error
    # pointed at everything. A check that refuses should say where.
    if joined != matrix:
        at = next((i for i, (a, b) in enumerate(zip(joined, matrix)) if a != b), min(len(joined), len(matrix)))
        require(False, 'Unsupported integration matrix shape: %d of %d row(s) recognised; first '
                       'unrecognised text at char %d: %r'
                       % (len(rows), matrix.count('          - name: '), at, matrix[at:at + 120]))
    steps = re.split(r'^      - name: ', body, flags=re.M)[1:]
    composer = [step for step in steps if step.startswith('Compose integration test filter\n')]
    runner = [step for step in steps if step.startswith('Run Integration Tests\n')]
    require(len(composer) == len(runner) == 1, 'Missing unique composer/execution step')
    for step in composer + runner:
        require(not re.search(r'^        if:', step, re.M), 'Conditional integration step is unsupported')
    executable = [value for value in composer[0].split('        run: |\n', 1)[1].splitlines()
                  if value.strip() and not value.lstrip().startswith('#')]
    # Assert the PROPERTIES that make the filter trustworthy, not a fixed snapshot of the step body.
    # This previously pinned the step to an exact three-line listing, so every legitimate addition to
    # it -- running the filter script's own self-test first, passing the release scope through, writing
    # the scope evidence file -- failed this audit. Because it runs ahead of every unit shard, one such
    # drift reddened all of them, and the drift was an improvement to the thing being audited.
    #
    # What must hold is narrower and does not decay: the filter is PRODUCED by the supported script,
    # bound to this shard's leg, captured as the parsed result, and EXPORTED exactly once from that
    # result. How much reporting or evidence the step writes around that is not this audit's business.
    #
    # PowerShell continuations are joined first, so the invocation reads as a single statement however
    # its parameter list is wrapped.
    statements, pending = [], ''
    for value in executable:
        trimmed = value.rstrip()
        if trimmed.endswith('`'):
            pending += trimmed[:-1]
            continue
        statements.append(pending + trimmed)
        pending = ''
    if pending:
        statements.append(pending)
    invocation = [value for value in statements if './eng/ci/get-integration-test-filter.ps1' in value]
    require(len(invocation) == 1, 'Composer must invoke get-integration-test-filter.ps1 exactly once')
    require("-Leg '${{ matrix.shard.leg }}'" in invocation[0], 'Composer must bind this shard its own leg')
    require('$filterInfo =' in invocation[0] and 'ConvertFrom-Json' in invocation[0],
            'Composer must capture the parsed filter result as $filterInfo')
    exports = [value for value in statements if 'INTEGRATION_TEST_FILTER=' in value]
    require(exports == ['          "INTEGRATION_TEST_FILTER=$($filterInfo.filter)" >> $env:GITHUB_ENV'],
            'Execution must export the composed filter exactly once, from the composer output')
    require(text.count('INTEGRATION_TEST_FILTER') == 3, 'Execution filter has an additional use or override')
    require('\n          dotnet test ${{ matrix.shard.filter }} \\\n' in runner[0] and
            '\n            --filter "${{ env.INTEGRATION_TEST_FILTER }}" \\\n' in runner[0], 'Execution source/filter binding changed')
    result = []
    for row in rows:
        name, leg, suite, source, _ = row.groups()
        # A LEGGED ROW IS A REAL ROUTE AND IS AUDITED. This used to `continue` on any non-empty leg,
        # annotated "this audit covers embedded unit assemblies, not namespace-split integration
        # assemblies". That was true of the SUITES and false of the AUDIT. A unit project can be listed
        # in a namespace-split suite's solution filter, and then the only routes that cover it are
        # legged ones -- so discarding them made this function report one route where it had reported
        # two, those projects resolved to NO route, and every integration-trait case in them was
        # reported as having no scheduled route. They were running the whole time, admitted by the
        # suite's complement leg, whose filter carries only negative clauses for the NAMED prefixes and
        # so selects any namespace outside them. The guard below could not detect the loss because it
        # only ever demanded at least one route.
        leg = '' if leg == "''" else leg
        require(not leg or suite, 'Legged route %r must declare its suite' % name)
        path = repo / source
        solution = json.loads(path.read_text())['solution']
        solution_root = (path.parent / solution['path'].replace('\\', '/')).resolve().parent
        projects = [(solution_root / p.replace('\\', '/')).resolve().relative_to(repo).as_posix()
                    for p in solution['projects']]
        result.append({'name': name, 'source': source, 'leg': leg, 'suite': suite or '',
                       'projects': projects,
                       'sourceSha256': hashlib.sha256(path.read_bytes()).hexdigest()})
    # EVERY RECOGNISED MATRIX ROW MUST BECOME A ROUTE. The guard below it demands only >= 1, which is
    # what let the dropped-leg regression through: one surviving route satisfied it while the inventory
    # had silently halved. This is derived from the matrix rather than pinned to a literal, so adding a
    # leg needs no edit here, but re-introducing a filter or a `continue` in the loop above fails.
    require(len(result) == len(rows),
            'Route inventory dropped %d of %d recognised matrix row(s)' % (len(rows) - len(result), len(rows)))
    require(result, 'No supported scheduled integration routes')
    return {'workflowSha256': hashlib.sha256(workflow.read_bytes()).hexdigest(), 'routes': result}


def compare(required, admitted):
    require(required.get('purpose') == 'execution', 'Wrong discovery purpose')
    require(required['discoveredCount'] == len(required['tests']), 'Incomplete independent discovery')
    expected = {case['id'] for case in required['tests']}
    require(len(expected) == len(required['tests']), 'Duplicate independent identity')
    observed = set()
    for census in admitted:
        for key in ('context', 'assemblySha256', 'adapterSha256', 'sdk', 'inputBundle'):
            require(census[key] == required[key], f'Route discovery input/context mismatch: {key}')
        require(census['discoveredCount'] == len(census['tests']), 'Incomplete route discovery')
        observed.update(case['id'] for case in census['tests'])
    missing = expected - observed
    require(not missing, 'Integration cases have no scheduled route: ' + ', '.join(
        case['name'] for case in required['tests'] if case['id'] in missing))
    return len(expected)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--repo', default='.')
    parser.add_argument('--required')
    parser.add_argument('--admitted', nargs='*', default=[])
    args = parser.parse_args()
    if args.required:
        count = compare(json.loads(Path(args.required).read_text(encoding='utf-8-sig')),
                        [json.loads(Path(p).read_text(encoding='utf-8-sig')) for p in args.admitted])
        print(f'EXAMINED: {count} independently discovered test identities', file=sys.stderr)
        print(count)
    else:
        result = routes(Path(args.repo).resolve())
        print(f"EXAMINED: {len(result['routes'])} scheduled integration routes", file=sys.stderr)
        print(json.dumps(result))
