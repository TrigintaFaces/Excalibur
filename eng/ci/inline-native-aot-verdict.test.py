#!/usr/bin/env python3
# SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
# SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
"""Fail-closed controls for the Native AOT smoke-test verdict.

The two arms that carry the whole gate are `test_a_managed_build_cannot_satisfy_the_run` and
`test_an_entry_point_that_does_no_work_cannot_satisfy_the_run`. This gate accepts a publish whose
log is full of vendor warnings, so the ONLY things standing between it and vacuity are that the
binary must be native and must reach our code. If either arm ever passes by accident, the gate is
worthless and should be deleted rather than trusted.
"""
import copy
import importlib.util
import json
from pathlib import Path
import tempfile
from unittest.mock import patch
import unittest

SPEC = importlib.util.spec_from_file_location('gate', Path(__file__).with_name('inline-native-aot-verdict.py'))
GATE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(GATE)

# Shaped on real ILC output measured from a strict win-x64 publish of the probe.
VENDOR = [
    'ILC : Trim analysis error IL2026: Microsoft.Data.SqlClient.Diagnostics.SqlDiagnosticListener.WriteConnectionCloseBefore(SqlConnection,String): Using member x [D:\\a\\probe\\SqlElasticInlineAotProbe.csproj]',
    'ILC : Trim analysis error IL2057: System.Configuration.TypeUtil.GetType(String,Boolean): Unrecognized value y [D:\\a\\probe\\SqlElasticInlineAotProbe.csproj]',
    'ILC : AOT analysis error IL3050: Microsoft.Data.SqlClient.SqlAuthenticationProviderRegistry.EnsureBootstrapped(): Requires dynamic code [D:\\a\\probe\\SqlElasticInlineAotProbe.csproj]',
]
EXPECT = 'INLINE_SQL required'


class VerdictTests(unittest.TestCase):
    def setUp(self):
        self.publish_log = 'Generating native code\n' + '\n'.join(VENDOR)
        self.run_log = 'Unhandled exception. System.InvalidOperationException: INLINE_SQL required\n   at Probe.Main()\n'
        self.properties = {'PublishAot': 'true', 'SuppressTrimAnalysisWarnings': 'false',
                           'TrimmerSingleWarn': 'false', 'RuntimeIdentifier': 'win-x64'}

    def check(self, publish_log=None, publish_exit=0, executable=True, run_exit=1, run_log=None):
        return GATE.classify(self.publish_log if publish_log is None else publish_log, publish_exit,
                             self.properties, executable, run_exit,
                             self.run_log if run_log is None else run_log, EXPECT)

    # ---- the two arms the gate rests on -------------------------------------------------------

    def test_a_managed_build_cannot_satisfy_the_run(self):
        managed = ('Unhandled exception. System.InvalidOperationException: dynamic code must be '
                   'disabled; a native result requires running the published native executable\n')
        with self.assertRaises(ValueError) as raised:
            self.check(run_log=managed)
        self.assertIn('managed build', str(raised.exception))

    def test_an_entry_point_that_does_no_work_cannot_satisfy_the_run(self):
        # Thompson's attack on the previous design: empty the probe's Program.cs and the publish
        # still succeeds with a native binary. Here that produces no expected output, so it fails.
        for empty in ('', '\n', 'Probe starting\n'):
            with self.subTest(run_log=repr(empty)), self.assertRaises(ValueError) as raised:
                self.check(run_log=empty)
            self.assertIn('did not reach the expected point', str(raised.exception))

    # ---- the happy path ----------------------------------------------------------------------

    def test_a_native_binary_that_ran_passes_and_counts_the_vendor_delta(self):
        result = self.check()
        self.assertEqual('native-binary-built-and-ran', result['decision'])
        self.assertEqual('pass', result['gate'])
        self.assertEqual('passed', result['publishStatus'])
        self.assertFalse(result['aotCertified'])
        self.assertEqual(3, result['vendorDiagnostics'])
        self.assertEqual({'IL2026': 1, 'IL2057': 1, 'IL3050': 1}, result['byCode'])

    def test_vendor_diagnostics_are_informational_and_do_not_gate(self):
        # Deliberate: a driver release that changes its message text or raises its count must not
        # redden this gate. Our own cleanliness is the analyzers' job, at compile time.
        grown = self.publish_log + '\n' + '\n'.join(
            'ILC : Trim analysis error IL2072: Microsoft.Data.SqlClient.Brand.New%d(): x' % n for n in range(40))
        result = self.check(publish_log=grown)
        self.assertEqual('pass', result['gate'])
        self.assertEqual(43, result['vendorDiagnostics'])

    # ---- publish-side guards -----------------------------------------------------------------

    def test_a_failed_publish_or_a_missing_binary_fails(self):
        with self.assertRaises(ValueError) as raised:
            self.check(publish_exit=1)
        self.assertIn('native publish failed', str(raised.exception))
        with self.assertRaises(ValueError) as raised:
            self.check(executable=False)
        self.assertIn('no native executable', str(raised.exception))

    def test_ilc_must_actually_have_run(self):
        with self.assertRaises(ValueError) as raised:
            self.check(publish_log='\n'.join(VENDOR))
        self.assertIn('ILC did not run', str(raised.exception))

    def test_analysis_cannot_be_switched_off_to_pass(self):
        for name, value in (('PublishAot', 'false'), ('SuppressTrimAnalysisWarnings', 'true'),
                            ('TrimmerSingleWarn', 'true')):
            with self.subTest(property=name):
                self.properties = {'PublishAot': 'true', 'SuppressTrimAnalysisWarnings': 'false',
                                   'TrimmerSingleWarn': 'false'}
                self.properties[name] = value
                with self.assertRaises(ValueError) as raised:
                    self.check()
                self.assertIn('not fully enabled', str(raised.exception))

    def test_a_missing_property_is_not_treated_as_satisfied(self):
        self.properties.pop('TrimmerSingleWarn')
        with self.assertRaises(ValueError):
            self.check()

    # ---- the parser ---------------------------------------------------------------------------

    def test_only_trim_and_aot_diagnostics_are_counted(self):
        noise = (self.publish_log + '\nfile: error MSB1001: Unknown switch'
                 + '\nwarning NU1901: Vulnerability' + '\nerror CS0103: name not found')
        self.assertEqual(3, len(GATE.diagnostics(noise)))

    def test_the_project_path_is_normalised_away(self):
        parsed = GATE.diagnostics(self.publish_log)
        self.assertTrue(all('.csproj' not in line for line in parsed), parsed)

    # ---- the CLI ------------------------------------------------------------------------------

    def _cli(self, root, run_log, publish_exit=0, run_exit=1, executable=True):
        (root / 'publish.log').write_text(self.publish_log)
        (root / 'run.log').write_text(run_log)
        (root / 'properties').write_text(json.dumps({'Properties': self.properties}))
        if executable:
            (root / 'probe.exe').write_bytes(b'native')
        cases = ''.join('<UnitTestResult testName="N.' + name + '" outcome="Passed" />' for name in GATE.TESTS)
        (root / 'sql-reflection-disabled.trx').write_text(
            '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">' + cases + '</TestRun>')
        argv = ['gate', '--publish-exit-code', str(publish_exit), '--run-exit-code', str(run_exit),
                '--expect-in-run', EXPECT]
        for name, value in {'publish-log': 'publish.log', 'properties': 'properties', 'results': '.',
                            'executable': 'probe.exe', 'run-log': 'run.log', 'output': 'verdict.json'}.items():
            argv.extend(['--' + name, str(root / value)])
        with patch.object(GATE.sys, 'argv', argv):
            code = GATE.main()
        return code, json.loads((root / 'verdict.json').read_text())

    def test_cli_passes_on_a_real_run_and_fails_on_a_managed_one(self):
        with tempfile.TemporaryDirectory() as directory:
            code, result = self._cli(Path(directory), self.run_log)
            self.assertEqual(0, code)
            self.assertEqual('native-binary-built-and-ran', result['decision'])
        with tempfile.TemporaryDirectory() as directory:
            code, result = self._cli(Path(directory), 'dynamic code must be disabled\n')
            self.assertEqual(1, code)
            self.assertEqual('fail', result['gate'])
            self.assertIn('managed build', result['reason'])

    def test_reflection_tests_cannot_be_absent_skipped_failed_or_duplicated(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'sql-reflection-disabled.trx'
            with self.assertRaises(ValueError):
                GATE.verify_tests(directory)
            cases = ''.join('<UnitTestResult testName="N.' + name + '" outcome="Passed" />' for name in GATE.TESTS)
            def write(value):
                path.write_text('<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">' + value + '</TestRun>')
            write(cases)
            GATE.verify_tests(directory)
            for invalid in ('', cases.replace('Passed', 'NotExecuted'), cases.replace('Passed', 'Failed'), cases + cases):
                write(invalid)
                with self.assertRaises(ValueError):
                    GATE.verify_tests(directory)


if __name__ == '__main__':
    unittest.main(verbosity=2)
