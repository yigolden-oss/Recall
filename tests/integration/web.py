"""Exercise the published web host on loopback with disposable workspaces."""
from contextlib import contextmanager
import http.client
import json
import os
import re
import signal
import shutil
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
    def serve(self, *args, port=None):
        self.port = port or free_port()
        self.origin = f"http://localhost:{self.port}"
        with subprocess.Popen([BIN, "serve", "--port", str(self.port), *args], env=self.env, cwd=self.cwd,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True) as process:
            try:
                if "listening" not in process.stdout.readline():
                    self.fail(process.stderr.read())
                launch = process.stdout.readline().strip()
                match = re.fullmatch(r"Open " + re.escape(self.origin) + r"/\?token=([\w-]{43})", launch)
                self.assertIsNotNone(match)
                self.token = match.group(1)
                yield
            finally:
                process.send_signal(signal.SIGINT)
                out, err = process.communicate(timeout=30)
                self.assertEqual(0, process.returncode, err)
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


class Hosting(Web):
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
            self.assertEqual(0o600, (self.home / "management.token").stat().st_mode & 0o777)
            self.assertIn("--port", self.cli("serve", "--port", str(self.port), ok=False))
        with self.serve():
            self.assertEqual(token, self.token)
        with self.serve("--rotate-token"):
            self.assertNotEqual(token, self.token)
            self.assertEqual(access, self.api("/access", token=token))
        (self.home / "management.token").chmod(0o644)
        self.assertIn("private", self.cli("serve", "--port", str(self.port), ok=False))

    def test_startup(self):
        copy = self.cwd / "install"
        copy.mkdir()
        for asset in BIN.parent.iterdir():
            if asset == BIN or asset.suffix == ".so":
                shutil.copy2(asset, copy)
        proc = subprocess.run([copy / "recall", "serve"], capture_output=True, timeout=5, env=self.env)
        self.assertNotEqual(0, proc.returncode)
        self.assertIn(b"web/", proc.stderr)
        self.assertNotIn(b"token", proc.stdout)
        subprocess.run([copy / "recall", "collection", "list"], check=True, env=self.env, timeout=5)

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
                process.send_signal(signal.SIGINT)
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
            for path in ("/api/missing", "/missing", "/_framework/absent.js", "/../recall", "/management.token"):
                self.request(path, status=404)
            headers, _ = self.request("/_framework/blazor.webassembly.js", headers={"Accept-Encoding": "br"})
            self.assertEqual("br", headers["Content-Encoding"])
            self.assertEqual("text/javascript", headers["Content-Type"])
            self.assertNotIn("immutable", headers["Cache-Control"])


class Reads(Web):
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
            self.assertEqual(str(file), doc["fullPath"])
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


if __name__ == "__main__":
    unittest.main()
