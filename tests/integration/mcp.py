import json
import select
import subprocess
import unittest

from cli import BIN, Cli


class Server:
    def __init__(self, test, *scope):
        self.proc = subprocess.Popen([*getattr(test, "prefix", []), BIN, "mcp", *scope], env=test.env, cwd=test.cwd,
                                     stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        test.addCleanup(self.close)
        self.n = 0
        self.request("initialize", {"protocolVersion": "2025-06-18", "clientInfo": {"name": "test", "version": "1"}, "capabilities": {}})
        self.send({"method": "notifications/initialized"})

    def close(self):
        if self.proc.stdin.closed:
            return
        self.proc.stdin.close()
        try:
            code = self.proc.wait(timeout=15)
        except subprocess.TimeoutExpired:
            self.proc.kill()
            self.proc.wait()
            raise
        error = self.proc.stderr.read()
        self.proc.stderr.close()
        self.proc.stdout.close()
        if code:
            raise AssertionError(error)

    def send(self, fields):
        print(json.dumps({"jsonrpc": "2.0", **fields}), file=self.proc.stdin, flush=True)

    def request(self, method, params):
        self.n += 1
        self.send(dict(method=method, params=params, id=self.n))
        if not select.select([self.proc.stdout], [], [], 60)[0]:
            raise AssertionError("Timed out waiting for " + method)
        raw = self.proc.stdout.readline()
        if not raw:
            raise AssertionError(self.proc.stderr.read())
        reply = json.loads(raw)
        assert reply["id"] == self.n and "result" in reply, reply
        return reply["result"]

    def call(self, name, error=False, **arguments):
        reply = self.request("tools/call", dict(name=name, arguments=arguments))
        assert bool(reply.get("isError")) == error, reply
        text = reply["content"][0]["text"]
        if error:
            return text
        data = json.loads(text)
        assert reply.get("structuredContent", data) == data
        return data


class McpTests(Cli):
    def test_scope(self):
        for name in ["work", "private"]:
            self.cli("collection", "create", name)
        for args in [[], ["--collection", "unknown"], ["--all", "--collection", "work"]]:
            self.cli("mcp", *args, ok=False)
        path = self.cwd / "secret.md"
        path.write_text("# Classified\nPrivatevalue\n")
        self.cli("add", "private", path)
        secret = self.data("search", "private", "Privatevalue")["results"][0]
        for scope in [("--all",), ("--collection", "private", "--collection", "work")]:
            server = Server(self, *scope)
            self.assertEqual(2, len(server.call("list_collections")))
            self.assertEqual([], server.call("search", collections=["work"], query="Privatevalue")["results"])
            self.assertEqual([secret], server.call("search", query="Privatevalue", collections=["private"])["results"])
            self.cli("collection", "create", "later")
            self.assertEqual(2, len(server.call("list_collections")))
            self.cli("collection", "remove", "later", "-y")
            server.close()
        server = Server(self, "--collection", "work")
        self.assertEqual({"search", "list_collections", "list_documents", "get_chunk", "get_document"},
                         {t["name"] for t in server.request("tools/list", {})["tools"]})
        for names in [[], ["private"], ["work", "unknown"], None]:
            server.call("search", query="Privatevalue", collections=names, error=True)
        for name, key in [("get_chunk", "chunkId"), ("get_document", "documentId")]:
            self.assertEqual(server.call(name, error=True, **{key: "missing"}),
                             server.call(name, error=True, **{key: secret[key]}))
        self.cli("collection", "remove", "work", "--yes")
        self.cli("collection", "create", "work")
        self.cli("add", "work", path)
        self.assertEqual([], server.call("list_collections"))
        self.assertEqual([], server.call("list_documents")["documents"])
        self.assertEqual([], server.call("search", query="Privatevalue")["results"])

    def test_workflow(self):
        self.cli("collection", "create", "engineering")
        root = self.cwd / "docs"
        root.mkdir()
        manual = root / "manual.md"
        manual.write_text("# Session\nOldpassage lifetime\n## Settings\nEnable cookies")
        (root / "second.txt").write_text("starlight")
        self.cli("add", "engineering", root)
        self.assertEqual(2, len(self.data("list", "engineering")))
        root.rename(self.cwd / "offline")
        server = Server(self, "--collection", "engineering")
        doc = server.call("list_documents", limit=1)
        self.assertEqual(1, doc["nextOffset"])
        self.assertEqual(1, len(server.call("list_documents", offset=1)["documents"]))
        result = server.call("search", query="Oldpassage")
        self.assertEqual(self.data("search", "engineering", "Oldpassage"), result)
        hit, = result["results"]
        self.assertEqual("manual.md", hit["path"])
        self.assertEqual("docs", hit["sourceName"])
        self.assertEqual("Session", hit["heading"])
        context = server.call("get_chunk", chunkId=hit["chunkId"], neighbors=1)
        self.assertEqual([], context["before"])
        self.assertEqual(1, len(context["after"]))
        self.assertEqual("Settings", context["after"][0]["heading"].split(" / ")[-1])
        doc = server.call("get_document", documentId=hit["documentId"], offset=2, length=7)
        self.assertEqual("Session", doc["content"])
        server.call("get_document", documentId=hit["documentId"], length=999999, error=True)
        (self.cwd / "offline").rename(root)
        manual.write_text("# Session\nNewpassage lifetime")
        (root / "third.txt").write_text("moonlight")
        self.assertEqual(result, server.call("search", query="Oldpassage"))
        self.cli("sync", "engineering", root)
        self.assertEqual(3, self.data("sync", "engineering", root)["unchanged"])
        self.assertEqual([], server.call("search", query="Oldpassage")["results"])
        self.assertEqual(2, server.call("search", query="Newpassage")["results"][0]["revision"])
        server.call("get_chunk", chunkId=hit["chunkId"], error=True)
        self.assertEqual(3, len(server.call("list_documents")["documents"]))
        self.cli("remove", "engineering", hit["documentId"])
        server.close()
        server = Server(self, "--all")
        self.assertEqual([], server.call("search", query="Newpassage")["results"])
        for word in ["starlight", "moonlight"]:
            self.assertEqual(1, len(server.call("search", query=word)["results"]))


if __name__ == "__main__":
    unittest.main()
