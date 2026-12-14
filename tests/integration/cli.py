"""Process-level checks. Set RECALL_BIN to run against another build."""
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

BIN = Path(os.getenv("RECALL_BIN", "src/Recall/bin/Debug/net11.0/recall")).resolve()


class Cli(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.cwd = Path(work.name)
        self.home = self.cwd / "state"
        self.env = dict(os.environ, RECALL_HOME=str(self.home))

    def cli(self, *args, ok=True, stdin="", env=None):
        p = subprocess.run([BIN, *args], input=stdin, text=True, capture_output=True,
                           env=env or self.env, cwd=self.cwd, timeout=90)
        self.assertEqual(ok, p.returncode == 0, (args, p.stdout, p.stderr))
        return p.stdout if ok else p.stderr

    def data(self, *args):
        return json.loads(self.cli(*args, "--json"))

    def test_collections(self):
        self.assertEqual([], self.data("collection", "list"))
        self.assertFalse(self.home.exists())
        first = self.data("collection", "create", "work")
        self.assertEqual([first], self.data("collection", "list"))
        self.assertIn("already exists", self.cli("collection", "create", "work", ok=False))
        self.assertIn("absolute", self.cli("collection", "list", ok=False, env=dict(self.env, RECALL_HOME="relative")))
        self.assertEqual("[]", self.cli("collection", "list", "--json", env=dict(self.env, RECALL_HOME=str(self.cwd / "other"))).strip())
        self.cli("collection", "remove", "work", stdin="no\n", ok=False)
        self.assertEqual(first, self.data("collection", "info", "work"))
        self.cli("collection", "remove", "work", stdin="yes\n")
        self.assertNotEqual(first["id"], self.data("collection", "create", "work")["id"])


if __name__ == "__main__":
    unittest.main()
