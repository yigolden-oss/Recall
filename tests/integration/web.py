"""Exercise the published web host on loopback with disposable workspaces."""
from contextlib import contextmanager
import gzip
import http.client
import json
import os
import re
import signal
import sqlite3
import socket
import subprocess
import time
import unittest

from cli import BIN, Cli
from mcp import Server


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


class Web(Cli):
    @contextmanager
    def serve(self, *args, port=None, prefix=()):
        self.port = port or free_port()
        self.origin = f"http://localhost:{self.port}"
        with subprocess.Popen([*prefix, BIN, "serve", "--port", str(self.port), *args], env=self.env, cwd=self.cwd,
                              start_new_session=True,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True) as process:
            try:
                if "listening" not in process.stdout.readline():
                    self.fail(process.stderr.read())
                launch = process.stdout.readline().strip()
                match = re.fullmatch(r"Open " + re.escape(self.origin) + r"/\?token=([\w-]{43})", launch)
                self.assertIsNotNone(match)
                self.token = match.group(1)
                yield process
            finally:
                expected = 0
                if process.poll() is None:
                    if os.name == "nt":
                        process.terminate()
                        expected = 1
                    else:
                        os.killpg(process.pid, signal.SIGINT)
                out, err = process.communicate(timeout=30)
                self.assertEqual(expected, process.returncode, err)
                self.assertNotIn(getattr(self, "token", "sentinel"), out + err)
                self.assertNotIn("secret-marker", out + err)

    def request(self, path, method="GET", data=None, token=None, headers=None, status=200):
        headers = dict(headers or {})
        if token:
            headers["Authorization"] = "Bearer " + token
        if data is not None:
            headers["Content-Type"] = "application/json"
            if not isinstance(data, bytes):
                data = json.dumps(data).encode()
        connection = http.client.HTTPConnection("localhost", self.port, timeout=30)
        try:
            connection.request(method, path, data, headers)
            response = connection.getresponse()
            body = response.read()
            self.assertEqual(status, response.status, (method, path.split("?")[0], body[:500]))
            return response.headers, body
        finally:
            connection.close()

    def api(self, path, *args, **kwargs):
        headers, body = self.request("/api" + path, *args, **kwargs)
        self.assertEqual("no-store", headers["Cache-Control"])
        return json.loads(body) if body else None

    @contextmanager
    def events(self, operation):
        connection = http.client.HTTPConnection("localhost", self.port, timeout=15)
        try:
            connection.request("GET", "/api" + operation + "/events", headers={"Accept": "text/event-stream"})
            with connection.getresponse() as response:
                self.assertEqual(200, response.status)
                self.assertEqual("text/event-stream", response.headers.get_content_type())
                self.assertIn("no-store", response.headers["Cache-Control"])

                def snapshots():
                    while line := response.readline():
                        self.assertEqual(b"event: operation", line.rstrip())
                        data = response.readline()
                        self.assertTrue(data.startswith(b"data: {"), data[:100])
                        self.assertEqual(b"", response.readline().strip())
                        result = json.loads(data[6:])
                        self.assertEqual("/api" + operation, result["statusUrl"])
                        yield result

                yield snapshots()
        finally:
            connection.close()

    def start(self, path, body=None, method="POST"):
        headers, data = self.request("/api" + path, method, body, token=self.token, status=202)
        result = json.loads(data)
        self.assertEqual(headers["Location"], result["statusUrl"])
        self.assertEqual(result["statusUrl"], "/api/operations/" + result["id"])
        return result["statusUrl"][4:]

    def write(self, path, body=None, method="POST", success=True):
        url = self.start(path, body, method)
        deadline = time.monotonic() + 90
        while time.monotonic() < deadline:
            data = self.api(url)
            if data["status"] != "running":
                self.assertEqual(data["status"], "completed" if success else "failed", data)
                self.assertGreaterEqual(data["elapsedMs"], 0)
                return data
            time.sleep(.03)
        self.fail("Operation did not finish")

    def profile(self):
        """Exercise a fresh installation with or without a bundled default model."""
        catalog = self.api("/models")
        packages = catalog["packages"]
        self.assertTrue(all(m["source"] == "bundled" and m["compatible"] for m in packages))
        default = BIN.parent / "models" / "default.json"
        selected = [m["key"] for m in packages if m["active"]]
        if default.exists():
            expected = json.loads(default.read_text())
            self.assertEqual([expected["id"] + "@" + expected["revision"]], selected)
        elif packages:
            self.assertFalse(selected)
            self.write("/models/" + packages[0]["key"] + "/use")

        c = "/collections/" + self.write("/collections", {"name": "guide"})["collectionId"]
        folder = self.cwd / "guide"
        folder.mkdir()
        (folder / "session.md").write_text("# Sessions\nSessions expire after 30 minutes of inactivity.")
        (folder / "guide.txt").write_text("Birds live in the forest.")
        self.assertEqual(2, self.write(c + "/sources", {"path": str(folder)})["changes"]["added"])
        folder.rename(self.cwd / "disconnected")
        query = "sessions"
        web = self.api(c + "/search", "POST", {"query": query})
        self.assertEqual("hybrid" if packages else "keyword", web["mode"])
        self.assertEqual(self.data("search", "guide", query), web)
        with_server = Server(self, "--collection", "guide")
        self.assertEqual(with_server.call("search", query=query), web)
        with_server.close()
        hit = web["results"][0]
        self.assertIn("30 minutes", hit["content"])
        offset, length = hit["start"], hit["end"] - hit["start"]
        part = self.api(c + "/documents/" + hit["documentId"] + f"?offset={offset}&length={length}")
        self.assertEqual(hit["content"], part["content"])
        return c, web

    def snapshot(self):
        return {p.relative_to(self.home): (p.stat().st_mtime_ns, p.stat().st_size)
                for p in self.home.rglob("*") if p.is_file()}

    def read_matrix(self, path, data=None, status=200):
        method = "POST" if data is not None else "GET"
        result = self.api(path, method, data, status=status)
        for token in ("invalid", self.token):
            self.assertEqual(result, self.api(path, method, data, token=token, status=status))
        for headers in ({"Host": "example.org"}, {"Origin": "https://example.org"}, {"Sec-Fetch-Site": "cross-site"}):
            self.api(path, method, data, headers=headers, token=self.token, status=403)
        return result

    def denied(self, routes):
        for method, path in routes:
            for token in (None, "invalid"):
                with self.subTest(method=method, route=path):
                    self.api(path, method, b"{", token=token, status=401)
            for headers in ({"Host": "example.org"}, {"Origin": "https://example.net"}, {"Sec-Fetch-Site": "cross-site"}):
                self.api(path, method, b"{", token=self.token, headers=headers, status=403)


class Writes(Web):
    def test_management(self):
        path = self.cwd / "note.txt"
        path.write_text("old sparrow")
        with self.serve():
            self.api("/collections?token=" + self.token, "POST", {"name": "a"}, status=401)
            self.assertFalse(self.data("collection", "list"))
            c = "/collections/" + self.write("/collections", {"name": "a"})["collectionId"]
            self.api("/collections", "POST", {"name": "a"}, self.token, status=400)
            self.api(c + "/sources", "POST", {"path": "note.txt"}, self.token, status=400)
            self.api(c + "/sources", "POST", {"path": str(path), "folder": True}, self.token, status=400)
            result = self.write(c + "/sources", {"path": str(path)})
            self.read_matrix(result["statusUrl"][4:])
            self.assertEqual(1, result["revision"])
            self.assertEqual(1, result["changes"]["added"])
            d = c + "/documents/" + result["documentId"]
            before = self.api(c)
            self.denied([("POST", "/collections"), ("DELETE", c), ("POST", c + "/reindex"),
                         ("POST", c + "/sources"), ("POST", d + "/update"), ("DELETE", d)])
            self.assertEqual(before, self.api(c))
            self.api(d + "/update", "POST", {}, self.token, status=400)
            self.api(d + "/update", "POST", {"path": "note.txt"}, self.token, status=400)
            self.assertEqual(1, self.write(d + "/update", {"path": str(path)})["changes"]["unchanged"])
            path.write_text("new sparrow")
            self.assertEqual(2, self.write(d + "/update?revision=1", {"path": str(path)})["revision"])
            self.api(d + "?revision=1", "DELETE", token=self.token, status=409)
            path.unlink()
            self.assertEqual(1, self.write(d + "/update", {"path": str(path)})["changes"]["failed"])
            self.assertEqual("new sparrow", self.api(d)["content"])
            self.write(c + "/reindex")
            other = "/collections/" + self.write("/collections", {"name": "b"})["collectionId"]
            self.api(other + d[len(c):], "DELETE", token=self.token, status=404)
            self.api(other + d[len(c):] + "/update", "POST", {"path": str(path)}, token=self.token, status=404)
            path.write_text("keep")
            self.write(d, method="DELETE")
        with self.serve():
            self.assertEqual([], self.data("list", "a"))
            self.assertEqual(0, self.api(c)["documents"])
            self.write(c, method="DELETE")
            self.api(c, status=404)
            self.assertEqual("keep", path.read_text())

    def test_progress_and_expiry(self):
        import fcntl
        c = "/collections/" + self.data("collection", "create", "a")["id"]
        seed = self.cwd / "seed.txt"
        seed.write_text("Garden")
        self.cli("add", "a", seed)
        folder = self.cwd / "batch"
        folder.mkdir()
        for i in range(130):
            (folder / f"{i}.txt").write_text("The quick brown fox.")
        with self.serve():
            # Hold a reader lease so the first indexing batch cannot finish before we observe it.
            lease = next((self.home / "indexes").glob("*/lease"))
            with lease.open("rb") as handle:
                fcntl.flock(handle, fcntl.LOCK_SH)
                operation = self.start(c + "/sources", {"path": str(folder)})
                with self.events(operation) as first, self.events(operation) as slow:
                    progress = next(event for event in first if event["phase"] == "Updating index")
                    self.assertEqual("running", progress["status"])
                    self.assertEqual(("documents", 0, 130), (progress["unit"], progress["processed"], progress["total"]))
                    self.assertEqual(130, progress["changes"]["added"])
                    with self.events(operation) as disconnected:
                        self.assertEqual("Updating index", next(disconnected)["phase"])
                    heartbeat = next(first)
                    self.assertGreaterEqual(heartbeat["elapsedMs"] - progress["elapsedMs"], 9500)
                    self.assertEqual("running", heartbeat["status"])
                    self.assertEqual("running", self.api(operation)["status"])
                    fcntl.flock(handle, fcntl.LOCK_UN)
                    result = list(first)[-1]
                    self.assertEqual("completed", result["status"])
                    self.assertEqual("ready", result["indexStatus"])
                    self.assertEqual(result, self.api(operation))
                    self.assertEqual(result, list(slow)[-1])
            with self.events(operation) as late:
                self.assertEqual([result], list(late))
            for headers in ({"Origin": "https://example.org"}, {"Host": "example.org"}, {"Sec-Fetch-Site": "cross-site"}):
                self.api(operation + "/events", headers=headers, token=self.token, status=403)
            for i in range(64):
                latest = self.write("/collections", {"name": f"collection-{i}"})
            self.api(operation, status=404)
            self.api(operation + "/events", status=404)
            self.assertEqual(latest, self.api(latest["statusUrl"][4:]))

    def test_failed_stream(self):
        with self.serve():
            operation = self.start("/models/install", {"path": str(self.cwd)})
            with self.events(operation) as events:
                result = list(events)[-1]
            self.assertEqual("failed", result["status"])
            self.assertTrue(result["error"]["code"])
            self.assertEqual(self.api(operation), result)

    def test_stream_after_index_failure(self):
        import fcntl
        c = "/collections/" + self.data("collection", "create", "a")["id"]
        seed = self.cwd / "seed.txt"
        seed.write_text("Garden")
        self.cli("add", "a", seed)
        seed.write_text("Revision")
        with sqlite3.connect(self.home / "recall.db") as db:
            db.execute("CREATE TRIGGER fail_ack BEFORE DELETE ON pending BEGIN SELECT RAISE(ABORT, 'interrupted'); END")
        db.close()
        with self.serve():
            with next((self.home / "indexes").glob("*/lease")).open("rb") as handle:
                fcntl.flock(handle, fcntl.LOCK_SH)
                operation = self.start(c + "/sources", {"path": str(seed)})
                with self.events(operation) as events:
                    running = next(event for event in events if event["phase"] == "Updating index")
                    self.assertEqual(1, running["changes"]["updated"])
                    fcntl.flock(handle, fcntl.LOCK_UN)
                    result = list(events)[-1]
            self.assertEqual("failed", result["status"])
            self.assertEqual(running["changes"], result["changes"])
            self.assertTrue(result["error"]["code"])
            self.assertIn("Saved changes", result["error"]["message"])
            self.assertEqual(result, self.api(operation))
            self.assertEqual(1, self.api(c)["pending"])

    def test_shutdown_ends_stream_before_draining(self):
        import fcntl
        c = "/collections/" + self.data("collection", "create", "a")["id"]
        seed = self.cwd / "seed.txt"
        seed.write_text("Garden")
        self.cli("add", "a", seed)
        seed.write_text("Larkspur")
        with self.serve("--progress", "always") as process:
            with next((self.home / "indexes").glob("*/lease")).open("rb") as handle:
                fcntl.flock(handle, fcntl.LOCK_SH)
                operation = self.start(c + "/sources", {"path": str(seed)})
                with self.events(operation) as events:
                    next(event for event in events if event["phase"] == "Updating index")
                    os.killpg(process.pid, signal.SIGINT)
                    self.assertEqual([], list(events))
                    self.assertIsNone(process.poll())
            self.assertEqual(0, process.wait(timeout=15))
        self.assertTrue(self.data("search", "a", "Larkspur")["results"])

    def test_writer_and_shutdown(self):
        import fcntl
        folder = self.cwd / "several"
        folder.mkdir()
        for i in range(170):
            (folder / f"{i}.txt").write_text("A dozen starlings flew into the garden. " * 20)
        with self.serve():
            c = "/collections/" + self.write("/collections", {"name": "a"})["collectionId"]
            with (self.home / "writer.lock").open("r+") as guard:
                fcntl.flock(guard, fcntl.LOCK_EX)
                self.api(c + "/reindex", "POST", token=self.token, status=409)
            operation = self.start(c + "/sources", {"path": str(folder), "folder": True})
            self.api(c + "/sources", "POST", {"path": str(folder)}, self.token, status=409)
            self.assertEqual("running", self.api(operation)["status"])
        with self.serve():
            self.api(operation, status=404)
            self.assertEqual(170, self.api(c)["documents"])
            self.assertEqual("ready", self.api(c)["indexStatus"])
            self.assertTrue(self.data("search", "a", "starlings")["results"])


class Hosting(Web):
    def expose_token(self):
        token = self.home / "management.token"
        if os.name == "nt":
            subprocess.run(["icacls", token, "/grant", "*S-1-1-0:R"], check=True)
        else:
            token.chmod(0o644)

    @unittest.skipUnless(os.name == "nt", "Windows ACLs")
    def test_shared_home(self):
        self.home.mkdir()
        subprocess.run(["icacls", self.home, "/grant", "*S-1-1-0:W"], check=True)
        self.assertIn("private Recall home", self.cli("serve", "--port", str(free_port()), ok=False))
        self.assertFalse((self.home / "management.token").exists())

    def test_access(self):
        with self.serve():
            access = self.api("/access")
            self.assertEqual("read-only", access["mode"])
            self.assertEqual(access, self.api("/access?token=" + self.token))
            self.assertEqual(access, self.api("/access?secret-marker", token="secret-marker"))
            self.assertEqual("manage", self.api("/access", token=self.token)["mode"])
            for headers in [{"Origin": "https://example.net"}, {"Origin": "null"}, {"Host": "localhost:1"},
                            {"Host": "example.org"}, {"Sec-Fetch-Site": "cross-site"}, {"Sec-Fetch-Site": "same-site"}]:
                self.api("/access", headers=headers, token=self.token, status=403)
            self.api("/access", headers={"Origin": self.origin})
            token = self.token
            if os.name != "nt":
                self.assertEqual(0o600, (self.home / "management.token").stat().st_mode & 0o777)
            self.assertIn("--port", self.cli("serve", "--port", str(self.port), "--rotate-token", ok=False))
        with self.serve():
            self.assertEqual(token, self.token)
        with self.serve("--rotate-token"):
            self.assertNotEqual(token, self.token)
            self.assertEqual(access, self.api("/access", token=token))
        self.expose_token()
        self.assertIn("private", self.cli("serve", "--port", str(self.port), ok=False))

    def test_live_rotation(self):
        with self.serve():
            first_port, old_token = self.port, self.token
            with self.serve("--rotate-token"):
                self.assertNotEqual(old_token, self.token)
                self.port = first_port
                self.api("/collections", "POST", {"name": "old"}, token=old_token, status=401)
                self.assertEqual("manage", self.api("/access", token=self.token)["mode"])
                self.expose_token()
                self.assertEqual("read-only", self.api("/access", token=self.token)["mode"])
                self.api("/collections", "POST", {"name": "unsafe"}, token=self.token, status=401)
                self.assertFalse(self.api("/collections")["collections"])

    def test_startup(self):
        processes = []
        try:
            for port in [free_port(), free_port()]:
                processes.append(subprocess.Popen([BIN, "serve", "--port", str(port)], stdout=subprocess.PIPE,
                                                  env=self.env, text=True, cwd=self.cwd))
            for process in processes:
                self.assertIn("listening", process.stdout.readline())
            self.assertTrue(processes[0].stdout.readline().split("?")[1] == processes[1].stdout.readline().split("?")[1])
            with self.serve():
                first = self.api("/access")
                self.env["RECALL_HOME"] = str(self.cwd / "separate")
                with self.serve():
                    self.assertNotEqual(first, self.api("/access"))
        finally:
            for process in processes:
                process.send_signal(signal.SIGTERM if os.name == "nt" else signal.SIGINT)
                process.communicate(timeout=10)

    def test_site(self):
        with self.serve():
            headers, page = self.request("/")
            self.assertEqual("no-store", headers["Cache-Control"])
            self.assertEqual("no-referrer", headers["Referrer-Policy"])
            self.assertIn("frame-ancestors 'none'", headers["Content-Security-Policy"])
            self.assertNotIn(self.token.encode(), page)
            for path in ("/collections/a/documents/b", "/collections/a/search", "/models"):
                self.assertEqual(page, self.request(path)[1])
            for path in ("/api/missing", "/missing", "/_framework/absent.js", "/../recall", "/management.token",
                         "/catalog/int8-v1.json", "/bootstrap.js.gz", "/bootstrap.js.br"):
                self.request(path, status=404)
            headers, _ = self.request("/_framework/blazor.webassembly.js", headers={"Accept-Encoding": "gzip, deflate, br"})
            self.assertEqual("br", headers["Content-Encoding"])
            self.assertEqual("text/javascript", headers["Content-Type"])
            self.assertNotIn("immutable", headers["Cache-Control"])
            runtime = re.search(rb"_framework/dotnet\.\w{10}\.js", page).group().decode()
            manifest = self.request("/" + runtime)[1]
            wasm = re.search(rb"Recall\.Web\.\w{10}\.wasm", manifest).group().decode()
            resource = "/_framework/" + wasm
            headers, compressed = self.request(resource, headers={"Accept-Encoding": "br;q=0.2, GZip"})
            self.assertEqual("gzip", headers["Content-Encoding"])
            self.assertEqual("application/wasm", headers["Content-Type"])
            self.assertIn("immutable", headers["Cache-Control"])
            headers, content = self.request(resource, headers={"Accept-Encoding": "br;q=0,gzip;q=0"})
            self.assertIsNone(headers["Content-Encoding"])
            self.assertLess(len(compressed), len(content))
            self.assertEqual(gzip.decompress(compressed), content)
            self.assertTrue(content.startswith(b"\0asm"))
            headers, body = self.request(resource, "HEAD")
            self.assertEqual(int(headers["Content-Length"]), len(content))
            self.assertEqual(body, b"")


class Reads(Web):
    def test_profile(self):
        # Exercise the native host with neither the SDK nor an installed runtime on the launch path.
        if not (BIN.parent / "recall.dll").exists():
            self.env = {"PATH": str(BIN.parent), "HOME": str(self.cwd), "RECALL_HOME": str(self.home),
                        "DOTNET_ROOT": str(self.cwd / "no-dotnet"), "LANG": "C.UTF-8"}
        with self.serve():
            self.profile()

    def test_read_only(self):
        folder = self.cwd / "library"
        folder.mkdir()
        (folder / "one.md").write_text("Swallow migration")
        other = folder / "two.txt"
        other.write_text("Early spring")
        c = "/collections/" + self.data("collection", "create", "birds")["id"]
        self.cli("add", "birds", folder)
        hit, = self.data("search", "birds", "Swallow")["results"]
        d = c + "/documents/" + hit["documentId"]
        # Simulate an interrupted index acknowledgement. Serve and reads must leave it pending.
        with sqlite3.connect(self.home / "recall.db") as db:
            db.execute("CREATE TRIGGER fail_ack BEFORE DELETE ON pending BEGIN SELECT RAISE(ABORT, 'interrupted'); END")
        db.close()
        other.write_text("Midwinter")
        self.cli("update", "birds", other, ok=False)
        with sqlite3.connect(self.home / "recall.db") as db:
            db.execute("DROP TRIGGER fail_ack")
        db.close()
        with self.serve():
            original = self.snapshot()
            self.read_matrix("/collections")
            self.assertEqual(1, self.read_matrix(c)["pending"])
            self.read_matrix(c + "/documents")
            self.read_matrix(d)
            self.read_matrix(c + "/chunks/" + hit["chunkId"])
            result = self.read_matrix(c + "/search", {"query": "Swallow"})
            self.assertTrue(result["incomplete"])
            self.assertEqual([hit], result["results"])
            self.api(c + "/sync/preview", "POST", {"path": str(folder), "prune": True}, self.token)
            catalog = self.read_matrix("/models")
            m = "/models/" + catalog["catalog"][0]["key"]
            self.read_matrix(m, status=404)
            self.read_matrix("/operations/unknown", status=404)
            self.read_matrix("/operations/unknown/events", status=404)
            self.denied([("POST", "/collections"), ("DELETE", c), ("POST", c + "/reindex"),
                         ("POST", c + "/sources"), ("POST", d + "/update"), ("DELETE", d),
                         ("POST", c + "/sync/preview"), ("POST", c + "/sync"), ("POST", "/models/install"), ("POST", "/models/download"),
                         ("POST", m + "/use"), ("DELETE", m)])
            self.assertEqual(original, self.snapshot())
            self.assertEqual(1, self.api(c)["pending"])
            self.write(c + "/reindex")
            self.assertEqual(0, self.api(c)["pending"])
            self.assertEqual("ready", self.api(c)["indexStatus"])

    def test_knowledge(self):
        folder = self.cwd / "source"
        folder.mkdir()
        for i in range(52):
            (folder / f"{i:02}.txt").write_text("reading list")
        text = "🕊" + "漢 " * 17000 + "\n\nDiscover an albatross.\n<em>Test</em>"
        file = folder / "unique.txt"
        file.write_text(text)
        with self.serve():
            self.assertFalse(self.api("/collections")["collections"])
            a, b = ["/collections/" + self.data("collection", "create", name)["id"] for name in ["a", "b"]]
            self.cli("add", "a", folder)
            self.assertEqual(53, self.api(a)["documents"])
            self.assertEqual(50, self.api(a + "/documents")["nextOffset"])
            self.assertEqual(3, len(self.api(a + "/documents?offset=50")["documents"]))
            doc, = self.api(a + "/documents?filter=UNI")["documents"]
            self.assertNotIn("fullPath", doc)
            self.assertEqual(("source", "unique.txt"), (doc["sourceName"], doc["path"]))
            ident = "/documents/" + doc["documentId"]
            self.api(b + ident, status=404)
            for path in ["/documents?offset=-1", "/documents?limit=500", ident + "?offset=1", ident + "?length=0"]:
                self.api(a + path, status=400)
            file.unlink()
            first = self.api(a + ident)
            end = self.api(a + ident + "?offset=32768&revision=1")
            self.assertEqual(first["content"] + end["content"], text)
            data = {"query": "albatross"}
            hits = self.api(a + "/search", "POST", data)
            self.assertEqual(hits, self.data("search", "a", "albatross"))
            server = Server(self, "--collection", "a")
            self.assertEqual(hits, server.call("search", **data))
            server.close()
            self.assertFalse(self.api(b + "/search", "POST", data)["results"])
            hit = hits["results"][0]
            chunk = "/chunks/" + hit["chunkId"]
            self.assertEqual(hit, self.api(a + chunk)["chunk"])
            self.api(b + chunk, status=404)
            self.api(a + chunk + "?neighbors=11", status=400)
            for invalid in [{}, {"query": ""}, {**data, "mode": "other"}, {**data, "limit": 1001}, b"{", {**data, "path": "/"}]:
                self.api(a + "/search", "POST", invalid, status=400)
            self.api(a + "/search", "POST", {**data, "mode": "hybrid"}, status=409)
            file.write_text("revised")
            self.cli("update", "a", file)
            self.api(a + ident + "?revision=1", status=409)
            self.api(a + chunk, status=404)
            self.cli("collection", "remove", "a", "--yes")
            self.cli("collection", "create", "a")
            self.api(a, status=404)
            self.api(a + "/search", "POST", data, status=404)


class Synchronization(Web):
    def test_preview_bound_to_path_and_source(self):
        first = self.cwd / "first"
        second = self.cwd / "second"
        first.mkdir()
        second.mkdir()
        c = "/collections/" + self.data("collection", "create", "a")["id"]
        with self.serve():
            for name in ["left", "right"]:
                self.write(c + "/sources", {"path": str(first), "source": name})
            self.assertEqual(["left", "right"], [s["name"] for s in self.api(c)["sources"]])
            body = {"path": str(first), "source": "left"}
            plan = self.api(c + "/sync/preview", "POST", body, self.token)
            for changes in [{"path": str(second)}, {"source": "right"}, {"prune": True}]:
                reply = self.api(c + "/sync", "POST", {**body, **changes, "digest": plan["digest"]}, self.token, status=409)
                self.assertEqual("plan_changed", reply["code"])
            self.assertEqual(0, self.api(c)["documents"])

    def test_preview_apply(self):
        source = self.cwd / "manuals"
        source.mkdir()
        first, second = source / "a.txt", source / "b.txt"
        first.write_text("a red balloon")
        second.write_text("b blue sea")
        c = "/collections/" + self.data("collection", "create", "a")["id"]
        self.cli("add", "a", source)
        first.write_text("a green balloon")
        (source / "c.md").write_text("c yellow")
        url = c + "/sync"

        def preview(prune=False, folder=source):
            return self.api(url + "/preview", "POST", {"path": str(folder), "source": folder.name, "prune": prune}, self.token)

        def apply(plan):
            target, = plan["sources"]
            return self.write(url, {"path": target["root"], "source": target["name"],
                                    "prune": plan["prune"], "digest": plan["digest"]})["changes"]

        with self.serve():
            self.denied([("POST", url)])
            before = self.snapshot()
            self.denied([("POST", url + "/preview")])
            for body in [{}, {"path": "relative"}, {"source": "absent", "path": str(source)}]:
                self.api(url + "/preview", "POST", body, self.token, status=400)
            plan = preview()
            self.assertEqual(before, self.snapshot())
            self.assertEqual(plan["totals"], self.data("sync", "a", source, "--dry-run"))
            self.assertEqual("a red balloon", self.data("search", "a", "balloon")["results"][0]["content"])
            self.assertEqual(plan["totals"], apply(plan))
            self.assertEqual("a green balloon", self.data("search", "a", "balloon")["results"][0]["content"])
            self.assertEqual(3, apply(preview())["unchanged"])
            second.rename(source / "d.txt")
            plan = preview()
            self.assertEqual(1, plan["totals"]["missing"])
            self.assertEqual(1, plan["totals"]["added"])
            self.assertEqual(0, apply(plan)["removed"])
            self.assertEqual(4, self.api(c)["documents"])
            plan = preview(True)
            first.unlink()
            self.api(url, "POST", {"path": str(source), "prune": True, "digest": plan["digest"]}, self.token, status=409)
            self.assertEqual(4, self.api(c)["documents"])
            self.assertEqual(2, apply(preview(True))["removed"])
            self.assertEqual(2, self.api(c)["documents"])

            other = self.cwd / "broken"
            other.mkdir()
            file = other / "saved.txt"
            file.write_text("remains searchable")
            self.cli("add", "a", other)
            file.unlink()
            link = other / "linked"
            link.symlink_to(source)
            (source / "d.txt").unlink()
            self.api(url + "/preview", "POST", {"path": str(source)}, self.token, status=400)
            plan = preview(True, other)
            self.assertEqual(1, plan["totals"]["failed"])
            self.assertEqual(0, plan["totals"]["removed"])
            self.assertEqual(0, apply(plan)["removed"])
            self.assertEqual(1, apply(preview(True))["removed"])
            self.assertTrue(self.data("search", "a", "searchable")["results"])
            link.unlink()
            (other / "bad.txt").write_bytes(b"\xff\x80")
            self.assertEqual(0, apply(preview(True, other))["removed"])
            self.assertEqual(2, self.api(c)["documents"])


class ModelRoutes(Web):
    def test_install_progress(self):
        from pathlib import Path
        package = self.cwd / "private-model"
        package.mkdir()
        manifest = (Path(__file__).resolve().parents[2] / "catalog/int8-v1.json").read_bytes()
        (package / "manifest.json").write_bytes(manifest)
        (package / "model.onnx").write_bytes(b"x" * 100000)
        (package / "tokenizer.json").write_bytes(b"{}")
        # Hold the last file open. Neither copying all known bytes nor a full
        # progress bar can imply that digest verification has succeeded.
        license_file = package / "LICENSE"
        os.mkfifo(license_file)
        with self.serve():
            operation = self.start("/models/install", {"path": str(package)})
            with self.events(operation) as events:
                view = next(e for e in events if e["phase"] == "Copying model" and e["processed"] == e["total"])
                self.assertEqual("running", view["status"])
                self.assertEqual("bytes", view["unit"])
                self.assertEqual(len(manifest) + 100002, view["processed"])
                self.assertNotIn("private-model", json.dumps(view))
                with license_file.open("wb", buffering=0) as gate:
                    gate.write(b"Fixture")
                result = list(events)[-1]
            self.assertEqual("failed", result["status"])
            self.assertEqual("Verifying model package", result["phase"])
            self.assertEqual(result, self.api(operation))
            self.assertEqual([], self.api("/models")["packages"])
            self.assertFalse(list((self.home / "staging").iterdir()))

    def test_catalog(self):
        with self.serve():
            data = self.api("/models")
            self.assertEqual([], data["packages"])
            self.assertCountEqual([
                ("multilingual-e5-small@int8-v1", 118054593 + 17082730),
                ("multilingual-e5-small@fp32-v1", 470268533 + 17082730),
                ("qwen3-embedding-0.6b@int8-v1", 613527539 + 11423705),
            ], [(item["key"], item["bytes"]) for item in data["catalog"]])
            key = data["catalog"][0]["key"]
            url = "/models/" + key
            self.api(url, status=404)
            self.denied([("POST", "/models/install"), ("POST", "/models/download"), ("POST", url + "/use"), ("DELETE", url)])
            self.api("/models/download", "POST", {"key": "unknown@1"}, self.token, status=400)
            self.api("/models/install", "POST", {"path": "./test"}, self.token, status=400)
            self.api(url + "/use", "POST", token=self.token, status=404)
            self.assertEqual(data, self.api("/models"))

    @unittest.skipUnless(os.getenv("RECALL_TEST_MODELS"), "requires local model fixtures")
    def test_lifecycle(self):
        from models import MODEL, INT8, FP32
        from pathlib import Path
        models = Path(os.environ["RECALL_TEST_MODELS"]).resolve() / MODEL
        c = "/collections/" + self.data("collection", "create", "a")["id"]
        file = self.cwd / "auth.txt"
        passage = "Sessions expire after 30 minutes of inactivity. Sign in again to resume your work."
        file.write_text(passage)
        self.cli("add", "a", file)
        file.unlink()
        with self.serve():
            url = "/models/" + INT8
            self.write("/models/install", {"path": str(models / "int8-v1")})
            self.assertFalse(self.read_matrix(url)[0]["active"])
            self.write(url + "/use")
            self.assertTrue(self.api("/collections")["hybridAvailable"])
            self.assertTrue(self.api(url)[0]["active"])
            self.api(url, "DELETE", token=self.token, status=409)
            q = "When will I be logged out if I leave my computer?"
            result = self.api(c + "/search", "POST", {"query": q, "mode": "semantic"})
            self.assertEqual(passage, result["results"][0]["content"])
            self.assertEqual(result, self.data("search", "a", q, "--mode", "semantic"))
            self.assertEqual(result, Server(self, "--collection", "a").call("search", query=q, mode="semantic"))
            (self.home / "indexes").rename(self.cwd / "saved")
            self.assertTrue(self.api(c + "/search", "POST", {"query": "sessions"})["incomplete"])
            self.assertEqual("missing", self.api(url)[0]["indexStatus"])
            self.write(c + "/reindex")
            self.assertEqual("hybrid", self.api(c + "/search", "POST", {"query": q})["mode"])
            active = self.home / "models" / MODEL / "int8-v1"
            active.rename(self.cwd / "absent")
            self.assertFalse(self.api("/collections")["hybridAvailable"])
            self.assertEqual("missing", self.api(url)[0]["source"])
            self.assertEqual("keyword", self.api(c + "/search", "POST", {"query": "sessions"})["mode"])
            self.api(c + "/search", "POST", {"query": q, "mode": "semantic"}, status=409)
            (self.cwd / "absent").rename(active)
            self.write("/models/install", {"path": str(models / "fp32-v1")})
            self.assertTrue(self.api(url)[0]["active"])
            # Fail publication after inference and staging. A reader must keep using the previous generation.
            with sqlite3.connect(self.home / "recall.db") as db:
                db.execute("CREATE TRIGGER fail_switch BEFORE UPDATE OF model ON state BEGIN SELECT RAISE(ABORT, 'interrupted'); END")
            db.close()
            failed = self.write("/models/" + FP32 + "/use", success=False)
            self.assertIn("error", failed)
            self.assertEqual(INT8, self.api("/collections")["activeModel"])
            self.assertEqual(result, self.api(c + "/search", "POST", {"query": q, "mode": "semantic"}))
            with sqlite3.connect(self.home / "recall.db") as db:
                db.execute("DROP TRIGGER fail_switch")
            db.close()
            self.write("/models/" + FP32 + "/use")
            self.write(url, method="DELETE")
            self.assertEqual(FP32, self.api("/collections")["activeModel"])
            self.api(url, status=404)


if __name__ == "__main__":
    unittest.main()
