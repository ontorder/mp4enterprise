# Architecture and data model

Status: architecture roadmap with phase-2 classic-sample/header inspection and
phase-3 self-contained fragmented-sample inspection (S08) implemented.
The running implementation uses `MediaInspection` as the worker-facing DTO facade,
an internal `MediaSnapshot` as the read-only source of truth, and independent
parsing/indexing/assessment stages in one Engine project. Navigation and Details
derive bounded views without changing findings. Engine-to-Contracts references
are confined to that facade; the GUI never loads the Engine.
README describes the current executable contract; later capabilities below are
proposals, not implemented or frozen public APIs.
Revised 2026-11-01: integration is process-based, not an embedded library API.
The engine remains modular internally; GUI and callers do not host media tools.

## 1. Principles and boundaries

The source of truth is a stable source's bytes. Parsed facts, external-tool
interpretations, heuristic hypotheses, and operator decisions are different
records with provenance; none silently overwrites another.

Use three conceptual models inside one engine:

| Model | Owns | Does not own |
|---|---|---|
| Inspection | Source identity, byte/box/sample observations, configuration epochs, queries | Whether a guessed replacement should be trusted |
| Assessment | Versioned rules, applicability, findings, evidence coverage | Mutating parsed source facts |
| Recovery | Plans, approval, execution state, candidate lineage, output policy and loss accounting | Rewriting the original analysis |

These are boundaries of meaning, not a demand for three services or databases.
The high-volume sample index is a read model, not a giant aggregate. Avoid one
object graph in which the file owns every packet, frame, NAL, and dependency.

## 2. Initial project shape

```text
Mp4Enterprise.Core
  Small shared source/evidence identities and time/range value semantics

Mp4Enterprise.Engine -> Core
  Features\
    OpenMedia\
    InspectStructure\
    IndexSamples\
    Validate\
    AnalyzeBitrate\
    InspectCodec\
    InspectFrames\
    PlanRecovery\
    ExecuteRecovery\
    CompareArtifacts\
    ExportReport\
  Formats\IsoBmff\        shared syntax readers, no GUI or recovery policy
  Codecs\Avc\ and Aac\    configuration/syntax observations, not a decoder
  Storage\               read windows, indexes, artifact lifecycle

Mp4Enterprise.Adapters.FFmpeg -> Engine, Core, Hosting
  Implement inward-facing probe/decode/remux ports; normalize vendor output here
  (S09: probe and decode ports; Hosting only for the owned kill-on-close job)

Mp4Enterprise.Contracts -> Core
  Versioned process requests/results/events and paged query messages

Mp4Enterprise.Hosting -> Contracts
  Shared bounded logging, local pipe transport, process ownership and result files

Mp4Enterprise.Worker -> Engine, Hosting, Adapters.FFmpeg
  Windowless executable; processing composition root; job and IPC host

Mp4Enterprise.WinForms -> Hosting (Contracts transitively)
  Feature views/presenters and process client; never loads media libraries
```

The FFmpeg and Untrunc adapter projects are deferred until their slices exist.
The processing boundary is a process from the first slice, not an assembly
loaded by a consumer or the GUI.
Further isolate native library access in owned helper processes where necessary;
external executables already provide that boundary. DLL separation by itself
does not contain native crashes or modal dialogs. Do not add a service/network
host or general plugin framework.

The **consuming engine slice owns its port**. For example, frame inspection owns
the decoded-frame provider contract; recovery owns candidate-production and
comparison contracts. Internal use-case/query DTOs live with their owning
Engine features; the worker translates them into versioned process contracts.
Core is not a dumping ground for every interface or result.
Shared format syntax is a justified technical module; feature-specific policy
and orchestration remain in the feature.

Tools implement typed capabilities, not a universal `Execute(object)` over a
mutable MP4 object. A parser, validator, decoder, and recovery strategy have
different inputs, lifetimes, side effects, and confidence requirements.

Illustrative contracts, to refine in the first slices:

| Contract | Responsibility |
|---|---|
| Source reader / read lease | Bounded offset reads tied to a stable source revision |
| Analysis queries | Paged structures/samples/observations at one published revision |
| Validation check | Consume declared evidence and emit scoped findings/coverage |
| Probe backend | Add versioned external observations without replacing native facts |
| Frame provider | Decode a requested region into bounded, explicitly owned frame leases |
| Recovery strategy | Assess applicability and propose typed operations/preconditions |
| Candidate executor | Execute one approved plan into owned artifacts with resource limits |
| Artifact evaluator | Compare retained evidence/content and apply named acceptance policy |

Do not promise binary plugin loading in v1. Register implementations explicitly.
No mediator framework, distributed bus, generic repository layer, workflow DSL,
or one assembly per box type is required.

## 3. Core vocabulary

| Model | Required semantics |
|---|---|
| Source revision | Session/source ID, opened file identity, size, stability mode, available content fingerprint |
| Byte range | Source revision, offset and length; validated nonnegative supported I/O range |
| Box observation | Occurrence identity, parent, declared/observed extent, type/version/flags, parse disposition |
| Track identity | Track occurrence identity plus declared track ID; duplicates remain diagnosable |
| Sample identity | Track occurrence and decode ordinal in a particular source/index revision |
| Sample record | Byte extent(s), timing evidence, description/configuration reference, container flags |
| Configuration epoch | Sample-entry/parameter-set state with explicit validity range and provenance |
| Packet observation | Backend/run/ordinal, declared positions/timestamps/flags, association evidence |
| Decoded observation | Decode run and output ordinal, frame/field properties, timestamps, warnings/concealment evidence |
| Media association | Typed many-to-many links between samples, packets, access units, decoded observations |
| Presentation occurrence | A source sample's occurrence after supported edits; not a new source sample |
| Dependency edge | Typed codec reference/container signaling/order relationship, producer and certainty |
| Evidence reference | Source byte/bit ranges or derived observation/run IDs, with version and settings |
| Finding | Stable rule ID/version, category, severity, confidence, applicability, evidence and affected ranges |
| Check execution | Scope, prerequisites, completion/coverage, exclusions and findings |
| Recovery plan | Immutable revision, source/reference revisions, preconditions, operations, losses, budgets and policy |
| Recovery job | Execution state and owned artifacts for exactly one approved plan revision |
| Artifact | Identity, parent source/candidate lineage, actual transformations, evaluation and publication state |

An MP4 sample, demuxed packet, access unit, decoded frame, and displayed picture
are not synonyms. Do not require one-to-one mappings. Multiple packets, fields,
edits, decoder delay, corruption, and missing positions can prevent exact
association. Keep unresolved associations rather than attaching the wrong frame
to an offset.

Represent unknown, absent, invalid, contradictory, and inferred values
deliberately. Avoid treating all of them as numeric zero or a single nullable
timestamp. A hypothesis can propose a replacement value without modifying the
raw field observation.

Avoid a heavyweight generic provenance wrapper on every hot-table number.
Keep compact immutable records with evidence/configuration IDs; richer
explanations are fetched on demand. Large lists belong behind page queries.

## 4. Time is a domain value

Preserve original integer values and positive rational time bases. Distinguish
track decode time, track composition time, and movie presentation time, including
fragment/discontinuity context. A display string in seconds is only a projection.

Use checked or widened arithmetic for run sums, offset additions, products, and
cross-timescale comparisons. Choose concrete integer widths with boundary
fixtures; `double`, milliseconds, or `TimeSpan` alone are not authoritative
representations. On-disk unsigned values outside supported I/O or time ranges
must be reported without wraparound.

Retain box versions, signed composition offsets, edits, gaps, decode order,
variable durations, AAC priming/padding evidence, and raw timestamp conflicts.
Do not impose monotonic packet-order PTS. Do not infer a single frame rate before
examining durations, edits, and reorder behavior.

Build separate indexes for byte order, decode order, and supported presentation
queries. The GUI's seconds hierarchy is a query projection with its own row
identities and generation, not an invented MP4 box or aggregate.

## 5. Source ownership, memory, and indexing

Open local sources with a read-only lifetime lease that prevents writes/deletion
where the filesystem permits. Path equality, length, and modification time alone
do not prove identity. Check actual file identity, including hard-link aliases.
If stable reads cannot be guaranteed, require an owned, verified local snapshot
before repair; otherwise expose a limited/unstable inspection mode.

Snapshot acquisition itself must be coherent: obtain a deny-write source lease,
an appropriate filesystem snapshot, or an already quiescent/stable input under a
documented acquisition contract. Copying a changing file and hashing the copy
does not prove it represents a single source instant. Initially restrict writer
guarantees to tested local filesystems; network/live sources cannot inherit them.

Keep the lease while native parsing and external readers operate. Source
replacement, loss of stability, or a changed reference invalidates dependent
work and approvals. Quick triage must not secretly hash/copy an entire 8 GiB
file. A full content hash is an explicit or piggybacked sequential operation,
with completion recorded. Initially keep indexes session-scoped and rebuildable;
cross-session cache reuse later requires a defensible content-identity policy.

Use offset-based `RandomAccess` reads over a `SafeFileHandle`, not shared
`FileStream.Position`. Read exact bounded regions with short-read handling.
Use pooled read windows with one clear owner; spans remain inside a synchronous
lease. Async consumers retain an owned memory lease or small copied records,
never borrowed buffers after return to a pool.

Whole-file operations stream from storage. Parsing an `mdat` header does not
load its payload. Small metadata and aggregate copies are fine; "zero-copy"
is not a design goal across process, disk, and bitmap boundaries.

Use bounded queues and a global memory budget for pages, read windows, decoded
surfaces, and concurrent jobs. Decode validation streams observations; frames
are retained only for the preview's bounded window. Disk indexes are also
bounded by quota; exhaustion produces a partial analysis, not a success.

An application resource coordinator reserves bytes and work per admitted
operation, not merely a number of channel entries. Include variable metadata,
logs, leased pages and worker allocations. Start with one expensive job at a
time. Limit nesting, declarations examined, records expanded, individual output
record length, queued bytes, scratch bytes, and candidate/decoder trial counts.

Index evolution:

1. First vertical slice: bounded headers/boxes and small supported metadata.
2. Before hour-long sample navigation: a measured paged sample index with
   compressed table runs, sparse lookup checkpoints, and bounded sorting.
3. Benchmark a compact rebuildable binary index against SQLite for actual
   byte/time/filter queries; select one, not two production implementations.
4. Do not persist an entire `ffprobe -show_packets -show_frames` JSON document
   in a managed object graph. Incrementally parse bounded structured records
   into the same observation store, preserving backend run identity.

At two hours, 60 fps gives 432,000 video presentation frames; 48 kHz AAC with
1024-sample access units adds about 337,500 audio units. Eight hours and 120 fps,
extra tracks, multiple decode runs, and per-NAL detail grow much faster.
Even one million compact 64-byte records is about 61 MiB before indexes, object
overhead, provenance, or pixels. Retain compressed runs and page only requested
detail; do not turn this estimate into an assertion that every record fits 64 bytes.

## 6. Revisions, flow, and programmatic use

```text
stable source lease
  -> bounded syntax observations / supported sample index
  -> published evidence revision + coverage
  -> checks / backend observations / derived views
  -> immutable proposed recovery plan
  -> explicit approval or constrained automation authorization bound to that revision
  -> unique scratch candidate
  -> candidate parse + decode as required + source comparison
  -> non-overwriting publication with report, or rejected/partial artifact
```

Build into an unpublished generation. Atomically publish an immutable descriptor
of visible records, coverage, producer and dependency manifest. Every page cursor,
finding and plan pins the descriptor it used; a partial revision never silently
gains new meaning. Track relevant dependencies rather than invalidating everything
whenever any unrelated session result changes. Unresolved media associations
must be explicit, not dangling references to unpublished records.

An active query or job retains its descriptor's transitive storage dependencies.
A durable evidence ID alone is not a retention lease. Reclamation either
preserves pinned records or returns explicit revision expiry when a non-retained
cursor is used; it never substitutes newer/rebuilt evidence under an old ID.

Progress events are coalesced notifications, not durable evidence. Findings and
coverage are reliably stored independently of progress delivery. Cancelled or
failed work retains its honest partial coverage.

`MediaSession` is an application-lifetime object, **not a domain aggregate**.
An internal source registry owns handles; admitted operations hold separate
leases. Proposed default close behavior: stop admitting work, request cancellation
of session-owned operations, and finish asynchronous disposal only after readers
and owned processes have stopped. Cancelling one operation does not invalidate
another's lease. A future detached/batch job must explicitly acquire independent
ownership; closing a tab does not accidentally orphan it.

Keep historical source descriptors separate from live handles. External adapters
must retain the pinned source access arrangement throughout use, not reopen an
unprotected path. Reports remain readable after source disposal; lazy byte queries
and preview require reacquiring and verifying the same source.

Without an adequate completed content identity or retained immutable snapshot,
reopening creates a new source revision. Matching path/file ID/length after a
lease ends is insufficient; historical byte/preview links must not silently
attach to the new bytes.

Recovery state transitions enforce approval/preconditions, input stability,
artifact ownership, evaluation, and publication rules. Execution status,
validation coverage, and artifact disposition are separate state dimensions.

For GUI and external callers alike, expose versioned requests/results,
cancellation, progress and bounded page queries across the process boundary.
Sessions and frame leases are internal worker resources; remote handles are
opaque IDs with explicit release/disconnect behavior, not native pointers.
Do not expose WinForms controls, backend JSON, index formats or mutable parser
objects. A caller must meet the same evidence, authorization and output
policies as a GUI user; "headless" does not bypass invariants. See section 9.

The WinForms presenter never performs disk/decode work in paint or virtual-cell
callbacks. It displays cached rows/placeholders and requests pages asynchronously.
Query generations cancel/ignore stale results; selection follows stable media
identity across sort/filter/revision changes. Rate-limit progress repainting.

## 7. External-tool boundary

FFmpeg/ffprobe are optional capability providers, not the canonical media model.
Record executable identity/version, build configuration, options, supported
features, stderr disposition, exit status, requested/observed coverage, and
the relationship to input evidence. Pin integration tests to actual builds.

Run known executables directly with an argument list, never through a shell
command assembled from a filename. Disable interaction, drain stdout/stderr
concurrently, bound log records/output/duration, and contain the owned process
tree. Do not treat a child process as a security sandbox. Do not follow file
data references, media URLs, or attachments automatically.

Capability mismatches disable the affected action with an explanation. Process
exit zero is one observation, not validation. Native decoder hangs/crashes must
not take down the GUI or calling application. All media processing runs outside
them, including libraries later used for exact frame/side-data access.

Headless code never opens a form, prompt, file dialog or message box, including
on initialization and argument errors. Configure noninteractive backend options
and applicable Windows error-reporting modes before loading native code.
Those settings cannot prevent an arbitrary library from showing its own modal:
use capability allowlists, owned-process deadlines and forced termination as
the final containment mechanism. A responsive heartbeat is not proof of useful
progress. Distinguish timeout, crash and operator cancellation; no auto-retry
of a possibly completed publication. Test hung/modal fake backends without
requiring anyone to dismiss a dialog. Containment is not a security sandbox.

A frame worker protocol needs version negotiation, request/generation IDs,
explicit pixel format/stride/color-conversion information, bounded message and
surface sizes, and ownership/acknowledgment. Start with the simplest measured
transport; do not promise zero-copy shared memory before demonstrating a need.

## 8. Repair policy and artifact lifecycle

All writers target new, exclusively created artifacts; the source and references
are never write targets. Check path aliases and file identities, not just string
names. A plan inventories every track, edit, metadata item and unsupported
structure, with preserve/transform/drop/unknown dispositions.

Separate strategies and their proof obligations:

| Strategy | Preconditions and acceptance burden |
|---|---|
| Remux / faststart | Supported readable streams; explicit mapping and metadata inventory; verify retained compressed content and timeline semantics |
| Deterministic container rewrite | Supported relocation rules and internally consistent replacement evidence; never "fix" arbitrary tables from averages |
| Range salvage | Locate credible decode restart points; account for dependent losses, audio alignment and chosen gap policy |
| Reference-assisted reconstruction | Reference compatibility evidence and per-field provenance; no assumption that same device means same configuration |
| Experimental reconstruction | Bounded hypotheses, explicit ambiguity, held-out evaluation; never an automatic production fallback |
| Transcode | Explicit representation/quality loss approval; report concealment, synthesized content, color conversion, timing and dropped metadata |

Fragmentation is an operation-specific eligibility gate. Initial writers accept
only their declared classic-MP4 subset. Accepting fragmented sources or producing
fragmented candidates requires supported fragment inspection/comparison plus
that operation's fragment-specific tests; S08 or FFmpeg acceptance alone is
insufficient. Apply the same rule to other unsupported container features.

The initial AVC salvage subset is conservative: supported progressive pictures,
known valid parameter state, and retained ranges beginning at verified IDRs.
Do not infer a complete reference graph from configuration parsing or vectors.
Broader non-IDR recovery, long-term/open-GOP relationships and field pictures
need explicit additional reference-state analysis and fixtures; otherwise abstain
or label unresolved safety rather than offering a supposedly safe cut.

Native rewriting is narrower than parsing. Unknown boxes can be shown and their
bytes retained for inspection, but blindly copying an unknown box during layout
changes may break hidden offsets. Refuse layout-changing repair when safe
preservation is not established, or offer a separately approved export with
explicit losses. Relocating `moov` may require iterative offset/table-size
recalculation, including `stco` -> `co64`; treat this as a writer algorithm, not
a byte-swap utility.

For every job, reserve estimated scratch/output/cache space with safety margin,
enforce a runtime quota, and cap candidate count, worker count and elapsed work.
Cancellation/failure closes owned handles and workers and leaves a clearly
marked incomplete artifact. Cleanup only explicitly owned job paths. On restart,
discover incomplete jobs conservatively; do not resume appending blindly.

Evaluate before publication. Compare source/candidate supported tracks and
metadata, payload mappings, timing/edit semantics, decoder warnings, retained
and missing intervals. File-hash equality is wrong for a remux; an explicit
normalized comparison is needed for declared bitstream transformations.
Transcodes use different criteria and cannot claim compressed-payload preservation.

When source evidence is missing, the comparator says what cannot be established.
A decoder accepting guessed timing does not establish the original cadence or
A/V sync. Never report a percentage of original recovery without a defensible
denominator.

Publication is a no-overwrite operation into a user-approved destination after
evaluation. Prefer same-volume staging for rename semantics; cross-volume copy
must finish and be verified before the destination is exposed as complete.
Record report/artifact identities and completed state recoverably; interrupted
publication must not leave a "verified" label attached to a partial destination.
The original is never deleted, even after successful publication.

### Preservation ledger

Every output operation defines acceptance rules for these dimensions before
approval: track inventory; compressed sample payloads and ordering; decode and
composition timing; edited presentation and A/V alignment; decoder configuration;
color/HDR; rotation/aspect/language; other metadata, groups and opaque structures.
For each dimension report **preserved, intentionally transformed, lost, unknown,
or not checked**, with evidence and scope.

Approval includes permitted losses, required checks, and how incomplete checks
affect acceptance. An operator can explicitly accept incomplete salvage; this
does not convert unknown dimensions to preserved. Never use a bare "verified"
badge that erases the ledger. Approval of a warning is not evidence.

Freeze evaluator/policy versions, comparison normalization, thresholds and
required-check configurations in the approved plan's manifest. If those approved
capabilities become unavailable, refuse or request a newly approved plan rather
than substitute whatever evaluator is currently registered.

Persist a small recovery/publication record, not an event-sourcing framework.
Use a no-replace final operation, not check-existence followed by an overwriting
move. Reconcile crashes between artifact completion, report creation and final
publication without upgrading interrupted work's acceptance state.

Evaluation pins the candidate's exact revision as well as the source. Prevent
candidate modification/substitution during evaluation and promotion; if continuity
cannot be maintained or identity changes, invalidate evaluation and do not publish
under its result. Apply this to cross-volume copies too. Test the actual staging,
handle and publication protocol rather than assuming a path identifies the
evaluated bytes.

Source coherence, artifact ownership, and no-overwrite are non-waivable safety
conditions. An operator may choose a different loss policy, not waive these
conditions. An incomplete required check cannot satisfy its approved policy.

The early report exporter needs a small version of output safety, not the whole
recovery engine: bounded serialization into an exclusively created partial file,
source/alias protection, and no-replace publication only after serialization
completes. A complete report may describe partial analysis; an interrupted report
write must not masquerade as a complete report.

## 9. External process contract and repeatable recovery

The public integration surface is a windowless process, not a .NET assembly.
Recommended v1 batch transport: **one UTF-8 JSON request file per invocation**,
with a separate final result file and selectable logging sink. A small invocation
such as the following is illustrative, not an implemented command:

```text
Mp4Enterprise.Worker.exe --request "C:\Jobs\job-0042.json"
```

Only a path needs command-line quoting. Programmatic launch uses an argument-list
API and no shell; JSON is serialized normally into a file rather than escaped
inside a command. Paths inside requests are absolute, avoiding working-directory
ambiguity. The caller creates a completed request before launch; the worker reads
it once within size/depth limits and pins its normalized contents. Reject unknown
versions, duplicate keys, invalid enums and unknown execution-affecting fields
instead of silently ignoring misspelled repair options.

Base64 JSON is not the default: it increases size by roughly one third, is not
secret, still hits process/shell argument limits and is harder to inspect/replay.
Windows has independent standard input/output/error handles and supports multiple
duplex named pipes; one stdin is not the only IPC option. No stdin contract or
HTTP service is required for batch v1.

For interactive GUI paging/cancellation use a local duplex named pipe to the
same worker, with version negotiation, length-bounded messages, request IDs,
timeouts and explicit session ownership. Restrict access to the intended user
and local machine; reject remote clients. Endpoint uniqueness is not authorization.
The job-file and pipe hosts translate to the same use cases; batch callers need
not implement a pipe just to submit one job. Do not send media payloads in JSON.

The windowless executable uses valid inherited stdout/stderr handles when supplied
without allocating or attaching a console. If stdout logging is requested but
unavailable, fail explicitly rather than quietly discard logs or open a window.
Shells differ in waiting for GUI-subsystem executables: callers await the actual
process and drain redirected output, not infer completion from a returned prompt.

### Request, profile and outcome

Illustrative request (names/schema to freeze in S01/S13):

```json
{
  "schemaVersion": 1,
  "jobId": "job-0042",
  "operation": "analyze-and-propose",
  "inputPath": "D:\\Uploads\\capture.mp4",
  "hints": {
    "preferredSourceProfile": "wowza-capture-v1"
  },
  "resultPath": "D:\\Jobs\\job-0042.result.json",
  "logging": {
    "destination": "file",
    "path": "D:\\Jobs\\job-0042.events.jsonl",
    "minimumLevel": "info"
  }
}
```

`wowza-capture-v1` is an example profile ID, not an implemented detector or a
claim that every Wowza output has a unique signature. The same applies to OBS,
phone models and previously successful reference recordings.

Separate three concepts:

- **Hints:** preferred source/profile, known capture settings or reference file;
  determine search order, not observed facts.
- **Recovery profile:** versioned detector/strategy/parameter defaults and
  compatibility preconditions, with provenance from previous evaluated jobs.
- **Authorization policy:** allowed operations, parameter bounds, loss/timing
  permissions, resource limits and required output checks.

Save and load profiles in both GUI and headless workflows. Never execute arbitrary
commands supplied in a profile. Known strategy IDs own typed, validated parameter
schemas; explicit overrides have documented precedence over profile defaults.
Resolve to a complete immutable effective configuration and record its digest,
tool/rule versions and evidence. Changing a file on disk after resolution cannot
change the running job.

A hint to "check Wowza first" prioritizes that detector. A required-source
constraint is different: contradiction or inadequate evidence blocks that
workflow. Preserve competing matches and unknown/unseen-source outcomes; a copied
tag or familiar box layout never authorizes repair by itself.

Two execution modes share the same invariants:

1. Propose alternatives, then execute an explicitly approved exact plan.
2. Analyze and execute only within a caller-supplied, versioned preauthorization
   policy. Bind the resulting plan to current evidence, record why every action
   was permitted, and require the same postconditions as interactive repair.

Policy authorization is not approval of any guessed plan. Unknown applicability,
conflicting evidence, broader losses or failed output checks return
`needs-review`/rejected; never launch a dialog or escalate to another policy.
Past successful parameters are a starting point, not permission to skip checks.

"Deterministic" describes an operation with satisfied preconditions, not a
producer label. Finalization needs sufficient surviving sample/configuration/
timing evidence; a missing `moov` may not supply it. Timestamp repair requires a
specific demonstrable defect and justified replacement, preserving reorder,
edits, VFR and A/V relationships. Metadata removal uses an explicit allowlist:
descriptive tags differ from decoder configuration, orientation and color/HDR
signaling. Do not offer "erase all metadata" as a universally safe optimization.

Separate job execution status, findings/coverage, and artifact disposition in the
final versioned result. Define stable exit categories for completed operations,
review required, invalid request, processing failure and cancellation; the result
carries detail. A completed analysis can contain serious media findings. A missing
or mismatched final result after crash is never success, regardless of partial logs.
Result writes follow exclusive/no-overwrite publication. Retrying a job ID does
not authorize overwriting prior artifacts or automatically resuming writes.
Callers own their launch timeout; GUI owns its worker and cancels/terminates its
owned tree on close. A raw crash may prevent a final event: report it from the
supervisor/process exit, not pretend the worker logged a graceful completion.

## 10. Shared logging and diagnostics

GUI and headless mode use the same event producers and event schema. Logging is
not a second validation engine: finding events reference durable finding IDs,
scope and evidence. UI filters do not change the stored assessment.

Use two **categories**, not two competing severities:

- `application`: startup/version, request validation, session/source lifecycle,
  scheduling, GUI actions, authorization, publication, resource and process errors.
- `media`: format/codec checks, findings, strategy decisions and backend lifecycle/
  output. Identify the specific check/strategy/tool with a component field.

Start with `debug`, `info`, `warning`, `error`. Normal runs log milestones,
findings and decisions; per-box/sample tracing and verbose tool lines require
debug and limits. Diagnostic severity is a separate field from event level.
Capture backend stderr as backend output, not automatically as an error.

An event includes schema version, UTC timestamp with offset, process ID, per-process
sequence, monotonic elapsed time, job/session/operation IDs, category, level,
stable event code, message and bounded structured properties/evidence references.
Cross-process timestamps do not impose a perfect total order; preserve origin
sequence and collector receipt time. Retain the backend's own timestamp as data.

Log initialization begun/completed/failed; file existence/open result; detected
format with evidence and uncertainty (not extension alone); check start/end and
coverage; findings; selected/rejected strategies and parameter provenance;
backend version/launch/exit/timeout; user actions such as open/analyze/select
workflow/approve/cancel/export; artifact evaluation/publication and shutdown.
Log navigation selections at debug, not every hover/repaint/pixel. Do not imply
initialization succeeded until its checks actually finish.

The caller selects stdout or file. Recommended wire/file format is UTF-8 JSON
Lines; the GUI formats the same events for humans. GUI default is a unique
bounded session file with its location visible. Stdout, when selected, contains
only these events, never raw child output, banners or final-result JSON mixed
into the stream. The final result is separate. Stderr is for bootstrap/sink
failure diagnostics where available; do not silently substitute sinks.

Initialize a bounded bootstrap event buffer before request processing; after
sink selection flush it in order. Minimal launcher switches for log destination
can report malformed-request failures; reject conflicts with request settings.
If neither a valid sink nor stderr is available, expose failure via exit status
and any safely available result destination, never a modal dialog.

Drain child output concurrently into bounded records and queues; slow/full/broken
sinks must not deadlock media work or consume unbounded RAM. Optional debug lines
may be dropped with explicit counts. Required decisions/findings are durably
retained or the job stops before accepted publication with a logging failure.
Set sink deadlines, file quotas/rotation and a retention policy; do not silently
drop required audit events. File logs/results cannot alias inputs, references or
candidate paths. Every file sink uses explicit owned paths and no accidental
overwrite. Redact secrets and bound hostile metadata/control characters; do not
dump full payloads or unfiltered environment variables. No telemetry/upload.
