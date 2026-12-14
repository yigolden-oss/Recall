"""Cross-workspace transfer using only the installed CLI and offline fixtures."""
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import unittest
import zipfile

from cli import Cli
from mcp import Server
from models import INT8, MODEL


class Archives(Cli):
    def setUp(self):
        super().setUp()
        self.folder = self.cwd / "alice" / "manuals"
        (self.folder / "sub").mkdir(parents=True)
        self.guide = self.folder / "sub" / "guide.md"
        self.guide.write_text("# Timeout\nSessions expire after 30 minutes of inactivity.")
        self.package = self.cwd / "guide.recall"
        self.backup = self.cwd / "backup.recall"
        self.cli("collection", "create", "docs")
        self.cli("add", "docs", self.folder, "--source", "reference")

    def switch(self, name):
        self.home = self.cwd / name
        self.env["RECALL_HOME"] = str(self.home)

    def test_workspace(self):
        self.cli("collection", "create", "other")
        self.cli("add", "other", self.guide)
        self.guide.write_text("# Revised\nSessions now last 45 minutes.")
        self.cli("sync", "docs", self.folder)
        before = self.data("collection", "list")
        hits = self.data("search", "docs", "sessions")
        (self.home / "management.token").write_text("private")
        (self.home / "staging").mkdir()
        (self.home / "staging" / "unexpected").write_text("not exported")
        generation, = (self.home / "indexes").iterdir()
        exported = self.data("workspace", "export", "-o", self.backup)
        self.assertEqual((2, 2), (exported["collections"], exported["documents"]))
        with zipfile.ZipFile(self.backup) as archive:
            manifest = json.loads(archive.read("manifest.json"))
            names = archive.namelist()
            self.assertEqual(generation.name, manifest["indexGeneration"])
            self.assertTrue(all(n in ("manifest.json", "checksums.json", "recall.db") or
                                n.startswith(f"indexes/{generation.name}/") for n in names))
            self.assertFalse(any(n.endswith("/lease") for n in names))
            self.assertNotIn(bytes(self.folder), archive.read("recall.db"))
            sums = json.loads(archive.read("checksums.json"))
            self.assertEqual({n: hashlib.sha256(archive.read(n)).hexdigest() for n in names if n != "checksums.json"}, sums)
        if os.name == "posix":
            self.assertEqual(0, self.backup.stat().st_mode & 0o077)
        original = self.backup.read_bytes()
        self.cli("workspace", "export", "-o", self.backup, ok=False)
        self.assertEqual(original, self.backup.read_bytes())
        moved = self.folder.rename(self.cwd / "bob manuals")
        self.switch("new state")
        self.assertEqual(exported, self.data("workspace", "import", self.backup))
        self.assertEqual(before, self.data("collection", "list"))
        self.assertEqual(hits, self.data("search", "docs", "sessions"))
        self.assertTrue((self.home / "indexes" / generation.name / "lease").exists())
        self.assertFalse((self.home / "management.token").exists())
        self.assertEqual(1, self.data("sync", "docs", moved)["unchanged"])
        self.assertIn("populated", self.cli("workspace", "import", self.backup, ok=False))
        self.assertEqual(before, self.data("collection", "list"))
        (moved / "sub" / "guide.md").write_text("Final revision")
        self.cli("sync", "docs", moved)
        result, = self.data("search", "docs", "final")["results"]
        self.assertEqual(hits["results"][0]["documentId"], result["documentId"])
        self.assertEqual(3, result["revision"])

    def test_collection(self):
        self.cli("collection", "create", "personal")
        private = self.cwd / "confidential.txt"
        private.write_text("SensitiveDocumentContent")
        self.cli("add", "personal", private)
        self.cli("collection", "export", "docs", "--output", self.package)
        with zipfile.ZipFile(self.package) as archive:
            self.assertCountEqual(["manifest.json", "checksums.json", "recall.db"], archive.namelist())
            self.assertNotIn(b"SensitiveDocumentContent", archive.read("recall.db"))
        self.folder.rename(self.cwd / "disconnected")
        self.switch("b")
        self.cli("collection", "create", "personal")
        self.cli("add", "personal", private)
        self.cli("workspace", "import", self.package, ok=False)
        self.cli("collection", "import", self.package)
        self.assertIn("already exists", self.cli("collection", "import", self.package, ok=False))
        self.cli("collection", "import", self.package, "--name", "duplicate")
        self.assertEqual(["docs", "duplicate", "personal"], [c["name"] for c in self.data("collection", "list")])
        first, = self.data("list", "docs")
        second, = self.data("list", "duplicate")
        self.assertNotEqual(first["documentId"], second["documentId"])
        self.assertEqual(first["sourceName"], second["sourceName"])
        self.assertEqual(1, len(self.data("search", "personal", "SensitiveDocumentContent")["results"]))
        self.cli("remove", "duplicate", second["documentId"])
        self.assertEqual([first], self.data("list", "docs"))
        server = Server(self, "--collection", "docs")
        self.assertEqual(self.data("search", "docs", "sessions"), server.call("search", query="sessions"))
        self.assertEqual([], server.call("search", query="SensitiveDocumentContent")["results"])

    def test_invalid_archive(self):
        self.cli("collection", "export", "docs", "-o", self.package)
        with zipfile.ZipFile(self.package) as original:
            entries = {name: original.read(name) for name in original.namelist()}

        self.switch("untouched")
        invalid = self.cwd / "bad.recall"

        def reject(updates, rebuild=True):
            modified = {**entries, **updates}
            if rebuild:
                modified["checksums.json"] = json.dumps({n: hashlib.sha256(v).hexdigest() for n, v in modified.items()
                                                        if n != "checksums.json"}).encode()
            with zipfile.ZipFile(invalid, "w") as output:
                for name, content in modified.items():
                    output.writestr(name, content)
            self.cli("collection", "import", invalid, ok=False)
            self.assertFalse(self.home.exists())

        reject({"recall.db": b"damaged"}, False)
        reject({"recall.db": b"damaged"})
        reject({"manifest.json": b"{}"})
        manifest = json.loads(entries["manifest.json"])
        for key, value in (("formatVersion", 9), ("databaseVersion", 0), ("collection", "other")):
            reject({"manifest.json": json.dumps({**manifest, key: value}).encode()})
        for name in ("../escape", "models/../../escape", "/absolute", "C:\\file", "management.token", "Recall.db"):
            reject({name: b"unwanted"})
        self.assertFalse((self.cwd / "escape").exists())
        db = self.cwd / "dirty.db"
        db.write_bytes(entries["recall.db"])
        with sqlite3.connect(db) as conn:
            conn.execute("PRAGMA ignore_check_constraints=ON")
            conn.execute("UPDATE documents SET path='/home/alice/file.md'")
        conn.close()
        reject({"recall.db": db.read_bytes()})
        db.write_bytes(entries["recall.db"])
        with sqlite3.connect(db) as conn:
            conn.execute("PRAGMA user_version=2")
        conn.close()
        reject({"recall.db": db.read_bytes()})
        self.assertFalse(list(self.cwd.glob(".recall_*")))

    def test_legacy_workspace_is_never_migrated(self):
        self.switch("old")
        self.home.mkdir()
        db = self.home / "recall.db"
        with sqlite3.connect(db) as conn:
            conn.execute("PRAGMA user_version=1")
            conn.execute("CREATE TABLE sources(root TEXT)")
            conn.execute("INSERT INTO sources VALUES('/old/source')")
        conn.close()
        before = db.read_bytes()
        self.assertIn("Unsupported Recall database", self.cli("collection", "create", "test", ok=False))
        self.assertEqual(before, db.read_bytes())

    def test_interrupted_index(self):
        # A stored revision can be newer than the active index. Export builds
        # an independent index and leaves the owner's recovery queue alone.
        db = self.home / "recall.db"
        with sqlite3.connect(db) as conn:
            conn.execute("CREATE TRIGGER stop BEFORE DELETE ON pending BEGIN SELECT RAISE(ABORT, 'stop'); END")
        conn.close()
        self.guide.write_text("Changed revision")
        self.cli("sync", "docs", self.folder, ok=False)
        self.assertEqual(1, self.data("collection", "info", "docs")["pending"])
        self.cli("workspace", "export", "-o", self.backup)
        self.assertEqual(1, self.data("collection", "info", "docs")["pending"])
        self.switch("restored")
        self.cli("workspace", "import", self.backup)
        self.assertEqual(0, self.data("collection", "info", "docs")["pending"])
        hit, = self.data("search", "docs", "Changed")["results"]
        self.assertEqual(2, hit["revision"])

    def test_missing_index(self):
        (self.home / "indexes").rename(self.cwd / "lost")
        self.cli("workspace", "export", "-o", self.backup)
        self.assertFalse((self.home / "indexes").exists())
        self.switch("restored")
        self.cli("workspace", "import", self.backup)
        self.assertEqual("ready", self.data("collection", "info", "docs")["indexStatus"])
        self.assertEqual(1, len(self.data("search", "docs", "sessions")["results"]))

    @unittest.skipUnless(os.getenv("RECALL_TEST_MODELS"), "needs the INT8 model")
    def test_offline_hybrid(self):
        self.cli("model", "install", Path(os.environ["RECALL_TEST_MODELS"]) / MODEL / "int8-v1")
        self.cli("model", "use", INT8)
        query = "Sessions expire after 30 minutes of inactivity."
        self.guide.unlink()
        hits = self.data("search", "docs", query, "--mode", "hybrid")
        self.assertTrue(hits["results"])
        generation, = (self.home / "indexes").iterdir()
        self.assertEqual([INT8], self.data("workspace", "export", "-o", self.backup)["models"])
        self.assertEqual([INT8], self.data("collection", "export", "docs", "--include-models", "-o", self.package)["models"])
        self.switch("hybrid")
        self.cli("workspace", "import", self.backup)
        self.assertTrue((self.home / "indexes" / generation.name).exists())
        self.assertEqual(hits, self.data("search", "docs", query, "--mode", "hybrid"))
        self.cli("collection", "import", self.package, "--name", "another")
        self.assertTrue(self.data("search", "another", query, "--mode", "semantic")["results"])
        self.switch("keyword")
        self.cli("collection", "import", self.package)
        self.assertFalse(self.data("model", "info", INT8)[0]["active"])
        self.assertEqual("keyword", self.data("search", "docs", "sessions")["mode"])


if __name__ == "__main__":
    unittest.main()
