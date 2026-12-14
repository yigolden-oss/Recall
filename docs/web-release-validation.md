# Web workspace release validation

## Live operation progress

The progress checks use a fresh Linux x64 NativeAOT host with the trimmed WebAssembly app embedded. See [CLI progress validation](release-validation.md#progress-reporting) for terminal behavior and shared callback tests. Use the E5 fixtures, Playwright browsers and local axe-core script described under [Reproduction](#reproduction). Set `RECALL_TEST_MODELS` and `RECALL_TEST_AXE` to their absolute paths before running these commands from the repository root.

```sh
dotnet build
dotnet test
./scripts/publish.sh linux-x64
export RECALL_BIN="$PWD/artifacts/linux-x64/recall"
python3 scripts/package.py
python3 scripts/package.py --model "$RECALL_TEST_MODELS/multilingual-e5-small/int8-v1" --default multilingual-e5-small@int8-v1
python3 scripts/verify.py --browser
python3 scripts/verify.py --full --bundle
python3 tests/integration/browser.py -v Browser.test_model_activation
RECALL_TEST_BROWSER=firefox python3 tests/integration/browser.py -v
RECALL_TEST_BROWSER=firefox python3 tests/integration/accessibility.py -v
```

Both packages from the 2026-12-14 progress run contain the same executable. Repackaging changes the archive checksums.

| File | Bytes | SHA-256 |
| --- | ---: | --- |
| `recall` | 60,906,504 | `b5d49fa178fa956e40de098b6101982099844b18c5a02bd25d12f86a83ee2ae9` |
| `recall-linux-x64.tar.gz` | 41,666,254 | `ef43c93591748d22007c693976c631cad860c8c1ade3db015c9bcbb5552a03c8` |
| `recall-linux-x64-models.tar.gz` | 124,799,152 | `b636c75a8ce2b70057cdd931981e510216ae4e00f27094a7cac0d489a7dbe3a3` |

The [host checks](../tests/integration/web.py) held indexing open after accepting a 130-file import. Two clients observed the same job and a third disconnected. The first stream delivered a running snapshot before the lock was released and a fresh elapsed time after ten seconds of silence. The slow reader and a late subscriber received the same final JSON object as the status route. Other cases covered a full byte count before digest rejection, a saved revision after failed indexing, access guards, history eviction at 64 jobs and shutdown while the writer was blocked. The stream closed before the accepted write finished draining.

The [browser checks](../tests/integration/browser.py) counted one write, no status polling on a healthy stream and one completion refresh. They exercised unavailable, malformed, truncated, mismatched and silent streams, status recovery, bounded retries, polling, expired history and manual reconnect. Reconnect observed the original ID without replaying the request. Local elapsed time advanced during a stalled phase and stopped at completion. Preview and pre-acceptance checks displayed local timers without a job. The [accessibility suite](../tests/integration/accessibility.py) included a running progress bar at 1280 and 320 CSS pixels.

The standard package run with Chromium passed 65 checks. Three model-dependent cases skipped by this configuration passed with local fixtures in the full run or the separate Chromium activation test. The full run with the INT8-default bundle passed 52 checks, including upgrades, offline hybrid search and network tracing. The Linux host skipped the Windows-only ACL check in both runs. The trace found no connection or send attempts in 20 CLI and MCP process trees. The web offline tests also passed with the download directed only to a local proxy.

Firefox passed all 21 browser tests. Chromium also opened the bundled archive in hybrid mode. Both browsers passed all three axe-core suites, including the narrow progress panel. The SDK reported that the optional `wasm-tools` native runtime optimization was absent. Browser assembly trimming was enabled.

## Original web workspace release

Validated on 2026-12-14 with the product build from `0adfb12`. The [implementation record](web-implemention-record.md) tracks the 12 steps and the earlier [CLI release](release-validation.md) records the original baseline.

[Desktop reader](images/web-documents.png) · [Hybrid search in dark mode](images/web-search.png) · [Phone citation](images/web-mobile.png)

These screenshots show the published INT8 bundle with disposable sample files. They contain no personal documents or launch credentials.

## Distribution

The tests ran as a standard user on Ubuntu 26.04 x64 with an AMD EPYC-Milan processor and 16 GiB of RAM. Both archives include the Linux x64 NativeAOT executable, four shared libraries, the complete locally hosted Blazor WebAssembly app and third-party notices. The optional archive selects `multilingual-e5-small@int8-v1` on first use. Existing databases retain their own model selection.

| File | Bytes | SHA-256 |
| --- | ---: | --- |
| `recall` | 37,009,928 | `8e33c0cb28e142c13d2db6397e922d83b9c5932346760ae3b97a88c56307dbe5` |
| `recall-linux-x64.tar.gz` | 41,461,730 | `5cfa25fd09e7f3fb815768025df02d6a5d0a48b881a3e43e00fef20403f179d2` |
| `recall-linux-x64-models.tar.gz` | 124,606,117 | `35a8a35256ec8cbd7be5655b6c401c7c544304c919265ca68e0bc4231e187c6b` |

Checksums identify these local builds. Repackaging changes archive timestamps. The package script writes a fresh SHA-256 sidecar alongside each archive.

## Reproduction

Use the pinned .NET 11.0.100 SDK with the NativeAOT prerequisites, Python 3.11+ with tarfile's data filter, strace and Playwright with its browser dependencies. Validation used Python Playwright 1.66.0. From the repository root, set `RECALL_TEST_MODELS` to the absolute directory containing both complete `multilingual-e5-small/{int8-v1,fp32-v1}` packages. The [earlier release notes](release-validation.md#reproduction) include optional fixture preparation commands.

```sh
dotnet restore
dotnet format --no-restore --verify-no-changes
dotnet build -c Release
dotnet test -c Release --no-build
scripts/publish.sh linux-x64
python3 scripts/package.py
python3 scripts/package.py \
  --model "$RECALL_TEST_MODELS/multilingual-e5-small/int8-v1" \
  --default multilingual-e5-small@int8-v1
python3 -m venv /tmp/recall-browser-tests
. /tmp/recall-browser-tests/bin/activate
python3 -m pip install playwright==1.66.0
python3 -m playwright install chromium firefox
export DOTNET_PROCESSOR_COUNT=3
python3 scripts/verify.py --benchmark --bundle --browser
RECALL_TEST_BROWSER=firefox python3 scripts/verify.py --full --bundle --browser
```

The optional [accessibility suite](../tests/integration/accessibility.py) takes a local copy of `axe.min.js` from the `axe-core` 4.14.1 package. The test driver injects it into disposable pages. It is excluded from published assets. With the same Python environment, set `RECALL_TEST_AXE` to the absolute script path and run the following commands against the published host.

```sh
export RECALL_BIN="$PWD/artifacts/linux-x64/recall"
python3 tests/integration/accessibility.py -v
RECALL_TEST_BROWSER=firefox python3 tests/integration/accessibility.py -v
```

The build and dependency installation can require network access. Application checks use local packages, disposable workspaces and read-only extracted installations. The network test directs an explicit model download to a refusing loopback proxy.

## Acceptance evidence

Chromium and Firefox each passed **44 process and browser tests** across both archives. Each run included the bundled startup, hosting and hybrid profile checks, plus the complete standard-package suite. The verifier also checked bundled model selection and offline search directly. Earlier interrupted validation attempts ended with SIGTERM from outside the tests. Both monitored reruns finished with exit code 0.

- **Runtime and packaging.** The formatting check passed. The Release build produced zero warnings and errors, and all 16 .NET tests passed with both model fixtures. Publishing used .NET 11.0.0, Fluent components and Icons 4.14.5, a trimmed browser and an independently compiled native host. Publishing produced no linker or AOT warnings. The SDK reported the optional `wasm-tools` native runtime optimization was absent. Browser assembly trimming was enabled. See [step 01](web-implemention-record.md#2026-12-14--step-01--done) for the interop metadata and import map requirements.
- **Startup and isolation.** [Host checks](../tests/integration/web.py) run the executable from an unrelated directory. The native profile used an empty user home, only the extracted package on PATH and a nonexistent .NET root. A separate file and socket trace showed no managed runtime loading or child program launch by the serving process. The build machine itself has an SDK. The independent container check below excluded it. The server bound only to IPv4 and IPv6 loopback. Missing assets, port conflicts, Ctrl+C, simultaneous starts, token rotation and independent CLI use were exercised.
- **Offline reading and retrieval.** A fresh workspace imported two files through HTTP. After disconnecting the folder, CLI JSON, a separate stdio MCP session and REST returned matching citations. The stored UTF-16 range and the browser highlight matched. Reloading the deep link succeeded. Tests cover other-collection IDs, HTML-like text, PDF diagnostics, Unicode boundaries, a 35,000-character document, a short replacement, missing indexes and a semantic paraphrase with no words shared with the passage. A supplemental reader check distinguished two files named `Authentication.md` by their parent folders and recovered the page 1 and page 3 text of a PDF after the originals were disconnected.
- **Sync and persistence.** The registered-folder preview matched CLI dry run. Rejected writes and reads left file sizes, modification times and deliberately pending work intact. A changed source and an added third file persisted after sync. An unchanged repeat, a rename, a new removal after confirmation, a skipped symlink, a failed read and a healthy sibling were checked. A stale prune plan returned 409. Removing a stored document preserved the original.
- **Writes and recovery.** Tests held a writer lock, paused indexing during a 130-file import, expired an operation by exceeding 64 jobs, and sent SIGINT during a 170-file import. The next launch saw the completed import. Dropping a status response, navigating away and reconnecting produced exactly one write. The browser recovered after CLI removal, collection recreation and offline index rebuilding. A delayed search could not replace results in another collection.
- **Access.** The route matrix exercises absent, invalid and valid credentials, foreign origins, cross-site metadata, forged hosts and native requests without Origin. Query strings cannot grant API access. Tests check the launch link is removed from the address, credentials go only to `/api/access` and authenticated writes, storage can be disabled, forgetting signs out other tabs and an already open tab loses management rights after rotation. A failed bind leaves the existing token intact.
- **Models and networking.** Both local packages were tested. A deliberately failed publication kept the old model and returned the same semantic hit. Removing inactive packages and restoring a missing active model were checked. [Linux tracing](../tests/integration/offline.py) covers normal and disconnected runs. The CLI and MCP suite checked 17 process trees. The web test injects `ENETDOWN` into outgoing connections while leaving local clients able to reach the listener. No outgoing connections or addressed datagrams were observed during normal serving, preview, local installation, activation, reindexing or queries. The authorized download reached only the local proxy, requesting the pinned host without the workspace credential. No live external download was performed.
- **Interaction and accessibility.** [Playwright checks](../tests/integration/browser.py) cover Enter and Escape, visible focus, Cancel as the safe default, Back, cross-tab sign-out, JSON and neighbor expansion, touch-width navigation, forced colors and reduced motion. The Chromium run also checked clipboard contents, the accessibility tree's polite live status and reflow at 640 × 400 with scale factor 2. Layouts were inspected down to 320 CSS px and across 959/960 px. Twenty Firefox menu placements fit on screen, including a 640 × 345 landscape viewport. The [supplemental axe-core 4.14.1 audit](../tests/integration/accessibility.py) checked 48 views for horizontal overflow and accessibility violations. There were no violations or horizontal overflow in either browser. Coverage includes first use, read-only access, both themes, search, sync, collection, models, access and collection menus, three dialogs, document list, reader and overflow controls. Accessibility-tree inspection and emulation do not replace testing with a human screen reader user or a physical phone.

### Independent offline run

To isolate the runtime, a separate Docker check ran the Chromium, CLI, MCP and server processes together under UID 1000 with `--network=none --read-only --cap-drop=ALL`. The only interface was loopback. The isolated filesystem contained the read-only extracted distribution, Python, the Playwright browser and libraries, system libraries, fonts and disposable test fixtures. It had no .NET installation. The workspace was on a temporary writable filesystem. All 14 standard-package browser tests and the bundled hybrid profile passed. Running Recall directly on the host requires no container.

The validated release target is Linux x64. Tests used headless Chromium and Firefox. Other operating systems and architectures, Safari, physical touch devices and manual screen-reader workflows have not been verified. The server requires private Unix file permissions.

## Browser measurements and findings

In a fresh Chromium 160.0.8195.19 profile, both archives transferred **612 entry bytes and 3,083,792 asset bytes**. Firefox 162.0 transferred **612 entry bytes and 3,098,475 asset bytes** on both. These are encoded response bodies from the Navigation Timing and Resource Timing APIs during the first search-page load, excluding API data and headers. The client uses Brotli when supported at equal preference, respects gzip weighting and caches fingerprinted assets immutably. Model weights remain on the server.

A development workspace with 1,000 matching documents took 2.82 seconds to show the first results and 1.68 seconds to return from a citation. With 25 results rendered per page, the same actions took 0.83 seconds and 0.17 seconds. These are single Playwright runs against the Release development host, useful for comparing rendering approaches. The archive tests also checked page navigation, ranking and Back with 160 results.

Three fresh Chromium runs on the final standard archive measured a median **384 ms** from pressing Enter to seeing the first page of a 1,000-hit keyword search, **177 ms** to open a highlighted citation and **135 ms** to return to results. Each run imported 1,000 short text files containing a shared term, set the limit to 1,000 and verified that the first page rendered 25 results. These times include local requests and rendering with the application already open.

The first read-only check exposed SQLite WAL sidecars being created on first read. A startup connection now initializes them without holding the writer lock. Firefox initially sent a null Origin on POST under the entry page's no-referrer policy. The API client now sends only the local origin as the referrer on non-GET requests and still rejects redirects. The native host continues to reject null and foreign origins. Removing the last collection exposed a final render with a cleared selection, so keyed pages now retain their collection until disposal.

A final offline check found that a rejected “Remember on this browser” setting still appeared checked. It now reports storage failures next to the checkbox and reflects the saved state. Fenced Markdown examples retain embedded shorter markers and list items use native list semantics. The blocked-download test checks for local installation guidance without exposing proxy details.

## Retrieval benchmark

The [benchmark](../tests/benchmark/run.py) indexed 24 short documents, disconnected the folder and checked CLI and MCP agreement on the initial query. The 12 relevant queries cover four identifiers, four paraphrases and four cross-language questions. “Found” counts queries where the expected document appeared anywhere in the results. Mean reciprocal rank (MRR) gives a miss zero credit. “Empty” counts correct empty answers to four unrelated queries.

| Profile | Mode | Found | MRR | Empty | Cold CLI ms | Warm MCP p95 ms | Peak KiB |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| No model | Keyword | 8/12 | 0.625 | 4/4 | 35 | 4.69 | 66,980 |
| INT8 | Semantic | 10/12 | 0.833 | 3/4 | 1,604 | 12.41 | 574,468 |
| INT8 | Hybrid | 11/12 | 0.917 | 3/4 | 1,513 | 14.20 | 574,468 |
| FP32 | Semantic | 9/12 | 0.750 | 4/4 | 2,963 | 13.16 | 1,199,668 |
| FP32 | Hybrid | 11/12 | 0.917 | 4/4 | 2,846 | 17.54 | 1,199,668 |

Cold time includes one CLI process start. The MCP percentile uses 80 calls per mode after warmup. Peak memory is the high-water mark of child processes so far within the profile. Indexing measured 240.84 documents/s with no model (25,469 index bytes), 13.86 with INT8 (62,548 bytes) and 7.27 with FP32 (62,568 bytes). These timings describe this small fixture on one machine with `DOTNET_PROCESSOR_COUNT=3`. Browser rendering is measured separately above.

Both hybrid runs missed the Japanese meeting-room query. INT8 also returned an unrelated passage for “volcanic eruptions”. The samples measure regression risk and illustrate why Recall shows the actual stored evidence for inspection.
