# Product plan

Status: product roadmap, revised 2026-11-01. The bounded read-only header
inspection slice is implemented; see README for actual capabilities. Decoder,
color, recovery and corpus experiments remain future work.
See [research](research.md) for evidence and [delivery](implementation-plan.md)
for gates; phase labels below are not completion claims.

## 1. Product position

Build an operator workstation that connects **bytes -> container structure ->
sample timing -> codec observations -> decoded observations -> findings ->
explicit recovery candidates**.

Its differentiator should be this connected, explainable evidence, not another
collection of FFmpeg command buttons. Reuse established decoders and recovery
tools where useful; own the inspection model, diagnostic reasoning, provenance,
comparison, and safety policies. Do not implement a new video decoder.

An operator should be able to answer:

1. What could be inspected, and what is still unknown?
2. Where is the problem, in bytes, track/sample identities, and relevant times?
3. Is it a container defect, a damaged coded stream, a decoder workaround, or a
   target-player compatibility concern?
4. What can be recovered without changing compressed media? What would require
   dropping content, changing timing, substituting configuration, or transcoding?
5. What did each attempted recovery actually retain, lose, or infer?

The original and any reference recordings remain read-only. A usable recovery
can still be incomplete, have incorrect inferred timing, or contain concealed
damage. "Decodes" and "matches the intended original" are different claims.

## 2. Scope and feature ladder

| Capability | First useful boundary | Later depth |
|---|---|---|
| Local file intake | One completed, seekable MP4; read-only inspection without external tools | Explicit source sets for init/media segments; no implicit network fetches |
| Box and field browser | Bounded box scan, unknown boxes, sizes, versions, flags, raw bytes, cross-links | More registered and vendor boxes; narrowly scoped resynchronization hypotheses |
| Tracks and sample tables | Classic self-contained AVC/AAC MP4, raw timing and sample-byte mapping | Fragment resolution, edit/presentation mapping, additional codecs |
| Diagnostics | Structural/index checks, applicability and coverage | Bitstream checks, full decode, named compatibility profiles |
| Virtual navigation | File tree plus paged track/sample list with synthetic time buckets | NAL/access-unit and decoded-frame views, bounded dependency neighborhoods |
| Statistics | Measured sample sizes, durations, track/container bitrate distinction | Windowed rates, GOP distributions, drift, damage maps, startup/interleave analysis |
| Color/HDR | Declared container/configuration values with provenance and unknown states | Per-range VUI/SEI changes, conflicts, static/dynamic metadata inspection |
| Producer clues | Literal metadata, brands, muxer/encoder strings, configuration summaries | Ranked fingerprint hypotheses and compatible-reference suggestions |
| Frame preview | Optional backend, next/previous presentation frame, resize/hide | Accurate side-data identity and motion-vector overlay |
| Conservative output | Explicitly approved candidate remux/faststart with preservation inventory | Narrow native table/offset repair after writer safety gates |
| Content salvage | Not part of the first inspection release | Dependency-aware range extraction and explicit A/V timeline policy |
| Missing metadata | Diagnose missing/truncated `moov`, identify surviving evidence | Reference-assisted reconstruction; constrained no-reference experiments |
| Process integration | Windowless worker, structured job/result files, same engine/events as GUI | Local duplex pipe for interactive queries; constrained profile-based automation, no embedded assembly requirement |
| Reporting | Local human-readable and versioned machine-readable evidence report | Candidate comparison, optional bounded diagnostic bundle with explicit privacy consent |

Initial support is deliberately asymmetric: a file may be inspectable without
being eligible for validation at every layer or for any safe repair.
Recognize fragmentation, encryption, external data references, unsupported sample
entries, and unsupported QuickTime extensions early. Show their bytes and the
coverage limitation; do not mislabel them as corrupt just because a handler is
missing. Repair of encrypted content, live/growing inputs, arbitrary MOV variants,
and separated streaming segments is outside the initial release.

Full HLS/DASH packaging, playback controls, a theme framework, cloud upload,
automatic tool downloading, and universal codec repair are not initial goals.

## 3. Inspection is a ladder, not a single green light

| Mode | Work | What it does not establish |
|---|---|---|
| Triage | Bounded headers, inventory, obvious truncation/offset issues | That all payload bytes or frames were checked |
| Container/index | Resolve supported tables and ranges, timing and relationships | That compressed content is decodable |
| Bitstream | Inspect supported AVC/AAC configuration and syntax | Full codec conformance or decoder reference correctness |
| Decode | Attempt selected ranges or the entire supported stream; retain warnings | Correct original pixels, absence of concealment, or all-player compatibility |
| Target profile | Apply named, versioned ingest/player constraints | General "streaming readiness" or certification |

Every result shows scope: streams, byte/sample/time ranges, rule/backend version,
completion, exclusions, and remaining work. Distinguish not run, unsupported,
blocked by missing evidence, cancelled, exhausted budget, and completed.

Diagnostics distinguish format rules, implementation limitations, interoperability
recommendations, and heuristic suspicions. A packet-order PTS decrease is not, by
itself, evidence of corruption: reordered pictures are normal. Do not recommend
timestamp regeneration merely because a flat list looks unsorted.

Progressive-download optimization concerns such matters as metadata placement and
interleaving. It does not certify CMAF, HLS, DASH, segment independence, or a
particular decoder profile.

## 4. Operator experience

Use native WinForms controls, flat solid colors, text plus small icons, keyboard
navigation, explicit refreshes, and no animation. No embedded browser or GPU
requirement for basic inspection.

```text
Open | Analyze [scope] | Plan recovery | Compare | Export report | Cancel
Source identity / size       Coverage / phase / progress / resource use

Structure / Tracks     | Summary | Findings | Samples | Codec | Recovery
  file                 | Virtual table: selected track/range/order/filter
    moov               | [00:12 - 00:13)   (synthetic time bucket)
      trak ...         |   sample #...   DTS   PTS   size   status
    mdat               |   sample #...
                       | [00:13 - 00:14)
-----------------------+-----------------------------------------------
Selected field: raw value, interpreted value, explanation, evidence links
Optional preview [show/hide] [previous] [next] [vectors] [size]
```

Two coordinated navigation structures, not one fictitious physical tree:

- **File structure:** real boxes and byte ranges, lazy children, table pages,
  sample-to-chunk/offset links. `mdat` is not expanded into millions of nodes.
- **Media structure:** track -> bounded time ranges -> synthetic seconds -> sample
  or frame observations -> requested codec details. Toggle raw decode order,
  composition order, and movie presentation order; label the chosen time domain.

Time bucket boundaries use exact rational comparisons, including negative time.
Unknown/unmappable time gets an explicit bucket. A picture or audio sample spanning
a boundary is one identity with interval links, not duplicated media. Repeated
edits can produce several presentation occurrences of the same sample.
Virtual row indexes are view positions, never durable media identities.

Native `TreeView` is for the small/lazy navigation tree, not the full sample set.
The large table uses an owner-data `ListView` or virtual `DataGridView`, chosen
by a spike. Do not assume native grouping or a third-party tree-grid solves
virtual hierarchy. Use explicit synthetic rows or a time-range navigator with
a paged table; the spike must demonstrate expansion, search, sorting, selection,
accessibility, and bounded memory at the intended scale.

On selection, show a persistent explanation pane, not only a tooltip:

| Field example | Operator explanation |
|---|---|
| `stco` / `co64` entry | Where a chunk starts in this source; link to target bytes and mapped samples |
| `stts` run | How many consecutive samples share a decode duration; not a frame-rate guarantee |
| `ctts` | Offset from decode time to composition time; signedness depends on box version |
| `stss` / sample flags | Container random-access/dependency signaling; show separately from codec evidence |
| `elst` | Mapping from track media time into movie presentation, including empty edits |
| `avcC` | Decoder configuration and NAL-length framing; not an encoder identity certificate |
| Color transfer code | Declared transfer characteristic and its source; not a measurement of the picture |

A finding presents a short explanation and a specific action, then expandable
technical details: raw values, expected relationship, pointer arithmetic,
affected ranges, conflicting evidence, and the precise repair preconditions.
Keep rule identifiers stable so reports, UI help, and API consumers agree.
Never reproduce proprietary specification text as a help database.

## 5. Frame, color, and statistical views

Preview is for inspection, not playback. Next/previous means presentation order;
decode from an appropriate earlier random-access point and retain only a bounded
frame window. A long or damaged GOP may make stepping expensive: show work and
allow cancellation rather than guessing a nearby frame. Match the preview to an
explicit decode-run/frame identity, not a floating-point timestamp alone.

Hiding preview stops preview jobs and releases surfaces. It does not cancel a
separately requested deep validation. Set a modest preview-size default for RDP;
full-resolution inspection is explicit. No automatic thumbnail generation.

Report primaries, transfer, matrix, range, bit depth, chroma format/location,
aspect ratio, crop/rotation, and available mastering/content-light/dynamic HDR
metadata with provenance and applicable intervals. Container, parameter-set,
SEI, and decoder reports may disagree. Missing metadata is not proof of SDR;
BT.2020 alone is not proof of HDR. A tone-mapped/SDR RDP preview is not an HDR
reference monitor. Record the preview conversion separately from source facts.

Color validation must also compare **declarations with decoded sample evidence**,
not merely list metadata. Show these findings in the ordinary warnings panel;
a histogram/graph is not required.

For ordinary 8-bit limited-range YCbCr, nominal luma is 16-235 and chroma 16-240,
not 16-255; full-range 8-bit codes span 0-255. Ten-bit nominal limited ranges are
64-940 and 64-960 respectively. Interpret components, bit depth and signal model
before applying thresholds; these are not universal RGB/HDR validity rules.

Offer a bounded sampled scan and an explicit full scan of decoded native planes
**before** scaling, RGB conversion, range expansion, tone mapping or preview.
Record pixel format/depth, active picture region, decoder/filter settings,
frame identities, sample selection and coverage. If a backend silently normalizes
range or cannot supply unchanged code values, that check is unavailable, not passed.
Preview can remain hidden throughout.

Use min/max, percentile summaries, proportions outside nominal bounds and
persistence across frames/scenes, not one extreme pixel. Compression ringing,
super-white/sub-black content, bars, fades, graphics, corruption and concealment
can produce misleading statistics. Full-range content need not reach either
endpoint. Even finding 0/255 does not prove that the correct interpretation is
full range. Distinguish a measured excursion from a suspected signaling error.

Examples of warning classes: container/VUI range conflict; sustained range
distribution inconsistent with a declaration; clipping suspicion; midstream
color-signaling change; missing/contradictory primaries/transfer/matrix or HDR
metadata. Conflicts can be directly observed; intended primaries/transfer/matrix
generally cannot be recovered from pixel distributions. Do not invent numerical
confidence until calibrated with owned controls and false-positive cases.

Each warning links declared fields and measured intervals with an explanation,
coverage, alternatives and possible actions. A metadata-only retag and a pixel
range conversion are different repairs. Retagging can fix a known wrong tag but
can misinterpret correctly tagged content; conversion changes samples and may
clip or double-expand values. Statistics alone never authorize either. Preserve
container/bitstream consistency and recheck the selected policy after changes.

Motion vectors are codec decoder/debug observations, not optical flow or an
exact reference-picture graph. If the selected backend cannot export trustworthy
frame-associated vectors, show unavailable. A full relationship view needs
separate dependency analysis; I/P/B labels and nearby timestamps are insufficient.

Bitrate views separate declared `btrt`/metadata values from measurements. State
the denominator and time domain: sample payload bytes versus total file bytes,
whole-track average versus fixed/sliding windows, and known versus inferred
duration. Include audio, overhead, bursts, and interleaving. Do not turn sample
size spikes into corruption findings without additional evidence.

## 6. Recovery experience

An automatic **analysis** can propose a ranked sequence of applicable strategies.
It must not launch every tool/flag combination, silently replace the input, or
escalate to content loss/transcoding.

Before execution, the plan shows exact input/reference identities, required
evidence, tool/build versions, stream and metadata inventory, timing policy,
expected/possible loss, unknowns, scratch/output estimates, and stopping budgets.
Approval binds that plan revision. Changed evidence or strategy requires new
approval, unless execution stays entirely within an explicit caller-supplied
automation policy (architecture section 9). Fingerprints can suggest a workflow;
they cannot guarantee a working or faithfully recovered video.

Candidate outcomes are separate:

- Candidate created, awaiting evaluation.
- Rejected or incompletely evaluated, with reason.
- Meets the named output policy for the checked scope.
- Explicitly accepted salvage, with retained/lost/uncertain ranges.

The candidate remains a separate artifact with its report. A successfully exited
process is not an accepted repair. Unknown original duration or sample count
means recovery percentage is unknown, not 100%.

## 7. Confirmed direction and remaining decisions

The user confirmed **Windows 10 22H2 x64**. The implementation now targets .NET 11
STS (upgraded from .NET 10 LTS); verify it on that target before claiming compatibility. Microsoft's current
support tables distinguish specific Windows 10 LTSC/Enterprise releases; runtime compatibility and vendor
support are not interchangeable. Do not silently substitute Windows 11 only.

The user accepts tools in different assemblies where necessary. This approves
modularity, not a particular binary redistribution or installer policy. Recommend
small managed adapters and separately versioned native tools; measure a framework-
dependent package against a larger self-contained alternative. A WinForms
framework-dependent deployment requires the Desktop Runtime, not just .NET Runtime.

The requested recovery UX is **proposed workflows with evidence/data that help
the operator choose**. Present alternatives, reasons, prerequisites and loss
tradeoffs; require approval for the selected plan or an explicit bounded
preauthorization policy. Reusable settings can prioritize a suspected producer
and previously successful parameters, but every input must satisfy the strategy's
preconditions and every candidate must satisfy its acceptance policy. Uncertain
headless work returns review-required rather than displaying a prompt.
Lossy salvage and transcode are never implicit fallbacks.

External use is always a separate process, not loading this application/media
libraries into another application. Headless startup creates no console/window.
GUI and automation share logging, including startup failures, input checks,
findings, tool operations, user decisions and timestamped outcomes; callers
choose stdout or a file. Categories separate application/media activity while
ordinary levels control verbosity. See architecture sections 9-10.

Application license, native-tool redistribution, exact Windows editions, and
named compatibility targets remain open. These are explicit delivery gates, not
reasons to postpone bounded read-only design.
