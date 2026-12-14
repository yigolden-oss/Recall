# Recall CLI design

This document records the implementation decisions for the first release of [Recall](requirements.md). Commands and data layouts describe the proposed behavior. The [web workspace](web-design.md) shares the same database.

Recall ships as a .NET 11 NativeAOT executable with platform-specific native libraries alongside it. It runs as a standard user without a container, background service, or separate database installation. The same executable manages documents, searches from the command line, and serves read-only MCP tools over stdio.

**The first release includes keyword, semantic (vector), and hybrid search.** A distribution can include ready-to-use embedding models. Users can also install models from disk or explicitly download them. Search always runs offline.

## Typical workflow

```sh
recall model list
recall collection create engineering
recall add engineering ./manuals
recall add engineering ./architecture.md
recall list engineering
recall search engineering "How long do sessions last?" --mode hybrid --limit 5
recall sync engineering "$PWD/manuals" --dry-run
recall sync engineering "$PWD/manuals"
recall mcp --collection engineering --collection research
```

The example assumes a bundled default model and an existing research collection. Import reads the documents once. Search and MCP read stored passages even if the source folder is disconnected. After a successful sync, the next query sees the changes without restarting MCP.

## Progress and output

The recursive `--progress auto|always|never` option applies to CLI commands, including the separate archive runner. Resolve it once per invocation, before workspace and model setup. Apply the first matching rule.

| Condition | Behavior |
| --- | --- |
| MCP, web host, help, parse error | Preserve protocol, startup and parser output |
| JSON, any `never` setting or any redirected standard stream | Disable rendering |
| `always` | Allow rendering on three terminals, including CI |
| Default `auto` | Require three terminals, an interactive environment and no CI indication. Suppress on detection failures. |

Use `--json` where supported or `--progress never` in agents with a pseudo-terminal. The CLI emits no redirected progress log or machine-readable progress events. The temporary line uses stdout. Stderr carries diagnostics and existing confirmation prompts. Commands with no result stay silent on success.

Core reports immutable phase snapshots with nullable 64-bit counts and units. A command replaces its latest snapshot without waiting for the terminal. A monotonic timer waits a second, then draws at most ten frames per second, with ASCII output constrained to one line. A positive total enables a phase percentage. Scans discover files once and report unknown totals during enumeration. Pause and clear for prompts, excluding that wait from elapsed time. Join the timer before writing any permanent output.

Hold the writer lease through indexing and the pending check, including partially successful imports. Preserve the saved result and diagnostics once on a failed drain and return nonzero. The next write can recover older pending work or a missing generation. Incremental counts advance after committed batches. Reindex and model activation rebuild **all collections**. Model validation, rechunking, embedding, index finalization and publication have separate phases. Enumeration can finish before the last commit and coverage check. Dry runs still hash, extract and chunk changed files without draining. Archive byte counts measure uncompressed payloads. Catalog byte totals cover both graph and tokenizer.

## Components and ownership

| Component | Responsibility |
| --- | --- |
| Recall | System.CommandLine commands, official C# MCP SDK, process startup and dependency registration |
| Recall.Core | Collection scope, ingestion, sync, search orchestration, ranking and result contracts |
| Recall.Sqlite | Microsoft.Data.Sqlite, schema initialization and snapshots, stored content, model selection and pending index operations |
| Recall.Search | Embedded [LeanCorpus](https://leancorpus.com/) index for BM25 and vector search |
| Recall.Extraction | Markdown, plain text and PDF readers that return structured passages with source locations |
| Recall.Embeddings | Local model discovery, tokenizer adapters and [ONNX Runtime](https://onnxruntime.ai/docs/api/csharp-api.html) CPU inference |

These are code boundaries within a process. The CLI and MCP adapters call the same application services. Explicitly register tools and model adapters, and use source-generated System.Text.Json serialization. Keep download code in the management command path. The web workspace reuses the same application callbacks.

## Deployment and model discovery

Example Windows distribution and separate per-user data directory. Other platforms ship their corresponding executable and native libraries.

```text
<executable-directory>/
  recall.exe
  e_sqlite3.dll
  onnxruntime.dll
  models/
    default.json
    multilingual-e5-small/
      v1/
        manifest.json
        model.onnx
        tokenizer.json
        LICENSE

<user-data-directory>/
  recall.db
  indexes/
    generation-001/
  models/
    <model-id>/<revision>/
  staging/
```

Resolve bundled models under `AppContext.BaseDirectory/models`, independent of the working directory used by the shell or MCP host. Treat the installation as read-only. Use the current user's local application data directory for mutable state, with an optional absolute `RECALL_HOME` override shared by CLI and MCP. Keep model and index files on local storage.

### Selection rules

1. Discover valid packages from both model directories. List their source, revision, dimensions, validation status and active state. Discovery never contacts a registry.
2. For a new database, use the exact package named by the distributor's optional `models/default.json`. For example, `{"id":"multilingual-e5-small","revision":"v1"}`. Persist its fingerprint when initializing the index. With no declared default, start in keyword mode.
3. An explicit user selection takes precedence. Keep one active embedding profile across all collections so a query can use one embedding for every collection. Installing a model does not activate it.
4. Resolve existing selections by fingerprint. Identical copies are interchangeable. If the same ID and revision have conflicting contents, report the conflict and require distinct revisions. Never silently switch models on an application upgrade.
5. If an active package is missing or invalid, report the problem and keep keyword search available. Restore the exact package or explicitly activate a replacement. Never fetch files during startup, indexing, or search.

### Model management

| Command | Behavior |
| --- | --- |
| `recall model list` | List bundled and user-installed models locally |
| `recall model info <id>@<revision>` | Show provenance, fingerprint, compatibility and index status |
| `recall model install <directory>` | Validate and copy a local package into user storage, including on an air-gapped machine |
| `recall model download <id>@<revision>` | Explicitly fetch and install a revision from a catalog of supported packages |
| `recall model use <id>@<revision>` | Build embeddings for all stored collections and activate the new index on success |
| `recall model remove <id>@<revision>` | Remove an inactive user copy. Protect active packages and bundled files |

Only `model download` may access the internet. Use a release catalog with pinned HTTPS locations and SHA-256 digests. Stage downloads and local copies outside the discovery directories, reject paths escaping the package, verify file hashes and run a local inference check before publishing by atomic rename. Interrupted installs leave existing packages usable. Include license and redistribution notices with bundled models.

A package manifest identifies the model and revision, supported adapter, ONNX graph and tokenizer files, their hashes, input and output names, token limit, dimensions, query and passage prefixes, pooling and normalization. Compute the embedding fingerprint from these settings, file digests and adapter version. Accept compatible packages only. Arbitrary ONNX graphs can require different preprocessing or outputs. Model packages cannot register executable plugins.

## Ingestion and synchronization

| Format | Reader | Source references |
| --- | --- | --- |
| Markdown | Markdig | Relative path, heading hierarchy and line range |
| Plain text | .NET text reader | Relative path and line range |
| PDF | [DocumentExtractionClient with the local PdfPig provider](https://devblogs.microsoft.com/dotnet/document-extraction-dotnet-preview/) | Relative path and one-based page numbers |

Keep the preview PDF provider behind an extraction interface. Use PdfPig directly if the wrapper fails NativeAOT validation. Preserve reading order where possible, retain page boundaries and flag pages without extractable text. Report image-only files as requiring OCR. Local OCR is deferred. Never send documents to an external extraction service.

Split by headings and paragraphs before splitting long passages. Preserve code blocks when possible. Start with a target of 400 tokens and 50 tokens of overlap. Count prefixes, heading context and special tokens against the model limit. Split oversize passages before inference. Retain full extracted text and source offsets so Recall can rechunk from SQLite when switching models.

### Management commands

| Command | Behavior |
| --- | --- |
| `recall collection create <name>` | Create a collection with a stable ID and unique name |
| `recall collection list` / `recall collection info <name>` | Show names, sources, document counts and indexing status |
| `recall collection remove <name>` | Remove the collection and its stored data after confirmation. Leave source files untouched |
| `recall add <collection> <path> [--source <name>]` | Register a folder and recursively import supported files, or import an individual file |
| `recall list <collection>` | List document IDs, paths and revisions |
| `recall update <collection> <path> [--source <name>] [--document-id <id>]` | Refresh one tracked document from its source file |
| `recall remove <collection> <document-id>` | Remove the stored document. A file still present in a registered folder will be imported again on sync |
| `recall sync <collection> <path> [--source <name>] [--dry-run] [--prune]` | Scan one folder, report changes and refresh content. Dry runs perform no writes |
| `recall collection reindex <name>` | Rebuild the shared index from stored content |
| `recall collection export <name> -o <archive> [--include-models]` | Export a scoped database and optionally the selected model |
| `recall collection import <archive> [--name <name>]` | Create a collection with a fresh ID and index with the destination profile |
| `recall workspace export -o <archive>` | Snapshot live data, current index, downloaded packages and active selection |
| `recall workspace import <archive>` | Restore into an empty home and preserve all IDs |

Identify folder documents by collection, source ID and normalized relative path. Hash content with SHA-256 and skip unchanged inputs unless extraction or chunking settings changed. A rename creates a new path. Report missing paths and remove them only with `--prune` after a complete successful scan of that source. Never prune an unavailable or partially scanned source. Preserve the previous revision on read or extraction failure. Report added, updated, missing, removed, unchanged and failed counts. Return a nonzero exit status for failures or incomplete indexing.

### Portable archives

Version 1 `.recall` packages are ZIP files with `manifest.json`, `checksums.json` and a self-contained `recall.db`. A fresh schema receives only current rows from the selected scope under the writer lock. Workspace archives add the active LeanCorpus generation and validated model files, including their licenses. Missing or pending indexes are rebuilt in a temporary workspace. Model packages use `models/<id>/<revision>`. The archive excludes machine-specific source locations, original files, tokens, leases and transient state.

Stage imports privately. Validate entry names, SHA-256 checksums, format and database versions, schema, source metadata, model fingerprints and index coverage before publication. Workspace restore uses the original IDs and generation. Collection import remaps colliding IDs, recreates chunks from the stored text with the destination tokenizer, and queues index work with the document transaction. An imported model never changes an existing workspace's selected model. Checksums detect damage. Only import archives from trusted senders.

## Persistence and recovery

Use one SQLite database with WAL enabled and one shared logical LeanCorpus index. SQLite owns the data needed to rebuild the index. LeanCorpus stores one searchable record per chunk with its collection ID, document ID, revision, location, title, heading, text and optional vector. Shared corpus statistics make lexical ranks comparable across collections.

| SQLite records | Key data |
| --- | --- |
| Collections and sources | Stable IDs, collection names, unique logical source names per collection, source types and scan state |
| Documents | Stable ID, source identity, title, content hash, current revision and extracted text with locations |
| Chunks | ID, document revision, ordinal, heading, offsets, page or line range and text |
| Index state | Active generation, embedding fingerprint, chunking version and last committed sequence |
| Pending operations | Sequence, collection, document ID, revision and replace or delete operation |

Serialize management writers with a per-database lock. Keep read transactions short and allow concurrent MCP readers.

1. Commit changed content, chunks and a pending index operation together in SQLite.
2. Apply pending changes in order. Replace all records for the affected document or delete them by stable ID. Batch passage inference for changed chunks when a model is active.
3. Commit the search index, then acknowledge the operations in SQLite. Replaying an operation after a crash must produce the same records without duplicates.
4. Resume pending operations on the next write or explicit reindex. Readers refresh committed index snapshots between requests and verify collection membership and current revisions in SQLite before returning content. Report incomplete indexing to callers while current records are pending.

For a model switch, hold the writer lock and build a separate generation from stored text. Stage any changed chunk boundaries under that generation. Validate coverage, dimensions and fingerprint, then switch the active generation, chunk references and model selection in one SQLite transaction. A failed build leaves the previous generation active. Each query pins one generation and matching inference session. Retire old files only after readers release them. Allow temporary disk space for both generations.

## Retrieval

```sh
recall search engineering "session timeout" --mode keyword
recall search engineering "When will I be logged out?" --mode semantic
recall search engineering "session expiry" --mode hybrid --limit 5 --json
```

| Mode | Algorithm |
| --- | --- |
| `keyword` | BM25 over title, heading and passage text |
| `semantic` | Exact cosine search over normalized Float32 passage vectors |
| `hybrid` | Retrieve both ranked lists and combine them with reciprocal rank fusion |

With no explicit mode, use hybrid when the selected model and vector index are ready. Otherwise use keyword and include the effective mode and reason in the response. An explicit semantic or hybrid request with unavailable embeddings returns an actionable error. No query initiates a download, index build or source scan.

### Embedding profile

Start with [multilingual-e5-small](https://huggingface.co/intfloat/multilingual-e5-small) on CPU. Evaluate an INT8 ONNX export against the original model before selecting the distributed artifact. Store 384-dimensional Float32 embeddings in either case. The initial profile uses a matching tokenizer, a 512-token limit, `query: ` and `passage: ` prefixes, attention-mask-aware mean pooling and L2 normalization. Check the graph outputs to avoid pooling twice. Reuse the local inference session across MCP requests and disable runtime telemetry.

### Ranking and scope

1. Resolve the permitted collection IDs before searching. Apply the same filter to both retrieval paths **before** selecting top candidates. If the index cannot prefilter vectors, use an exact scan of eligible vectors. Global top-k followed by filtering can lose every relevant result for a small collection.
2. Embed the query once for semantic or hybrid retrieval. Start with exact search to establish a quality baseline. Consider approximate search only after measuring latency and recall on representative collections.
3. For hybrid mode, take the top 50 eligible candidates per path, or more if required by the requested limit. For each chunk, sum `1 / (60 + rank)` over lists containing it, with ranks starting at one. Break ties by stable chunk ID.
4. Validate revisions, remove duplicate passages and return up to the requested limit, default 10. Refill candidates if stale records displace valid hits. Calibrate a minimum semantic similarity per model on labeled queries so unrelated nearest neighbors can be rejected. Return an empty list when no eligible result qualifies.

## MCP over stdio

```sh
recall mcp --collection engineering
recall mcp --collection engineering --collection research
recall mcp --all
```

Require either repeated collection names or explicit `--all`. Reject unknown names, missing scope or conflicting flags at startup. Resolve names to stable IDs and snapshot the allowed collections at startup, including for `--all`. Restart to expose newly created collections. This prevents a newly created collection from silently entering an existing session. Reserve stdout for MCP messages and write diagnostics to stderr.

| Read-only tool | Arguments and behavior |
| --- | --- |
| `list_collections` | Return only allowed collections that still exist |
| `list_documents` | Optional collections and pagination. Return scoped IDs and source metadata |
| `search` | Query, optional collections, mode and limit. Return ranked excerpts and references |
| `get_document` | Document ID, offset and length. Read a bounded range of stored extracted text |
| `get_chunk` | Chunk ID and optional neighbor count. Return context within the same document revision |

Omitting the collections argument searches the session scope. A supplied list must be a nonempty subset. Reject attempts to broaden it. Scope all ID lookups, including neighboring chunks, and treat inaccessible IDs like missing IDs. MCP cannot install models or mutate documents.

Example hybrid search response with one PDF passage

```json
{
  "mode": "hybrid",
  "results": [
    {
      "collection": "engineering",
      "documentId": "doc_42",
      "chunkId": "chunk_128",
      "path": "manuals/auth.pdf",
      "page": 12,
      "heading": "Session lifetime",
      "content": "Sessions expire after 30 minutes of inactivity."
    }
  ]
}
```

## Release validation

- Publish .NET 11 NativeAOT builds for each supported platform. Run the published artifacts as a standard user from a read-only installation and an unrelated working directory. Verify native library loading, MCP serialization, PDF extraction and model discovery.
- Test zero, one and multiple bundled packages, explicit defaults, local installs, interrupted downloads, checksum failures, missing active models and upgrades. Compare tokenizer outputs and embeddings with reference examples.
- Run all three modes through CLI and MCP with networking disabled, then with networking available while monitoring DNS and outbound connections. Require zero connection attempts during startup and queries, including missing-model failures.
- Test Markdown, plain text, multilingual PDFs, multi-column pages and image-only PDFs. Verify page citations, incremental sync, repeated sync, failed reads and pruning safeguards.
- Exercise one, several and all collections. Put the nearest 100 vectors outside the allowed scope and verify that the best eligible passage still appears. Test direct ID lookups and collection deletion during a session.
- Interrupt writes between SQLite and LeanCorpus commits and during model replacement. Verify idempotent recovery, cross-process reader refresh, no stale deletions and no comparisons across embedding profiles.
- Benchmark keyword, semantic and hybrid retrieval on exact identifiers, paraphrases, cross-language questions and unrelated queries. Record recall at 10, ranking quality, cold start, warm p95 latency, peak memory, index size and ingestion throughput. Use these results to tune chunking, candidate counts and similarity thresholds.

## First release implementation details

The validated distribution target is Linux x64. The standard archive starts in keyword mode. The optional model archive can declare a default. [Release validation](release-validation.md) records the measurements and supported test environment.

### Storage and synchronization details

- Paths inside registered folders use forward slashes. Individual file sources store only the basename. The logical source defaults to the basename of the supplied file or folder. An explicit name disambiguates identical basenames. Sync requires a local folder path and requires a source name if multiple folders are registered. A nested symbolic link makes the scan incomplete and disables pruning for that source.
- The source text, stored sections and passage boundaries use UTF-16 units with an exclusive end. Citations use one-based inclusive line or page numbers. The preview local PdfPig provider passed NativeAOT checks. The initial version applies overlap inside long blocks and limits heading input to 128 tokens while retaining the original heading for citations.
- A per-home file lock serializes management writes. A preview uses a read-only snapshot and skips all queue work. Readers lease the current generation, reopen its committed searcher per request and validate live chunk IDs and revisions against SQLite. Reindex validates the named collection and rebuilds the shared generation. Collection and model status also report a missing shared index. The next management write rebuilds it from SQLite even when no document has changed. Queries and previews leave it untouched.
- LeanCorpus 4.1 applies queued term deletions to records added in the same commit. Incremental indexing commits deletions first and replacements second while holding the same exclusive generation lease. The pending operations survive both commits until coverage is verified. The final commit publishes background merges before closing a short-lived writer. Search uses lowercase normalization, English stop words and overlapping bigrams for Chinese ideographs.
- Model activation stages document processing versions and changed chunks in connection-local SQLite tables. The replacement generation is built in a new directory. The transaction copies staged chunks and publishes the new pointer, profile and sequence together. A later publication retries retirement of generations still pinned by readers.

### Model package contract

The catalog manifests for [INT8](../catalog/int8-v1.json) and [FP32](../catalog/fp32-v1.json) are complete examples. Both reference the same XLM-R tokenizer. A package uses a flat directory containing manifest.json, the named graph and tokenizer, and a nonempty LICENSE. Use ASCII alphanumeric IDs and revisions with optional internal dots, dashes and underscores. A model key is the ID and revision separated by @. Paths must be simple filenames. Linked assets are rejected. The adapter supports a token output with mean pooling, or a rank-two sentence output with pooling set to pooled. The fingerprint covers normalized settings, digests and adapter version. Local packages must come from a trusted source.

The pinned Linux ONNX Runtime has no 1DS client. Changing it requires repeating network monitoring of long-lived MCP sessions. A short CLI process alone is insufficient. The runtime API still disables telemetry before creating inference sessions.

### Request limits

A query accepts 1–8192 UTF-16 units, with a 512-token budget including special tokens and prefix when embedding. The result limit is 1–1000. MCP list_documents pages contain at most 100 documents. get_document returns up to 32768 UTF-16 units, and get_chunk accepts up to ten neighbors per side. JSON uses camelCase fields. The CLI supports --json on data-returning commands and --yes for confirmed collection removal.
