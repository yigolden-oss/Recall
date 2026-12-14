# Progress reporting for the CLI and web workspace

Implementation plan for the next agent. The CLI should show activity through the last index commit, leave a clean result for agents and scripts, and keep diagnostics readable. The web workspace should receive live snapshots of accepted operations over Server-Sent Events (SSE). Use the same application callbacks for both interfaces.

## 1. Define the output contract first

Add a recursive `--progress auto|always|never` option in [Program.cs](../src/Recall/Program.cs). Use this precedence, from top to bottom.

| Condition | Behavior |
|---|---|
| `mcp`, `serve`, help or parse errors | No CLI progress. Preserve protocol, startup and error output. |
| `--json` or `--progress never` | Disable progress even with `--progress always` and even in a pseudo-terminal. |
| `--progress always` | Request interactive rendering only when stdin, stdout and stderr are terminals. May override CI suppression. |
| `auto` (default) | Require all three streams to be terminals, an interactive environment and no CI indication. Suppress on uncertain detection. |

**Use stdout for interactive progress.** Clear it before writing the normal result. Keep stderr for genuine diagnostics and existing prompts. Some hosts treat any stderr output as failure. Never redirect progress to stderr when stdout is unavailable. Preserve existing stdout schemas, result counts, exit codes and confirmation behavior. Do not add progress fields to CLI JSON or invent results for normally silent commands.

The conservative choice for `always` resolves a conflict with the earlier idea of forced log output. It cannot override JSON or redirection. Document this in help. Defer machine-readable progress events and redirected progress logs. Agents with a pseudo-terminal should use `--json` where supported or `--progress never`. Do not rely on detection alone to identify an agent.

## 2. Introduce shared progress reports

Add a small immutable value in `Recall.Core`, for example

```csharp
public enum ProgressUnit { None, Files, Documents, Chunks, Bytes }

public readonly record struct OperationProgress(
    string Phase, long? Processed = null, long? Total = null,
    ProgressUnit Unit = ProgressUnit.None);
```

Use an optional synchronous `Action<OperationProgress>?` per invocation. Adapt the existing [ingestion](../src/Recall.Core/Documents.cs) and [indexing](../src/Recall.Core/Indexing.cs) callbacks and update all callers, including [WriteContext](../src/Recall/Web/Operations.cs). Preserve the separate change summary, diagnostics, sync decisions and completion data. Keep terminal, HTTP and browser dependencies out of Core.

- Emit a phase before entering expensive work, including the first file or model load. Reset counters and units on phase changes. Count completed work within the current phase. Use null for unknown totals. Never walk a tree twice just to calculate a percentage.
- Report meaningful increments with 64-bit counters. Avoid per-token callbacks, formatting and allocations in hot loops. Let adapters throttle presentation. Always deliver phase boundaries and final counts.
- Keep callbacks cheap and independent of consumer speed. Never block the writer on terminal output, HTTP or a slow subscriber. A display failure must not fail the job.
- Use stable, short phase descriptions. Avoid raw paths, URLs, tokens and control characters in progress text. Leave detailed diagnostics on their existing paths.

### Coverage checklist

| Entry point | Where to instrument and what to show |
|---|---|
| `add`, `update`, `sync`, `sync --dry-run` | [Documents.cs](../src/Recall/Documents.cs) and Core ingestion. Show scanning, reading or extracting a single large file, processed files, and reconciliation or pruning when applicable. Count added, updated, unchanged and failed files once. Dry runs still hash, extract and chunk changed files. Never drain or write on a dry run. |
| `remove`, `collection remove`, all writes | Show deletion and subsequent index work. Include pending work from earlier writes and automatic recovery of a missing generation, even after a small command such as `collection create`. |
| `collection reindex`, `model use` | Show shared scope across **all collections**. Report activation validation and rechunking separately from rebuilding, embedding, finalizing and publishing. Keep incremental drain counts tied to committed batches. Rebuild enumeration reaching its total can precede [index commit](../src/Recall.Search/Corpus.cs). Show a finalizing phase during that gap. |
| `model download`, `model install` | Replace the unconditional stderr URL in [Download.cs](../src/Recall/Download.cs). Count bytes across graph and tokenizer using catalog sizes when reliable. Instrument local copies and verification, inference check and installation in [Installation.cs](../src/Recall.Embeddings/Installation.cs). Wire [web model actions](../src/Recall/Web/ModelApi.cs) too. Preserve streaming, digest checks, staging, cleanup and atomic publication. |
| `workspace` and `collection` import/export | Cover the separate [archive runner](../src/Recall/Archives.cs), [ArchiveService](../src/Recall/Transfer/ArchiveService.cs) and [ArchiveFile](../src/Recall/Transfer/ArchiveFile.cs). Report snapshot, validation, packing or extraction, model and index checks, restore and local indexing. Count bytes inside existing copy loops using consistent uncompressed units. Include temporary workspace export rebuilds. |
| `search`, model inspection, listing and other slow reads | Give slow setup a descriptive phase, such as loading a model or searching. Provide generic elapsed activity for other slow commands. Stop rendering before normal output starts, including multi-line lists. |

## 3. Implement the CLI lifetime and renderer

Add command-scoped mode resolution, progress state and a terminal renderer under `src/Recall/Progress/`. Use the BCL and injectable clock, terminal capabilities and output writer so tests can advance time deterministically.

1. Start the scope before workspace and model setup. Route the common `Run` path and separate archive path through it. Keep a disabled path with no timer. Never install a global console redirect.
2. In [Program.Run](../src/Recall/Program.cs), separate executing a write from printing its result. Capture immutable result data or a deferred printer. Audit document summaries, collection creation, model installation and activation, archives and JSON. Avoid buffering large read outputs. Preserve the current writer lease and drain behavior even for partial imports returning nonzero.
3. Complete `Indexing.Drain()` and the pending-count check before emitting a final success. On failure, preserve available partial results and diagnostics exactly once and return nonzero. Distinguish an already saved change from an indexing failure. Never imply rollback or success incorrectly. Do not let deferred output depend on disposed stores or models.
4. Pause and clear progress around prompts and diagnostics. Exclude time waiting for confirmation from activity rendering. Serialize timer writes, clearing and result output. Stop and join the timer before printing results. Clean up on exceptions and Ctrl+C without changing command cancellation or server shutdown semantics.
5. Wait one second before the first frame. Refresh a single line at most 10 times per second. Use monotonic elapsed time even during blocking calls. Use a bar and percentage only with a reliable positive total. Otherwise show a spinner, optional count and elapsed time. Omit ETA. Fit narrow or resized terminals, avoid wrapping, overwrite leftover characters and support ASCII. Disable rendering gracefully if terminal operations fail.

Example successive frames on the same line, followed by the existing permanent result

```text
Scanning documents   342 files processed              00:04
Indexing documents   [##########----------] 256/512   00:18
Finalizing index                                      00:36
added 512, updated 0, missing 0, removed 0, unchanged 0, failed 0
```

## 4. Stream web operation snapshots

Keep the write lifecycle in [Operations.cs](../src/Recall/Web/Operations.cs). An accepted request still returns `202 Accepted`, `Location` and an initial `OperationView`. Keep `GET /api/operations/{id}` for status and recovery. Add `GET /api/operations/{id}/events` in [Manage.cs](../src/Recall/Web/Manage.cs) with the same access policy, host and origin checks as status. Never put a management token in an event URL.

SSE covers jobs created by `Operations.Start`. Ordinary reads, synchronous [sync preview and pre-acceptance checks](../src/Recall/Web/Sync.cs) have no job ID. Keep their current request contracts and show an immediate local busy indication with elapsed time while awaiting a response. Preserve digest validation and writer locking. CLI-only transfer operations do not need new web endpoints.

### Server

- Extend [OperationView](../src/Recall.Web.Contracts/Management.cs) with an optional unit and widen processed and total to nullable `long`. Preserve existing JSON names, statuses and optional result fields. Use stable wire names for units and source-generated serialization. Update the UI's integer pattern matches. Preserve the 200 ms web throttle for counts, bypassing it for phase changes, final counts, summaries and terminal states.
- Validate and expire the ID under the existing lock **before** returning a streaming result. Unknown or expired IDs must return the usual JSON 404 before headers start. Retain the 30-minute and 64-job limits.
- Add one bounded `Channel<OperationView>` per subscriber with capacity one, `DropOldest`, a single reader and asynchronous continuations. Under the same job lock, register and enqueue the latest snapshot atomically. A finished job sends one final snapshot and closes. A single shared reader queue would divide events between tabs.
- In `Report` and `Finish`, update state and use `TryWrite` under the lock. Never await, serialize, yield or perform network I/O under it. Enqueue the terminal snapshot before completing channels. Use `Status` (completed or failed), never the phase label or percentage, to decide completion. Preserve the existing single writer and release sequence.
- On 10 seconds of silence, send a fresh snapshot with current elapsed time. Avoid overlapping channel reads or timers. Unregister in `finally` on disconnect, request cancellation or host shutdown. End streams promptly during shutdown so waiting for HTTP connections cannot delay draining accepted writes. Never pass subscriber cancellation into a write.
- Return `TypedResults.ServerSentEvents(snapshots, eventType: "operation")` with an async sequence of strings serialized once via `JsonSerializer.Serialize(view, ApiJson.Default.OperationView)`. Use the string overload to keep NativeAOT metadata explicit. Confirm `text/event-stream`, timely flushing and no double encoding. After headers start, a transport failure closes the stream. Job failures are ordinary terminal snapshots carrying `ApiError`.

### Blazor WebAssembly client

1. Add `WatchOperationAsync` to [ApiClient.cs](../src/Recall.Web/ApiClient.cs). Use the existing same-origin and redirect controls, `HttpCompletionOption.ResponseHeadersRead`, `ReadAsStreamAsync` and `SseParser.Create(stream).EnumerateAsync(cancellation)`. Validate status, content type, event type, operation ID and JSON using the existing generated metadata. Dispose request, response and stream. No JS bridge or SignalR is required.
2. Replace primary `PollAsync` in [Management.cs](../src/Recall.Web/Management.cs) with one observer per operation. Share the existing completion handler between SSE and polling. Apply callbacks, reload, version changes, errors and toasts exactly once. Ignore stale updates and dispose the observer when replaced or the UI is disposed. Update [WorkspaceState.cs](../src/Recall.Web/WorkspaceState.cs) reconnect handling.
3. On unexpected EOF, malformed stream or heartbeat timeout, check the existing status URL. If still running, retry SSE with bounded backoff, then use the existing 180/600 ms polling cadence when streaming is unavailable. A missing events route alone does not prove the job expired. Only a status 404 triggers the existing history-expired refresh. Preserve offline and manual Reconnect behavior if status is unreachable. **Never retry the write.**
4. Update [OperationPanel.razor](../src/Recall.Web/Components/OperationPanel.razor) for indeterminate stages, file or document counts, byte units, progress bars and finalization. Advance elapsed time locally between snapshots and stop on completion. Keep progress accessible without announcing every timer tick.

The repository targets .NET 11. The APIs are also available in .NET 10. See Microsoft's [ASP.NET Core SSE results](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.http.typedresults.serversentevents?view=aspnetcore-10.0), [SseParser](https://learn.microsoft.com/en-us/dotnet/api/system.net.serversentevents.sseparser.create?view=net-10.0) and [browser response streaming](https://learn.microsoft.com/en-us/dotnet/core/compatibility/networking/10.0/default-http-streaming). A standalone .NET 11 smoke test received an event before the producer completed. Verify the published Recall host and browser separately.

## 5. Acceptance tests and handoff

| Test area | Required evidence |
|---|---|
| Renderer unit tests | Fake time covers sub-second silence, stalled phases, throttling, reset, zero and unknown totals, large byte counts, narrow widths, ASCII fallback, cleanup and no timer output after completion. |
| CLI process tests | Use a real pseudo-terminal for live frames and prompts. Capture streams separately for redirection of each standard stream, pipes, CI, flag precedence, JSON, invalid flags and errors. Compare existing outputs and exit codes. No progress escapes or routine download notices in machine output. Test partial imports, Ctrl+C, failed drain, recovery after interrupted writes, dry runs and MCP isolation. |
| Progress sources | Verify ordering and units across all rows above. Exercise large single files, empty jobs, unchanged sync, model activation, archive rebuild and transfer. Use local fixtures or a controlled stream for byte tests. No network dependency for ordinary tests. |
| Server integration | Gate work so a client must receive a running event before completion. Cover late subscribers, two tabs, slow readers, heartbeat, terminal failure, expiry, disconnected clients, cleanup and graceful shutdown. Compare terminal SSE data with GET status. Verify same access controls and no write cancellation. |
| Browser integration | In Chromium and Firefox, verify visible progress before completion and no recurring GET polling on a healthy stream. Update interception in [browser.py](../tests/integration/browser.py) to target both routes. Exercise broken streams, unavailable SSE, offline reconnect, expired history and completion during reconnect. Assert one write and one completion action. Check accessibility and elapsed timer cleanup. |

Add tests under [Recall.Tests](../tests/Recall.Tests) and [integration](../tests/integration). Use a fresh NativeAOT publish with embedded trimmed WebAssembly assets. Run from the repository root, following [README prerequisites and fixture setup](../README.md#build-and-verify).

```sh
dotnet build
dotnet test
./scripts/publish.sh linux-x64
export RECALL_BIN="$PWD/artifacts/linux-x64/recall"
python3 scripts/package.py
python3 scripts/verify.py --browser
RECALL_TEST_BROWSER=firefox python3 tests/integration/browser.py -v
```

Run the model and offline suites with the documented fixtures when available. Include new tests in the verification scripts. Record any skipped coverage and the reason. Update command help, [README](../README.md), [agent instructions](../skills/recall/SKILL.md), [CLI design](cli-design.md), [web design](web-design.md) and relevant release validation notes. Document the output matrix, shared-index scope, event endpoint, fallback and the rule that reconnecting observes an accepted write without submitting it again.
