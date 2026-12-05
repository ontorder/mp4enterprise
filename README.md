# MP4 Enterprise

Planning a local, evidence-first MP4 inspection, validation, and best-effort
recovery workstation for streaming operators.

**Status: phase 1 read-only structure inspector implemented; recovery remains planned.**
C# / WinForms is backed by an isolated windowless worker, also usable through
structured job files. No FFmpeg, native decoder or embedded public .NET API is
required for this increment.

The inspector reads box headers, descends a small known-container set and shows
offsets, extents, raw header bytes and findings. It does **not** validate sample
tables, compressed packets, frames, color, playback, or repair anything.

## Build and run

Requires Windows x64, the .NET 11 SDK selected by `global.json` for development,
and .NET 11 Desktop Runtime for the framework-dependent GUI.

```powershell
dotnet build Mp4Enterprise.slnx -c Release
dotnet test tests\Mp4Enterprise.Tests -c Release
dotnet format Mp4Enterprise.slnx --verify-no-changes --no-restore
dotnet publish src\Mp4Enterprise.WinForms -c Release --no-self-contained -o artifacts\phase1
.\artifacts\phase1\Mp4Enterprise.WinForms.exe
```

Copy the **entire** `artifacts\phase1` directory, including its `worker`
subdirectory. The GUI can also take one file path as an argument. In the GUI,
Open starts a separate worker; Cancel retains partial evidence where available;
Export writes a new JSON report and refuses existing destinations.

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
$p = Start-Process -FilePath .\artifacts\phase1\worker\Mp4Enterprise.Worker.exe `
  -ArgumentList '--request "C:\Jobs\inspect-request.json"' -Wait -PassThru
$p.ExitCode
```

Schema 1 supports only `operation: "inspect"`. Unknown/duplicate fields, unsupported
versions and invalid limits are rejected. Producer hints and recovery settings
in the design documents are **not implemented**. Use normal absolute local
drive-letter paths; UNC/device paths and alternate streams are rejected.

| Exit | Meaning |
|---|---|
| 0 | Supported header traversal completed; **not** a video-validity verdict |
| 2 | Partial/unconfirmed inspection, including structural problems or limits |
| 3 | Invalid request/arguments |
| 4 | Processing, startup, logging or export failure |
| 5 | Cancelled inspection (interactive transport supports cancellation) |

The result contains the job ID, evidence revision, explicit inspection scope,
box records, findings and stop reason. Header identities are indexes within
that revision, not stable across reopening. Initialization/crash/output failures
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

## Phase 1 bounds and behavior

- Read-only source lease denies concurrent modification/deletion while open.
  Reports/logs use new files; report publication is non-overwriting.
- Defaults: 10,000 boxes, depth 24, 1 MiB header reads and 60 seconds. Hard caps:
  50,000 boxes, depth 64, 16 MiB header reads and 600 seconds. Findings stop at
  1,000 with explicit partial coverage; reports are capped at 64 MiB.
- Payload bytes are skipped, not loaded. Unknown boxes and special containers
  requiring extra interpretation remain opaque. A familiar FourCC is only
  BMFF-like evidence; brands and full MP4 validity are not checked.
- Results publish once at completion/cancellation. The virtual GUI fetches
  100-row pages with an eight-page cache; there is no disk-backed sample index.
- IPC is a current-user, local-only, bounded named pipe; worker ownership uses
  a kill-on-close Windows job. Close/disconnect cancels work; the GUI terminates
  an unresponsive owned worker after its shutdown deadline. Idle pipe sessions
  expire after 15 minutes; reopen the source if a session has expired.
- `Core` holds evidence values; `Engine` owns inspection; `Contracts` defines
  wire messages; `Hosting` holds shared pipe/log/process/file support;
  `Worker` hosts processing; `WinForms` does not reference the engine.

Tests use generated fixtures, including an 8+ GiB **sparse** file, malformed
headers, limits/cancellation, strict JSON, file/hard-link overwrite protection,
actual worker batch/IPC/lifecycle execution and a desktop rendering regression.
The desktop test requires an interactive Windows desktop; use
`--filter "Category!=Desktop"` for worker-only environments.
Fixtures, including intentionally missing paths, belong under a dedicated
temporary test directory (`%TEMP%\Mp4EnterpriseTests`) or repository
`artifacts\smoke-tests`, never directly under a drive root.
No external media corpus or codec conformance validation is included.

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
