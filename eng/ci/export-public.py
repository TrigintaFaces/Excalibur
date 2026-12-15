"""Prepare files for manual copying or verify a separate public Git snapshot."""
import argparse
import hashlib
import os
from pathlib import Path
import subprocess
import sys


def git(repo, *args):
    return subprocess.check_output(["git", "-C", repo, *args])


def commit(repo, revision):
    return git(repo, "rev-parse", "--verify", "--end-of-options",
               revision + "^{commit}").decode().strip()


def tree(repo, revision):
    entries = git(repo, "ls-tree", "-rz", "--full-tree", revision)
    result = {}
    for entry in entries.split(b"\0"):
        if entry:
            header, path = entry.split(b"\t", 1)
            mode, _, oid = header.decode().split()
            result[path.decode()] = (mode, oid)
    return result


def selection(source, baseline, additions, removals):
    configs = {"NuGet.Config", "NuGet.config"}
    if len(configs & source.keys()) != 1 or len(configs & baseline.keys()) != 1:
        raise ValueError("Expected one root NuGet.Config or NuGet.config in each repository")
    config = next(iter(configs & source.keys()))
    selected = {}
    seen = set()
    if not removals <= baseline.keys() or removals & (source.keys() | configs):
        raise ValueError("Only an existing public path deleted in the source can be removed")
    for path in sorted((baseline.keys() | additions) - removals):
        parts = path.split("/")
        if any(part in ("", ".", "..") or part.casefold() == ".git"
               or part.endswith((" ", ".")) or ":" in part or "\\" in part for part in parts):
            raise ValueError(f"Unsafe path {path!r}")
        if path.casefold() in seen or (path in configs and path not in baseline):
            raise ValueError(f"Case collision at {path}")
        seen.add(path.casefold())
        original = config if path in configs else path
        if original not in source:
            raise ValueError(f"Missing in source: {path}. Review deletion before using --remove.")
        mode, oid = source[original]
        if mode not in ("100644", "100755"):
            raise ValueError(f"Only regular files can be exported: {path}")
        # Manual copies on Windows retain the public index's executable bits.
        public_mode = baseline[path][0] if path in baseline else mode
        if public_mode not in ("100644", "100755"):
            raise ValueError(f"Unsupported public mode: {path}")
        selected[path] = public_mode, oid
    return selected


def prepare(source, public, selected, destination, algorithm):
    out = destination.resolve()
    if out.is_relative_to(public) or (out.is_relative_to(source) and not out.is_relative_to(source / "artifacts")):
        raise ValueError("Choose a new directory under private artifacts or outside both repositories")
    out.mkdir()
    # Batch raw blob reads bypass checkout filters, attributes, and uncommitted files.
    with subprocess.Popen(["git", "-C", source, "cat-file", "--batch"],
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE) as proc:
        try:
            for path, (mode, oid) in selected.items():
                proc.stdin.write((oid + "\n").encode())
                proc.stdin.flush()
                actual, kind, size = proc.stdout.readline().decode().split()
                if (actual, kind) != (oid, "blob"):
                    raise ValueError(f"Unexpected object for {path}")
                data = proc.stdout.read(int(size))
                if proc.stdout.read(1) != b"\n" or len(data) != int(size):
                    raise ValueError(f"Truncated object for {path}")
                target = out / path
                target.parent.mkdir(parents=True, exist_ok=True)
                with target.open("xb") as stream:
                    stream.write(data)
                if mode == "100755":
                    target.chmod(0o755)
                digest = hashlib.new(algorithm, f"blob {size}\0".encode())
                digest.update(target.read_bytes())
                if digest.hexdigest() != oid:
                    raise ValueError(f"Exported content mismatch for {path}")
        finally:
            proc.stdin.close()
        if proc.wait():
            raise ValueError("Git failed to read source objects")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", required=True, help="private commit ID")
    parser.add_argument("--public", type=Path, required=True, help="public checkout")
    parser.add_argument("--base", required=True, help="public commit ID before manual copy")
    parser.add_argument("--include", action="append", default=[], help="approve one new file")
    parser.add_argument("--remove", action="append", default=[], help="approve one deletion")
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--prepare", type=Path, help="create a new manual-copy folder")
    action.add_argument("--check-staged", action="store_true")
    action.add_argument("--check-commit", help="public commit to verify before push")
    args = parser.parse_args()
    source = Path(__file__).resolve().parents[2]
    public = args.public.resolve()
    if any(os.environ.get(key) for key in ("GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE")):
        raise ValueError("Run outside Git hooks with no repository environment overrides")
    if source == public or Path(git(public, "rev-parse", "--show-toplevel").decode().strip()).resolve() != public:
        raise ValueError("Specify the root of a separate public checkout")
    algorithm = git(source, "rev-parse", "--show-object-format").decode().strip()
    if git(public, "rev-parse", "--show-object-format").decode().strip() != algorithm:
        raise ValueError("Git object formats differ")
    private = commit(source, args.source)
    base = commit(public, args.base)
    if private != args.source or base != args.base:
        raise ValueError("Pin --source and --base to full commit IDs")
    selected = selection(tree(source, private), tree(public, base),
                         set(args.include), set(args.remove))
    if args.prepare:
        prepare(source, public, selected, args.prepare, algorithm)
    else:
        if args.check_staged:
            if commit(public, "HEAD") != base:
                raise ValueError("Public HEAD changed since the baseline")
            candidate = git(public, "write-tree").decode().strip()
        else:
            candidate = commit(public, args.check_commit)
            if git(public, "show", "-s", "--format=%P", candidate).decode().split() != [base]:
                raise ValueError("Public commit must have only the selected public baseline as parent")
        actual = tree(public, candidate)
        differences = sorted(p for p in actual.keys() | selected.keys() if actual.get(p) != selected.get(p))
        if differences:
            raise ValueError("Public snapshot differs:\n" + "\n".join(differences))
        if args.check_staged and (git(public, "write-tree").decode().strip() != candidate
                                  or commit(public, "HEAD") != base):
            raise ValueError("Public index or HEAD changed during validation")
        print(f"Verified public {'tree' if args.check_staged else 'commit'} {candidate}")
    print(f"PASS {len(selected)} files from {private} against {base}")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, subprocess.CalledProcessError) as error:
        sys.exit(f"REFUSE: {error}")
