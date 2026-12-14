"""Linux release benchmark. Run once per revision with RECALL_BIN and RECALL_TEST_MODELS set."""
import json
import math
import os
from pathlib import Path
import resource
import sys
import time

from corpus import DOCS, QUERIES

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "integration"))
from cli import Cli
from mcp import Server

case = Cli()
case.setUp()
try:
    revision = sys.argv[1]
    docs = case.cwd / "docs"
    docs.mkdir()
    for name, body in DOCS.items():
        (docs / (name + ".txt")).write_text(body)
    case.cli("collection", "create", "test")
    if revision != "keyword":
        case.cli("model", "install", Path(os.environ["RECALL_TEST_MODELS"]) / "multilingual-e5-small" / revision)
        case.cli("model", "use", "multilingual-e5-small@" + revision)
    start = time.perf_counter()
    case.cli("add", "test", docs)
    rate = len(DOCS) / (time.perf_counter() - start)
    docs.rename(case.cwd / "offline")
    size = sum(p.stat().st_size for p in (case.home / "indexes").rglob("*") if p.is_file())
    print(revision, f"{rate:.2f} docs/s", size, "index bytes", flush=True)
    for mode in (["keyword"] if revision == "keyword" else ["semantic", "hybrid"]):
        start = time.perf_counter()
        cli = case.data("search", "test", "RC921", "--mode", mode)
        cold = time.perf_counter() - start
        server = Server(case, "--all")
        assert cli == server.call("search", query="RC921", mode=mode)
        durations, rr = [], []
        breakdown = {}
        for category, examples in QUERIES.items():
            good = 0
            for query, expected in examples:
                for i in range(5):
                    start = time.perf_counter()
                    reply = server.call("search", query=query, mode=mode)
                    durations.append((time.perf_counter() - start) * 1000)
                paths = [Path(x["path"]).stem for x in reply["results"]]
                if expected:
                    good += expected in paths
                    rr.append(1 / (paths.index(expected) + 1) if expected in paths else 0)
                else:
                    good += not paths
                print(query, paths)
            breakdown[category] = good
        server.close()
        print(json.dumps(dict(mode=mode, correct=breakdown, recall=sum(v > 0 for v in rr)/len(rr),
                              mrr=sum(rr)/len(rr), cold_ms=cold*1000, p95_ms=sorted(durations)[math.ceil(0.95*len(durations))-1],
                              peak_kib=resource.getrusage(resource.RUSAGE_CHILDREN).ru_maxrss)), flush=True)
finally:
    case.doCleanups()
