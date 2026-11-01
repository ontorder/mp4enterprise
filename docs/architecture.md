# Architecture and data model

Status: proposed modular monolith, not implemented. The names below describe
responsibilities and candidate contracts, not a frozen public API.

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

Mp4Enterprise.Adapters.FFmpeg -> Engine, Core
  Implement inward-facing probe/decode/remux ports; normalize vendor output here

Mp4Enterprise.WinForms -> Engine, Core, Adapters.FFmpeg
  Feature views/presenters; adapter references only at composition root
```

Add an Untrunc adapter when its slice exists. Add an isolated decoder worker
only when frame-side-data requirements justify it. Do not create empty projects
for speculative future functionality.

The **consuming engine slice owns its port**. For example, frame inspection owns
the decoded-frame provider contract; recovery owns candidate-production and
comparison contracts. Public use-case/query DTOs also live with their owning
Engine features. Core is not a dumping ground for every interface or result.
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
  -> explicit approval bound to that revision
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

For GUI and API alike, expose typed requests/results, cancellation, progress,
page queries and explicitly disposable sessions/frame leases. Do not expose
WinForms controls, native pointers, backend JSON, the index file format, or mutable
parser objects as the public API. An API consumer must pass the same approval
and output policies as a GUI user; "headless" does not bypass invariants.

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
not take down the GUI; use an isolated worker where in-process APIs would
otherwise be necessary, particularly for exact frame/side-data access.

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
