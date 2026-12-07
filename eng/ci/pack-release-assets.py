#!/usr/bin/env python3
"""Pack the canonical package set into ONE archive, inside the official build, before attestation.

WHY ONE ARCHIVE. Every release asset is a separate content-creating API request. The published
ceiling is 80 such requests per minute and 100 concurrent; a 200-package set attached file by file
exceeds both, and no pacing changes that because the request count IS the asset count. One asset
puts the ceiling out of reach by construction rather than by arithmetic.

WHY IT IS PACKED **HERE**, IN THE PRODUCING BUILD, AND NOT IN THE RELEASE JOB. Because the archive
is then an attestation subject like every package inside it. A consumer runs one verification
against the file they downloaded and learns that this is the complete set and only that set --
signed, not asserted. Packed downstream instead, the archive's own bytes would appear in no
attestation, so the release job would be vouching for a container it had just produced, and the
one question an archive takes away from a consumer -- "is this all of them?" -- would have no
answer at all.

WHY THE RELEASE MUST CARRY THE PACKAGES. The public gallery repository-signs what it serves, adding
a countersignature to the archive, so the bytes a consumer downloads from the gallery are NOT the
bytes built and attested here and cannot satisfy this build's provenance attestation. The release
is the only place the attested bytes exist.

WHAT IS DELIBERATELY NOT IN HERE. Symbol packages and the hash manifest are not attestation
subjects. Carrying unattested bytes inside a container whose whole point is that its contents are
attested would make the guarantee untrue of part of it, which is worse than their absence.

The read-back is not ceremony. The asset a consumer receives is the archive, so verifying the
inputs and trusting the write would leave the only artifact that ships unmeasured.
"""
import argparse
import hashlib
import sys
sys.dont_write_bytecode = True
import zipfile
from pathlib import Path

# Already-compressed data: deflating a .nupkg again buys a rounding error, costs CPU on every
# release, and STORED keeps the container trivially reproducible.
COMPRESSION = zipfile.ZIP_STORED
# Fixed timestamp, so two runs over the same packages produce identical bytes. A container nobody
# can reproduce cannot be independently rebuilt and compared.
EPOCH = (1980, 1, 1, 0, 0, 0)


class Refusal(ValueError):
    pass


def digest_bytes(data):
    return hashlib.sha256(data).hexdigest()


def digest_file(path):
    value = hashlib.sha256()
    with path.open('rb') as handle:
        for block in iter(lambda: handle.read(1024 * 1024), b''):
            value.update(block)
    return value.hexdigest()


def archive_name(version):
    # Not <Id>.<Version>.zip: that is the shape of a package file name, and someone will try to
    # install it. This reads unmistakably as an archive.
    return f'excalibur-dispatch-v{version}-packages.zip'


def write_archive(destination, members):
    """Deterministic: sorted names, fixed timestamps, flat. Separated so a test can corrupt it."""
    with zipfile.ZipFile(destination, 'w', compression=COMPRESSION) as bundle:
        for name, path in members:
            entry = zipfile.ZipInfo(filename=name, date_time=EPOCH)
            entry.compress_type = COMPRESSION
            entry.external_attr = 0o644 << 16
            bundle.writestr(entry, path.read_bytes())


def pack(args):
    directory = Path(args.packages)
    if not directory.is_dir():
        raise Refusal('No package directory to pack: ' + str(directory))

    # Flat, and packages at the root: a consumer extracts and points a feed straight at the folder.
    names = sorted(path.name for path in directory.glob('*.nupkg'))
    if not names:
        raise Refusal('Zero packages to pack; an empty archive would read as a complete release')

    # EXAMINED: the denominator. A reader of a PASS cannot otherwise tell an archive holding the
    # whole set from one whose glob quietly matched fewer files than were built.
    print(f'EXAMINED: {len(names)} package(s) to pack')

    expected = {name: digest_file(directory / name) for name in names}
    archive = directory / archive_name(args.version)
    if archive.exists():
        raise Refusal('Refusing to overwrite an existing archive: ' + archive.name)
    write_archive(archive, [(name, directory / name) for name in names])

    # Read the container BACK, because the container is the artifact that ships.
    with zipfile.ZipFile(archive) as bundle:
        packed = sorted(bundle.namelist())
        if packed != names:
            raise Refusal('Packed archive does not contain exactly the package set that was built')
        for name in packed:
            if digest_bytes(bundle.read(name)) != expected[name]:
                raise Refusal(name + ': archive entry bytes do not match the package on disk')
        if any(zipfile.Path(bundle, name).at.count('/') for name in packed):
            raise Refusal('Archive must be flat; a nested entry breaks a folder-as-feed extraction')

    print(f'PACKED {archive.name} ({archive.stat().st_size} bytes) holding {len(names)} package(s)')
    return archive


def parse(argv=None):
    parser = argparse.ArgumentParser(description='Pack the canonical package set into one attestable archive.')
    parser.add_argument('--packages', required=True, help='directory holding the canonical *.nupkg set')
    parser.add_argument('--version', required=True, help='the version read back out of the packages')
    return parser.parse_args(argv)


if __name__ == '__main__':
    try:
        pack(parse())
    except Refusal as refusal:
        print('REFUSE release archive: ' + str(refusal))
        raise SystemExit(1)
