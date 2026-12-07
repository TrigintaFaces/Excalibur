#!/usr/bin/env python3
"""Controls for the release archive packer.

The archive becomes an attestation subject, so what it contains IS the guarantee. Every arm here
is about that: it holds exactly the built package set, it holds nothing unattested, it is flat, it
is reproducible, and a bad write is caught by reading the container back rather than trusted.
"""
import hashlib
import importlib.util
import subprocess
import sys
sys.dont_write_bytecode = True
import tempfile
import unittest
import zipfile
from pathlib import Path

SCRIPT = Path(__file__).with_name('pack-release-assets.py')
spec = importlib.util.spec_from_file_location('packer', SCRIPT)
packer = importlib.util.module_from_spec(spec)
spec.loader.exec_module(packer)

VERSION = '10.0.0-alpha.22'


def digest(data):
    return hashlib.sha256(data).hexdigest()


class PackerControls(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix='packer-')
        self.addCleanup(self.temporary.cleanup)
        self.packages = Path(self.temporary.name) / 'packages'
        self.packages.mkdir()
        self.payloads = {}
        for name in ('Excalibur.Dispatch', 'Excalibur.Dispatch.Abstractions', 'Excalibur.Outbox'):
            filename = f'{name}.{VERSION}.nupkg'
            body = f'payload of {filename}'.encode('utf-8')
            (self.packages / filename).write_bytes(body)
            self.payloads[filename] = body
        # Present on disk in the real build and deliberately NOT attestation subjects. Their
        # presence is part of the happy path: the packer must leave them out.
        (self.packages / 'SHA256SUMS.txt').write_bytes(b'not a subject\n')
        (self.packages / 'build-receipt.json').write_bytes(b'{"not":"a subject"}')
        (self.packages / f'Excalibur.Dispatch.{VERSION}.snupkg').write_bytes(b'symbols')

    def pack(self):
        return packer.pack(packer.parse(['--packages', str(self.packages), '--version', VERSION]))

    def archive(self):
        return self.packages / packer.archive_name(VERSION)

    def run_command(self):
        return subprocess.run([sys.executable, str(SCRIPT), '--packages', str(self.packages),
                               '--version', VERSION], capture_output=True, text=True)

    # ---- what the attestation will cover --------------------------------------------------

    def test_holds_exactly_the_built_package_set(self):
        self.pack()
        with zipfile.ZipFile(self.archive()) as bundle:
            self.assertEqual(sorted(bundle.namelist()), sorted(self.payloads))
            for name in bundle.namelist():
                self.assertEqual(bundle.read(name), self.payloads[name])

    def test_nothing_unattested_rides_inside(self):
        self.pack()
        with zipfile.ZipFile(self.archive()) as bundle:
            held = bundle.namelist()
        for unattested in ('SHA256SUMS.txt', 'build-receipt.json'):
            self.assertNotIn(unattested, held, unattested + ' is not an attestation subject')
        self.assertFalse([name for name in held if name.endswith('.snupkg')],
                         'symbol packages are not attestation subjects')

    def test_is_flat_so_the_extracted_folder_is_a_feed(self):
        self.pack()
        with zipfile.ZipFile(self.archive()) as bundle:
            self.assertFalse([name for name in bundle.namelist() if '/' in name])

    def test_is_byte_identical_across_runs(self):
        self.pack()
        first = self.archive().read_bytes()
        self.archive().unlink()
        self.pack()
        self.assertEqual(digest(self.archive().read_bytes()), digest(first),
                         'a container nobody can reproduce cannot be independently rebuilt')

    def test_the_name_cannot_be_mistaken_for_a_package(self):
        name = packer.archive_name(VERSION)
        self.assertEqual(name, f'excalibur-dispatch-v{VERSION}-packages.zip')
        self.assertFalse(name.endswith('.nupkg'))
        self.assertNotEqual(name, f'Excalibur.Dispatch.{VERSION}.packages.zip')

    # ---- refusals -------------------------------------------------------------------------

    def test_an_empty_package_set_is_refused(self):
        for path in self.packages.glob('*.nupkg'):
            path.unlink()
        with self.assertRaisesRegex(packer.Refusal, 'Zero packages to pack'):
            self.pack()

    def test_a_missing_directory_is_refused(self):
        with self.assertRaisesRegex(packer.Refusal, 'No package directory'):
            packer.pack(packer.parse(['--packages', str(self.packages / 'absent'), '--version', VERSION]))

    def test_an_existing_archive_is_not_silently_overwritten(self):
        self.archive().write_bytes(b'someone else got here first')
        with self.assertRaisesRegex(packer.Refusal, 'Refusing to overwrite'):
            self.pack()

    def test_an_archive_written_wrong_is_caught_by_the_read_back(self):
        """Non-vacuity for the read-back.

        Verifying the inputs and trusting the write is the gap: the asset a consumer receives is
        the archive, so the archive is what has to be measured.
        """
        honest = packer.write_archive

        def smuggle(destination, members):
            honest(destination, members)
            with zipfile.ZipFile(destination, 'a') as bundle:
                bundle.writestr('Excalibur.Smuggled.nupkg', b'never built')

        packer.write_archive = smuggle
        try:
            with self.assertRaisesRegex(packer.Refusal, 'does not contain exactly the package set'):
                self.pack()
        finally:
            packer.write_archive = honest

    def test_a_nested_entry_is_refused(self):
        honest = packer.write_archive

        def nest(destination, members):
            honest(destination, members)
            with zipfile.ZipFile(destination, 'a') as bundle:
                bundle.writestr('nested/Excalibur.Dispatch.' + VERSION + '.nupkg', b'wrong place')

        packer.write_archive = nest
        try:
            with self.assertRaises(packer.Refusal):
                self.pack()
        finally:
            packer.write_archive = honest

    # ---- runnable as a process ------------------------------------------------------------

    def test_the_command_line_reports_what_it_examined_and_exits_zero(self):
        result = self.run_command()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn(f'EXAMINED: {len(self.payloads)} package(s)', result.stdout)
        self.assertIn('PACKED ' + packer.archive_name(VERSION), result.stdout)

    def test_a_refusal_exits_nonzero_and_says_why(self):
        for path in self.packages.glob('*.nupkg'):
            path.unlink()
        result = self.run_command()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('REFUSE', result.stdout + result.stderr)


if __name__ == '__main__':
    unittest.main()
