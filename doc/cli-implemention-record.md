# Recall CLI implementation plan and record

**Next step** — All 12 CLI steps are complete on Linux x64. See [release validation](release-validation.md) for the tested scope and limitations.

The [requirements](requirements.md) define the user workflow and acceptance scenario. The [CLI design](cli-design.md) specifies the first release, including the choices left open in the requirements. The proposed order delivers a working offline keyword workflow through CLI and MCP first. Release also requires semantic and hybrid retrieval, model management and published-binary validation. The web UI and OCR are deferred.

## How to maintain this record

Work in numbered order unless the dependencies below allow an independent change. Update the status table and the next step above whenever work stops. Use **Planned**, **In progress**, **Blocked** or **Done**. Mark a step done when its checks pass and the evidence is recorded. If a check fails, record the failure and the next action.

Append a dated entry under [Implementation history](#implementation-history) for each work session. Keep step IDs stable and retain earlier entries when revisiting a step. Document changes to intended behavior in the design and link the decision here.

| Step | Deliverable | Depends on | Status |
| --- | --- | --- | --- |
| 01 | NativeAOT build and compatibility tests | — | Done |
| 02 | Shared storage and collections | 01 | Done |
| 03 | Extraction and chunking | 01 | Done |
| 04 | Document commands and durable changes | 02, 03 | Done |
| 05 | Keyword search and index recovery | 04 | Done |
| 06 | Folder synchronization | 05 | Done |
| 07 | Read-only MCP session | 05 | Done |
| 08 | Local embedding profile and discovery | 02, 03 | Done |
| 09 | Model installation and removal | 08 | Done |
| 10 | Vector indexing and model activation | 05, 08 | Done |
| 11 | Semantic and hybrid retrieval | 07, 10 | Done |
| 12 | Packaging and release validation | 06, 09, 11 | Done |

## Milestone 1 — Offline keyword workflow

### 01 — Publish a minimal executable

- Create the .NET 11 C# solution with the Recall host, Recall.Core, Recall.Sqlite, Recall.Search, Recall.Extraction and Recall.Embeddings. Keep application contracts in Core and wire adapters explicitly in the host.
- Set up System.CommandLine, source-generated System.Text.Json, tests with isolated data directories and a repeatable NativeAOT publish command. Record the SDK, dependency versions and target runtime identifiers.
- Exercise the risky integrations early in a published process. Open SQLite, commit and reopen a LeanCorpus index, test cross-process refresh and scoped vector filtering, extract a PDF, run local ONNX inference and exchange a stdio message using the official C# MCP SDK.

**Check** — Run from an unrelated working directory as a standard user with a read-only installation. Record native library loading, trimming issues and results per target. Use PdfPig directly if the local DocumentExtractionClient provider fails NativeAOT validation. Plan an exact scan of eligible vectors if the index cannot prefilter them.

### 02 — Persist collections and source identity

- Resolve mutable state under the user's local application data directory or an absolute `RECALL_HOME`. Share this resolution across CLI and MCP. Keep bundled assets under `AppContext.BaseDirectory`.
- Introduce SQLite WAL migrations for collections, sources, documents, revisions, chunks, generation state, embedding fingerprints and sequenced pending operations. Serialize writers per database and keep reader transactions short.
- Implement `collection create`, `collection list`, `collection info` and confirmed `collection remove`. Use stable IDs and unique names. Show sources, counts and indexing status. Queue index deletions when removing stored data.

**Check** — Reopen the database in another process, verify stable IDs and isolated homes, reject duplicate names and relative overrides, and test cancellation and confirmed removal. Verify source files survive and a recreated name receives a new ID.

### 03 — Extract text with reproducible citations

- Read Markdown with Markdig, plain text with .NET and PDFs with the local provider selected in 01. Preserve full extracted text, offsets, headings, line ranges and one-based PDF pages. Flag empty pages and report image-only PDFs as requiring OCR.
- Split at headings and paragraphs, preserving code blocks where possible. Target 400 tokens with 50 tokens of overlap. Version extraction and chunking settings. Provide a token-counting interface for the model-specific budget in 08.

**Check** — Test long code blocks, multilingual text, multi-column PDFs, empty pages and image-only files. Reconstruct excerpts from stored offsets and verify their headings, lines or pages. Repeat chunking without source files and compare boundaries.

### 04 — Manage stored documents

- Implement `add` for individual files and registered recursive folders, `list` with IDs, paths and revisions, `update` by tracked path and `remove` by document ID. Scope every operation to its collection.
- Match folder documents by collection, source ID and normalized relative path. Compare SHA-256 and processing versions. Commit text, locations, revision, chunks and a pending replace or delete together. Preserve the previous revision on failed reads or extraction.

**Check** — Add a folder twice, update one file and remove another. Verify identity, revision changes, collection isolation and untouched sources. Force a transaction failure and verify neither partial content nor a stray operation persists. Keep pending indexing visible until 05 drains the queue.

### 05 — Search stored content and recover interrupted writes

- Maintain one shared LeanCorpus index with one record per chunk. Apply pending operations in sequence by stable document ID, commit the index, then acknowledge in SQLite. Resume on the next write or `collection reindex`. Rebuild from stored text with the source disconnected.
- Implement `search` with keyword BM25 over title, heading and passage, `--limit` (default 10) and `--json`. Filter by allowed collection IDs before ranking. Refresh snapshots between requests, verify membership and revision against SQLite, deduplicate and refill stale hits.
- Return cited excerpts or an empty list. Report incomplete indexing and return nonzero status for failed or incompletely indexed management commands. Keep queries free of scans of source folders, repairs and network access.

**Check** — Interrupt after the SQLite commit and after the index commit before acknowledgement. Test replace and delete replay, including collection removal. Verify no stale hits or duplicates, correct no-match results and equivalent results after reindex.

### 06 — Synchronize registered folders safely

- Share change detection between `sync --dry-run` and `sync`. Report added, updated, missing, removed, unchanged and failed counts. Dry runs must perform no writes, including pending operation recovery.
- Treat a rename as a new path and a missing old path. With `--prune`, remove missing documents only for sources scanned completely and successfully. Reimport a manually removed file still present in a registered folder.

**Check** — Compare database and index state before and after a dry run. Test edits, additions, renames, failed reads and an unavailable root alongside a healthy root. Verify pruning is safe per source and a second unchanged sync creates no revisions or index work.

### 07 — Expose scoped MCP tools over stdio

- Require repeated `--collection` options or `--all` for `mcp`. Reject missing, unknown or conflicting scope. Snapshot allowed IDs at startup. Accept only nonempty subsets when a tool specifies collections.
- Register only `list_collections`, paginated `list_documents`, `search`, bounded `get_document` and `get_chunk` with same-revision neighbors. Reuse Core services. Treat inaccessible IDs as missing. Reserve stdout for protocol messages and send diagnostics to stderr.

**Check** — Drive a real stdio subprocess with one, several and all collections. Test invalid subsets, direct IDs, neighbor boundaries and deletion followed by recreation under the same name. Run the acceptance scenario below in keyword mode after 06. Keep MCP alive across sync and verify the next request sees committed updates.

## Milestone 2 — Local models and all search modes

### 08 — Discover models and verify inference

- Implement local `model list` and `model info` for bundled and user packages. Show provenance, compatibility, revision, dimensions, fingerprint, validation, active state and index status. Validate manifests and fingerprint settings, file digests and adapter version.
- Implement the multilingual-e5-small CPU adapter with matching tokenizer, query and passage prefixes, 512-token budget, mask-aware mean pooling when needed and L2-normalized 384-dimensional Float32 output. Disable telemetry and reuse sessions. Include headings and special tokens in the budget and split oversized passages.

**Check** — Compare tokens and vectors with reference examples. Exercise absent packages, identical copies, conflicting revisions and invalid manifests offline. Compare INT8 and original exports before choosing the release artifact.

### 09 — Manage packages independently of activation

- Implement `model install` from disk and `model download` from a pinned HTTPS catalog with SHA-256 digests. Isolate network code in the download command. Stage outside discovery roots, reject escaping paths, verify hashes and run inference before atomic publication.
- Implement `model remove` for inactive user copies. Protect bundled and active packages. Installation alone leaves selection unchanged.

**Check** — Install offline, simulate interruption and invalid checksums, test path traversal and removal restrictions, and verify the previous package and selection remain usable.

### 10 — Build and switch index generations

- Initialize a new database with the exact bundled default from `models/default.json` when declared. Otherwise start with keyword search. Persist one profile across collections and resolve by fingerprint on upgrades. Preserve explicit selection and keep keyword retrieval available if the package disappears.
- Batch embeddings for incremental changes. Under the writer lock, make `model use` build a separate generation from stored text across all collections. Stage rechunking, validate coverage, dimensions and fingerprint, then switch generation, chunk references and selection in one SQLite transaction.
- Pin the generation and matching inference session per request. Retain old files until all readers release them.

**Check** — Switch with disconnected sources and concurrent MCP readers. Interrupt the build, simulate insufficient disk space and verify rollback. Confirm a successful switch never mixes profiles. Test missing and restored packages and incremental sync with an active model.

### 11 — Rank semantic and hybrid results

- Share mode selection across CLI and MCP. Default to hybrid when ready, otherwise report keyword mode and the reason. Fail explicit unavailable semantic or hybrid requests with recovery instructions.
- Embed once per query. Rank eligible vectors by exact cosine similarity and calibrate a per-model minimum on labeled queries. For hybrid search, take at least `max(50, limit)` eligible candidates per path when available. Sum `1 / (60 + rank)` per chunk using one-based ranks and break ties by stable chunk ID.

**Check** — Place the nearest 100 vectors outside scope and verify the best eligible result survives. Test ties, large limits, stale candidates, unrelated queries, fallback and explicit errors. Compare CLI JSON and MCP results for the same scope and mode.

## Milestone 3 — Release

### 12 — Validate published distributions

- Package the executable, native libraries and optional models with licenses and redistribution notices. Test zero, one and multiple bundled packages, defaults, upgrades and local installations on each supported platform.
- Run the acceptance scenario for all modes through the published CLI and MCP. Include missing-model startup and query failures in network monitoring. Record the monitoring method and observed attempts.
- Benchmark identifiers, paraphrases, cross-language questions and unrelated queries. Record corpus, hardware, profile, recall at 10, ranking quality, cold start, warm p95 latency, peak memory, index size and ingestion throughput. Record any tuning and rerun affected checks.

**Check** — Attach results per platform, including recovery and concurrent reader tests. Record unresolved failures explicitly before deciding release readiness.

### Acceptance scenario

1. Run as a standard user without a container or database service. Use a fresh data directory and a read-only installation.
2. Create a collection, import two supported files and list them. Verify each appears once.
3. Disconnect the source folder and disable networking. Query a distinctive passage through MCP and verify its citation. Repeat with networking enabled while monitoring startup and queries. Require zero DNS or outbound connection attempts.
4. Reconnect the folder, edit the passage and add a third file. Verify the old passage remains searchable until sync.
5. Sync twice. Verify three documents, the revised passage in the running server and no changes on the second sync.
6. Remove a document through the CLI and restart MCP. Verify only the remaining documents are searchable.

## Implementation history

2026-12-14 — Step 01 — In progress

Read requirements and design. Baseline contains no application code. SDK 11.0.100 and clang available on Ubuntu 26.04 x64. Testing the preview PDF provider and pinned E5 exports.

Entry template

```text
YYYY-MM-DD — Step NN — Status
Changes and affected files or commit
Decisions, rationale and any design changes
Verification commands, environment, results and evidence links
Remaining issues and next action
```

### 2026-12-14 — Step 01 — Done

Created the net11.0 solution, isolated MSTest project and scripts/publish.sh. SDK 11.0.100, Ubuntu 26.04 linux-x64 (the available release target), clang. Direct versions are pinned in the project files. dotnet test passed (1). The temporary integration probe published without trim or AOT warnings. Two standard-user runs from /tmp/recall-ref against a chmod a-w copy loaded e_sqlite3 (3.53.4), ONNX Runtime, its shared provider library and tokenizers_proto. Reopening LeanCorpus yielded 101 keyword records and one vector hit filtered to the sole eligible record. PdfPig via DocumentExtractionClient returned “Test PDF”. E5 INT8 returned 7 × 384 floats for “query: hello”, with IDs matching Python tokenizers. Official MCP SDK replied to initialize over stdio. Continue checking long-lived cross-process refresh and JSON serialization with the production commands in 05–07. No other RID tested.

### 2026-12-14 — Step 02 — Done

Added the WAL schema, version guard, per-home writer lock and collection commands including --yes and --json. Removal queues deletions in the same transaction as cascading stored data. dotnet build --no-restore was clean. python3 tests/integration/cli.py passed against separate Debug processes, including duplicate and relative path rejection, home isolation, cancellation, persistence and ID replacement. Source survival with actual content is covered next in 04.

### 2026-12-14 — Step 03 — Done

Added IExtractor, the local preview PDF adapter, Markdig sections, strict text decoding and a repeatable chunker with a replaceable token counter. Ranges use UTF-16 start and exclusive end. Overlap is applied inside oversized blocks to avoid duplicating unrelated paragraphs. dotnet test passed 4 tests, including the generated PDF fixtures (two columns, blank middle page, Chinese and accented text, image-only), Unicode ranges, CRLF, nested headings and long/short code fences.

### 2026-12-14 — Step 04 — Done

Implemented recursive imports, individual files, list, tracked update, scoped remove, source registration and per-document transactions. dotnet test --no-build passed all 5 after a clean build. StorageTests forces a pending insert failure with a SQLite trigger, verifies rollback of text/chunks/metadata, bad UTF-8 handling, stable identities, unchanged inputs, isolation and source survival. Manual CLI import of doc reported 3 documents and (as expected before 05) incomplete indexing.

### 2026-12-14 — Step 05 — Done

Implemented scoped BM25 over title, heading and text, SQLite validation and refill, JSON/text citations, shared rebuilds from stored content, generation leases and ordered pending replay. Initial update failed the count check because LeanCorpus 4.1 applies queued deletions to additions in the same commit. Fixed by committing deletions first under the same exclusive lease, acknowledging only after replacement and coverage checks. dotnet test passed 7 tests. RecoveryTests reopens at SQLite-only, delete-only and committed-but-unacknowledged boundaries, including collection deletion, offline rebuild, multi-scope and 101 out-of-scope matches. A separate CLI add/update/search/reindex/remove run also passed. Reindex rebuilds the shared generation to recover even from missing files.

### 2026-12-14 — Step 06 — Done

Shared import traversal and sync detection. Dry runs skip registration, status writes, pruning and queue recovery. The first snapshot comparison found that SQLite ReadOnly creates WAL sidecars. Added a shared writer guard and immutable access when checkpointed. python3 tests/integration/cli.py now passes both suites, comparing all file sizes and modification times, rename and per-source pruning, unreadable content, unavailable roots, manual removal/reimport and unchanged resync.

### 2026-12-14 — Step 07 — Done

Added five explicit tools with generated JSON output, paginated lists, bounded text and neighbors, startup ID snapshots and subset checks. python3 tests/integration/mcp.py McpTests against a read-only copy of the linux-x64 NativeAOT publish passed 4 suites, including the keyword workflow with disconnected source, live sync and restart, direct ID denial, invalid scope, one/several/all collections and recreation. Debug MCP checks passed too. Network monitoring follows in 12.

### 2026-12-14 — Step 08 — Done

Implemented model list/info, strict manifests and digest verification, fingerprint matching, duplicate/conflict detection and local CPU E5 with native Hugging Face tokenization and ONNX Runtime. Tested both revisions from Xenova commit 761b726dd34fb83930e26aab4e9ac3899aa1fa78. RECALL_TEST_MODELS=/tmp/recall-ref dotnet test passed 10 tests. English and multilingual token IDs matched Python tokenizers, first three normalized components for “query: hello” matched Python ONNX Runtime 1.32.0 within 0.0001 for both exports. Long headings and Unicode passages fit the batch budget. Both are catalog candidates, with no implicit distribution default. Compare relevance in 11–12.

### 2026-12-14 — Step 09 — Done

Added pinned HTTPS catalog download, staged offline install, digest and inference checks, atomic rename, and protected removal. The only HTTP client is in the download command. Debug model download multilingual-e5-small@int8-v1 completed with an inactive verified copy. RECALL_TEST_MODELS=/tmp/recall-ref dotnet test passed 11, including interrupted staging, bad digest, traversal, identical copies, active/bundled protection and successful removal.

### 2026-12-14 — Step 10 — Done

Added bundled default selection for a new database, batched incremental embeddings, connection-private staged rechunking, separate LeanCorpus generations, coverage and profile validation, transactional publication and deferred retirement. dotnet test passed 9 portable tests (3 opt-in model tests skipped in this invocation). GenerationTests forced inference cancellation and a simulated disk-full SQLite trigger during publication, then checked rollback, old leases, two collections and successful selection. RECALL_TEST_MODELS=/tmp/recall-ref python3 tests/integration/models.py ModelTests.test_switch passed with disconnected sources, real INT8 then FP32, simultaneous MCP keyword queries, unchanged sync, incremental update, missing and restored packages.

### 2026-12-14 — Step 11 — Done

Integrated exact Float32 vector search with LeanCorpus HNSW disabled, prefiltering, semantic minimum, defaults and explicit errors. Both paths refill stale and tied candidates before stable rank fusion. RankingTests passed with 105 closer out-of-scope vectors, a sub-threshold record, >100 tied hits, deletion and fallback. Reference calibration on tests/benchmark/corpus.py chose 0.795 INT8 and 0.780 FP32 (largest unrelated maxima 0.7914 and 0.7788). Published CLI and MCP agree on the benchmark query for each mode. Hybrid recall@10 was 12/12 for each export. Unrelated queries still produced false positives. See step 12 for the final measurements.

### 2026-12-14 — Step 12 — In progress

The initial short native CLI query had an empty strace network trace. A longer network-enabled MCP session using Microsoft.ML.OnnxRuntime 1.32.0 made a CONNECT request to mobile.events.data.microsoft.com through the system proxy. The disabled run showed two failed socket creations. This fails acceptance despite OrtEnv.DisableTelemetryEvents(). The [runtime privacy documentation](https://github.com/microsoft/onnxruntime/blob/v1.32.0/docs/Privacy.md#disabling-telemetry) explains that API suppression can be too late for initialization. Replacing the runtime with a Linux build without 1DS, then rerunning the full network test and comparing reference vectors.

### 2026-12-14 — Step 12 — In progress

Pinned Microsoft.ML.OnnxRuntime 1.28.0. The linux-x64 native asset does not include the 1DS endpoint. An existing publish directory retained the newer library due to PreserveNewest. Changed native publication to IfDifferent and added an independent native SHA-256 guard to scripts/package.py. Verified fresh and overlaid publishes both match 1461ef7cc3d9e49982591721683cc3e3a55580aeca9a5254e7aac47b75ee4bab. All 14 .NET tests passed with both local packages, including the Python reference tolerances. On a read-only install, tests/integration/offline.py passed with all 17 strace -f -e trace=%network logs empty, both with socket creation denied via syscall injection and with normal networking. Final package and benchmark checks remain.

### 2026-12-14 — Steps 05, 10, 12 — In progress

Published upgrade tests passed for zero, one and two bundled packages, exact default selection, explicit user selection, replacement of an installation, offline restores and read-only paths. A 100-sync test found the short-lived index writer disposed completed background merges before publication, leaving 89 separate segments after 88 changes. Waiting for merges and committing before disposal reduced the workload from over one minute to 8.81 s. tests/integration/recovery.py passed the repeated-sync checks (every MCP result compared with source expectations) and replay after actual process termination between commits and a forced acknowledgment failure. Dry-run file hashes remained identical with pending work.

### 2026-12-14 — Steps 03, 05, 10, 11 — Done

The published multilingual PDF test located 中文测试 but missed 中文. Switched both query and indexing analysis to LeanCorpus CJK bigrams with lowercase and stop-word filtering. The format regression now passes with correct page citations. Limited incremental work to batches of 128 documents, prepared embeddings before the exclusive generation lease and validated candidate IDs without loading every excerpt. RECALL_TEST_MODELS=/tmp/recall-ref dotnet test passed 15 tests, including 260 incremental additions and 18 vector updates through merges.

### 2026-12-14 — Steps 11–12 — In progress

The first full archive verifier passed all ten integration tests and 17 empty network traces. At 0.795 INT8 and 0.780 FP32 the 16-question held-out set produced 12/12 hybrid recall@10 for each, but one and two false positives respectively among four unrelated queries. Expanded the independent calibration set to 24 targets and 30 unrelated queries. Maximizing the mean of target recall@10 and unrelated rejection on a 0.005 grid favors 0.800 INT8 and 0.795 FP32. Retest the cutoff changes and direct file loading for the two pinned, self-contained exports against the baseline peaks of 674416 and 1643080 KiB.

### 2026-12-14 — Step 03 — In progress

During release review the complete packaged suite passed, including 17 empty traces and semantic requests concurrent with the INT8 to FP32 switch. Two additional manual checks found gaps. StreamReader BOM detection tolerated damaged UTF-8, UTF-16 and UTF-32 input and replaced the previous document. Moving the generation directory aside caused search to signal incomplete indexing while an unchanged sync still exited successfully. Add strict decoders, report a missing shared index in the status commands and recover it from SQLite on the next write. Then rebuild both archives and rerun validation.

### 2026-12-14 — Step 03 — Done

Changed decoding to check the longest BOM first and reject malformed UTF-8, UTF-16 and UTF-32, and advanced the extraction version. A first storage test had unintentionally reimported another still-present file. Isolated the update test and added a separate two-file sync test. All 13 portable .NET tests passed, including valid and truncated inputs for all five encodings. Three model checks are deferred to the full run. The new sync regression reproduced the failure on the previous Debug CLI. After dotnet build, python3 tests/integration/cli.py CliTests.test_sync passed. A failed BOM-marked edit preserves both the stored version and the missing sibling under --prune.

### 2026-12-14 — Step 05 — Done

When a generation is absent but SQLite contains passages, collection and model status report the missing index. Queries and dry runs do no repair. A normal write or explicit reindex can restore it without a source connection, as detailed in the [design](cli-design.md#storage-and-synchronization-details). Debug build passed. The new Recovery.test_missing_index test removed the source and moved the index, checked CLI and MCP status, and verified unchanged sync restored the identical citation to the live server. ModelTests.test_switch passed with real INT8 reindex, keyword and semantic queries during FP32 activation, and agreement with fresh CLI results on both sides of the switch.

### 2026-12-14 — Step 11 — Done

Reran the 16-query benchmark against the final NativeAOT archive after calibrating at 0.800 INT8 and 0.795 FP32. Keyword recall@10 was 8/12, hybrid was 11/12 for each revision. Both missed the Japanese meeting-room question. INT8 returned one false positive among four unrelated queries. FP32 rejected all four. Direct graph loading reduced peak memory to 547.8 and 1158.8 MiB, respectively. Selected INT8 for the optional archive based on these [retrieval measurements](release-validation.md#retrieval-measurements).

### 2026-12-14 — Step 12 — Done

Release formatting, build, all 16 .NET tests with both model fixtures, and scripts/publish.sh linux-x64 passed without warnings or skipped tests. Created the standard archive and the optional INT8-default archive with scripts/package.py. SHA-256 checks passed. Both archives contained the same executable, libraries and notices. The bundled distribution returned a hybrid citation after source removal.

Ran python3 scripts/verify.py --benchmark --bundle on the final packages. All 12 initial process tests, bundle verification, network monitoring and all five benchmark combinations passed. Reran the packaged smoke suite with the new concurrent writer test, bringing the total to 13 distinct passing process tests. Repeated the writer test five more times. Twelve overlapping CLI imports of six files produced exactly six revision-one documents visible to MCP. Both normal and socket-disabled network checks had zero network calls across 17 traced process trees. A separate network-disabled model download failed with staging empty and stored data still searchable.

Linux x64 is ready for the first CLI release. Other platforms remain untested. See the [release validation report](release-validation.md) for reproduction, checksums, measurements, early failures and limitations, the [design details](cli-design.md#first-release-implementation-details) for decisions and the [user guide](../README.md) for commands. The Web UI and OCR remain outside this release.
