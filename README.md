# MP4 Enterprise

Planning a local, evidence-first MP4 inspection, validation, and best-effort
recovery workstation for streaming operators.

**Status: phase 3 (S08) adds self-contained fragmented-MP4 sample inspection to the phase 2
read-only sample/header inspector; recovery remains planned.**
C# / WinForms is backed by an isolated windowless worker, also usable through
structured job files. No FFmpeg, native decoder or embedded public .NET API is
required for this increment.

The inspector maps classic MP4 sample tables and the track runs of self-contained
fragmented files (ftyp + moov/mvex + moof/mdat in one file), checks sample locations
and exact timing, inspects AVC NAL/parameter/slice headers and AAC configuration, and
compares container/bitstream color declarations. Virtual Media, GOP, Boxes and Findings
views share field explanations and evidence links. It does **not** decode frames,
inspect actual pixel range, prove playback, join a media segment with a separate
initialization segment, or repair files.

## Build and run

Requires Windows x64, the .NET 11 SDK selected by `global.json` for development,
and .NET 11 Desktop Runtime for the framework-dependent GUI.

```powershell
dotnet build Mp4Enterprise.slnx -c Release
dotnet test tests\Mp4Enterprise.Engine.Tests -c Release
dotnet test tests\Mp4Enterprise.Tests -c Release
dotnet format Mp4Enterprise.slnx --verify-no-changes --no-restore
dotnet publish src\Mp4Enterprise.WinForms -c Release --no-self-contained -o artifacts\phase2
.\artifacts\phase2\Mp4Enterprise.WinForms.exe
```

Copy the **entire** `artifacts\phase2` directory, including its `worker`
subdirectory. The GUI can also take one file path as an argument. In the GUI,
Open starts a separate worker; Cancel retains partial evidence where available;
Export writes a new JSON report and refuses existing destinations.
Double-click a hierarchy row (or press Enter) to expand it. Select a field for
its explanation; Findings offers navigation to the original subject. Field and
table windows can be paged independently. Seconds and GOPs are navigation groups,
not invented objects in the MP4.

Compatibility target: **Windows 10 22H2 x64**. Development/integration checks
were performed on Windows 11 build 26200. Windows 10 target-machine qualification,
RDP performance and long-session resource measurements are still pending; this
is not a claim of Microsoft's support for that Windows edition.
.NET 11 is an STS release; its [supported Windows versions](https://github.com/dotnet/core/blob/main/release-notes/11.0/supported-os.md)
do not include Windows 10 22H2. That compatibility target remains unqualified.

## Headless inspection

Copy `examples\inspect-request.json`, set absolute paths, and ensure the output
directories already exist. Result and log files must not already exist. Start
the worker and explicitly wait for its process (a windowless executable may
otherwise return the shell prompt immediately):

```powershell
$p = Start-Process -FilePath .\artifacts\phase2\worker\Mp4Enterprise.Worker.exe `
  -ArgumentList '--request "C:\Jobs\inspect-request.json"' -Wait -PassThru
$p.ExitCode
```

Schema 2 supports only `operation: "inspect"`; schema 1 is no longer accepted.
`bitstream` selects `off`, `light` (default), or `full`. Full mode still checks
compressed headers, not entropy decoding or picture reconstruction. `failOn`
selects `error` (default), `warning`, or `none`; heuristic findings never gate a job.
Unknown/duplicate fields, unsupported
versions and invalid limits are rejected. Producer hints and recovery settings
in the design documents are **not implemented**. Use normal absolute local
drive-letter paths; UNC/device paths and alternate streams are rejected.

| Exit | Meaning |
|---|---|
| 0 | Requested supported checks completed without gating findings; **not** a playback-validity verdict |
| 1 | Specification/interoperability findings meet `failOn` |
| 2 | Degrading incomplete/unsupported coverage |
| 3 | Invalid request/arguments |
| 4 | Processing, startup, logging or export failure |
| 5 | Cancelled inspection (interactive transport supports cancellation) |

Exit precedence is cancellation (5), gating finding (1), failed coverage (4),
degrading incomplete coverage (2), then success (0).
The result contains the job ID, exit code, evidence revision, scope, effective
limits, track statistics/facts, coverage, findings/evidence, rule revisions and
parameters, affected sample ranges, and producer clues. Entity identities belong to
that revision, not across reopening. Producer clues are not authenticated identities.
Initialization/crash/output failures
may leave no final result: callers must check process exit and the matching result,
not assume that a missing report means success.

Logs are timestamped UTF-8 JSON Lines with application/media categories. Select
`logging.destination: "stdout"` and omit `logging.path` to use an inherited output
handle; drain stdout/stderr concurrently. Without such a handle, stdout logging
fails without creating a console. Bootstrap failures use stderr when available;
there is no bootstrap-log switch yet. Required lifecycle/finding/audit records
are always retained; `minimumLevel` filters optional diagnostic detail.

GUI logs are under `%LOCALAPPDATA%\Mp4Enterprise\Sessions`; the active worker log
path is displayed. Each log has an 8 MiB hard quota; reaching it fails the job
rather than dropping required records. Automatic cross-session retention/rotation
is not implemented; logs can contain local paths and should be handled accordingly.

## Bounds and behavior (phases 2 and 3)

- Read-only source lease denies concurrent modification/deletion while open.
  Reports/logs use new files; report publication is non-overwriting.
- Defaults: 15 minutes, 1 GiB accounted analysis state, five million samples per
  track/eight million per file, 256 MiB light-mode sample budget per track.
  Structure traversal caps at 250,000 boxes/depth 32. Limits produce explicit
  partial coverage. Finding examples and affected ranges are bounded; exact
  occurrence counts remain available. Reports stream to a 64 MiB output cap.
- Media payloads are read through bounded windows, not loaded wholesale.
  Recognized box-local checks use at most 1 MiB per box; larger payloads are
  explicitly unchecked. Unknown boxes remain visible without a validity claim.
  Color checks compare declarations, not decoded pixels. MMCO 5 reset pictures
  have explicit partial POC/CTS-comparison coverage.
- Fragmented files (S08): every top-level moof is resolved in file order. Samples
  inherit trun, then tfhd, then trex values; data is addressed from
  base_data_offset, default-base-is-moof, the first-traf rule or the end of the
  previous traf/run; decode time follows tfdt, else continues the track. Each trun
  becomes one index run after any moov samples, so position, timing, chunk-overlap,
  unreferenced-mdat, AVC/AAC and statistics checks apply unchanged. `fragment.*`
  rules cover unknown tracks, missing tfhd/defaults, invalid data offsets, sample
  description indexes, mfhd order, tfdt gaps/regressions, flag conflicts and mehd;
  `fragment.cmaf-*` rules run only when ftyp/styp declares `cmfc`/`cmf2`. Coverage
  scope `fragments` reports `complete`, `no-fragments` (initialization segment,
  not degrading), `missing-init` (media segment alone, degrading), cut fragments,
  unattributed samples and budgets; a track whose fragment samples are not all
  indexed is partial too. Nothing the file does not declare is guessed. A decode
  time that is unreadable or would pass 2^63 - 1 ticks, or a run without any
  duration, is never replaced: those samples are not indexed and the ones after
  them wait for the next tfdt (`decode-time-unsupported`, `decode-time-unknown`,
  `durations-unknown`); unplaced runs still advance time by their known durations.
  Samples without sample flags have no sync state (shown as not declared, no group
  of pictures derived for the track, no sync checks) and samples without a sample
  description index have no sample entry: their bytes are not examined and, since
  the data reference is unknown, their positions and layout are not judged
  (`sample-entry-unknown`); `fragment.missing-default` reports both. A budget that runs out during the last
  run still yields partial coverage, track runs count against the per-track chunk
  limit (`chunk-cap`), and samples of an unknown track leave chunk layout partial. Decode time that goes back keeps a separate,
  reachable Media-view second.
  Not covered: sample groups/sync from traf
  sbgp/sgpd, sidx/mfra cross-checks, encryption (senc/saiz/saio), `imda`/external
  data references, and fragment-aware writer or comparison work.
- Results publish once at completion/cancellation. The virtual GUI fetches
  100-row pages with an eight-page cache; there is no disk-backed sample index.
- IPC is a current-user, local-only, 1 MiB framed named pipe with schema-2
  handshake and evidence/view revisions. Commands: `hello`, `open`, `status`,
  `cancel`, `outline.open/rows/toggle/locate`, `details`, `help`, `report.export`,
  `shutdown`. Pages cap at 200 rows; details reads cap at 8 MiB/two seconds.
  Field and related-finding payloads are bounded separately; omitted related
  findings are counted, with the full bounded example set available in the report.
  Worker ownership uses a kill-on-close Windows job and a 3 GiB process-memory
  ceiling (also applied to direct batch launches). Close/disconnect cancels work; the GUI terminates
  an unresponsive owned worker after its shutdown deadline. Idle pipe sessions
  expire after 15 minutes; reopen the source if a session has expired.
- `Core` holds shared vocabulary; `Engine` owns parsing/indexing/assessment and
  exposes DTOs only through its worker-facing facade; `Contracts` defines
  wire messages; `Hosting` holds shared pipe/log/process/file support;
  `Worker` hosts processing; `WinForms` does not reference the engine.

Tests use generated fixtures, including an 8+ GiB **sparse** file, malformed
headers, hand-written and builder-generated fragments cross-checked against an
independent trun reader and the ffprobe packets of `avc_fragmented.mp4`,
limits/cancellation, strict JSON, file/hard-link overwrite protection,
actual worker batch/IPC/lifecycle execution and a desktop rendering regression.
The desktop test requires an interactive Windows desktop; use
`--filter "Category!=Desktop"` for worker-only environments.
Fixtures, including intentionally missing paths, belong under a dedicated
temporary test directory (`%TEMP%\Mp4EnterpriseTests`) or repository
`artifacts\smoke-tests`, never directly under a drive root.
Committed small encoder-generated/synthetic fixtures include ffprobe oracles,
provenance and hashes. They are not a codec-conformance certification suite;
structural stand-ins and intentionally malformed fixtures are labeled as such.

## Design documents

- [Product scope and operator experience](docs/product-plan.md)
- [Core architecture, ownership, and data models](docs/architecture.md)
- [Research, sources, and unresolved questions](docs/research.md)
- [Implementation slices and release gates](docs/implementation-plan.md)

The central promise is not "every file can be fixed." It is to explain what is
known, locate damage, recover what the evidence supports, and make every change
and uncertainty visible while leaving original files untouched.

No application license or third-party binary distribution policy has been
selected yet. Referencing an upstream project does not grant permission to
redistribute its code, binaries, or sample media.
