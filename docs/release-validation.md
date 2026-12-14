# Linux x64 release validation

## Progress reporting

Validated on 2026-12-14 with .NET 11.0.100 on Linux x64. See [live web progress](web-release-validation.md#live-operation-progress) for the packages, reproduction commands and browser results. The [CLI design](cli-design.md#progress-and-output) describes the terminal and stream rules.

- A clean build and the Linux NativeAOT publish completed without compiler, trimming or AOT warnings. With no model packages, 27 .NET tests passed and four fixture-dependent tests were skipped. With both local E5 revisions, 30 passed. The optional Qwen3 reference inference test was skipped because its model package was absent.
- [Renderer tests](../tests/Recall.Tests/RendererTests.cs) used a controlled clock for the first second, stalled phases, frame limits, prompt pauses, phase resets, resizing, large counts and cleanup. A blocked writer did not block progress reports. A failed terminal stopped drawing.
- [Progress source tests](../tests/Recall.Tests/ProgressTests.cs) covered empty and unchanged scans, changed and failed files, pruning, preview, interrupted commits, missing generations and temporary export rebuilds. An interrupted incremental commit left the count at zero. A full rebuild had already entered finalization when the commit failed. Packing and extracting counted the same uncompressed payload bytes.
- The nine [process tests](../tests/integration/progress.py) exercised separate pseudo-terminals and pipes, each redirected stream, CI, JSON, repeated options, invalid options, prompts and Ctrl+C. MCP and the web host stayed free of progress frames even with three terminals and `--progress always`. Locks and named pipes held the first file, model inspection, search, export and indexing open. Partial imports printed one summary. Both a failed acknowledgment and a remaining pending entry produced a nonzero exit with the saved data visible. A dry run left the entry intact and a later collection creation recovered it.
- A controlled HTTP handler counted both catalog files and tested checksum failure and staging cleanup. Local installation verified byte totals and ran inference. The download failure tests used a loopback proxy. No external model download was required.

Formatting verification passed on all changed C# files. Repository-wide verification also reports an existing IDE0008 finding in `src/Recall.Embeddings/OnnxEncoder.cs` at line 133.

The original CLI results below predate `recall serve`.

## Original CLI release

Run on 2026-12-14 as a standard user on Ubuntu 26.04 x64, AMD EPYC-Milan, eight visible processors, 16 GiB RAM. SDK 11.0.100, .NET 11.0.0 NativeAOT, clang and embedded SQLite 3.53.4. Linux x64 is the tested target. Other platforms remain untested. The [implementation record](cli-implemention-record.md) tracks fixes and retests.

## Reproduction

Run from the repository root. Python 3.11+ with the tarfile data filter, strace and the .NET NativeAOT prerequisites are needed for the package tests. For local model fixtures, set `RECALL_TEST_MODELS` to the absolute directory containing both catalog packages. To prepare them from scratch use the temporary home and the two explicit download commands below. All remaining runtime tests use local content.

```sh
dotnet restore
dotnet format --no-restore --verify-no-changes
dotnet build -c Release
scripts/publish.sh linux-x64

# Skip this block if you already set RECALL_TEST_MODELS.
export RECALL_HOME="$(mktemp -d)"
artifacts/linux-x64/recall model download multilingual-e5-small@int8-v1
artifacts/linux-x64/recall model download multilingual-e5-small@fp32-v1
export RECALL_TEST_MODELS="$RECALL_HOME/models"

dotnet test -c Release --no-build
python3 scripts/package.py
python3 scripts/package.py --model "$RECALL_TEST_MODELS/multilingual-e5-small/int8-v1" --default multilingual-e5-small@int8-v1
python3 scripts/verify.py --benchmark --bundle
```

The [verifier](../scripts/verify.py) checks the SHA-256 file for each archive, extracts it into a temporary installation, removes write permission and launches the published executable from other working directories. It sets a separate home for each test. The package includes SQLite, ONNX Runtime, the shared provider library, native tokenizers and redistribution notices. The unbundled and INT8-default distributions were both exercised offline. Both archives contained identical executable and library bytes. These SHA-256 values identify this run. Repackaging can change archive timestamps and hashes.

| Tested file | SHA-256 |
| --- | --- |
| recall | `baaee92cbd10195988f23d3c9bd1463b75b34627bf3d867f6aaa61958ae103d3` |
| recall-linux-x64.tar.gz | `267e1b9904a2668e4c48f83a96881e894e0d682116164abb78754133dde613a0` |
| recall-linux-x64-models.tar.gz | `5ad0f4bd00a736b0185b8b66cb625f4e63bb8a4c7c41664f8cf9b31d88b39225` |

## Evidence

- The Release build and NativeAOT publish completed without warnings. Formatting verification passed. All 16 .NET tests passed with both packages present. The suite against the packaged binary passed all 13 process tests and the bundled model check. Without local fixtures, three optional model tests are skipped.
- The CLI suite covered isolated homes, duplicate names, relative path rejection, confirmation, registration, revision identity, unchanged sync, renames, failed reads, unavailable roots, per-source pruning, reimport and source survival. Truncated UTF-8, UTF-16 and UTF-32 with byte-order marks failed safely. A generated two-column multilingual PDF yielded ordered text, a blank second page warning and a Chinese citation on page three. The image-only fixture reported OCR required.
- The stdio suites initialized the official MCP SDK, checked the five-tool list, scoped reads by one, multiple and all collections, tested invalid subsets, direct IDs, neighbors, bounded ranges, pagination and deletion followed by recreation. The acceptance workflow used disconnected folders and a running MCP reader across two syncs. Removal persisted on restart.
- Recovery checks killed an update after its SQLite commit, interrupted the replacement between LeanCorpus commits and prevented acknowledgment after commit. Searches filtered stale IDs. Pending work replayed without duplicates. Preview file hashes were unchanged. After moving the index away, a normal sync restored keyword search from SQLite, and an explicit reindex restored INT8 search without the original files. In the concurrent writer test, twelve CLI imports of six files left exactly six documents at revision one. A live MCP reader returned all six. A 100-sync workload compared all returned passages with the expected live set after every iteration. Another test verified vector coverage across 260 incremental additions and 18 subsequent updates.
- Generation checks used both real E5 revisions. An interrupted build and a simulated disk-full trigger during SQLite publication preserved the prior generation. A pinned reader retained the old generation, and concurrent MCP keyword and semantic requests continued during activation. Results matched fresh native CLI processes before and after the switch. Tests covered zero, one and two bundles, upgrade defaults, explicit selection, duplicate copies, conflicts, missing packages and restoration. Installation tests rejected bad digests, escaping paths and protected removals.
- The native download command retrieved the INT8 package from the pinned HTTPS catalog. A separate FP32 download with networking disabled failed cleanly, left staging empty and preserved keyword search. The installation tests also interrupted staging after a partial write. The independent tokenizer and vector checks compared English and multilingual IDs, a normalized 384-component output and reference values for both exports. Reference inference used Python tokenizers and ONNX Runtime 1.32.0. The runtime shipped in Recall is 1.28.0.

## Network isolation

[The network test](../tests/integration/offline.py) traced each process and all its threads with `strace -f -qq -e trace=%network`. In the disabled pass, `-e inject=socket:error=ENETDOWN` denied socket creation for the traced processes. This leaves the host network configuration intact. The enabled pass had normal network access. Startup, keyword, semantic, hybrid, multiple requests over stdio, restarts, missing-model fallback and explicit failures were covered. All 17 trace files were empty. No socket, DNS, connection or send attempts were observed.

An early build using ONNX Runtime 1.32.0 failed the longer test with a telemetry connection attempt despite disabling telemetry via its API. The [runtime documentation](https://github.com/microsoft/onnxruntime/blob/v1.32.0/docs/Privacy.md#disabling-telemetry) discusses initialization timing. The shipped Linux 1.28.0 library excludes the 1DS client. Its SHA-256 is `1461ef7cc3d9e49982591721683cc3e3a55580aeca9a5254e7aac47b75ee4bab`. The archive builder refuses other hashes. Retest long-running sessions before changing this pin.

## Retrieval measurements

The [workload](../tests/benchmark/corpus.py) contains 24 original, single-passage text files. Calibration uses separate questions from the benchmark. Run `python3 tests/benchmark/calibrate.py` with NumPy, tokenizers and onnxruntime installed to reproduce the cosine sweep. The calibration score is the mean of recall@10 on 24 relevant queries and the proportion of empty responses on 30 unrelated queries. A sweep from 0.760 to 0.840 in 0.005 steps gave 0.800 for INT8 and 0.795 for FP32. The earlier cutoffs were 0.795 and 0.780. At the selected thresholds, INT8 achieved 83.3% calibration recall and rejected 96.7% of unrelated queries. FP32 achieved 75% recall and rejected all 30 unrelated queries.

Each benchmark category has four questions. The first three columns count target passages found in the top ten. The fourth counts correct empty responses. Recall and mean reciprocal rank (MRR) use the twelve relevant questions. Missing targets score zero. Hybrid uses a pool of at least 50 candidates per path where available, with rank constant 60.

| Profile and mode | Identifiers | Paraphrases | Cross-language | Unrelated empty | Recall@10 | MRR@10 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| No model keyword | 4/4 | 3/4 | 1/4 | 4/4 | 0.667 | 0.625 |
| INT8 semantic | 4/4 | 3/4 | 3/4 | 3/4 | 0.833 | 0.833 |
| INT8 hybrid | 4/4 | 4/4 | 3/4 | 3/4 | 0.917 | 0.875 |
| FP32 semantic | 3/4 | 3/4 | 3/4 | 4/4 | 0.750 | 0.750 |
| FP32 hybrid | 4/4 | 4/4 | 3/4 | 4/4 | 0.917 | 0.917 |

The [measurement script](../tests/benchmark/run.py) times a new CLI process through its first search, including model startup. This measures cold process startup with normal filesystem caching. Warm p95 uses 80 timed requests to a warmed MCP process over stdio, including JSON and IPC. Peak resident memory is the Linux child-process maximum for the workload through each row, including model management. Index size includes the active generation files and excludes the source files, SQLite and model packages. Ingestion measures one folder add after selection, including process startup and index publication.

| Profile and mode | Cold CLI ms | Warm MCP p95 ms | Peak MiB | Index bytes | Docs/s |
| --- | ---: | ---: | ---: | ---: | ---: |
| No model keyword | 31.1 | 4.6 | 53.6 | 25484 | 527.20 |
| INT8 semantic | 1502.5 | 10.5 | 547.8 | 62560 | 14.83 |
| INT8 hybrid | 1675.9 | 14.1 | 547.8 | 62560 | 14.83 |
| FP32 semantic | 2929.4 | 12.6 | 1158.6 | 62562 | 7.42 |
| FP32 hybrid | 3007.6 | 16.0 | 1158.8 | 62562 | 7.42 |

## Release decision and limits

The standard distribution starts with keyword search. The optional archive bundles INT8 as its default because it had the same hybrid recall as FP32, a shorter cold start and lower peak memory. The release build loads the two catalog graphs directly from disk. Earlier builds copied the weights into managed memory and reached 658.6 MiB with INT8 and 1604.6 MiB with FP32.

The earlier thresholds retrieved all twelve targets in hybrid mode but returned hits for one unrelated query with INT8 and two with FP32. At the new thresholds, both missed the Japanese meeting-room capacity question. INT8 still returned a retries passage for “volcanic eruptions”. FP32 rejected all four unrelated questions. The INT8 hybrid airport bus result came second in a tie. The tie breaker uses a stable chunk ID, which can differ after a fresh import into another database.

The Linux x64 build passed the offline workflow and recovery checks. Semantic retrieval can miss relevant content and return false positives. Check citations and measure against representative documents before assuming these scores or latencies apply to larger collections. The test corpus is too small to extrapolate exact vector scan performance at scale.
