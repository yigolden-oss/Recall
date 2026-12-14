"""Linux cross-process WAL/index boundaries and sustained sync."""
from concurrent.futures import ThreadPoolExecutor
import fcntl
import hashlib
from pathlib import Path
import random
import sqlite3
import subprocess
import time
import unittest

from cli import BIN, Cli
from mcp import Server


class Recovery(Cli):
    def test_replay(self):
        self.cli("collection", "create", "a")
        docs = self.cwd / "docs"
        docs.mkdir()
        path = docs / "input.txt"
        path.write_text("beforechange")
        self.cli("add", "a", docs)
        path.write_text("afterchange")
        lease = next((self.home / "indexes").glob("*/lease"))
        with lease.open("rb") as handle:
            fcntl.flock(handle, fcntl.LOCK_SH)
            proc = subprocess.Popen([BIN, "update", "a", path], cwd=self.cwd, env=self.env, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            try:
                with sqlite3.connect(self.home / "recall.db") as db:
                    deadline = time.monotonic() + 15
                    while db.execute("SELECT count(*) FROM pending").fetchone()[0] == 0:
                        self.assertLess(time.monotonic(), deadline)
                        time.sleep(0.01)
            finally:
                proc.kill()
                proc.communicate()
        db.close()
        stale = self.data("search", "a", "beforechange")
        self.assertTrue(stale["incomplete"])
        self.assertEqual([], stale["results"])

        def snapshot():
            return {p: hashlib.sha256(p.read_bytes()).digest() for p in self.home.rglob("*") if p.is_file()}

        state = snapshot()
        self.cli("sync", "a", docs, "--dry-run")
        self.assertEqual(state, snapshot())
        self.assertEqual(1, self.data("collection", "info", "a")["pending"])
        self.cli("sync", "a", docs)
        result = self.data("search", "a", "afterchange")
        self.assertEqual(1, len(result["results"]))
        self.assertFalse(result["incomplete"])
        with sqlite3.connect(self.home / "recall.db") as db:
            db.execute("CREATE TRIGGER fail_ack BEFORE DELETE ON pending BEGIN SELECT RAISE(ABORT, 'interrupted'); END")
        path.write_text("newrevision")
        self.cli("sync", "a", docs, ok=False)
        self.assertTrue(self.data("search", "a", "newrevision")["incomplete"])
        with sqlite3.connect(self.home / "recall.db") as db:
            db.execute("DROP TRIGGER fail_ack")
        self.cli("collection", "create", "b")
        hits = self.data("search", "a", "newrevision")["results"]
        self.assertEqual(1, len(hits))
        self.assertEqual(3, hits[0]["revision"])
        docs.rename(self.cwd / "offline")
        self.cli("collection", "reindex", "a")
        self.assertEqual(hits, self.data("search", "a", "newrevision")["results"])

    def test_concurrent_writers(self):
        self.cli("collection", "create", "a")
        server = Server(self, "--collection", "a")
        paths = [self.cwd / f"file{i}.txt" for i in range(6)]
        for path in paths:
            path.write_text("Moonstone " + path.stem)

        # Competing processes register the same sources in a different order.
        with ThreadPoolExecutor(max_workers=6) as pool:
            changes = list(pool.map(lambda p: self.data("add", "a", p), [*paths, *reversed(paths)]))
        self.assertEqual(len(paths), sum(c["added"] for c in changes))
        self.assertEqual(len(paths), sum(c["unchanged"] for c in changes))
        documents = self.data("list", "a")
        self.assertEqual(sorted(p.name for p in paths), [d["path"] for d in documents])
        self.assertTrue(all(d["revision"] == 1 for d in documents))
        reply = server.call("search", query="Moonstone")
        self.assertFalse(reply["incomplete"])
        self.assertCountEqual([d["documentId"] for d in documents], [h["documentId"] for h in reply["results"]])

    def test_missing_index(self):
        self.cli("collection", "create", "a")
        docs = self.cwd / "docs"
        docs.mkdir()
        path = docs / "guide.txt"
        path.write_text("Moonstone")
        self.cli("add", "a", docs)
        path.unlink()
        expected = self.data("search", "a", "Moonstone")
        server = Server(self, "--all")
        indexes = self.home / "indexes"
        indexes.rename(self.cwd / "lost")
        self.assertEqual("missing", self.data("collection", "info", "a")["indexStatus"])
        self.assertEqual("missing", self.data("collection", "list")[0]["indexStatus"])
        self.assertEqual("missing", server.call("list_collections")[0]["indexStatus"])
        self.assertTrue(server.call("search", query="Moonstone")["incomplete"])
        self.cli("sync", "a", docs, "--dry-run")
        self.assertFalse(indexes.exists())
        self.cli("sync", "a", docs)
        self.assertEqual("ready", self.data("collection", "info", "a")["indexStatus"])
        self.assertEqual("ready", server.call("list_collections")[0]["indexStatus"])
        self.assertEqual(expected, server.call("search", query="Moonstone"))

    def test_repeated_sync(self):
        rng = random.Random(54)
        self.cli("collection", "create", "a")
        root = self.cwd / "docs"
        root.mkdir()
        files = {}
        for i in range(125):
            path = root / f"doc{i}.txt"
            files[path] = f"UID{i}token label common initial"
            path.write_text(files[path])
        self.cli("add", "a", root)
        server = Server(self, "--all")
        for iteration in range(100):
            for i in rng.sample(range(160), 12):
                path = root / f"doc{i}.txt"
                if path.exists() and rng.randrange(5) == 0:
                    del files[path]
                    path.unlink()
                else:
                    files[path] = f"UID{i}token label common r{iteration}"
                    path.write_text(files[path])
            self.cli("sync", "a", root, "--prune")
            docs = server.call("search", mode="keyword", query="common", limit=200)["results"]
            self.assertEqual(len(files), len(docs))
            self.assertEqual(files, {root / d["path"]: d["content"] for d in docs})
        self.assertLess(len(list((self.home / "indexes").rglob("*.seg"))), 40)


if __name__ == "__main__":
    unittest.main()
