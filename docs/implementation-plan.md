# Implementation slices and release gates

Status: dependency backlog after initial research and specialist review, not a
calendar estimate. Phase 2 now implements classic sample indexing/timing,
field explanations, container/AVC-header/AAC-config checks, color-declaration
cross-checking and virtual worker-backed inspection. Phase 3 implements S08
self-contained fragmented-MP4 sample inspection and S09 optional FFprobe
observations with bounded FFmpeg decode validation. See README for the exact
scope, schema-2 process contract and bounds; later recovery and frame-access slices remain planned.
S00 has a framework-dependent package and current-host smoke checks, but Windows
10 22H2 x64 target qualification and RDP/resource measurements remain pending.
Updated 2026-12-06 for phase-2 implementation, the .NET 11 runtime decision and
the phase-3 S08 and S09 slices.

## 1. Decisions and stop points

| Decision | Current disposition | Must be settled before |
|---|---|---|
| Desktop | Confirmed C# / WinForms, flat low-RDP controls, hideable preview | Already fixed |
| Windows 10 | Confirmed target: Windows 10 22H2 x64; actual target-machine qualification pending | Support claim and release acceptance |
| Runtime/CPU | .NET 11 STS / x64 selected; Windows 10 22H2 is not in Microsoft's .NET 11 support matrix; target-machine qualification remains pending | Target qualification |
| Process isolation | External integration and GUI media work use a separate windowless process, not hosted media DLLs | S01; native-tool containment cannot wait for frame preview |
| Job transport | Recommend versioned UTF-8 request/result files; local duplex pipe for GUI queries; no base64/stdin requirement | S01 protocol and launch spike |
| Logging | Same structured event schema in GUI/headless; selectable stdout/file, application/media categories | S01 including startup/invalid-request/sink failure |
| Deployment/license | Framework-dependent plus separately versioned tools proposed; distribution rights not decided | Redistributing code/binaries or publishing a release |
| Recovery interaction | Propose evidence-backed choices; also allow explicitly bounded caller preauthorization, never signature-only execution | S13 and S23 authorization/acceptance contracts |
| Default output policy | Recommend strict supported preservation; separately approved salvage policies | S13/S14 writer acceptance |
| Session close | Propose cancel session-owned operations and await resource release; no background orphaning | S01 lifecycle tests |
| Restart | Restart analysis from source; recognize incomplete artifacts, not resume interrupted media writes | S13 publication contract |
| Filesystems | Propose stable local files for initial repair guarantees | Any writer release |
| Target compatibility | No named ingest/player targets supplied | Any target-profile or "ready for X" claim |
| Corpus | Synthetic/owned fixtures first; customer-media permission undecided | External asset ingestion/public CI |

Do not block read-only design on distant research choices. Do block shipping a
writer whose preservation rules, source coherence, or licensing are unresolved.
Windows 10 compatibility must be measured, not inferred from Windows 11 success;
distinguish application compatibility from Microsoft's edition-specific support.

## 2. First useful release

Implementation note: phase 2 adds supported S02/S04-S07 and S10 subsets; S03
uses the bounded packed in-memory index, not a SQLite backend. This is not a
claim that every planned acceptance criterion is complete (notably Win10/RDP
qualification and external decoder coverage). Phase 3 adds the S08 subset:
fragment runs are appended to the same packed per-track index (one index run per
trun), so the S04-S07/S10 checks apply to them unchanged. It uses
a single published result revision and virtual page queries. Shared technical
logging/pipe/process/export helpers live in `Hosting`. S09 adds the first
optional tool adapter, `Mp4Enterprise.Adapters.FFmpeg`, behind probe/decode
ports owned by the engine's `Features\ExternalTools` slice; the worker composes
it only when a job names the executables. Runtime behavior and current
deviations are in README.

Deliver **Open and inspect a file** end to end before a recovery engine:
read-only stable input -> bounded box observations -> coverage -> WinForms
structure view -> selected field/byte evidence -> local report. The identical
engine use case must run through a windowless process from a non-UI caller using
a structured request, result and logs. Internal unit tests may invoke the engine,
but a public embedded .NET API is no longer a product goal. GUI media work uses
the worker too. No FFmpeg dependency for this slice.

S01 already needs truthful pinned partial coverage in its UI, report and API,
including cancellation and budget exhaustion; do not defer that minimum to S06.
Its small report exporter uses exclusive temporary creation, source/alias
protection, bounded serialization and no-replace final publication. Test existing
or raced destinations and interrupted writes without importing the full recovery
framework. Partial analysis in a complete report is different from an incomplete
report file.

Then add supported classic sample mapping, exact timing, structural diagnostics
and virtual navigation. This first release should already be useful when an
operator wants to know where the broken table or invalid sample range is.
It should not advertise general codec validity or repair readiness.

Use SDK scaffolding and ordinary .NET tests when coding begins; do not invent a
test framework or build system. Add fixture generators/mutations to tests, not a
separate production framework. Each slice includes its own narrow acceptance
tests and necessary integration/UI work.

## 3. Dependency-ordered slices

Dependencies below are actual prerequisites, not an instruction to run all other
rows first. Split a large row further at implementation time; do not turn one row
into an unreviewable parser/codec implementation.

| ID | Deliverable | Depends on | Completion evidence |
|---|---|---|---|
| S00 | Windows 10/runtime/deployment spike and fixture conventions | Relevant decisions above | Minimal WinForms app on declared Windows 10 build; package/working-set measurements; no media binaries redistributed without policy |
| S01 | Open and inspect bounded container layout end to end | S00 | Stable source lease; bounded box pages and UI evidence; request/result schema; windowless worker and minimal local query pipe; shared startup/media/action logging; external caller; safe report and lifecycle tests |
| S02 | Supported field parsing and explanations | S01 | `ftyp`, movie/track/media headers and supported container children; raw/interpreted values, flags and byte links; unknown boxes retained; rule-help catalog starts here |
| S03 | Sample index and virtual-row storage spike | S02 | One packed-index and one SQLite prototype evaluated on ordinal/time/range/filter queries and partial publication; choose one; virtual-control hierarchy/accessibility feasibility demonstrated |
| S04 | Classic sample mapping, in focused table groups | S02, S03 | `stsc`, `stsz`/`stz2`, `stco`/`co64`, `stsd` association and timing-run counts; no expansion from untrusted counts; configuration changes/contradictions retained |
| S05 | Exact time and edit/presentation mapping | S04 | `stts`, versioned `ctts`, track/movie time domains, supported edits, priming/preroll distinctions; unsupported rates explicit; repeat/gap/reorder fixtures |
| S06 | Structural/index assessment and scoped coverage | S04, S05 | Rule IDs, applicability, severity and evidence; no false corruption for valid reordering; partial/unsupported/cancelled distinct from pass |
| S07 | Virtual media navigation, bitrate and complete inspection report | S03, S05, S06 | Synthetic seconds/range hierarchy; byte/time/diagnostic links; cached UI callbacks; raw versus measured rates; bounded API pages and machine report |
| S08 | Self-contained fragmented-MP4 inspection | S04, S05, S06 | Fragment default inheritance/addressing, multiple runs and incomplete ranges; profile-specific findings; explicit missing-init/configuration state |
| S09 | FFprobe observations and bounded decode validation | S04, S05, S06 | Adapter capabilities/build identity; incremental output; stdout/stderr containment; full versus sampled decode coverage and concealment caveats; fake-backend failure cases |
| S10 | AVC/AAC configuration, color/HDR and producer evidence | S04, S05 | NAL framing and parameter history, ASC variants, raw color/SEI evidence/conflicts, literal producer claims distinct from inferred hypotheses |
| S11 | Optional frame stepping | S09, S10 | Presentation-identity mapping, decode-forward seek, bounded surfaces, repeated timestamp/field/edit cases, hide/release behavior, explicit color-conversion labeling |
| S12 | Motion-vector/debug dependency capability spike | S11 | Actual frame-associated vector side data from selected build; unsupported path honest; no exact-reference claim from vector direction; decide isolated native interop cost |
| S13 | Recovery plan selection and preservation evaluator | S06, S07, S09, S10 | Evidence-backed alternatives; immutable approval or bound policy authorization; preservation ledger; source/candidate comparison; job/publication fault model |
| S14 | First conservative remux/faststart candidate workflow | S13 | Explicit supported-track/metadata scope, owned scratch, no overwrite, reparse/decode/ledger evaluation, crash/disk/source-race tests; no blanket "lossless" label |
| S15 | Narrow native container writer and deterministic repairs | S13, S14 | Documented supported rewrite subset, offset fixpoint/`co64` transitions, unknown-offset refusal, golden and round-trip/mutation evidence |
| S16 | Dependency-aware damaged-range salvage | S10, S13, S14 | Verified supported restart/configuration boundaries, dependency loss, explicit gap/A-V policy and uncertain intervals; no "next I-frame" shortcut |
| S17 | Reference compatibility assessment and untrunc workflow | S10, S13, S14 | Pinned adapter; wrong-reference controls; borrowed config/timing/speed disclosed; candidate evaluated independently of backend success |
| S18 | Fingerprint/reference-ranking research | S10, S17 | Feature provenance, unknown/out-of-distribution outcome, remux/stripped/copied tags, held-out device/settings evaluation; no authenticated-encoder claim |
| S19 | Bounded no-reference/boundary-recovery research | S10, S13, S16 | Constrained experiment in research document; frozen baselines, negative controls, ambiguity and resource limits; go/no-go decision, not mandatory shipping |
| S20 | Explicit last-resort transcode workflow | S13, S14 | Operator-approved representation/timing/color policy, original retained, concealment/synthetic content and metadata changes reported |
| S21 | Named target profiles and stable process-contract packaging | S07 plus capabilities required by each profile | Real target/version matrix; no general "streaming ready"; request/result/event compatibility, deployment and license review |
| S22 | Decoded color-consistency checks | S09, S10 | Native-plane sampled/full scans; coverage and warning evidence; known mistagged fixtures and valid excursions; no automatic retagging from extrema; works without preview |
| S23 | Reusable recovery profiles and constrained unattended jobs | S10, S13, S14 | Typed strategy settings, hint/required-source distinction, recorded effective config, versioned preauthorization and required postchecks; unknown/conflicting matches return needs-review |

S08, S09 and S10 can proceed independently once their prerequisites hold.
S11/S12 need not block the first writer release; reliable evidence and comparison
do. S18/S19 are research branches, not gates preventing a useful workstation.
An early remux spike can inform S13, but its output must not be shipped as a
trusted repair before S13 acceptance is implemented.

S14-S17 are initially limited to their supported classic-MP4 operations.
Fragmented input/output requires S08 plus fragment-aware comparison and
operation-specific writer fixtures; S08 alone is not writer qualification.
Even an externally remuxable fragmented file stays ineligible until those gates
are met.

S16 initially means conservative progressive-AVC range salvage beginning at
verified IDRs with valid parameter state, not a complete dependency graph.
Broader recovery requires an explicit reference-state implementation. Cover
missing reference B pictures, open GOPs without a subsequent IDR, long-term
references across nominal GOPs and truncated field pairs; abstain where safe
boundaries cannot be established. S12 vector support does not meet this burden.

S22 is independent of preview/MVs and should join deep inspection, not wait for
repair. S23 initially uses a narrow reviewed detector/profile set; S18's broader
fingerprint research is not a prerequisite. Additional strategies become eligible
only after their own gates (S15-S20 as applicable). A prior successful job/profile
does not bypass current source validation, candidate checks or permitted-loss rules.

## 4. Release gates

| Gate | Required scope | Must not claim |
|---|---|---|
| R0: inspection alpha | S00-S07, lifecycle/resource and status-honesty fixtures | Complete bitstream/decoder validation, arbitrary MP4 support |
| R1: deep inspection | R0 plus released parts of S08-S11/S22; explicit support matrix | Missing side data means no vectors; decoding means no damage; extrema prove intended range |
| R2: conservative output | S13-S14, preservation/publication tests and distribution decisions | All metadata preserved without evidence; process success means repaired |
| R3: advanced recovery | Each of S15-S17 independently meets its operation policy | Same camera guarantees reference compatibility; plausible timing is original timing |
| RX: experimental | S18/S19 with bounded opt-in UI, measured gain and negative controls | Universal repair, calibrated confidence without calibration, silent fallback |
| RA: unattended recovery | S23 plus the gate for each allowed strategy | Recognized producer guarantees repair; unknown evidence may be silently guessed |

Transcode is independently gated by S20; it is never smuggled into a preservation
workflow. A feature can remain unavailable when prerequisites or comparison
coverage are missing even if an external executable happens to accept the file.

Before R2, demonstrate three distinct outcomes: accepted unknown preservation
remains unknown salvage; an incomplete required check does not meet its policy;
failed source coherence, artifact ownership or no-overwrite blocks publication
regardless of approval. Candidate mutation/substitution after evaluation
invalidates that evaluation; only its exact evaluated revision can be published.

## 5. Acceptance matrix

| Area | Focused cases | Required outcome |
|---|---|---|
| Box parsing | Truncate at each header/field edge; sizes 0/1; `uuid`; nested overflow; huge counts | Bounded termination, exact evidence location, no allocation based solely on declaration |
| Byte/sample mapping | `stz2` odd counts, constant `stsz`, malformed `stsc`, config changes, `co64`, duplicate tables | Preserve contradictions and partial maps; never manufacture complete coverage |
| Time | Negative `ctts`, VFR, duplicate PTS, large accumulations, zero timescale, empty/repeated/non-unit edits | Correct supported rational mapping or explicit limitation; no blanket PTS monotonicity error |
| Large files | Sparse and real 8+ GiB; offsets around 2^31 and 2^32; count products near integer limits | No signed narrowing/wrap; targeted synthetic tests supplement realistic movies |
| Fragmentation | Inherited defaults, negative data offset, multiple `traf`/`trun`, overlaps, missing init/`tfdt` | Correct scope-specific results; MSE-only rules not universal corruption |
| Codec | Multi-slice/field AVC, 1/2/4-byte NALs, SPS/PPS changes, reference B/open GOP, AAC variants | Distinct sample/picture identities; unsupported dependency/configuration states explicit |
| Color/provenance | Container/VUI conflicts, changing HDR SEI, stripped/copied encoder tags, unknown device | Conflicts retained; no invented producer/HDR certainty |
| Decoded color | Known limited/full mistags, valid super-white/ringing, low-contrast full range, bars/graphics, 8/10-bit, HDR, normalized backend output, concealed frames | Scoped excursion measurements and calibrated suspicion/abstention; no extrema-only retag or implicit pixel conversion |
| Headless transport | Spaces/Unicode paths, large settings, duplicate/unknown fields, changed request/profile, invalid/missing output handles | Validated pinned config; no shell/console/modal; result/exit contract and no secret parameter dumping |
| Process containment | Crash, stalled/modal backend, responsive heartbeat but no progress, disconnect/cancel, child stderr flood | Caller/GUI survives; deadlines kill owned work, no accepted artifact from incomplete result |
| Logging | Same GUI/headless job, initialization failure, missing file, full disk, broken/slow stdout, debug flood, sink/source alias | Same semantic event codes; bounded output with recorded dropped debug counts, required audit retained or acceptance blocked |
| Automation | Wrong/copied producer tag, conflicting hint, incompatible reused params, disallowed loss, failed postcheck | Skip/refuse/review-required without dialogs; fingerprint never substitutes for preconditions |
| Decoder | Corrupt reference, concealment, reordered output, unsupported side data, crash/hang | Coverage and uncertainty survive output; owned worker termination and unavailable state |
| Evidence revisions | Pause/cancel between table writes while querying; unrelated new observations | Coherent pinned pages/findings/plans; published partial generations never change meaning |
| Retention/reopening | Storage pressure with active old revision; dispose unhashed source, modify in place and reopen | Retained records stay coherent or cursor explicitly expires; unverified reopened bytes get a new revision |
| Session lifetime | Two readers, close/dispose, cancel one, source replacement | Documented lease behavior; no use-after-dispose, source drift or leaked handles |
| Preservation | Deliberately change one of payload/order/timing/edits/track/color/rotation/metadata | Ledger detects supported changes and cannot overstate preservation |
| Approval semantics | Change evaluator/version/normalization after approval | Use exactly approved semantics or refuse; never silently substitute |
| Recovery | Known-original mutations, two indistinguishable damaged timing cases, wrong references/random bytes | Ground-truth scoring where available, ambiguity/abstention otherwise |
| Publication | Full disk, revoked access, hard-link alias, existing/raced destination, crash at each transition | Zero original writes/overwrites; interrupted candidates never upgraded to accepted |
| Candidate continuity | Modify/substitute evaluated candidate before promotion or during cross-volume copy | Invalidate evaluation or maintain protected identity; never publish different bytes under the old result |
| Early report export | Source/alias output path, destination race, oversized report, interrupted serialization | No original/existing-file overwrite; incomplete write never presented as a completed report |
| UI/RDP | Fast scroll/filter, repeated edits/timestamps, stale pages, hide preview, disconnect/reconnect | Stable identities, bounded resources, no paint-time I/O or unwanted preview work |

Every rule records the property-specific oracle and shared tool dependencies.
Use source-known media and hand-auditable structures, not just agreement with
FFmpeg-generated expected output. A non-shared parser corroborates supported
container claims; actual decoder/player runs corroborate named behavior, not
historical correctness of inferred timing.

Property-based mutation and fuzzing should target the bounded parser and later
writer predicates, with reproducible seeds and budgets. Fuzz success is not a
conformance proof. Maintain a regression for each found failure rather than
attempting maximal theoretical coverage before a usable slice.

## 6. Resource and RDP budgets to measure

These are provisional prototype gates, not achieved metrics. Record CPU, storage,
OS edition/build, memory, backend versions, RDP settings and cold/warm state.
Use a 4-core/16 GiB local-SSD reference configuration plus the real operator setup.

| Metric | Proposed target / measurement |
|---|---|
| Initial file facts | Warm p95 <=2 seconds for bounded facts; track discovery/indexing/completion measured separately |
| Cached navigation | Local application p95 <=100 ms; measure remote user-visible latency separately |
| Progress | At most 5 updates/sec; no per-sample repaint |
| Inspection memory, preview off | Managed live heap <=512 MiB and process private bytes <=1 GiB as initial spike targets; record working set separately |
| Retained growth | No continuing retained-memory trend after caches fill during 30 minutes of repeated navigation |
| Workers/preview | Separate explicit native/process/surface budgets; aggregate limits enforced, not hidden behind managed-heap numbers |
| Cancellation | Cooperative p95 <=2 seconds; owned-worker escalation deadline 5 seconds in tested workloads |
| Disk | Per-operation estimate and quota for index, scratch, candidate and final-copy overlap; runtime exhaustion is partial/failure |
| Expensive concurrency | One expensive job initially; UI queries remain independent and bounded |
| Experimental search | Research caps of 64 MiB region / beam 16 / 1,000 decoder trials / 60 seconds, measured before changing |

Test head- and tail-located `moov`, huge metadata, long recordings, many small
samples, rapid navigation and repeated preview enable/disable. An 8 GiB file
alone is not a proxy for high record count or pathological declared sizes.
Record cold-cache behavior without pretending the two-second triage target
includes an entire file hash or full video decode.

Define a representative RDP resolution, latency and bandwidth profile with the
operator before asserting remote responsiveness. Avoid new theme/animation
dependencies; optimize measured repaint and frame-transfer behavior first.

## 7. Specialist review reconciliation

Three independent initial reviews were reconciled into the documents, then all
three specialists reviewed the written plan in a second round. They assess a
proposal, not working code.
That historical review predates the 2026-11-01 process/logging/color revisions; those changes
are not represented as specialist-reviewed or executable validation.

| Reviewer | Main challenge | Applied design response |
|---|---|---|
| DDD/VSA | Session aggregate mixed domain state with live resource ownership | Application session plus operation-owned source leases; small recovery state machine |
| DDD/VSA | A revision number alone does not make incremental tables coherent | Unpublished generation, atomic immutable descriptor and dependency-pinned queries/plans |
| DDD/VSA | Core could become a canonical-model dumping ground | Tiny shared values; results/ports live with consuming Engine slices |
| DDD/VSA | Custom disk format too early | First bounded structure slice, then measured packed-index/SQLite spike |
| Skeptical QA | "Verified" could erase metadata/timing uncertainty | Operation-specific preservation ledger; execution, coverage and disposition kept separate |
| Skeptical QA | File ID/hash alone does not establish a coherent snapshot | Stable acquisition contract, lease/snapshot requirement and publication race tests |
| Skeptical QA | Playable output can be confidently wrong recovery | Source-known scoring, wrong-reference negatives, unknown denominators and abstention |
| Skeptical QA | Bounded channels do not bound retained bytes or total work | Global resource reservations, per-record/work limits and one expensive job initially |
| MPEG | Original timing may be unrecoverable; untrunc may borrow/change timing | Separate recovered bytes, configuration and chronology; disclose inference/speed changes |
| MPEG | I-picture, vector arrow and POC are not sufficient dependency/time evidence | Separate partial dependency model; verified restart boundaries; POC not used as time |
| MPEG | Fragment/profile, AAC priming/preroll and HDR provenance can be flattened | Distinct fragment slice, explicit time mappings and per-source/range metadata |
| MPEG | Research results do not prove full MP4 recovery | Narrow AVC experiment, held-out baselines and explicit kill gates |

Where recommendations differed in sequencing, choose inspection-first without
requiring full fragmentation, frame preview or motion vectors before a useful
classic-MP4 release. Keep those visible roadmap commitments, not hidden omissions.
Repair safety and evidence comparison, unlike preview, are mandatory writer gates.

Second-round refinements are incorporated: evidence retention/expiry; new source
revisions for unverifiable reopening; frozen evaluator semantics; S01 report
export safety and partial coverage; non-waivable safety; candidate continuity
through publication; conditional fragmented-writer gates; a defined conservative
AVC salvage subset; and primary-source NVENC/libx264 research.

The plan reviewers supported bounded S00/S01 development with those conditions.
On 2026-12-05, the MPEG/streaming, skeptical QA and DDD/VSA reviewers also examined
the phase-2 implementation. Follow-up fixes enforce streaming report-size limits,
clear/reload uncached GUI selections, and await analysis before releasing its source
and log. MMCO 5 POC-reset comparison boundaries now have explicit partial coverage;
this is not a claim of full decoder validation. Automated engine, process and
desktop checks exercise the implemented scope, not unimplemented recovery.
Windows 10 qualification and RDP/long-session measurements remain outstanding.

## 8. Next implementation boundary

The phase-2 read-only classic-sample/header slice and the phase-3 S08 slice
(self-contained fragmented files) are implemented. S08 resolves tfhd/trex
inheritance, base and run data addressing, tfdt continuity, multiple trafs/runs,
cut fragments and the missing-init state; `fragment.cmaf-*` rules apply only
under a declared CMAF brand. Still outside S08: joining separate init/media
segments, traf sample groups, sidx/mfra cross-checks, encrypted fragments and
`imda`. Qualify both slices on representative uploaded media and resolve the
Windows/runtime release target before claiming deployment compatibility.
Isolated decode validation (S09) is implemented as an optional, explicitly
requested check: recorded tool/build identity (SHA-256, version banner,
configuration, decodable codecs, optional pin) established inside the analysis
under its time limits, streamed and bounded output,
time-limit/stall/flood/crash/cancellation containment in an owned job, stream
matching by unique track ID only, a packet-by-packet cross-check of FFprobe
against the native index, and full versus sampled decode coverage. A decode
without messages is complete coverage that says it is not proof of undamaged
data; it is never a finding-free "pass". Exit code zero alone completes nothing:
probe output must have been understood to its end, a tool's pipes must have been
drained, and a decode must have reported output. Sample windows are placed in the
stream's own timeline and counted only when they produced output. Still outside S09: hardware decoders,
decoded-pixel/audio-level checks (S22), frame access (S11), timestamp
comparison with FFprobe, remux ports, and pinning the integration tests to one
committed FFmpeg build (they run against whichever build is present and are
skipped without one). The header checks alone still decode nothing. Do not start a repair writer without its
preservation evaluator, candidate validation and publication gates; fragmented
writers additionally need fragment-aware comparison (see section 3).
