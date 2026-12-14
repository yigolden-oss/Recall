"""Linux terminal and stream contracts. File locks gate work independently of CPU speed."""
from contextlib import contextmanager
import fcntl
import json
import os
import pty
import select
import signal
import socket
import sqlite3
import subprocess
import termios
import unittest

from cli import BIN, Cli
from mcp import Server


def read(fd, timeout=0):
    data = b""
    while select.select([fd], [], [], timeout)[0]:
        chunk = os.read(fd, 8192)
        if not chunk:
            break
        data += chunk
        timeout = 0
    return data.replace(b"\r\n", b"\n")


class Progress(Cli):
    @contextmanager
    def command(self, *args, pipe=None, ci=False, term="ansi"):
        terminals = [pty.openpty() for _ in range(3)]
        env = dict(self.env, TERM=term)
        for key in ("CI", "CONTINUOUS_INTEGRATION", "GITHUB_ACTIONS", "TF_BUILD", "GITLAB_CI",
                    "JENKINS_URL", "TEAMCITY_VERSION", "BUILDKITE", "CIRCLECI", "TRAVIS"):
            env.pop(key, None)
        if ci:
            env["CI"] = "true"
        streams = [slave for _, slave in terminals]
        for slave in streams:
            termios.tcsetwinsize(slave, (25, 100))
        if pipe is not None:
            streams[pipe] = subprocess.PIPE
        try:
            with subprocess.Popen([BIN, *args], cwd=self.cwd, env=env, stdin=streams[0], stdout=streams[1],
                                  stderr=streams[2], start_new_session=True) as process:
                try:
                    yield process, *(master for master, _ in terminals)
                finally:
                    if process.poll() is None:
                        process.kill()
        finally:
            for pair in terminals:
                for fd in pair:
                    os.close(fd)

    def test_matrix(self):
        self.cli("collection", "create", "seed")
        for n, (args, ci, pipe, visible) in enumerate([
            ([], False, None, True),
            (["--progress", "auto"], True, None, False),
            (["--progress", "always"], True, None, True),
            (["--progress", "never"], False, None, False),
            (["--progress", "never", "--progress", "always"], False, None, False),
            (["--progress", "always", "--json"], False, None, False),
            *[(["--progress", "always"], False, i, False) for i in range(3)],
        ]):
            with self.subTest(args=args, ci=ci, pipe=pipe), (self.home / "writer.lock").open("rb") as lock:
                fcntl.flock(lock, fcntl.LOCK_EX)
                name = f"test{n}"
                terminal = "ansi" if visible else "xterm"
                with self.command(*args, "collection", "create", name, pipe=pipe, ci=ci, term=terminal) as (proc, _, out, err):
                    frame = read(out, 5 if visible else 1.4)
                    self.assertIsNone(proc.poll())
                    if visible:
                        self.assertIn(b"Opening workspace", frame)
                        self.assertIn(b"00:01", frame)
                    else:
                        self.assertFalse(frame)
                    fcntl.flock(lock, fcntl.LOCK_UN)
                    stdout, stderr = proc.communicate(timeout=10)
                    result = stdout if pipe == 1 else read(out)
                    self.assertFalse(stderr or read(err))
                    self.assertEqual(0, proc.returncode)
                    if visible:
                        self.assertRegex(result, rb"\r +\rtest")
                        result = result.split(b"\r")[-1]
                    if "--json" in args:
                        self.assertEqual(name, json.loads(result)["name"])
                    else:
                        self.assertTrue(result.startswith(name.encode() + b"\t"))
                    self.assertEqual(1, result.count(b"\n"))
                    self.assertNotIn(b"\r", result)
                    self.assertNotIn(b"\x1b", result)

    def test_xterm_json_and_silent_commands(self):
        self.cli("collection", "create", "work")
        plain = self.cli("collection", "list").encode()
        with self.command("collection", "list", "--progress", "never", term="xterm") as (proc, _, out, err):
            self.assertEqual(0, proc.wait(timeout=10))
            self.assertEqual(plain, read(out))
            self.assertFalse(read(err))
        with self.command("collection", "list", "--json", "--progress", "always", term="xterm") as (proc, _, out, err):
            self.assertEqual(0, proc.wait(timeout=10))
            self.assertEqual("work", json.loads(read(out))[0]["name"])
            self.assertFalse(read(err))
        with self.command("collection", "remove", "work", "--json", term="xterm") as (proc, inp, out, err):
            self.assertIn(b"[y/N]", read(err, 5))
            os.write(inp, b"no\n")
            self.assertEqual(1, proc.wait(timeout=10))
            self.assertIn(b"Removal cancelled", read(err))
            self.assertFalse(read(out))
        with self.command("collection", "remove", "work", "-y", term="xterm") as (proc, _, out, err):
            self.assertEqual(0, proc.wait(timeout=10))
            self.assertFalse(read(out) or read(err))

    def test_prompt_and_interrupt(self):
        self.cli("collection", "create", "work")
        with (self.home / "writer.lock").open("rb") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            with self.command("collection", "remove", "work", "--progress", "always") as (proc, inp, out, err):
                self.assertIn(b"Opening workspace", read(out, 5))
                fcntl.flock(lock, fcntl.LOCK_UN)
                self.assertIn(b"[y/N]", read(err, 5))
                self.assertRegex(read(out), rb"\r +\r$")
                self.assertFalse(read(out, 1.4))
                os.write(inp, b"no\n")
                self.assertNotEqual(0, proc.wait(timeout=10))
                self.assertIn(b"Removal cancelled.", read(err))
                self.assertFalse(read(out))
            fcntl.flock(lock, fcntl.LOCK_EX)
            with self.command("collection", "create", "interrupted") as (proc, _, out, err):
                self.assertIn(b"Opening workspace", read(out, 5))
                proc.send_signal(signal.SIGINT)
                self.assertNotEqual(0, proc.wait(timeout=8))
                self.assertRegex(read(out), rb"\r +\r$")
                self.assertFalse(read(err))
        self.assertEqual(["work"], [c["name"] for c in self.data("collection", "list")])

    def test_first_file_and_preview(self):
        self.cli("collection", "create", "a")
        folder = self.cwd / "docs"
        folder.mkdir()
        self.cli("add", "a", folder)
        fifo = folder / "private-marker.txt"
        os.mkfifo(fifo)
        for args, phase in [
            (("sync", "a", folder, "--dry-run"), b"Scanning and extracting files"),
            (("add", "a", fifo), b"Reading and extracting file"),
        ]:
            with self.command(*args) as (proc, _, out, err):
                with fifo.open("r+b", buffering=0) as gate:
                    frame = read(out, 6)
                    self.assertIn(phase, frame)
                    self.assertNotIn(b"private-marker", frame)
                    self.assertIsNone(proc.poll())
                    gate.write(b"A larkspur meadow.")
                self.assertEqual(0, proc.wait(timeout=10))
                self.assertEqual(1, read(out).count(b"added 1, updated 0"))
                self.assertFalse(read(err))
            self.assertEqual(0 if "--dry-run" in args else 1, len(self.data("list", "a")))

    def test_archive_runner(self):
        self.cli("collection", "create", "a")
        archive = self.cwd / "name.recall"
        with (self.home / "writer.lock").open("rb") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            with self.command("workspace", "export", "-o", archive) as (proc, _, out, err):
                self.assertIn(b"Opening workspace for export", read(out, 5))
                self.assertFalse(archive.exists())
                fcntl.flock(lock, fcntl.LOCK_UN)
                self.assertEqual(0, proc.wait(timeout=10))
                self.assertEqual(1, read(out).count(b"Exported workspace"))
                self.assertFalse(read(err))

    def test_search_and_silent_removals(self):
        self.cli("collection", "create", "work")
        for i in range(2):
            note = self.cwd / f"{i}.txt"
            note.write_text("A sparrow in a haystack.")
            self.cli("add", "work", note)
        first = self.data("list", "work")[0]["documentId"]
        query = ("search", "work", "sparrow")
        results = self.cli(*query).encode()
        with next((self.home / "indexes").glob("*/lease")).open("rb") as lock:
            for args, phase, expected in [
                (query, b"Searching documents", results),
                (("remove", "work", first), b"Updating index", b""),
                (("collection", "remove", "work", "-y"), b"Updating index", b""),
            ]:
                fcntl.flock(lock, fcntl.LOCK_EX)
                with self.subTest(args=args), self.command(*args) as (proc, _, out, err):
                    self.assertIn(phase, read(out, 5))
                    fcntl.flock(lock, fcntl.LOCK_UN)
                    self.assertEqual(0, proc.wait(timeout=10))
                    self.assertEqual(expected, read(out).split(b"\r")[-1])
                    self.assertFalse(read(err))
        self.assertEqual([], self.data("collection", "list"))

    def test_model_inspection(self):
        self.cli("collection", "create", "work")
        folder = self.home / "models" / "sample" / "local"
        folder.mkdir(parents=True)
        manifest = folder / "manifest.json"
        os.mkfifo(manifest)
        with self.command("model", "list") as (proc, _, out, err):
            with manifest.open("r+b", buffering=0) as gate:
                self.assertIn(b"Inspecting models", read(out, 6))
                gate.write(b"{}")
            self.assertEqual(0, proc.wait(timeout=10))
            result = read(out).split(b"\r")[-1]
            self.assertFalse(read(err))
        manifest.unlink()
        manifest.write_text("{}")
        self.assertIn(b"sample@local", result)
        self.assertEqual(self.cli("model", "list").encode(), result)

    def test_partial_and_failed_drain(self):
        self.cli("collection", "create", "work")
        seed = self.cwd / "seed.txt"
        seed.write_text("seed")
        self.cli("add", "work", seed)
        folder = self.cwd / "input"
        folder.mkdir()
        (folder / "valid.txt").write_text("indexed")
        (folder / "bad.txt").write_bytes(b"\xff\x80")
        with next((self.home / "indexes").glob("*/lease")).open("rb") as lock:
            fcntl.flock(lock, fcntl.LOCK_SH)
            with self.command("add", "work", folder) as (proc, _, out, err):
                frame = read(out, 5)
                self.assertIn(b"Updating index", frame)
                self.assertNotIn(b"added", frame)
                self.assertFalse(read(err))
                fcntl.flock(lock, fcntl.LOCK_UN)
                self.assertEqual(1, proc.wait(timeout=10))
                self.assertEqual(1, read(out).count(b"added 1, updated 0"))
                self.assertEqual(1, read(err).count(b"bad.txt"))
        self.assertEqual(0, self.data("collection", "info", "work")["pending"])
        with sqlite3.connect(self.home / "recall.db") as db:
            db.execute("CREATE TRIGGER fail_ack BEFORE DELETE ON pending BEGIN SELECT RAISE(ABORT,'interrupted'); END")
        seed.write_text("changed")
        result = subprocess.run([BIN, "update", "work", seed, "--json", "--progress", "always"],
                                env=self.env, capture_output=True, timeout=10)
        self.assertEqual(1, result.returncode)
        self.assertEqual(1, json.loads(result.stdout)["updated"])
        self.assertEqual(1, result.stderr.count(b"Indexing failed"))
        self.assertIn(b"Saved changes", result.stderr)
        with db:
            db.execute("DROP TRIGGER fail_ack")
            db.execute("CREATE TRIGGER ignore_ack BEFORE DELETE ON pending BEGIN SELECT RAISE(IGNORE); END")
        saved = subprocess.run([BIN, "collection", "create", "saved", "--json"], env=self.env, capture_output=True, timeout=10)
        self.assertEqual(1, saved.returncode)
        self.assertEqual("saved", json.loads(saved.stdout)["name"])
        self.assertIn(b"Indexing incomplete", saved.stderr)
        with db:
            db.execute("DROP TRIGGER ignore_ack")
        db.close()
        self.cli("sync", "work", folder, "--dry-run", ok=False)
        self.assertEqual(1, self.data("collection", "info", "work")["pending"])
        self.cli("collection", "create", "next")
        self.assertEqual(0, self.data("collection", "info", "work")["pending"])

    def test_protocol_and_errors(self):
        from web import free_port

        self.cli("collection", "create", "a")
        self.assertIn("--progress", self.cli("collection", "create", "--help"))
        self.assertIn("invalid", self.cli("collection", "list", "--progress", "invalid", ok=False))
        self.cli("collection", "list", "--progress", "--json", ok=False)
        self.cli("collection", "list", "--progress", "never", "--progress", ok=False)
        server = Server(self, "--all", "--progress", "always")
        self.assertEqual(["a"], [item["name"] for item in server.call("list_collections")])
        server.close()
        # All three streams are terminals, so the command itself must suppress rendering.
        with self.command("mcp", "--all", "--progress", "always") as (proc, inp, out, err):
            self.assertFalse(read(out, 1.4))
            os.write(inp, b"\x04")
            self.assertEqual(0, proc.wait(timeout=10))
            self.assertFalse(read(out) or read(err))
        with self.command("serve", "--port", str(free_port()), "--progress", "always") as (proc, _, out, err):
            launch = read(out, 5)
            while launch.count(b"\n") < 3:
                chunk = read(out, 5)
                self.assertTrue(chunk)
                launch += chunk
            # Never echo the launch URL in an assertion failure.
            self.assertTrue(launch.startswith(b"Recall is listening") and launch.endswith(b"Press Ctrl+C to stop.\n"))
            self.assertEqual(3, launch.count(b"\n"))
            self.assertFalse(read(out, 1.4))
            proc.send_signal(signal.SIGINT)
            self.assertEqual(0, proc.wait(timeout=10))
            self.assertFalse(read(err))
        # A closed local proxy keeps this test offline.
        with socket.socket() as proxy:
            proxy.bind(("127.0.0.1", 0))
            url = f"http://127.0.0.1:{proxy.getsockname()[1]}"
            env = dict(self.env, https_proxy=url, HTTPS_PROXY=url, NO_PROXY="", no_proxy="")
            error = self.cli("model", "download", "multilingual-e5-small@int8-v1", "--json", ok=False, env=env)
            self.assertNotIn("Downloading", error)
            self.assertNotIn("huggingface.co", error)
            self.assertEqual([], list((self.home / "staging").iterdir()))


if __name__ == "__main__":
    unittest.main()
