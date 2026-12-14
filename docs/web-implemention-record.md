# Recall Web UI implementation plan and record

**Next step** — All 12 steps verified on Linux x64. Append a new entry when the host, browser, contracts or package changes.

The [web design](web-design.md) extends the [requirements](requirements.md) beyond the initial CLI release. Keep the [CLI](../README.md), stdio MCP server and browser on the same local workspace. The first usable milestone lets a visitor inspect and search stored revisions with the source folder offline. Management follows once access controls and write coordination are tested.

## How to maintain this record

- Start a step when its dependencies are done. Use **Planned**, **In progress**, **Blocked** or **Done**. Keep step IDs stable.
- At each stopping point, update the table and **Next step**, then append a dated entry under [Implementation history](#implementation-history). Keep earlier entries when reopening a step.
- Mark a step **Done** only after its check passes and the entry records evidence. For failed or skipped checks, record what remains and how to resume. Link changes in intended behavior to the corresponding design update.
- Use isolated Recall homes and disposable source fixtures. Redact tokens, launch links and private document content from evidence.

| Step | Deliverable | Depends on | Status |
| --- | --- | --- | --- |
| 01 | Published host and browser compatibility | — | Done |
| 02 | Serve lifecycle and workspace credentials | 01 | Done |
| 03 | API access controls and browser sign-in | 02 | Done |
| 04 | Workspace navigation and collection reads | 03 | Done |
| 05 | Stored document browser | 04 | Done |
| 06 | Offline search and citations | 05 | Done |
| 07 | Write coordination and operation tracking | 03 | Done |
| 08 | Collection management and MCP configuration | 04, 07 | Done |
| 09 | Document and folder management | 05, 08 | Done |
| 10 | Sync preview and confirmed application | 09 | Done |
| 11 | Models and search availability | 06, 08 | Done |
| 12 | Distribution and acceptance evidence | 10, 11 | Done |

## Milestone 1 — Browse and search offline

### 01 — Publish the host and browser together

- Add standalone Blazor WebAssembly in `src/Recall.Web` and shared DTOs in `src/Recall.Web.Contracts` to `Recall.slnx`. Keep storage, inference and filesystem dependencies out of the browser. Use generated JSON metadata for all payloads, including errors and nested collections.
- In `src/Recall`, try a loopback-only test endpoint with `CreateSlimBuilder`, explicit Minimal API routes and generated request delegates. Exercise it with a typed client. Publish the trimmed Release SPA first and stage its full web root under `web/` beside the independently published NativeAOT executable.
- Exercise a typed grid, explicit icons and a statically referenced dialog with local Fluent assets and layout providers. Pin compatible component and Icons versions after the publish check.

**Check** — Use the pinned SDK and start with Linux x64, the [validated CLI target](release-validation.md). Load the published page offline, exercise the controls and round-trip JSON with reflection disabled. Record versions, analyzer and linker findings, any narrow preservation rules and baseline transfer and executable sizes.

### 02 — Start and stop a local workspace

- Implement `recall serve` on localhost port 5278 with `--port` and `--rotate-token`. Initialize workspace state before accepting requests. Print the launch URL only after binding succeeds. Explain port conflicts and missing assets. Leave browser launch to the user.
- Atomically create and reuse a random 256-bit URL-safe token in a user-only file under the resolved Recall home. Fail closed on unsafe permissions. Exclude credentials, query strings and authorization headers from logs and diagnostics.
- Serve packaged assets from a fixed root under `AppContext.BaseDirectory`. Set WASM MIME and compression headers, cache only fingerprinted assets immutably and restrict shell fallback to known navigation routes. Apply no-store and no-referrer to the entry page. Test a local-only content security policy that prevents framing.

**Check** — Start from another directory with a read-only installation. Test simultaneous startup, separate homes, rotation, unsafe permissions, occupied ports and Ctrl+C. Verify deep links, traversal rejection and missing asset/API errors. Remove the web root and verify other CLI commands still work.

### 03 — Enforce access at the HTTP boundary

- Follow the [REST contract](web-design.md#rest-contract) for every subsequent route. Validate Host, port, Origin and cross-site request metadata. Keep CORS disabled. Require bearer authorization by default, compare in constant time before reading write bodies or resolving paths, and explicitly allow audited anonymous reads. Bound requests and return structured, no-store errors.
- Strip the launch token from history before Blazor starts. Validate it through `GET /api/access`. Return effective access and a nonsecret workspace ID. Send credentials only to same-origin endpoints that need them. Never authorize API calls from query strings.
- Default to memory. Support opt-in workspace-specific storage, revalidation, launch-token precedence and cross-tab forgetting. Revert to read-only on rejection without retrying writes.

**Check** — Build a reusable route test matrix for missing, invalid and valid credentials, foreign origins, forged hosts and native clients without Origin. Verify 400/401/403/404/409 mappings as routes land. Test history, redaction, disabled storage, port changes and rotation. Compare workspace state before and after anonymous reads and rejected writes, including pending work, timestamps and indexes.

### 04 — Navigate collections

- List collections and load counts, sources, pending work and index health by stable ID per request. Avoid the startup snapshot used by MCP sessions. Show actual readiness in the footer.
- Build the Fluent shell with a searchable picker, access menu, theme settings, active route indicators and global Models navigation. Restore the last valid collection or first by name. Show empty and read-only guidance. Keep paths, queries and credentials out of navigation URLs.
- Preserve list and search state in memory on Back. Discard stale responses on collection changes. Apply the [layout and accessibility rules](web-design.md#workspace) to each new page.

**Check** — Create, remove and recreate collections via CLI while connected. Test empty state, stale IDs, rapid switching, keyboard navigation and responsive detail routes on either side of 960 px.

### 05 — Read stored revisions

- Filter by path before server pagination, defaulting to 50 rows. Distinguish duplicate filenames and refresh from storage. Show source and revision metadata, expandable technical details and range-loaded plain text, including extracted PDF text.
- Scope every document and chunk lookup to its collection. Detect revision changes between ranges and offer reload. Treat filenames, text and diagnostics as untrusted.

**Check** — With sources disconnected, test matches beyond page one, cross-collection IDs, long Unicode text, embedded markup and a concurrent CLI update. Verify no external fetches or mixed revisions.

### 06 — Search and inspect citations

- Reuse local retrieval. Omit mode for Auto, default to 10 hits and validate 1–1000. Show effective mode, fallback reason and explicit Keyword, Semantic or Hybrid errors. Keep valid partial results with recovery links.
- Show rank, path, revision, heading and page or line references. Support neighbors, exact range highlighting, Copy citation and View JSON. Offer rerun for stale hits.

**Check** — Compare browser, CLI JSON and MCP citations offline with sources absent. Include a semantic hit without shared words, no matches, missing models, incomplete indexes, stale hits and collection isolation.

## Milestone 2 — Manage the shared workspace

### 07 — Coordinate writes and track long operations

- Extract reusable application services from CLI handlers. Acquire `Workspace.LockWriter()` per write across CLI and HTTP. Reject conflicting submissions and drain active writes on shutdown.
- Return 202 and a status URL for long writes. Keep bounded, expiring in-memory records with opaque IDs and sanitized results. Show target, phase, elapsed time and available counts across pages. On reconnect check status, refreshing actual state if the record expired. Never replay automatically.

**Check** — Exercise concurrent CLI and HTTP writes, duplicate clicks, disconnect during a write, expiry, restart and Ctrl+C. Verify lock release, consistent stored state and no duplicate effects.

### 08 — Manage collections and configure MCP

- Wire creation and first import guidance, collection details, shared reindex from stored text and typed-name deletion. Explain global impact and source preservation.
- Generate copyable stdio configuration with executable, workspace, repeated `--collection` or explicit `--all` at startup. Keep process launch with the MCP client.

**Check** — Test duplicate names, cancellation, wrong confirmation, deletion and missing-index recovery offline. Launch a separate MCP process with copied settings and verify scope.

### 09 — Import, update and remove documents

- Accept absolute server paths for individual files and recursive folders. Explain supported Markdown, text and PDF formats. Report counts, path errors and OCR diagnostics.
- Update from the tracked file, preserving stored content on failure. Confirm stored-only removal, explain possible reimport and select the nearest remaining row.

**Check** — Import two files, repeat an unchanged update, change one file and simulate a failed read. Verify revisions, removal and source preservation across restart using CLI and browser.

### 10 — Review and apply folder sync

- Extend the shared ingestion planner beyond `Changes` totals with per-source and per-path decisions. Bound concurrent anonymous previews to registered folders. Leave no persistent plan, staging data or index changes.
- Default pruning off. Refresh the digest and preview when toggled. Show renames as added and missing. Block pruning for failed or skipped-symlink sources while allowing healthy sources to sync.
- Confirm proposed removals. Revalidate under the writer lock and return 409 for a stale plan before applying changes. Report actual counts, diagnostics and indexing status.

**Check** — Compare preview with CLI dry run and verify unchanged storage. Edit one file, add a third and sync twice. Test missing files with and without pruning, partial failure, a changed removal set and reimport after removal.

### 11 — Manage local models

- Show global package details, fingerprints, dimensions, validation, compatibility and readiness. Separate local installation from confirmed catalog download, the only permitted internet operation. Never forward workspace credentials.
- Explain two-generation space needs and global rebuild before activation. Keep the prior selection until success. Allow removal only for inactive user packages.

**Check** — Test installation without activation, failed and successful switches, removal restrictions, missing active model, keyword fallback and explicit semantic failure. Monitor network activity with download denied and confirmed.

## Milestone 3 — Validate the release

### 12 — Package and run acceptance checks

Extend `scripts/publish.sh`, `scripts/package.py` and `scripts/verify.py` for both standard and model-bundled archives. Include local assets and notices. Document startup, anonymous data exposure, token handling and recovery in the README.

**Check** — Rerun CLI and MCP regressions and all [web acceptance checks](web-design.md#acceptance-checks) against published archives. Record commands, fixtures, platform, browser, checksums, compressed first-load and CLI sizes, failures and untested combinations in [release validation](release-validation.md). Link the evidence from the step entry.

| Design check | Steps | Evidence to collect |
| --- | --- | --- |
| 1 | 01–03 | Fresh offline profile, standard account without .NET, Fluent controls, deep links and outbound traffic |
| 2 | 04–06, 09 | Stored range and citation agreement across clients, second collection isolated |
| 3 | 10 | Before and after state, repeat sync, failed source and stale prune conflict |
| 4 | 07–09 | Restart persistence, writer contention, stale selection and index recovery |
| 5 | 02–03, 07–11 | Complete route matrix, rejected-write state comparisons and token lifecycle |
| 6 | 06, 08, 11 | Model transitions, fallback and network traces |
| 7 | 04–11 | Keyboard, Cancel focus, focus return, live announcements, narrow screens, 200% zoom, themes, forced colors, reduced motion and large datasets |

## Implementation history

Copy the template below for each session. Append entries in chronological order.

```markdown
### YYYY-MM-DD — Step NN — Status

- Changes made and affected files or commit
- Decisions and design links
- Checks run, environment, results and evidence
- Remaining issues, skipped checks or blockers
- Next action
```

### 2026-12-14 — Step 01 — Done

Published with .NET 11.0.100, Fluent components and Icons 4.14.5, browser trimming and Linux x64 NativeAOT. Chromium 160 opened a local page, fetched access JSON, rendered a typed grid and icon, and opened and closed a dialog. Resource bodies totaled 3,696,786 compressed bytes excluding the entry page. The executable was 34,922,664 bytes.

The initial grid used AsQueryable and triggered IL3050. A typed ItemsProvider avoided dynamic queries. Route discovery lost a component constructor after trimming, so the shell uses direct component references. JS interop needed generated metadata for ordinary arguments. InteropJson adds it to the pinned runtime's protected options before startup. Retest this accessor when upgrading .NET. Reflection defaults and AOT analyzers remain enabled as configured by the repository. The published import map needs its own CSP hash to resolve runtime modules.

### 2026-12-14 — Step 02 — Done

Added serve, packaged asset lookup and workspace credentials. The three Hosting tests in tests/integration/web.py passed on the native publish from an unrelated directory. They exercise simultaneous startup, separate workspaces, rotation, unsafe permissions, occupied ports, deep links, headers, missing web assets, CLI independence and graceful SIGINT. Linux x64 is the target. Serve fails closed on Windows pending a private file ACL implementation. Repeat from a read-only archive in 12.

### 2026-12-14 — Step 03 — Done

Added launch bootstrap, workspace-scoped optional storage, cross-tab sign-out, default authorization, origin checks and structured errors. The Hosting tests and Chromium Browser.test_access passed. Opening a second tab with no remembered token stayed read only. Opting in, reopening, forgetting and loading with storage blocked behaved as expected. Write-specific rejection tests follow in 07–11.

### 2026-12-14 — Steps 04 and 05 — Done

Connected the responsive workspace to live collection and stored-range APIs. Reads.test_knowledge and Browser.test_documents passed on Linux x64 with a Release host and trimmed SPA. Tested 53 documents, a 35,000-character file, URL and history behavior, 390 px layout, picker filtering, theme and focus restoration. HTML-like input stayed inert. The short replacement test initially returned an offset error. SQLite now checks the expected revision in the same read before slicing. The reader offers reload on conflict. Markdown headings and lists have a reading view with a plain-text toggle.

### 2026-12-14 — Step 06 — Done

Search passes the stored UTF-16 range through to the reader. With the file deleted, Reads.test_knowledge compared the entire API search response with CLI JSON and a live stdio MCP session. Cross-collection documents and chunks returned 404. Browser.test_search verified neighbors, JSON, exact highlight, Back, no matches, explicit semantic failure and a stale passage. Exercise actual models and index recovery again in 11 and 12.

### 2026-12-14 — Step 07 — Done

The operation coordinator takes the workspace writer lease before validation and retains it through indexing. It reports status by opaque ID for up to 30 minutes and keeps at most 64 records. Kestrel handles shutdown signals so the default CLI timeout does not cut off writes. Writes.test_writer_and_shutdown passed with a 170-file import, competing lock, conflicting write, SIGINT, restart, expired ID and successful query. Browser.test_reconnect dropped a status request, navigated across pages, reconnected and counted exactly one POST.

### 2026-12-14 — Steps 08 and 09 — Done

Writes.test_management and Browser.test_writes passed with the Release host and trimmed browser. Created two collections, imported and updated text, checked unchanged and failed reads, verified revision conflicts and checked removal against the original file. The browser confirmed Cancel focus, Escape restoration and exact-name confirmation. Parsed the generated MCP configuration, launched its executable and arguments over stdio, checked both collection names and selected all-at-startup mode. Removed a false stale-collection warning after deliberate deletion. The reconnect test also verified a two-file folder import.

### 2026-12-14 — Step 10 — Done

The CLI scanner now optionally reports per-path decisions. Anonymous preview uses a read-only snapshot under a shared lock. The server compares a fresh digest under the writer lock and limits final pruning to approved document IDs even if the filesystem changes during application.

Synchronization.test_preview_apply passed with identical workspace file times and sizes before and after preview, CLI dry-run parity, repeat sync, rename, changed removal set, a skipped symlink, a failed read and a healthy sibling folder. Browser.test_sync verified read-only preview, Cancel focus, 409 recovery, explicit confirmation of two paths, actual removal counts, the revised passage and an empty follow-up preview.

### 2026-12-14 — Step 11 — Done

Added global package management, a local catalog, confirmation for downloads and activation, and missing-model recovery. The web handlers use the same pinned download catalog and installation, activation and removal paths as the CLI. ModelRoutes and Browser.test_model_activation passed with local INT8 and FP32 fixtures. Activation and reindexing used stored text after deleting the source. The semantic paraphrase opened the exact stored range and matched CLI and MCP. Verified missing-package fallback, explicit failure, active removal refusal, switching, inactive removal and cancelling a download without installing anything. Network tracing follows in 12.

### 2026-12-14 — Step 12 — In progress

Packaged the trimmed browser, local Fluent assets and notices alongside the native host. The first read-only archive passed the CLI, MCP, recovery, API and Chromium checks without the optional model fixtures. The strengthened access matrix exposed WAL files created at first read. Startup now initializes them and leaves a connection open without a transaction or writer lease. Tests verify unchanged file sizes, modification times, pending work and index contents across anonymous reads and rejected writes. A port conflict no longer rotates credentials and a second server observes rotation in the same workspace.

Chromium checks cover narrow layouts and reconnecting during a write. The Linux host trace found no outgoing connections during offline reads, preview, installation from disk, activation and reindexing. A confirmed download reached a refusing local proxy without the workspace token. Retest both archives with the real fixtures and record final sizes and checksums.

### 2026-12-14 — Step 12 — Done

- **Changes.** Finished packaging and operational guidance in `0d5419b` and `a91b027`. Refined small screens, recovery, progress, paging and cross-browser behavior in `9ebddaa`, `a270a34`, `c1a3191` and `bd0b219`. Tightened network checks in `05e8c45` and fixed nested code examples, blocked storage and download feedback in `0adfb12`. Added the repeatable accessibility audit in `beb4b2c`.
- **Decisions.** The [workspace design](web-design.md#workspace) records where native controls complement Fluent. Paging renders 25 hits at once while preserving all requested results, their ranking and expanded context. Browser back navigation restores the selected page and position.
- **Verification.** The [web release validation](web-release-validation.md) records exact commands, checksums, transfer sizes, benchmark results and screenshots. Formatting passed, the Release build was clean and all 16 .NET tests passed. Both the Chromium and Firefox runs passed 44 tests against the Linux x64 archives. A separate non-root run with no installed .NET runtime and loopback as the only network interface covered all 14 Chromium workflows plus the bundled hybrid profile. The final accessibility audit found no violations in 48 views per browser.
- **Limits.** The download test used a refusing local proxy and the successful installs used local fixtures. Other platforms, physical phones and manual screen-reader use remain unverified.
- **Follow-up.** Repeat the published checks after any SDK or Fluent upgrade, especially the interop metadata, trimming, asset import map and origin behavior. Keep both archive profiles in the release checks.
