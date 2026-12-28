# Linux retrieval benchmarks

From the repository root, use the same unbundled release binary and machine for every profile. To prepare a fresh set of fixtures, run the following commands. Only the download loop needs network access.

```sh
scripts/publish.sh linux-x64
export RECALL_BIN="$PWD/artifacts/linux-x64/recall"
export RECALL_HOME="$(mktemp -d)"
export RECALL_TEST_MODELS="$RECALL_HOME/models"
for model in multilingual-e5-small@int8-v1 multilingual-e5-small@fp32-v1 qwen3-embedding-0.6b@int8-v1
do
    "$RECALL_BIN" model download "$model" || exit 1
done
```

If the packages already exist, set RECALL_BIN and RECALL_TEST_MODELS to the executable and the parent of the model directories. Run any profile independently.

```sh
python3 tests/benchmark/run.py keyword
python3 tests/benchmark/run.py multilingual-e5-small@int8-v1
python3 tests/benchmark/run.py multilingual-e5-small@fp32-v1
python3 tests/benchmark/run.py qwen3-embedding-0.6b@int8-v1
```

The short names `int8-v1` and `fp32-v1` still select E5. A direct model run requires its local package. For package validation, run `python3 scripts/package.py` followed by `python3 scripts/verify.py --benchmark`. This runs the full checks, requires both E5 revisions and reports a skip if the Qwen3 revision directory is absent. An incomplete directory fails validation.

Each invocation creates a new home, indexes the same 24 documents once and disconnects the source. Each JSON summary identifies the profile and mode. Compare semantic with semantic and hybrid with hybrid.

- `correct` counts hits in the top ten for each relevant category and empty responses for unrelated queries. Recall and MRR average over the 12 relevant queries, with zero for misses.
- `cold_ms` covers a fresh CLI process through its first search with normal filesystem caching. After checking CLI/MCP parity, `p95_ms` measures warm MCP round trips over stdio (16 queries × 5 calls).
- `peak_kib` is the Linux maximum RSS of completed child processes so far, including installation and indexing. The hybrid row also includes the earlier semantic workload.
- `docs_per_second` includes startup and publication for one folder add. `index_bytes` counts files under the indexes directory. Both values are shared by the two modes.

The [original release measurements](../../docs/release-validation.md) cover keyword and E5. Qwen3 measurements are pending. Rerun the baselines alongside Qwen3 for a current comparison.

Run `python3 tests/benchmark/test_runner.py` to check profile selection and reporting with simulated CLI and MCP responses. This test produces no model measurements.
