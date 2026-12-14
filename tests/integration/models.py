"""Set RECALL_TEST_MODELS to the folder holding both catalog revisions."""
import os
from pathlib import Path
import sqlite3
import subprocess
import time
import unittest

from cli import BIN, Cli
from mcp import Server

MODEL = "multilingual-e5-small"
INT8 = MODEL + "@int8-v1"
FP32 = MODEL + "@fp32-v1"


@unittest.skipUnless(os.getenv("RECALL_TEST_MODELS"), "needs both local packages")
class ModelTests(Cli):
    def setUp(self):
        super().setUp()
        self.models = Path(os.environ["RECALL_TEST_MODELS"]) / MODEL
        self.docs = self.cwd / "corpus"
        self.docs.mkdir()
        self.cli("collection", "create", "a")
        (self.docs / "session.md").write_text("# Session lifetime\nSessions expire after 30 minutes of inactivity.")
        (self.docs / "travel.txt").write_text("The train to Amsterdam departs at noon.")
        self.cli("add", "a", self.docs)

    def state(self):
        with sqlite3.connect(self.home / "recall.db") as db:
            return db.execute("SELECT generation,model,fingerprint FROM state").fetchone()

    def test_interrupted_activation(self):
        self.cli("model", "install", self.models / "int8-v1")
        (self.docs / "long.txt").write_text("Starfruit grows in a tropical climate. " * 3000)
        self.cli("sync", "a", self.docs)
        before = self.state()
        original = self.data("search", "a", "Amsterdam")
        self.docs.rename(self.cwd / "offline")
        indexes = self.home / "indexes"
        old = set(indexes.iterdir())
        process = subprocess.Popen([BIN, "model", "use", INT8], env=self.env, cwd=self.cwd,
                                   stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        try:
            deadline = time.monotonic() + 60
            # A fresh generation is created after staging chunks and before embedding batches.
            while set(indexes.iterdir()) == old:
                self.assertIsNone(process.poll())
                self.assertLess(time.monotonic(), deadline)
                time.sleep(0.005)
        finally:
            process.kill()
            process.communicate()
        self.assertEqual(before, self.state())
        self.assertEqual(original, self.data("search", "a", "Amsterdam"))
        self.cli("collection", "reindex", "a")
        self.assertEqual(original, self.data("search", "a", "Amsterdam"))
        self.assertEqual(1, len(list(indexes.iterdir())))

    def test_switch(self):
        server = Server(self, "--collection", "a")
        original = self.state()
        self.cli("model", "install", self.models / "int8-v1")
        self.assertEqual(original, self.state())
        self.docs.rename(self.cwd / "offline")
        self.cli("model", "use", INT8)
        activated = self.state()
        self.assertEqual(INT8, activated[1])
        question = "Sessions expire after 30 minutes of inactivity."
        self.assertEqual(self.data("search", "a", question, "--mode", "semantic"),
                         server.call("search", query=question, mode="semantic"))
        (self.home / "indexes").rename(self.cwd / "missing-index")
        self.assertEqual("missing", self.data("model", "info", INT8)[0]["indexStatus"])
        self.cli("collection", "reindex", "a")
        self.assertEqual("ready", self.data("model", "list")[0]["indexStatus"])
        self.assertEqual("session.md", server.call("search", query=question, mode="semantic")["results"][0]["path"])
        activated = self.state()
        self.cli("model", "remove", INT8, ok=False)
        self.assertTrue(self.data("model", "info", INT8)[0]["active"])
        self.cli("model", "install", self.models / "fp32-v1")
        process = subprocess.Popen([BIN, "model", "use", FP32], env=self.env, cwd=self.cwd, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        calls = 0
        while process.poll() is None:
            self.assertEqual(1, len(server.call("search", query="Amsterdam", mode="keyword")["results"]))
            hit = server.call("search", query=question, mode="semantic")["results"][0]
            self.assertEqual("session.md", hit["path"])
            calls += 1
            time.sleep(0.02)
        out, err = process.communicate(timeout=60)
        self.assertEqual(0, process.returncode, (out, err))
        self.assertGreater(calls, 0)
        final = self.state()
        self.assertEqual(FP32, final[1])
        self.assertNotEqual(activated[0], final[0])
        self.assertNotEqual(activated[2], final[2])
        self.assertEqual(self.data("search", "a", question, "--mode", "semantic"),
                         server.call("search", query=question, mode="semantic"))
        self.cli("model", "remove", INT8)
        (self.cwd / "offline").rename(self.docs)
        self.assertEqual(2, self.data("sync", "a", self.docs)["unchanged"])
        (self.docs / "travel.txt").write_text("The ferry departs at midday.")
        self.assertEqual(1, self.data("sync", "a", self.docs)["updated"])
        self.assertEqual(1, len(server.call("search", query="ferry", mode="keyword")["results"]))
        active = self.home / "models" / MODEL / "fp32-v1"
        active.rename(self.cwd / "absent")
        self.assertEqual("missing", self.data("model", "list")[0]["source"])
        self.assertEqual(1, len(server.call("search", query="ferry", mode="keyword")["results"]))
        (self.cwd / "absent").rename(active)
        self.assertTrue(self.data("model", "info", FP32)[0]["active"])


if __name__ == "__main__":
    unittest.main()
