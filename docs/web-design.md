# Recall Web UI and `recall serve`

**Status** — Implemented for Linux x64. See the [implementation record](web-implemention-record.md) and [release validation](web-release-validation.md). This extends the [original requirements](requirements.md) and follows the [current CLI](../README.md) where the requirements leave behavior open.

Recall opens a local workspace for browsing the knowledge base, checking what an agent can retrieve, and managing the same data as the CLI. The central distinction in the interface is between **the stored revision** and **the file on disk**. A user can inspect and query the former even when the latter is unavailable.

[Desktop reader](images/web-documents.png) · [Dark mode search](images/web-search.png) · [Phone citation](images/web-mobile.png)

## Starting and returning

```console
$ recall serve
Recall is listening on localhost.
Open http://localhost:5278/?token=<management-token>
Press Ctrl+C to stop.
```

Use a stable default port of 5278 and accept `--port` for conflicts. If binding fails, explain how to choose another port. Print the actual launch URL only after binding succeeds. Do not open a browser automatically. Ctrl+C stops accepting requests, drains active writes safely and exits. No background service is required.

The first visit opens **Documents** in the last selected collection that still exists, falling back to the first collection by name. With no collections, show **Create collection**, then **Add file or folder** after creation. A read-only visitor sees how to unlock management. Models and access settings remain available without a collection.

## Workspace

Use [Fluent UI Blazor](https://www.fluentui-blazor.net/) throughout. Keep the selected collection visible while the user moves between browsing, searching and synchronization.

```text
 Recall   [ engineering  v ]                             [ Manage  v ]
 ─────────────────────────────────────────────────────────────────────
 Documents       Search       Sync       Collection       │    Models
 ━━━━━━━━━
 Documents   5 stored                    [ Preview sync ] [ + Add  v ]

 Filter by path…          │ auth.md                    Stored · rev 4
                          │ /work/manuals/auth.md            [ … ]
 > auth.md                │
   api.md                 │ Session lifetime
   deployment.pdf         │ Sessions expire after 30 minutes of
   migration.txt          │ inactivity. The timer resets whenever
   setup.md               │ the user makes an authenticated request.
                          │
                          │ ▸ Document details
                          │ [ Update from file ]   [ Remove… ]
 ─────────────────────────────────────────────────────────────────────
 localhost                       Index ready · Hybrid search available
```

- **Header.** Use a searchable collection picker with counts and a separate **New collection** action. The access menu shows **Manage** or **Read only** in text. Never show the token in the header. Put theme preferences in the same menu.
- **Navigation.** Use route links styled as a horizontal Fluent navigation bar. Underline the current page and set `aria-current`. Models is global. Separate it visually and label its scope on the page. The footer reports actual index readiness and search availability.
- **Layout.** At 960 px and above, give the list approximately one third of the content width, with a 280 px minimum. Let the reader use the remaining space and cap text lines at about 80 characters. Below 960 px, open details as a full page with **Back to documents** or **Back to results**. Collapse navigation into a menu when it no longer fits. Keep primary actions visible and move secondary actions into an overflow menu.
- **History.** Use routes such as `/collections/{id}/documents/{documentId}`, `/collections/{id}/search`, `/collections/{id}/sync`, `/collections/{id}/info` and `/models`. Use stable IDs, with an optional chunk anchor for a citation. Back restores list position, selection and search state in memory. Keep paths, queries and credentials out of generated links. Switching collections clears the previous selection and cancels or discards stale responses.

### Fluent visual language

| Purpose | Fluent UI Blazor building blocks | Behavior |
| --- | --- | --- |
| Shell and commands | `FluentLayout`, `FluentHeader`, `FluentCombobox`, `FluentToolbar`, `FluentMenu` | One primary action per task. Pair unfamiliar icons with text. |
| Lists and inspection | `FluentDataGrid`, `FluentPaginator`, `FluentAccordion`, `FluentBadge` | Compact rows, clear selection, expandable technical details. |
| Search and forms | `FluentSearch`, `FluentSelect`, `FluentNumberField`, `FluentTextField`, `FluentCheckbox` | Persistent labels, inline validation and explicit submit. |
| Feedback | `FluentMessageBar`, `FluentProgressRing`, dialog and toast providers | Persistent warnings for incomplete data, dialogs for consequential changes, toasts for routine success. |

The released client uses Fluent for the theme, layout, source grid, icons, command buttons, dialog, text field, progress indicators and providers. It combines these with native links, form controls and disclosures. Links retain browser history, number inputs provide range validation and the disclosure elements keep details accessible by keyboard. The responsive controls share the same theme and focus styles.

Use Fluent design tokens for neutral surfaces, borders, typography, focus rings and interaction states. Set a teal accent through the theme, with a pale accent selection surface and a distinct focus outline. Reserve warning and error colors for actionable conditions. Default to the system color scheme and offer light and dark overrides. Use the local system font stack, a 4 px spacing scale, 16–24 px content gutters and Fluent outline icons. Limit custom CSS to layout, responsive behavior and document typography.

Support keyboard-only use, visible focus, forced colors, reduced motion and 200% zoom. Enter opens a selected item. Escape closes a menu or dialog and returns focus to its trigger. Announce changed result counts and operation outcomes through a polite live region. Preserve text labels for status and errors. Destructive dialogs default focus to Cancel.

## Workflows

### Documents

List stored documents by path with title, file type and revision. Filter across the collection on the server before pagination. Show 50 rows per page by default. Display enough parent path to distinguish duplicate filenames. A refresh checks the database for CLI changes without rescanning source files.

The reader shows stored text with preserved line breaks, including extracted PDF text. Show the logical source name and relative path, revision and a collapsible section with document ID, source ID, hash and processing version. Load long documents in ranges. Markdown has a reading view for headings, lists and fenced examples. Plain text shows the stored characters. Cited ranges always use the original text so highlighting stays aligned. On revision change, offer to reload instead of combining text from different revisions. Never fetch embedded images, execute markup or load the original file to populate the reader.

| Action | Interaction and outcome |
| --- | --- |
| Add file / Add folder | Enter an absolute path on the server machine. Show supported extensions and recursive folder behavior. Validate on submit, then show counts and path-specific errors. Accept a logical source name or use the basename. Discard the local path after the operation. |
| Update from file | Show the source name, relative path and current revision. Ask for an absolute local file path and show the resulting revision or unchanged status. Preserve the stored copy on failure. |
| Remove | Confirm the path and explain that only the stored copy is removed. Folder sync can import the file again. Return to the nearest remaining row. |

Accept Markdown (`.md`, `.markdown`), UTF-8 or BOM-marked text (`.txt`) and PDFs with extractable text. Surface extraction diagnostics, including pages that need OCR. Do not add a document editor that would make the database diverge from its source.

### Search

Place the query, mode, limit and **Search** button on one line where space permits. Scope every request to the selected collection. Default to **Auto** by omitting the mode, with limit 10 and allowed range 1–1000. Offer **Keyword**, **Semantic** and **Hybrid**. Display the effective mode and any fallback reason. Explain unavailable modes and link to Models. Never silently change an explicitly requested mode.

Show ranked passages with path, revision, heading and available page or line references. Keep the full ranking in memory and display up to 25 passages per page. Expand neighboring passages in place or open the document at the cited range. Highlight the exact stored range, even for a semantic match with no shared keywords. If the revision has changed, offer to rerun the search. Provide **Copy citation** and **View JSON**. Show rank only because the current citation contract has no numeric score.

Distinguish no matches, unavailable model, incomplete indexing and request failure. When results are incomplete, keep valid hits visible and link to Collection for recovery. Searches must work with the network disconnected and source folders absent.

### Sync

**Preview sync** requires management access. Select a registered source and enter the absolute local folder path for this scan. This performs the equivalent of `sync <collection> <path> --source <name> --dry-run`. Individually added files use Update. Group proposed changes by source and show added, updated, missing, unchanged and failed counts. Keep **Remove missing files** off by default. Changing it refreshes the preview with the corresponding prune flag.

- Missing files remain searchable unless pruned. Show a rename as a new path and a missing path.
- A failed read or skipped nested symlink blocks pruning for that source. Identify the affected path and preserve old content. Other healthy sources can still sync.
- With pruning enabled, list proposed removals and require explicit confirmation. Revalidate the plan under the writer lock before applying. If the removal set changes, return a conflict and require a fresh preview.
- After applying, show actual counts, diagnostics and indexing status. A second preview of unchanged sources should show no work.

The current `Changes` type exposes totals and diagnostics. Extend the shared ingestion planner to report per-source and per-path decisions for review and revalidation. Do not infer file changes from counts or implement a second scanner in the SPA.

### Collection and MCP

The picker provides collection list and creation. **Collection** shows name, ID, registered files and folders, document count, pending work and index status. **Rebuild index** explains that the shared index covers all collections and uses stored text. **Remove collection** requires typing the collection name and states that source files remain untouched.

Offer a copyable MCP client configuration with the executable path, workspace and selected collection. Support repeated `--collection` and explicit `--all` for collections existing at MCP startup. Explain that the MCP client launches a separate stdio process. The browser never starts a shell or exposes an HTTP MCP endpoint.

### Models

List locally available revisions, origins, fingerprints, dimensions, validation state and active selection. Model details show compatibility and index readiness. Offer local directory installation and a separate **Download** action for catalog entries. Download is the only operation that contacts the internet and requires explicit confirmation. Installation leaves the active selection unchanged.

**Activate** explains the space needed for both index generations and the rebuild across all collections. Keep the current selection until activation succeeds. Allow removal only for inactive user packages. A missing active model should leave keyword search available with recovery guidance.

### Long operations and errors

An accepted management write returns `202`, a `Location` header and the initial `OperationView`. The status resource is `GET /api/operations/{id}`. Its `/events` child streams `text/event-stream` with event type `operation` and one JSON snapshot per event. Both routes allow the same reads and enforce the host and origin policy. No management token belongs in either URL. Unknown and expired IDs return a JSON 404 before streaming starts. Retain at most 64 jobs and expire finished jobs after 30 minutes.

The CLI and host consume the same phase callbacks. Optional `processed` and `total` are 64-bit integers. The optional `unit` is `files`, `documents`, `chunks` or `bytes`. Each phase starts its own counts. Only `status` of `completed` or `failed` ends observation. A full bar can precede finalization, and a failed operation carries an `ApiError`. Model activation and reindexing work across all collections.

Under the job lock, each subscriber receives the latest snapshot and its own capacity-one channel. A new snapshot replaces an unread one. Ordinary count changes are throttled to 200 ms. Phase boundaries, final counts, summaries and terminal state bypass the throttle. Serialization and network writes run outside the lock. Ten seconds of silence produces a fresh elapsed-time snapshot. A late subscriber gets the terminal snapshot once. Disconnect and host shutdown release subscriptions independently of the writer lease.

The browser observes one accepted operation at a time. After EOF, invalid events, a missing stream route or 25 seconds of silence, it checks status. While still running it retries streaming twice with bounded delays, then polls at 180 ms during the first second and 600 ms thereafter. Only a status 404 expires history and triggers a workspace refresh. If status is unreachable, **Reconnect** resumes observation of the same ID. It never submits the write again. All completion paths use the same callbacks, refresh and notification. Local timers advance between snapshots and stop at completion. Read requests, sync preview and checks before acceptance show local elapsed time without creating jobs.

Show an operation panel for imports, sync, reindexing, downloads and model changes. Display the target, phase, elapsed time and available counts. Use indeterminate progress where totals are unknown. Keep the panel available across pages. Disable duplicate submissions while a write is running. On disconnect, show **Server unavailable** and offer reconnect. Check operation status before offering a retry. Never automatically replay a write.

## Access and privacy

This design assumes a trusted local machine. **Anonymous reads expose stored text, logical source names, search results and model details to other local clients.** The management token protects changes and local folder previews. It does not provide document confidentiality.

1. Bind Kestrel only to loopback and use the advertised `localhost` origin. Validate Host and port, reject foreign browser origins and cross-site API requests, and do not enable cross-origin access. Permit native clients without an Origin header subject to the same token rules.
2. Generate a random 256-bit URL-safe token once per workspace. Create it atomically in a user-only file under the resolved Recall home, outside the public asset tree. Reuse it across runs. Fail closed if permissions are unsafe. Support explicit rotation with `recall serve --rotate-token` on restart.
3. Print the token only in the requested CLI launch URL. Serve the entry page with `Referrer-Policy: no-referrer` and `Cache-Control: no-store`. Before Blazor startup, a small local bootstrap script reads the token and removes it with `history.replaceState`. Exclude query strings and authorization headers from logs, diagnostics and telemetry. Terminal scrollback and copied launch links remain sensitive.
4. Validate the candidate via `GET /api/access` using `Authorization: Bearer <token>`. Return only the access mode. Accept the query token solely as a browser bootstrap mechanism. API handlers never authorize from the query string. For same-origin POST and DELETE requests the client sends only the origin as a referrer, so Firefox can supply a verifiable Origin header. The page itself keeps its no-referrer policy. Send the bearer only to same-origin endpoints that need it. Never forward it to model download hosts.
5. Keep the validated token in memory and offer **Remember on this browser** as an opt-in. Cache it in `localStorage` under a workspace-specific key using a nonsecret workspace identifier from the server. Revalidate on return. A new launch token takes precedence. If storage is unavailable, continue in memory. **Forget token** clears both copies and signals other tabs. A rejected token returns the UI to read-only mode without replaying the action.
6. Render document text, filenames and diagnostics as untrusted text. Restrict scripts, connections and other resources to local assets with a content security policy tested against the published WASM runtime and Fluent components. Disallow framing and third-party scripts. Serve only allowlisted embedded web assets. Never expose arbitrary file reads or directory enumeration.

Browser storage persists by origin, so a port change requires reopening the launch link. Scripts running under the same origin, including another service later occupying that port, could read a saved token. This is why persistence is optional. See [MDN on localStorage](https://developer.mozilla.org/en-US/docs/Web/API/Window/localStorage) and [OWASP browser storage guidance](https://cheatsheetseries.owasp.org/cheatsheets/HTML5_Security_Cheat_Sheet.html).

## REST contract

Use same-origin JSON under `/api`. In the table, `C` expands to `/collections/{collectionId}`. Resolve every nested document, chunk and source within that collection. Paths are data in authenticated request bodies, never route segments. Access follows side effects, including changes outside the database.

| Access | Method and route relative to `/api` | Purpose |
| --- | --- | --- |
| Anonymous | `GET /access` | Workspace identifier and effective access for an optional bearer |
| Anonymous | `GET /collections`, `GET C` | List, counts, sources and index health |
| Anonymous | `GET C/documents?offset=0&limit=50&filter=…` | Filtered document page and next offset |
| Anonymous | `GET C/documents/{id}?offset=0&length=32768` | Stored text range, total length and revision |
| Anonymous | `GET C/chunks/{id}?neighbors=2` | Cited passage and surrounding context |
| Anonymous | `POST C/search` | Query, optional mode and limit in the body |
| Bearer | `POST C/sync/preview` | Read-only preview for `path`, optional `source` and `prune`, returning a plan digest |
| Anonymous | `GET /models`, `GET /models/{key}` | Local package list and details |
| Anonymous | `GET /operations/{id}` | Read status and sanitized outcomes by opaque operation ID |
| Anonymous | `GET /operations/{id}/events` | Stream current operation snapshots over SSE |
| Bearer | `POST /collections`, `DELETE C`, `POST C/reindex` | Create, remove or rebuild the shared index |
| Bearer | `POST C/sources` | Add by absolute `path`, optional `source` name and `folder` flag |
| Bearer | `POST C/documents/{id}/update`, `DELETE C/documents/{id}` | Refresh from the supplied absolute `path` or remove the stored revision |
| Bearer | `POST C/sync` | Apply with the same path, source, prune setting and preview digest |
| Bearer | `POST /models/install`, `POST /models/download` | Install a local directory or download a known catalog key |
| Bearer | `POST /models/{key}/use`, `DELETE /models/{key}` | Activate or remove a package |

Require authorization by default and explicitly mark audited read-only handlers anonymous. Validate tokens before processing write bodies or resolving paths. Use constant-time comparison. No anonymous call may migrate storage, recover pending work, install a model, update a last-used timestamp or trigger indexing. Initialize necessary workspace state during server startup. Bind the preview digest to the normalized absolute path, source identity, prune setting and file decisions. Preview must leave no persistent path, plan or staging data. Bound request sizes and concurrent scans.

Return `202 Accepted` and a status URL for long writes. Keep operation records in memory for a bounded lifetime. After restart, reload actual state if a record is gone. Use `400` for invalid arguments, `401` for missing or invalid write credentials, `403` for disallowed origins, `404` for absent resources and `409` for stale revisions, plans or conflicting writes. Return structured errors with a stable code, actionable message and safe diagnostics. Set `no-store` on API responses.

## Implementation and distribution

| Boundary | Responsibility |
| --- | --- |
| `src/Recall` | Add the serve command, loopback host and [NativeAOT-compatible ASP.NET Core Minimal APIs](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/native-aot). Use `CreateSlimBuilder`, explicit route registration and generated request delegates. |
| `src/Recall.Web` | Standalone Blazor WebAssembly SPA, Fluent components, browser state and typed HTTP client. No SQLite, inference runtime or filesystem dependencies. |
| `src/Recall.Web.Contracts` | Small request and response records, operation states and source-generated JSON metadata shared by both targets. |
| Existing application services | Reuse workspace resolution, storage, extraction, ingestion, retrieval and model lifecycle. Extract command-only logic where necessary. Do not invoke CLI subprocesses to implement REST. |

Use the repository's pinned .NET SDK. Keep CLI NativeAOT publishing independent of browser trimming. Respect the existing disabled reflection-based JSON default. Use explicit `JsonSerializerContext` entries for all payloads, including errors and nested collections. Scope reads to the current collection ID per request. A process-long MCP `Session` would freeze collection membership at startup. Coordinate writes with `Workspace.LockWriter()` across HTTP and CLI, releasing it after each operation. Never hold it for the server lifetime.

### Fluent integration and trimming

- Pin compatible versions of `Microsoft.FluentUI.AspNetCore.Components` and its Icons package after a trimmed publish check. Follow the [library setup guide](https://github.com/microsoft/fluentui-blazor#readme) for `AddFluentUIComponents()`, providers and local static assets. Register dialog, toast, menu and tooltip providers once in the layout.
- Use concrete component types, typed grid columns, explicit icon references and statically referenced dialogs. Avoid runtime assembly scanning, dynamic icon lookup and reflection-based property discovery.
- Publish the browser project in Release with `PublishTrimmed=true`. Verify the repository-wide AOT analyzer settings separately for the browser target. Do not assume that the Fluent package or every component survives trimming. Investigate linker warnings, prefer typed alternatives and document any narrowly scoped preservation rules. Do not disable trimming globally.
- Publish the SPA during the CLI build and embed its published web root as assembly resources under `web/`, including `_framework`, `_content`, scoped CSS, Fluent modules and any fingerprinted assets. Stream resources directly from the CLI assembly. Use correct WASM MIME types and compression headers. Serve the SPA shell for known navigation routes only. Missing API routes and assets return errors.
- Bundle all fonts, icons, scripts and styles locally. No CDN, analytics, remote model checks or service worker. Keep the shell revalidated and cache immutable fingerprinted assets only. Track compressed first-load size and published CLI size in release validation. Report missing UI assets on `serve` without breaking other commands.

## Acceptance checks

1. Run the published NativeAOT distribution as a standard user without a .NET installation. Disconnect the internet, load the trimmed SPA in a fresh browser profile and verify all Fluent controls, dialogs, icons and deep links. Monitor for unexpected outbound requests.
2. Create a collection, import two files, disconnect the source and find a distinctive passage. Compare the web citation, stored range, CLI JSON and MCP result. Verify isolation with a second collection.
3. Edit the source and add a third file. Reject anonymous preview. Preview with a token and verify stored revisions, pending work and indexes are unchanged. Apply with a token, repeat sync and verify three documents with the revised passage. Exercise a missing file, a failed source and a changed prune plan.
4. Update an individual file, remove its stored copy and restart. Check persistence from both CLI and browser. Exercise concurrent CLI writes, stale selections, missing indexes and recovery.
5. Exercise every API with absent, invalid and valid credentials. Verify rejected writes have no side effects. Test hostile origins, unexpected Host headers, token removal from history, log redaction, rotation, storage disabled and forgetting access.
6. Verify keyword fallback, explicit semantic failure, local installation, activation, reindexing and inactive package removal. Confirm only an explicit authorized download uses the internet.
7. Test keyboard navigation, focus restoration, narrow layouts, light and dark themes, high contrast, large collections, long documents and screen-reader announcements against the published build.
