# Recall

Recall stores documents locally. Browse and search in a [web workspace](#open-the-web-workspace), use the command line or connect an MCP client over stdio. Search returns cited passages from the last stored revision, even after you disconnect the source folder. Only an explicit model download needs internet access.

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
recall sync engineering "$PWD/manuals" --dry-run
recall sync engineering "$PWD/manuals"
```

By default, data lives under the user's local application data directory in `Recall`, typically `~/.local/share/Recall` on Linux. Set `RECALL_HOME` to an **absolute local directory** to change it. Use the same account and home for the CLI, web server and MCP host. The database and indexes contain document text. Keep this directory private.

## Command progress and scripts

After one second, an interactive command can show a temporary line on stdout with the current phase and elapsed time. A percentage covers just that phase. A full bar can be followed by index finalization and publication. The line clears before results, diagnostics or prompts. Diagnostics and confirmation prompts stay on stderr.

| Condition, in priority order | CLI progress |
| --- | --- |
| `mcp`, `serve`, help or a parse error | Off |
| `--json`, `--progress never`, or redirected stdin, stdout or stderr | Off, even with `--progress always` |
| `--progress always` | Enabled when all three streams are terminals, including in CI |
| `--progress auto` (default) | Requires three terminals, an interactive environment and no CI indication |

Use `--json` for structured results or `--progress never` for plain output in scripts and agents, especially in a pseudo-terminal. For example, `recall --progress never collection reindex engineering` stays silent on success. Progress adds no fields to JSON. Check the exit code even when a result is present. A partial import can save some documents, and indexing can fail after a change is saved.

## Transfer data between computers

Install the same Recall release on both computers. Copy the resulting `.recall` file privately. It contains extracted document text and may include model weights. Archives are ZIP files with a versioned manifest and SHA-256 checksums. They are unencrypted. Only import archives from a trusted sender. Checksums detect corruption and do not authenticate the sender.

### Move the entire workspace

On the first computer, run the following command with the usual Recall home. Choose a new output file. Export takes the writer lock while it reads committed data.

```sh
recall workspace export -o knowledge.recall
```

On the second computer, use an empty Recall home. The following example sets one for this shell.

```sh
export RECALL_HOME="$HOME/Recall-Imported"
recall workspace import knowledge.recall
recall collection list
recall model list
recall search engineering "sessions"
```

Use that same home in future shells, the web server and your MCP client. Workspace transfer preserves all collections, IDs, revisions, the shared search index, downloaded models and the active model selection. It includes the active bundled model so the recipient can use the standard executable offline. If the index was missing or pending, export rebuilds it in a temporary copy. Restore refuses a populated workspace.

### Share one collection

```sh
# Sender
recall collection export engineering -o engineering.recall

# Recipient
recall collection import engineering.recall
```

Use `--name engineering-copy` on import to avoid a name conflict. Import creates a separate collection, preserves revisions and remaps conflicting source and document IDs. It indexes the imported text with the recipient's current settings. To include the sender's selected model package, add `--include-models` to the collection export. This installs the package on import without switching models. Restart existing MCP sessions to expose the new collection.

Both formats omit original source files, management credentials and machine-specific source locations. Browsing, search and reindexing work from stored text. To continue syncing, transfer the original files separately and supply the folder's new location, for example `recall sync engineering /home/bob/manuals --dry-run`. Allow disk space for a temporary copy during transfer.

**Development compatibility.** This release starts with a fresh version 1 schema. Earlier development databases containing absolute source roots need a separate home and a fresh import from the original documents. Recall leaves those databases untouched.

## Use Recall with an AI agent

Copy the entire [`skills/recall`](skills/recall) folder into your agent's skills directory. For Codex, run this from the repository root on the target machine.

```sh
skills_dir="${CODEX_HOME:-$HOME/.codex}/skills"
mkdir -p "$skills_dir"
cp -R skills/recall "$skills_dir/"
```

The skill uses the [installed CLI](#quick-start). Give the agent shell access to `recall` on the same account and with the same `RECALL_HOME` as your terminal. No repository checkout or running server is needed after copying.

After the quick start, try asking “Use $recall to find when sessions expire in engineering and cite the source lines.”

## Open the web workspace

Run this from any working directory, including before you create a collection.

```sh
recall serve
```

Open the private link printed in the terminal to manage the workspace. Recall listens on loopback at `http://localhost:5278` and leaves browser launch to you. Use `recall serve --port 5280` if the address is busy. Keep the terminal running. Ctrl+C stops the server after accepted writes finish.

**Use this on a trusted machine.** Anyone who can reach this local port can read stored documents, logical source names, search results and model details. The token protects changes and local folder previews. Do not forward the port or expose it through a proxy.

- **Documents** lets you create a collection, add files or recursively import a folder. Enter an absolute path on the machine running Recall and optionally give the source a name. The reader uses stored text, including extracted PDF text. Refresh checks for CLI changes. Update from file asks for the current file path.
- **Search** defaults to Auto. Open a result to see the cited range, or expand its context, copy the citation or inspect the JSON. Back restores the previous search in this tab.
- **Sync** requires management access. Choose a folder source, enter its absolute path on this computer and select **Preview**. Missing files stay searchable by default. To prune, enable **Remove missing files**, review the listed paths and confirm. A changed plan needs a fresh preview.
- **Collection** shows pending work and sources. Rebuild the shared index from stored text here, or copy a scoped configuration for your MCP client. The client starts its own stdio process.
- **Models** manages the whole workspace. Install from a local directory or explicitly confirm a catalog download. Activate a model separately to rebuild the index across all collections.

### Access and recovery

Opening the address without the launch token gives read-only access unless this browser remembers a valid token. The browser removes the token from the address before starting the app and keeps it in memory by default. Protect terminal scrollback and copied launch links. The access menu also controls the light, dark and system themes.

**Remember on this browser** saves the token for this workspace in browser storage. A different service later using the same origin could read it. **Forget token** clears saved access and signs out other open tabs on that origin. After a port change, reopen the private link. If a link leaks, restart with `recall serve --rotate-token` to invalidate it.

On Linux, `management.token` in the Recall home must be a private file with mode `0600`. Remove group and other write access to the Recall home.

On Windows, the default home is `%LOCALAPPDATA%\Recall`. Use a local directory with Windows access controls, such as an NTFS folder. Only your account, SYSTEM and Administrators may own or modify the home or have access to `management.token`. Recall creates the token with access restricted to your account.

After a write is accepted, the browser receives live snapshots at `GET /api/operations/{id}/events`. If streaming stops, it checks `GET /api/operations/{id}`, retries the stream briefly and falls back to polling. Preview and validation show local elapsed time while the request is pending.

The CLI and web workspace share a single writer. If another write is running, let it finish before trying again. After a disconnect, use **Reconnect** to check progress. Operation history lives in memory for up to 30 minutes and keeps the latest 64 operations. After a restart or lost response, check the refreshed collection or model status before repeating a change. The browser never automatically retries a write.

## Manage documents

| Command | Effect |
| --- | --- |
| `recall collection list` | Show collections, source names, counts and pending work |
| `recall collection info engineering` | Inspect one collection |
| `recall add engineering ./summary.md` | Import an individual file |
| `recall update engineering ./summary.md` | Read a matching document from the supplied file |
| `recall list engineering --json` | Find document IDs, relative paths, source names, source IDs and revisions |
| `recall remove engineering <document-id>` | Remove a stored copy |
| `recall sync engineering /data/manuals --dry-run --prune` | Preview updates and removals without changing stored data |
| `recall sync engineering /data/manuals --prune` | Remove missing paths after a complete scan of this source |
| `recall collection reindex engineering` | Rebuild the shared index from stored text across **all collections** |
| `recall collection remove engineering` | Confirm deletion of stored data. Pass `--yes` for unattended use |

Recall stores logical source names and source-relative paths. The default name is the file or folder basename. Use `--source` to give a source a distinct name. Reusing the same name targets the same source, even when the local directory changes. Names are unique within a collection and cannot contain slashes, backslashes, colons, control characters or surrounding whitespace.

```sh
recall add engineering /data/reference --source handbook
recall add engineering /data/specifications --source specs
recall sync engineering /new/location --source handbook --dry-run
recall sync engineering /new/location --source handbook
```

Sync scans one local folder per command. With a single folder source, omit `--source`. Otherwise specify its name. Check the folder and preview changes before using `--prune`. For single-file updates, the supplied file path must end in the stored relative path. Use `--source` to narrow a match or `--document-id <id>` to target a specific document from a file with the same extension.

Folder scans recurse through Markdown (`.md`, `.markdown`), text (`.txt`) and PDF files. Supply UTF-8 or BOM-marked text. PDFs need an extractable text layer. Blank pages produce diagnostics. Image-only PDFs require external OCR before import. A file registered individually is refreshed with `update`. Sync only scans registered folders.

A rename creates a new path. Missing paths stay searchable until pruned. A failed read preserves the old revision and prevents pruning that source. Nested symbolic links are skipped and prevent pruning that source. Removing a stored document never deletes the source file. A later sync imports it again if present.

If a write is interrupted, the next write retries pending indexing even when it only creates a collection. A dry run still reads and processes changed files but leaves the recovery queue untouched. A missing index is reported by `collection info` and rebuilt on the next write. Search omits stale revisions and reports incomplete indexing. Use `collection reindex` to rebuild from stored text without reconnecting the source folders. A management failure returns a nonzero exit status. Check stderr for the offending paths.

## Local embedding models

With no model selected, keyword search works immediately. Install and activate a CPU model for semantic and hybrid retrieval. The catalog offers `multilingual-e5-small@int8-v1` and `multilingual-e5-small@fp32-v1` (384 dimensions), plus `qwen3-embedding-0.6b@int8-v1` (1,024 dimensions, about 625 MB to download). Recall uses a 512-token budget for each model, including the query instruction. Qwen processes one passage at a time to keep embeddings consistent across rebuilds.

To activate Qwen, run

```sh
recall model download qwen3-embedding-0.6b@int8-v1
recall model use qwen3-embedding-0.6b@int8-v1
```

For a smaller download, use E5 INT8.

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

### Publish the CLI from a fresh clone on Linux x64

Install Git, the .NET SDK version pinned in `global.json` (11.0.100), and the NativeAOT build prerequisites, including Clang and zlib development headers.

```sh
git clone https://github.com/yigolden-oss/Recall.git
cd Recall

dotnet restore Recall.slnx
dotnet build src/Recall.Web/Recall.Web.csproj -c Release
dotnet publish src/Recall/Recall.csproj \
  -c Release \
  -r linux-x64 \
  -o artifacts/linux-x64
```

The explicit Web build lets you catch browser build errors early. The CLI publish step automatically publishes the Blazor WebAssembly app and embeds its assets in the executable. For subsequent builds, run `./scripts/publish.sh linux-x64` from the repository root, including after changes to the web app.

Start the server and open the private link printed in the terminal. Press Ctrl+C to stop it.

```sh
./artifacts/linux-x64/recall serve
```

The server streams assets directly from the executable. When deploying, keep `recall` and the four shared libraries together. No separate `web/` directory is needed.

### Package and verify

Use Python 3.11+ for packaging and process tests. To create a distribution archive from the published CLI, run the following from the repository root.

```sh
python3 scripts/package.py
```

Packaging creates `artifacts/recall-linux-x64.tar.gz` and its SHA-256 file. To include models, pass repeated `--model /path/to/revision` arguments to the packaging script. Use `--default multilingual-e5-small@int8-v1` to select that bundled revision on first use.

Run the .NET tests, then point the integration suites at the published CLI.

```sh
dotnet build
dotnet test
export RECALL_BIN="$PWD/artifacts/linux-x64/recall"
python3 tests/integration/cli.py
python3 tests/integration/progress.py
python3 tests/integration/archives.py
python3 tests/integration/mcp.py
python3 tests/integration/recovery.py
```

See the [web design](docs/web-design.md), [implementation record](docs/web-implemention-record.md), [release validation](docs/release-validation.md) and example manifests in `catalog/`. Set `RECALL_TEST_MODELS` to the directory containing `multilingual-e5-small/{int8-v1,fp32-v1}` to enable the E5 tests. Include `qwen3-embedding-0.6b/int8-v1` under the same directory to run the Qwen inference test.

To check the standard package, run `python3 scripts/verify.py` on Linux. This checks the archive checksum and runs the CLI, pseudo-terminal progress, workspace and collection transfer, live MCP, web API, sync and crash-recovery suites against a temporary read-only installation. With both E5 models available, use `python3 scripts/verify.py --full` to include upgrades and offline network monitoring with strace. Add `--benchmark` for the [labeled retrieval workload](tests/benchmark/README.md). This includes Qwen3 when its local package is present. After building the optional model archive, use `--bundle` to check its license files, initial selection and hybrid search with the source disconnected.

For end-to-end UI checks, install Playwright and Chromium in your test environment. Set `RECALL_TEST_AXE` to the absolute path of a local `axe.min.js` to include the [accessibility checks](tests/integration/accessibility.py) with `--browser`. The application itself uses only the assets shipped in the archive.

```sh
python3 -m pip install playwright
python3 -m playwright install chromium
python3 scripts/verify.py --browser
# To exercise Firefox as well
python3 -m playwright install firefox
RECALL_TEST_BROWSER=firefox python3 tests/integration/browser.py -v
# With both model fixtures and the optional model archive available
python3 scripts/verify.py --benchmark --bundle --browser
```
