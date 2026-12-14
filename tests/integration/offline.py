"""Linux acceptance. strace follows every thread and injects ENETDOWN in the disconnected run."""
import os
import re
from pathlib import Path
import unittest

from cli import Cli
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
                server.close()

        self.prefix = []
        (self.cwd / "unplugged").rename(folder)
        (folder / "session.md").write_text("# Storage\n" + revised)
        (folder / "third.txt").write_text("Dolphins use echolocation to locate prey.")
        verify(server, original, "session.md")
        self.cli("sync", "work")
        self.assertEqual(3, self.data("sync", "work")["unchanged"])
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


if __name__ == "__main__":
    unittest.main()
