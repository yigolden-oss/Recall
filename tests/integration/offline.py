"""Linux acceptance. strace follows every thread and injects ENETDOWN in the disconnected run."""
import json
import os
import re
from pathlib import Path
import unittest

from cli import Cli
from web import Web
from mcp import Server
from models import MODEL, INT8


class Offline(Cli):
    def test_network(self):
        model = Path(os.environ["RECALL_TEST_MODELS"]) / MODEL / "int8-v1"
        self.cli("collection", "create", "work")
        self.cli("model", "install", model)
        self.cli("model", "use", INT8)
        folder = self.cwd / "manuals"
        folder.mkdir()
        original = "Sessions expire after 30 minutes of inactivity."
        revised = "Bicycles must be stored in the orange shed beside the railway station."
        (folder / "session.md").write_text("# Timeout\n" + original)
        (folder / "second.txt").write_text("Polar bears live in the Arctic.")
        self.cli("add", "work", folder)
        self.assertEqual(2, len(self.data("list", "work")))
        folder.rename(self.cwd / "unplugged")
        logs = []

        def trace(disabled=False):
            log = Path(os.getenv("RECALL_TRACE_DIR", self.cwd)) / f"network-{len(logs)}.log"
            logs.append(log)
            self.prefix = ["strace", "-qq", "-f", "-o", log, "-e", "trace=%network"]
            if disabled:
                self.prefix += ["-e", "inject=socket:error=ENETDOWN"]

        def verify(server, query, path):
            for mode in ["keyword", "semantic", "hybrid"]:
                reply = server.call("search", query=query, mode=mode)
                self.assertEqual(path, reply["results"][0]["path"], (mode, reply))
                self.assertIn(query, reply["results"][0]["content"])
                self.assertEqual(mode, reply["mode"])

        for disabled in [True, False]:
            trace(disabled)
            server = Server(self, "--collection", "work")
            verify(server, original, "session.md")
            for mode in ["keyword", "semantic", "hybrid"]:
                trace(disabled)
                self.assertEqual(self.data("search", "work", original, "--mode", mode),
                                 server.call("search", query=original, mode=mode))
            if disabled:
                archive = self.cwd / "offline.recall"
                destination = dict(self.env, RECALL_HOME=str(self.cwd / "restored"))
                trace(True)
                self.cli("workspace", "export", "-o", archive)
                trace(True)
                self.cli("workspace", "import", archive, env=destination)
                trace(True)
                result = self.cli("search", "work", original, "--mode", "hybrid", "--json", env=destination)
                self.assertEqual(server.call("search", query=original, mode="hybrid"), json.loads(result))
                server.close()

        self.prefix = []
        (self.cwd / "unplugged").rename(folder)
        (folder / "session.md").write_text("# Storage\n" + revised)
        (folder / "third.txt").write_text("Dolphins use echolocation to locate prey.")
        verify(server, original, "session.md")
        self.cli("sync", "work", folder)
        self.assertEqual(3, self.data("sync", "work", folder)["unchanged"])
        self.assertEqual(3, len(self.data("list", "work")))
        verify(server, revised, "session.md")
        hit = server.call("search", query=revised)["results"][0]
        self.cli("remove", "work", hit["documentId"])
        server.close()
        trace()
        server = Server(self, "--all")
        verify(server, "Polar bears live in the Arctic.", "second.txt")
        verify(server, "Dolphins use echolocation to locate prey.", "third.txt")
        for mode in ["keyword", "semantic", "hybrid"]:
            self.assertFalse(any(x["documentId"] == hit["documentId"] for x in server.call("search", query=revised, mode=mode)["results"]))
        active = self.home / "models" / MODEL / "int8-v1"
        active.rename(self.cwd / "absent")
        self.assertEqual("keyword", server.call("search", query="Dolphins")["mode"])
        server.close()
        for disabled in [True, False]:
            trace(disabled)
            server = Server(self, "--all")
            reply = server.call("search", query="Dolphins")
            self.assertTrue(reply["reason"])
            for mode in ["semantic", "hybrid"]:
                self.assertIn("restore", server.call("search", query="Dolphins", mode=mode, error=True).lower())
                trace(disabled)
                self.cli("search", "work", "Dolphins", "--mode", mode, ok=False)
            trace(disabled)
            self.assertEqual(reply, self.data("search", "work", "Dolphins"))
            server.close()
        for log in logs:
            calls = log.read_text()
            if calls:
                print(log.name, calls[:800])
            # Fail on any attempted connection or packet, including failed DNS sends.
            self.assertIsNone(re.search(r"\b(connect|sendto|sendmsg|sendmmsg|bind|listen)\(", calls), calls[:1000])
        print(f"Verified {len(logs)} process trees with no connection or send attempts.")



class WebOffline(Web):
    def test_network(self):
        from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
        from threading import Thread

        # This proxy always refuses CONNECT, without forwarding any traffic.
        targets = []
        class Block(BaseHTTPRequestHandler):
            def do_CONNECT(self):
                targets.append((self.path, self.headers))
                self.send_error(403)

            def log_message(self, *args):
                pass

        c = "/collections/" + self.data("collection", "create", "work")["id"]
        folder = self.cwd / "manuals"
        folder.mkdir()
        (folder / "guide.md").write_text("# Sessions\nSessions expire after 30 minutes.")
        self.cli("add", "work", folder)
        folder.rename(self.cwd / "unplugged")
        model = Path(os.environ["RECALL_TEST_MODELS"]) / MODEL / "int8-v1"
        query = {"query": "sessions"}
        with ThreadingHTTPServer(("127.0.0.1", 0), Block) as proxy:
            thread = Thread(target=proxy.serve_forever, daemon=True)
            thread.start()
            try:
                uri = f"http://127.0.0.1:{proxy.server_port}"
                self.env.update(https_proxy=uri, HTTPS_PROXY=uri, no_proxy="", NO_PROXY="")
                for disabled in (True, False):
                    log = self.cwd / "host-connect.log"
                    # Capture socket addresses but never HTTP request or response bytes.
                    trace = ["strace", "-qq", "-f", "-o", log, "-s", "0", "-e",
                             "trace=bind,connect,sendto,sendmsg,sendmmsg"]
                    if disabled:
                        trace += ["-e", "inject=connect:error=ENETDOWN"]
                    with self.serve(prefix=trace):
                        self.request("/")
                        self.api("/collections")
                        self.api("/models")
                        self.api(c + "/documents")
                        self.api(c + "/sync/preview", "POST", {"path": str(folder)}, self.token)
                        self.api("/models/download", "POST", {"key": INT8}, status=401)
                        self.api("/models/download", "POST", {"key": "unknown@1"}, self.token, status=400)
                        if disabled:
                            self.assertEqual("keyword", self.api(c + "/search", "POST", query)["mode"])
                            self.write("/models/install", {"path": str(model)})
                            self.write("/models/" + INT8 + "/use")
                        self.assertEqual("hybrid", self.api(c + "/search", "POST", query)["mode"])
                        self.write(c + "/reindex")
                    calls = log.read_text()
                    self.assertNotIn("connect(", calls, calls[:600])
                    # Responses go to accepted sockets. No send may specify a new network destination.
                    addresses = [line for line in calls.splitlines() if "AF_INET" in line]
                    self.assertTrue(addresses)
                    self.assertTrue(all("bind(" in line and ('"127.0.0.1"' in line or '"::1"' in line)
                                        for line in addresses), addresses[:3])
                    self.assertFalse(targets)
                # Confirm the download path in a new process with only a loopback proxy.
                with self.serve(prefix=trace):
                    other = MODEL + "@fp32-v1"
                    report = self.write("/models/download", {"key": other}, success=False)
                    self.assertEqual("download_failed", report["error"]["code"])
                    self.assertIn("Install from folder", report["error"]["message"])
                    self.assertEqual([INT8], [m["key"] for m in self.api("/models")["packages"]])
                    self.assertTrue(targets)
                    for target, headers in targets:
                        self.assertEqual("huggingface.co:443", target)
                        self.assertFalse("Authorization" in headers or self.token in str(headers))
                    calls = [line for line in log.read_text().splitlines() if "connect(" in line]
                    self.assertTrue(calls)
                    self.assertTrue(all("127.0.0.1" in line and f"htons({proxy.server_port})" in line for line in calls), calls[:5])
            finally:
                proxy.shutdown()
                thread.join(timeout=5)


if __name__ == "__main__":
    unittest.main()
