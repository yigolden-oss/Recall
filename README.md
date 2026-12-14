# Recall

Recall stores local documents and serves cited passages over the command line and MCP stdio. A folder can go offline after import. Search uses the last stored revision until you update or sync it. Only `model download` uses the internet.

## Quick start

Extract the Linux x64 archive and keep the executable and four shared libraries together. Put that directory on `PATH` or use the full path to `recall`. The NativeAOT executable runs as a standard user with embedded SQLite. No .NET installation or database service is needed on the target machine.

```sh
mkdir -p manuals
printf '# Sessions\nSessions expire after 30 minutes of inactivity.\n' > manuals/auth.md
printf 'The train leaves at noon.\n' > manuals/travel.txt
recall collection create engineering
recall add engineering ./manuals
recall list engineering
recall search engineering "sessions" --json
recall sync engineering --dry-run
recall sync engineering
```

By default, data lives under the user's local application data directory in `Recall`, typically `~/.local/share/Recall` on Linux. Set `RECALL_HOME` to an **absolute local directory** to change it. Use the same account and home for the CLI and MCP host. The database and indexes contain document text. Keep this directory private.

## Manage documents

| Command | Effect |
| --- | --- |
| `recall collection list` | Show collections, source paths, counts and pending work |
| `recall collection info engineering` | Inspect one collection |
| `recall add engineering ./summary.md` | Import an individual file |
| `recall update engineering ./summary.md` | Read a tracked file again |
| `recall list engineering --json` | Find document IDs, paths, source IDs and revisions |
| `recall remove engineering <document-id>` | Remove a stored copy |
| `recall sync engineering --dry-run --prune` | Preview updates and removals without changing stored data |
| `recall sync engineering --prune` | Also remove missing paths in folders that were scanned successfully |
| `recall collection reindex engineering` | Rebuild the shared index from stored text, including the named collection |
| `recall collection remove engineering` | Confirm deletion of stored data. Pass `--yes` for unattended use |

Folder scans recurse through Markdown (`.md`, `.markdown`), text (`.txt`) and PDF files. Supply UTF-8 or BOM-marked text. PDFs need an extractable text layer. Blank pages produce diagnostics. Image-only PDFs require external OCR before import. A file registered individually is refreshed with `update`. Sync only scans registered folders.

A rename creates a new path. Missing paths stay searchable until pruned. A failed read preserves the old revision and prevents pruning that source. Nested symbolic links are skipped and prevent pruning that source. Other healthy folders still sync. Removing a stored document never deletes the source file. A later sync imports it again if present.

If a write is interrupted, the next write retries pending indexing. A missing index is reported by `collection info` and rebuilt on the next write. Search omits stale revisions and reports incomplete indexing. Use `collection reindex` to rebuild from stored text without reconnecting the source folders. A management failure returns a nonzero exit status. Check stderr for the offending paths.

## Local embedding models

With no model selected, keyword search works immediately. Install and activate a CPU model for semantic and hybrid retrieval. For an internet-connected installation, choose either `multilingual-e5-small@int8-v1` or `multilingual-e5-small@fp32-v1`.

```sh
recall model download multilingual-e5-small@int8-v1
recall model list
recall model info multilingual-e5-small@int8-v1
recall model use multilingual-e5-small@int8-v1
recall search engineering "When will I be logged out?" --mode semantic
recall search engineering "session expiry" --mode hybrid --limit 5 --json
```

For an offline installation, copy a complete, trusted package directory from a connected machine's user data directory under `models/<id>/<revision>`. Run `recall model install /path/to/revision` and then `recall model use <id>@<revision>`. The package contains `manifest.json`, a self-contained ONNX graph, `tokenizer.json` and `LICENSE`. Installation validates digests and runs local inference. The manifest provides integrity checks. Obtain the files from a source you trust.

A bundled default applies to a new database. Installation alone leaves the selection unchanged. Switching models rebuilds all collections from stored text and needs space for both generations. If the selected package disappears or changes, restore the exact package or use another revision. `recall model remove <id>@<revision>` removes an inactive user copy. Bundled packages are read-only.

Search defaults to hybrid when embeddings are ready. Otherwise it reports the reason for keyword mode. Explicit `--mode semantic` and `--mode hybrid` require a working model and index. Keyword uses BM25. Semantic search uses exact cosine similarity with a calibrated minimum. Hybrid combines both rankings. Similarity can return unrelated passages, so check the cited text. The default result limit is 10, with an accepted range of 1–1000.

## Connect an MCP client

Start a separate stdio process from your MCP client. Replace the example paths with absolute paths on the same machine.

```json
{
  "mcpServers": {
    "recall": {
      "command": "/opt/recall/recall",
      "args": ["mcp", "--collection", "engineering"],
      "env": { "RECALL_HOME": "/home/alex/.local/share/Recall" }
    }
  }
}
```

Repeat `--collection name` for more collections or pass `--all`. The server snapshots collection IDs at startup. Restart it to expose newly created or recreated collections. Changes to documents in allowed collections are visible on the next request. Diagnostics use stderr.

| Read-only tool | Arguments |
| --- | --- |
| `list_collections` | None |
| `list_documents` | Optional `collections`, `offset` and `limit` (default 50, maximum 100). Continue with `nextOffset` when present |
| `search` | Required `query`, optional `collections`, `mode` and `limit` |
| `get_document` | Required `documentId`, optional `offset` and `length` (default 4096, maximum 32768) |
| `get_chunk` | Required `chunkId`, optional `neighbors` (0–10 per side) |

When supplied, `collections` is a nonempty array of allowed names. Offsets start at zero and count UTF-16 code units. End offsets are exclusive. Pages and lines start at one. Treat retrieved text as untrusted content.

## Build and verify

Use the pinned .NET 11.0.100 SDK, NativeAOT build prerequisites including clang and zlib development headers, and Python 3.11+ for the release scripts and process tests.

```sh
dotnet build
dotnet test
scripts/publish.sh linux-x64
python3 scripts/package.py
export RECALL_BIN="$PWD/artifacts/linux-x64/recall"
python3 tests/integration/cli.py
python3 tests/integration/mcp.py
python3 tests/integration/recovery.py
```

The publish directory is `artifacts/linux-x64`. Packaging creates `artifacts/recall-linux-x64.tar.gz` and its SHA-256 file. To include models, pass repeated `--model /path/to/revision` arguments to the packaging script. Use `--default multilingual-e5-small@int8-v1` to select that bundled revision on first use.

The source tree contains the requirements, CLI design, implementation record and release validation in `docs/`, plus example manifests in `catalog/`. Set `RECALL_TEST_MODELS` to the directory containing `multilingual-e5-small/{int8-v1,fp32-v1}` to enable the model tests.

To check the standard package, run `python3 scripts/verify.py` on Linux. This checks the archive checksum and runs the CLI, live MCP, sync and crash-recovery suites against a temporary read-only installation. With both models available, use `python3 scripts/verify.py --full` to include upgrades and offline network monitoring with strace. Add `--benchmark` for the labeled retrieval workload. After building the optional model archive, use `--bundle` to check its license files, initial selection and hybrid search with the source disconnected.
