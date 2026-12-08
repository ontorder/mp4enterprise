# MP4 Enterprise

Planning a local, evidence-first MP4 inspection, validation, and best-effort
recovery workstation for streaming operators.

**Status: phase 3 adds self-contained fragmented-MP4 sample inspection (S08) and
optional FFprobe observations and bounded FFmpeg decode validation (S09) to the phase 2
read-only sample/header inspector; recovery remains planned.**
C# / WinForms is backed by an isolated windowless worker, also usable through
structured job files. No FFmpeg, native decoder or embedded public .NET API is
required: the external checks are off unless a job asks for them and names the
executables, and no FFmpeg binary ships with or is downloaded by this application.

The inspector maps classic MP4 sample tables and the track runs of self-contained
fragmented files (ftyp + moov/mvex + moof/mdat in one file), checks sample locations
and exact timing, inspects AVC NAL/parameter/slice headers and AAC configuration, and
compares container/bitstream color declarations. Virtual Media, GOP, Boxes and Findings
views share field explanations and evidence links. By itself it does **not** decode
frames. On request it runs a named FFprobe build to list streams and packets (compared
with the native sample index by offset and size) and a named FFmpeg build to decode
tracks in full or in sample windows, and reports what those tools said as observations
of those builds. **A decode that reports no errors is not proof that a file is
undamaged**: decoders conceal some damage and accept other damage silently, and a
sampled decode says nothing about what lies outside its windows. The inspector does
not inspect actual pixel range, prove playback, join a media segment with a separate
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

### External checks (S09, optional)

`examples\inspect-request-external.json` adds the optional `externalTools` member.
The schema stays 2: the member and the `externalTools` section of the result are
additions, and a request without the member behaves exactly as before.

| Field | Meaning |
|---|---|
| `ffprobe.path`, `ffmpeg.path` | Absolute local paths of the executables. Nothing is searched for on `PATH` or anywhere else. |
| `ffprobe.sha256`, `ffmpeg.sha256` | Optional pin. An executable whose bytes hash differently is not run (`tool-identity-mismatch`). |
| `probe` | `off` (default), `streams`, or `packets` (streams plus every packet, compared with the sample index). |
| `decode` | `off` (default), `sampled`, or `full`. Needs both executables: FFprobe matches tracks to streams. |
| `sampleWindows`, `sampleWindowSeconds` | Sampled decode: windows per track (default 5, 1-64) and their length in seconds (default 2, 1-600), spread from the first to the last timestamp FFprobe reports for the stream. A stream need not start at zero, and no value is assumed for one the tool did not print. |
| `toolTimeoutSeconds`, `stallSeconds` | Longest single tool run, identifying the tool included (default 600), and longest time without progress (default 30). The job's `limits.timeoutSeconds` also applies: identifying a tool and every run draw on the same remaining job time, so a step never gets more than is left. |

What the result records and how to read it:

- **Tool identity.** Each executable is hashed (SHA-256), asked for its version
  banner, build configuration and library versions and, for FFmpeg, its decodable
  codecs, and is held open against replacement from then until the job ends. This
  happens inside the job, when the tool is first needed, within
  `toolTimeoutSeconds` and the job's remaining time; nothing is read or run before.
  A missing file, a different program, a pin mismatch or a tool that does not
  identify itself in time (`tool-timeout`) leaves the tool unavailable with a
  reason; the checks that need it are reported as skipped, degrading coverage. A
  tool the job never got to is listed as `not-identified`.
- **Every run.** Purpose, exact argument list, how it ended (`Exited`, `TimedOut`,
  `Stalled`, `Cancelled`, `OutputLimit`, `OutputIncomplete`, `StartFailed`), exit
  code, duration, output byte counts and the first stderr lines (for decode runs,
  the first lines above info level). An exit code of zero is one observation about
  the run, not a verdict about the media. `OutputIncomplete` means the process
  exited while something it had started kept its output open, so the output was
  not read to its end; such a run carries no exit code and is never treated as
  finished. A run that wrote more than its limit is `OutputLimit` even when the
  process had already exited.
- **Streams and packets.** A stream is matched to a track only by a track ID that
  exactly one stream and one track carry; anything else stays unmatched and is
  neither compared nor decoded (`probe.stream-unassociated`). Packets are compared
  with the sample of the same number by file offset and size, with edit lists
  ignored and only when every sample of the track is indexed; a different count is
  reported instead of a cascade of shifted mismatches. A value the tool did not
  print, or a sample whose sample entry the file does not declare, is not judged.
  Timestamps are not compared. Exit code zero does not make a listing complete:
  output that was not understood, a record that never closes, or a stream listing
  without its closing format record is `tool-output-malformed` partial coverage,
  and its records are neither compared with the tracks nor used to pick streams.
- **Decode.** FFmpeg decodes one stream at a time into its null output with its
  default error concealment. Lines at error or warning level and concealment
  notices become findings (`decode.error-messages`, `decode.warning-messages`,
  `decode.concealment-reported`); messages of the discarding output stage are
  counted separately and are not findings (filters and the null output count as
  that stage). A sample window is requested by stream timestamp
  (`-seek_timestamp 1 -ss`), so it lands in the stream wherever the file's
  timestamps start. In a window that starts inside the stream, error lines are
  reported as warnings because some stem from starting there.
- **Coverage, not verdicts.** A full decode that finished is `Complete` coverage
  whose text ends "This is not proof that the data is undamaged." A sampled decode
  is `Partial` with reason `sampled` (not degrading: it did what was asked) and
  says that everything outside the windows was not decoded. It reports the frames
  and output time the tool said it produced, not the seconds that were asked for:
  a window that ends without a frame or any output time shows nothing about its
  range and makes the coverage degrading (`window-without-output`), as does a
  whole-stream decode without output (`no-output`). Windows are not placed when
  the tool's first timestamp, duration and time base give no range
  (`duration-not-reported`, `stream-times-unusable`). A run that timed out,
  stalled, crashed, exited non-zero, was cancelled, left its output unread
  (`tool-output-incomplete`) or exited without reporting the end of the stream is
  degrading partial coverage with that reason. A step stopped for time is
  `tool-timeout` when it had the whole `toolTimeoutSeconds` and `time-budget` when
  the job had less than that left, which includes the time that identifying the
  tool used; a tool identified with no job time left after it is not run. There is no "passed" field anywhere
  in the result.

In the GUI, **External checks** (off by default, chosen per session) selects the
mode for the next file opened; **FFmpeg folder...** names the folder holding
`ffprobe.exe` and `ffmpeg.exe`. Results appear in the file's details under
"External tools" and "Not checked".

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
- External tools (S09) run only when requested, after the native analysis, one
  process at a time, directly from the given path with an argument list (no shell),
  stdin closed, a scrubbed FFmpeg environment (`FFREPORT` removed), the working
  directory set to the tool's folder and the input passed as `file:<path>` with
  `-f mov -protocol_whitelist file`, so a reference inside the file cannot send the
  tool to another protocol. Stdout and stderr are drained concurrently into bounded
  lines (16 MiB of stderr per run, 1-4 KiB per line, 40 kept stderr lines, 64
  distinct message wordings per decode run; counts stay exact). FFprobe output is
  consumed record by record and nothing is kept per packet; the packet run stops at
  `limits.maxSamplesPerFile` packets. Each process lives in a kill-on-close job and
  is terminated with its children at the tool time limit, at the job's remaining
  time, after `stallSeconds` without progress (a repeated progress block is a
  heartbeat, not progress), when it floods a pipe (the limit is checked again once
  an exited process's output has been drained), or on cancellation. A process that
  exits while one it started still holds its output is waited for only for what is
  left of its allowance, at most two seconds; what it left behind is terminated and
  the run is not a finished one. Identifying a tool (hash, `-version`, `-codecs`)
  is bounded by the same limits. At most 256
  streams are kept and 256 decode runs started per job. This is containment of a
  misbehaving tool, not a security sandbox: the tool runs with the worker's rights.
  Not covered: hardware decoders, decoded-pixel or audio-level checks, frame hashes,
  timestamp comparison, codecs the given build cannot decode
  (`decoder-unavailable`), and media segments without their initialization segment
  (FFprobe fails on them and the probe is reported as failed).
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
  `Adapters.FFmpeg` implements the engine's probe/decode ports (the engine knows
  no FFmpeg option or output format) and owns the tool processes;
  `Worker` hosts processing and composes the adapter; `WinForms` does not
  reference the engine or the adapter.

Tests use generated fixtures, including an 8+ GiB **sparse** file, malformed
headers, hand-written and builder-generated fragments cross-checked against an
independent trun reader and the ffprobe packets of `avc_fragmented.mp4`,
limits/cancellation, strict JSON, file/hard-link overwrite protection,
actual worker batch/IPC/lifecycle execution and a desktop rendering regression.
The external-tool boundary is tested without FFmpeg: in-memory probe/decode
backends drive every coverage and finding path of the engine, and a scripted
stand-in executable (`tests\FakeMediaTool`, copied as `ffprobe.exe`/`ffmpeg.exe`)
hangs, stalls, floods, crashes, exits non-zero, spawns children and impersonates
another program on demand. When a real build is present at
`artifacts\tools\ffmpeg\bin` (or in `MP4ENTERPRISE_FFMPEG_BIN`), the
`Category=RealFfmpeg` tests additionally compare every committed fixture with it
packet for packet and decode it; without one they are reported as skipped.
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
