"""Exercise installation-relative models and explicit selection across upgrades."""
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import unittest

from cli import BIN, Cli
from models import MODEL, INT8, FP32


@unittest.skipUnless(os.getenv("RECALL_TEST_MODELS"), "needs both local packages")
class Distribution(Cli):
    def bundle(self, directory, *keys, default=None):
        install = self.cwd / directory
        install.mkdir()
        for file in BIN.parent.iterdir():
            if file == BIN or file.name.endswith(".so"):
                shutil.copy2(file, install)
        for key in keys:
            name, revision = key.split("@")
            src = Path(os.environ["RECALL_TEST_MODELS"]) / name / revision
            shutil.copytree(src, install / "models" / name / revision)
        if default:
            name, revision = default.split("@")
            (install / "models/default.json").write_text(json.dumps(dict(id=name, revision=revision)))
        for p in install.rglob("*"):
            p.chmod(0o555 if p.is_dir() or p.name == "recall" else 0o444)
        install.chmod(0o555)
        self.addCleanup(self.unprotect, install)
        return install / "recall"

    @staticmethod
    def unprotect(install):
        install.chmod(0o755)
        for p in install.rglob("*"):
            if p.is_dir():
                p.chmod(0o755)

    def run_bin(self, binary, *args, ok=True):
        result = subprocess.run([binary, *args, "--json"], capture_output=True, text=True, cwd=self.cwd, env=self.env, timeout=90)
        self.assertEqual(ok, result.returncode == 0, (args, result.stderr))
        return json.loads(result.stdout) if result.stdout and ok else None

    def test_bundle_to_standard_transfer(self):
        bundled = self.bundle("sender", INT8, default=INT8)
        plain = self.bundle("receiver")
        self.run_bin(bundled, "collection", "create", "wiki")
        file = self.cwd / "sessions.txt"
        file.write_text("Sessions expire after 30 minutes of inactivity.")
        self.run_bin(bundled, "add", "wiki", file)
        file.unlink()
        expected = self.run_bin(bundled, "search", "wiki", "sessions")
        archive = self.cwd / "wiki.recall"
        self.assertEqual([INT8], self.run_bin(bundled, "workspace", "export", "-o", archive)["models"])
        self.env["RECALL_HOME"] = str(self.cwd / "receiver-data")
        self.run_bin(plain, "workspace", "import", archive)
        self.assertEqual(expected, self.run_bin(plain, "search", "wiki", "sessions", "--mode", "hybrid"))
        model, = self.run_bin(plain, "model", "list")
        self.assertEqual("user", model["source"])
        self.assertTrue(model["active"])

    def test_upgrades(self):
        plain = self.bundle("zero")
        one = self.bundle("one", INT8, default=INT8)
        many = self.bundle("many", FP32, INT8, default=FP32)
        self.assertEqual([], self.run_bin(plain, "model", "list"))
        self.assertEqual(1, len(self.run_bin(one, "model", "list")))
        self.run_bin(one, "collection", "create", "a")
        self.assertTrue(self.run_bin(one, "model", "info", INT8)[0]["active"])
        self.run_bin(one, "model", "remove", INT8, ok=False)
        self.assertEqual(2, len(self.run_bin(many, "model", "list")))
        self.assertTrue(self.run_bin(many, "model", "info", INT8)[0]["active"])
        path = self.cwd / "a.md"
        path.write_text("Sedimentary rocks formed in the lake.")
        self.run_bin(many, "add", "a", path)
        path.unlink()
        self.assertEqual("hybrid", self.run_bin(many, "search", "a", "rocks")["mode"])
        self.run_bin(many, "model", "use", FP32)
        self.assertEqual("missing", self.run_bin(one, "model", "info", FP32)[0]["source"])
        self.assertEqual("keyword", self.run_bin(plain, "search", "a", "rocks")["mode"])
        self.run_bin(plain, "search", "a", "rocks", "--mode", "hybrid", ok=False)
        self.run_bin(plain, "model", "install", Path(os.environ["RECALL_TEST_MODELS"]) / MODEL / "fp32-v1")
        self.assertEqual("hybrid", self.run_bin(plain, "search", "a", "rocks")["mode"])
        self.assertEqual(2, len(self.run_bin(many, "model", "info", FP32)))
        self.run_bin(plain, "model", "remove", FP32, ok=False)
        with sqlite3.connect(self.home / "recall.db") as db:
            self.assertEqual(FP32, db.execute("SELECT model FROM state").fetchone()[0])


if __name__ == "__main__":
    unittest.main()
