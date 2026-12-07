#!/usr/bin/env python3
"""Controls for the release archive packer, run as the WORKFLOW actually runs it.

The packing step is inline in the privileged finalizer because that job never checks the
repository out -- its inputs are downloaded artifacts, which are data and not tools, and the
reviewed-contract digest pins the job's YAML rather than the contents of any file it might
reference. So these arms extract the step's own body and execute it, the way this repository
already tests other inline workflow steps. A suite pointed at a convenient copy of the logic
would pass while the thing that ships went unexercised.

The archive becomes an attestation subject, so what it contains IS the guarantee: it must hold
exactly the built package set, nothing unattested, flat, reproducibly -- and a bad write must be
caught by reading the container back rather than trusted.
"""
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import sys
sys.dont_write_bytecode = True
import tempfile
import unittest
import zipfile

import yaml

REPO = Path(__file__).resolve().parents[2]
STEP = 'Pack the single attestable release archive'
VERSION = '10.0.0-alpha.22'
ARCHIVE = f'excalibur-dispatch-v{VERSION}-packages.zip'


def step_body(job, name):
    document = yaml.safe_load((REPO / '.github/workflows/official-build.yml').read_text(encoding='utf-8'))
    step = next(s for s in document['jobs'][job]['steps'] if s.get('name') == name)
    assert step.get('shell') == 'pwsh', 'this suite executes the step as pwsh; its shell changed'
    assert step.get('working-directory') == 'packages', 'the step runs inside the package directory'
    return step['run']


class InlinePackerControls(unittest.TestCase):
    def setUp(self):
        self.pwsh = shutil.which('pwsh')
        self.assertIsNotNone(self.pwsh, 'actual pwsh is required; a parser-only pass is not an execution proof')
        self.temporary = tempfile.TemporaryDirectory(prefix='packer-')
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.packages = self.root / 'packages'
        self.packages.mkdir()
        self.payloads = {}
        for name in ('Excalibur.Dispatch', 'Excalibur.Dispatch.Abstractions', 'Excalibur.Outbox'):
            filename = f'{name}.{VERSION}.nupkg'
            body = f'payload of {filename}'.encode('utf-8')
            (self.packages / filename).write_bytes(body)
            self.payloads[filename] = body
        # Present in the real build and deliberately NOT attestation subjects. Their presence is
        # part of the happy path: the step must leave them out.
        (self.packages / 'SHA256SUMS.txt').write_bytes(b'not a subject\n')
        (self.packages / 'build-receipt.json').write_bytes(b'{"not":"a subject"}')
        (self.packages / f'Excalibur.Dispatch.{VERSION}.snupkg').write_bytes(b'symbols')
        self.body = step_body('packages', STEP)

    def run_step(self, body=None):
        script = self.root / 'step.ps1'
        script.write_text(body if body is not None else self.body, encoding='utf-8')
        return subprocess.run([self.pwsh, '-NoProfile', '-File', str(script)],
                              cwd=self.packages, capture_output=True, text=True, timeout=180,
                              env=dict(os.environ, VERSION=VERSION))

    def archive(self):
        return self.packages / ARCHIVE

    # ---- what the attestation will cover --------------------------------------------------

    def test_holds_exactly_the_built_package_set(self):
        result = self.run_step()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn(f'EXAMINED: {len(self.payloads)} package(s)', result.stdout)
        with zipfile.ZipFile(self.archive()) as bundle:
            self.assertEqual(sorted(bundle.namelist()), sorted(self.payloads))
            for name in bundle.namelist():
                self.assertEqual(bundle.read(name), self.payloads[name])

    def test_nothing_unattested_rides_inside(self):
        self.assertEqual(self.run_step().returncode, 0)
        with zipfile.ZipFile(self.archive()) as bundle:
            held = bundle.namelist()
        for unattested in ('SHA256SUMS.txt', 'build-receipt.json'):
            self.assertNotIn(unattested, held, unattested + ' is not an attestation subject')
        self.assertFalse([n for n in held if n.endswith('.snupkg')], 'symbols are not subjects')

    def test_is_flat_so_the_extracted_folder_is_a_feed(self):
        self.assertEqual(self.run_step().returncode, 0)
        with zipfile.ZipFile(self.archive()) as bundle:
            self.assertFalse([n for n in bundle.namelist() if '/' in n])

    def test_entries_are_stored_not_deflated(self):
        """A .nupkg is already compressed; deflating again costs CPU every release for nothing."""
        self.assertEqual(self.run_step().returncode, 0)
        with zipfile.ZipFile(self.archive()) as bundle:
            self.assertEqual({i.compress_type for i in bundle.infolist()}, {zipfile.ZIP_STORED})

    def test_is_byte_identical_across_runs(self):
        self.assertEqual(self.run_step().returncode, 0)
        first = hashlib.sha256(self.archive().read_bytes()).hexdigest()
        self.archive().unlink()
        self.assertEqual(self.run_step().returncode, 0)
        self.assertEqual(hashlib.sha256(self.archive().read_bytes()).hexdigest(), first,
                         'a container nobody can rebuild cannot be independently compared')

    def test_the_name_cannot_be_mistaken_for_a_package(self):
        self.assertEqual(self.run_step().returncode, 0)
        self.assertTrue(self.archive().exists())
        self.assertFalse(ARCHIVE.endswith('.nupkg'))
        self.assertNotEqual(ARCHIVE, f'Excalibur.Dispatch.{VERSION}.packages.zip')

    # ---- refusals -------------------------------------------------------------------------

    def test_an_empty_package_set_is_refused(self):
        for path in self.packages.glob('*.nupkg'):
            path.unlink()
        result = self.run_step()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('zero packages to pack', result.stdout + result.stderr)

    def test_an_existing_archive_is_not_silently_overwritten(self):
        self.archive().write_bytes(b'someone else got here first')
        result = self.run_step()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('refusing to overwrite', (result.stdout + result.stderr).lower())

    def test_an_archive_written_wrong_is_caught_by_the_read_back(self):
        """Non-vacuity for the read-back, proved against the body that actually ships.

        Smuggle one entry in after the write. Verifying the inputs and trusting the write would
        let this through, and the archive is the artifact a consumer receives.
        """
        anchor = '} finally { $archive.Dispose() }'
        self.assertIn(anchor, self.body, 'the mutation anchor moved; this arm proves nothing')
        smuggle = anchor + """
          $tamper = [System.IO.Compression.ZipFile]::Open((Join-Path (Get-Location) $name), 'Update')
          try { $null = $tamper.CreateEntry('Excalibur.Smuggled.nupkg') } finally { $tamper.Dispose() }
"""
        result = self.run_step(self.body.replace(anchor, smuggle, 1))
        self.assertNotEqual(result.returncode, 0, 'a smuggled entry must not survive the read-back')
        self.assertIn('does not contain exactly the package set', result.stdout + result.stderr)

    def test_a_tampered_entry_payload_is_caught_by_the_read_back(self):
        """The set can be right while a payload is wrong, and that is the quieter failure."""
        anchor = '} finally { $archive.Dispose() }'
        swap = anchor + """
          $tamper = [System.IO.Compression.ZipFile]::Open((Join-Path (Get-Location) $name), 'Update')
          try {
            $victim = $tamper.Entries[0]
            $target = $victim.Open()
            try { $target.SetLength(0); $bytes = [System.Text.Encoding]::UTF8.GetBytes('swapped'); $target.Write($bytes, 0, $bytes.Length) } finally { $target.Dispose() }
          } finally { $tamper.Dispose() }
"""
        result = self.run_step(self.body.replace(anchor, swap, 1))
        self.assertNotEqual(result.returncode, 0, 'a swapped payload must not survive the read-back')
        self.assertIn('do not match the package on disk', result.stdout + result.stderr)


if __name__ == '__main__':
    unittest.main()
