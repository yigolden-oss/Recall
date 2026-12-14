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
        p = subprocess.run([*getattr(self, "prefix", []), BIN, *args], input=stdin, text=True, capture_output=True,
                           env=env or self.env, cwd=self.cwd, timeout=90)
        self.assertEqual(ok, p.returncode == 0, (args, p.stdout, p.stderr))
        return p.stdout if ok else p.stderr

    def data(self, *args):
        return json.loads(self.cli(*args, "--json"))


class CliTests(Cli):
    def test_formats(self):
        self.cli("collection", "create", "a")
        fixtures = Path(__file__).resolve().parents[1] / "Recall.Tests" / "Fixtures"
        self.assertIn("page 2", self.data("add", "a", fixtures / "pages.pdf")["diagnostics"][0])
        self.assertIn("OCR", self.cli("add", "a", fixtures / "image.pdf", ok=False))
        for term, page in [("Left", 1), ("中文", 3), ("CAFÉ", 3)]:
            hit, = self.data("search", "a", term)["results"]
            self.assertEqual(page, hit["page"])
        path = self.cwd / "more.txt"
        path.write_text("extra")
        self.cli("update", "a", path, ok=False)
        self.cli("add", "a", path)
        path.write_text("modified")
        self.cli("update", "a", path)
        self.assertEqual(2, self.data("search", "a", "modified")["results"][0]["revision"])
        self.cli("collection", "remove", "a", "--yes")
        self.assertEqual("modified", path.read_text())

    def test_sync(self):
        self.cli("collection", "create", "work")
        a, b = self.cwd / "a", self.cwd / "b"
        a.mkdir()
        b.mkdir()
        (a / "one.txt").write_text("yellow submarine")
        (a / "two.txt").write_text("other")
        (b / "three.md").write_text("# Old\nmissing")
        for root in [a, b]:
            self.cli("add", "work", root)
        (a / "one.txt").write_text("revised")
        (a / "two.txt").rename(a / "four.txt")
        (b / "three.md").unlink()
        (b / "bad.txt").write_bytes(b"\xff\x80")

        def snapshot():
            return {p: (p.stat().st_mtime_ns, p.stat().st_size) for p in self.home.rglob("*") if p.is_file()}

        before = snapshot()
        self.assertIn("--source", self.cli("sync", "work", a, "--prune", ok=False))
        self.cli("sync", "work", a, "--source", "unknown", ok=False)
        preview = self.cli("sync", "work", b, "--source", "b", "--prune", "--dry-run", ok=False)
        self.assertIn("bad.txt", preview)
        self.assertEqual(before, snapshot())
        self.assertIn("yellow submarine", self.cli("search", "work", "yellow"))
        self.cli("sync", "work", b, "--source", "b", "--prune", ok=False)
        self.cli("sync", "work", a, "--source", "a", "--prune")
        docs = self.data("list", "work")
        self.assertEqual(["four.txt", "one.txt", "three.md"], [x["path"] for x in docs])
        self.assertEqual(2, docs[1]["revision"])
        b.rename(self.cwd / "offline")
        self.cli("sync", "work", b, "--source", "b", "--prune", ok=False)
        self.assertEqual(docs, self.data("list", "work"))
        (self.cwd / "offline").rename(b)
        (b / "bad.txt").unlink()
        self.assertEqual(1, self.data("sync", "work", b, "--source", "b")["missing"])
        self.assertEqual(1, self.data("sync", "work", b, "--source", "b", "--prune")["removed"])
        self.cli("remove", "work", docs[0]["documentId"])
        self.assertEqual(1, self.data("sync", "work", a, "--source", "a")["added"])
        previous = self.data("list", "work")
        self.assertEqual(2, self.data("sync", "work", a, "--source", "a")["unchanged"])
        self.assertEqual(previous, self.data("list", "work"))
        self.assertTrue((a / "four.txt").exists())
        (a / "four.txt").unlink()
        (a / "one.txt").write_bytes(b"\xef\xbb\xbftruncated\xc3")
        self.cli("sync", "work", a, "--source", "a", "--prune", ok=False)
        self.assertEqual(previous, self.data("list", "work"))
        self.assertEqual("revised", self.data("search", "work", "revised")["results"][0]["content"])

    def test_portable_sources(self):
        self.cli("collection", "create", "a")
        folder = self.cwd / "alice" / "docs"
        (folder / "sub").mkdir(parents=True)
        (folder / "sub" / "one.md").write_text("original")
        for invalid in [str(folder), "a/b", "a\\b", ".", "..", "C:", " bad "]:
            self.cli("add", "a", folder, "--source", invalid, ok=False)
        self.assertEqual([], self.data("collection", "info", "a")["sources"])
        self.cli("add", "a", folder, "--source", "guides")
        source, = self.data("collection", "info", "a")["sources"]
        self.assertNotIn("root", source)
        self.assertEqual("guides", source["name"])
        doc, = self.data("list", "a")
        self.assertEqual("guides", doc["sourceName"])
        self.assertEqual("sub/one.md", doc["path"])
        self.assertNotIn(bytes(self.cwd), (self.home / "recall.db").read_bytes())
        new = folder.rename(self.cwd / "bob")
        self.cli("sync", "a", ok=False)
        self.assertEqual(1, self.data("sync", "a", new)["unchanged"])
        self.assertEqual([doc], self.data("list", "a"))
        file = new / "sub" / "one.md"
        file.write_text("revised")
        self.assertEqual(1, self.data("sync", "a", new)["updated"])
        changed, = self.data("list", "a")
        self.assertEqual((doc["documentId"], 2), (changed["documentId"], changed["revision"]))
        self.cli("add", "a", file, "--source", "individual")
        file.write_text("separate")
        self.assertIn("Several", self.cli("update", "a", file, ok=False))
        self.cli("update", "a", file, "--source", "individual")
        self.assertEqual("individual", self.data("search", "a", "separate")["results"][0]["sourceName"])
        self.cli("update", "a", file.rename(new / "other.md"), "--document-id", doc["documentId"])
        self.assertEqual(2, len(self.data("search", "a", "separate")["results"]))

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
