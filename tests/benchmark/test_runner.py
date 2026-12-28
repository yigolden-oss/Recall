"""Exercise the benchmark protocol without a published binary or model weights."""
from contextlib import redirect_stdout
import io
import json
from pathlib import Path
import runpy
import sys
import tempfile
import unittest
from unittest.mock import patch

from corpus import DOCS, QUERIES

RUNNER = Path(__file__).with_name("run.py")


class BenchmarkTests(unittest.TestCase):
    def test_profiles(self):
        targets = dict(example for examples in QUERIES.values() for example in examples)
        for requested, profile in [
            ("keyword", "keyword"),
            ("int8-v1", "multilingual-e5-small@int8-v1"),
            ("fp32-v1", "multilingual-e5-small@fp32-v1"),
            ("multilingual-e5-small@int8-v1", "multilingual-e5-small@int8-v1"),
            ("multilingual-e5-small@fp32-v1", "multilingual-e5-small@fp32-v1"),
            ("qwen3-embedding-0.6b@int8-v1", "qwen3-embedding-0.6b@int8-v1"),
        ]:
            with self.subTest(profile=profile), tempfile.TemporaryDirectory() as root:
                calls = []

                def cli(case, *args):
                    calls.append(args)
                    if args[0] == "add":
                        self.assertEqual(len(list(args[2].glob("*.txt"))), len(DOCS))
                        indexes = case.home / "indexes"
                        indexes.mkdir(parents=True)
                        (indexes / "data").write_bytes(b"index")

                def search(name, query, mode):
                    target = targets[query]
                    return {"results": [{"path": target + ".txt"}] if target else []}

                if profile != "keyword":
                    package = Path(root).joinpath(*profile.split("@"))
                    package.mkdir(parents=True)
                    (package / "manifest.json").write_text("{}")

                output = io.StringIO()
                with (patch.dict("os.environ", RECALL_TEST_MODELS=root),
                      patch("sys.argv", [str(RUNNER), requested]), patch("sys.path", sys.path.copy()),
                      redirect_stdout(output)):
                    sys.path.insert(0, str(RUNNER.resolve().parents[1] / "integration"))
                    with (patch("cli.Cli.cli", cli), patch("cli.Cli.data", return_value=search("search", "RC921", "")),
                          patch("mcp.Server") as server):
                        server.return_value.call.side_effect = search
                        runpy.run_path(str(RUNNER))

                modes = ["keyword"] if profile == "keyword" else ["semantic", "hybrid"]
                if profile != "keyword":
                    self.assertEqual(calls[1:3], [("model", "install", package), ("model", "use", profile)])
                else:
                    self.assertFalse(any(args[0] == "model" for args in calls))
                rows = [json.loads(line) for line in output.getvalue().splitlines() if line.startswith("{")]
                self.assertEqual([row["mode"] for row in rows], modes)
                self.assertEqual(server.return_value.call.call_count, len(modes) * (1 + 5 * len(targets)))
                for row in rows:
                    self.assertEqual(row["profile"], profile)
                    self.assertEqual(row["correct"], {k: len(v) for k, v in QUERIES.items()})
                    self.assertEqual((row["recall"], row["mrr"], row["index_bytes"]), (1, 1, 5))
                    for key in ["cold_ms", "p95_ms", "peak_kib", "docs_per_second"]:
                        self.assertGreaterEqual(row[key], 0)


if __name__ == "__main__":
    unittest.main()
