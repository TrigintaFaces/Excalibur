"""Exercise manual publication using independent private and public histories."""
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest


def git(repo, *args):
    return subprocess.check_output(["git", "-C", repo, "-c", "user.name=Fixture",
                                    "-c", "user.email=fixture@example.invalid",
                                    "-c", "commit.gpgsign=false", *args], text=True).strip()


class PublicationTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.source = self.root / "source"
        self.public = self.root / "public"
        self.out = self.root / "copy"
        for repo in (self.source, self.public):
            repo.mkdir()
            git(repo, "init", "-q")
            git(repo, "config", "core.autocrlf", "false")
            (repo / "NuGet.config" if repo == self.source else repo / "NuGet.Config").write_bytes(b"config")
            for name in ("store.cs", "store tests.cs"):
                (repo / name).write_bytes(b"new" if repo == self.source else b"old")
            if repo == self.source:
                (repo / "private.txt").write_bytes(b"internal")
                (repo / "new.bin").write_bytes(b"\0\x80\xff")
            git(repo, "add", ".")
            git(repo, "commit", "-qm", "baseline")
        self.script = self.source / "eng/ci/export-public.py"
        self.script.parent.mkdir(parents=True)
        shutil.copyfile(Path(__file__).with_name("export-public.py"), self.script)
        self.base = git(self.public, "rev-parse", "HEAD")
        self.sha = git(self.source, "rev-parse", "HEAD")
        (self.source / "store.cs").write_bytes(b"uncommitted")

    def check(self, *args, error=None):
        result = subprocess.run([sys.executable, self.script, "--source", self.sha, "--base",
                                 self.base, "--public", self.public, *args],
                                capture_output=True, text=True)
        if error:
            self.assertNotEqual(result.returncode, 0)
            self.assertIn(error, result.stderr)
        else:
            self.assertEqual(result.returncode, 0, result.stderr)

    def test_manual_copy_and_commit(self):
        self.check("--prepare", self.out)
        self.assertEqual({p.name for p in self.out.iterdir()}, {"NuGet.Config", "store.cs", "store tests.cs"})
        self.assertEqual((self.out / "store.cs").read_bytes(), b"new")
        self.check("--prepare", self.out, error="REFUSE")
        shutil.copy(self.out / "store tests.cs", self.public)
        git(self.public, "add", ".")
        self.check("--check-staged", error="store.cs")
        shutil.copy(self.out / "store.cs", self.public)
        git(self.public, "add", ".")
        self.check("--check-staged")
        git(self.public, "commit", "-qm", "manual copy")
        self.check("--check-commit", "HEAD")
        git(self.public, "commit", "--allow-empty", "-qm", "wrong parent")
        self.check("--check-commit", "HEAD", error="parent")

    def test_additions_and_missing_files(self):
        self.check("--prepare", self.out, "--include", "new.bin")
        shutil.copytree(self.out, self.public, dirs_exist_ok=True)
        git(self.public, "add", ".")
        self.check("--check-staged", error="new.bin")
        self.check("--check-staged", "--include", "new.bin")
        git(self.public, "update-index", "--chmod=+x", "store.cs")
        self.check("--check-staged", "--include", "new.bin", error="store.cs")
        git(self.public, "rm", "--cached", "-f", "store tests.cs")
        self.check("--check-staged", "--include", "new.bin", error="store tests.cs")
        self.check("--prepare", self.out, "--include", "../secret", error="Unsafe")


if __name__ == "__main__":
    unittest.main()
