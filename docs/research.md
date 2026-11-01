# Research and feasibility

Research dates: 2026-10-31 and 2026-11-01. Public primary sources and upstream implementations
were inspected; no media, decoder, recovery experiment, benchmark, or conformance
test was run. This is an evidence-based starting point, not completed standards
research. Links to moving branches must be pinned before adopting behavior.

The MPEG reviewer resolved the examined upstream revisions as:

- FFmpeg: `6d1bfd760916ab52814b950692d1c1635d29f3c7`
- anthwlock/untrunc: `9d86ec9ef2ffed1bf8131abe80742c0574db52b6`

## 1. Findings that materially change the design

| Finding | Consequence | Evidence |
|---|---|---|
| A missing `moov` can remove information not recoverable from coded pictures | Recover bytes/configuration/timing separately; original cadence, edits and sync can be unknowable | S1-S3, S17 |
| untrunc is not restricted to clean end truncation | Evaluate its unknown-byte scanning and invalid-size behavior rather than caricaturing its scope | S1-S2 |
| untrunc may repeat reference durations/composition patterns or adjust speed | Report borrowed timing and speed changes; "same camera" is not sufficient reference validation | S2 |
| `genpts` and `discardcorrupt` are not general repair algorithms | Do not offer them as magic fixes for missing `moov` or unsafe dependencies | S3, S11 |
| Decoders may conceal damage and still output pictures | Keep warnings, error flags, coverage and unknown concealment status; exit zero is insufficient | S10 |
| I/P/B type and exported vectors do not establish a complete reference graph | Stage dependency analysis separately; label partial evidence | S8, S12 |
| Relocation can overflow 32-bit offsets and enlarge tables | Native faststart needs real writer logic and `co64` transition fixtures | S13 |
| Public malformed samples do not have a blanket redistribution license | Track sample rights independently of software licenses | S6, S18 |
| Published fingerprint/recovery experiments are narrower than full MP4 restoration | Use them to form bounded experiments, not to promise universal automatic recovery | S16-S17 |

Two files can contain the same elementary video bytes but different container
durations/edits. Removing the distinguishing metadata can leave indistinguishable
damaged inputs. No amount of decoder acceptance can then prove which original
timeline was correct. This is an information limit, not just an implementation
challenge.

## 2. Standards and rule authority

Obtain lawful access to the editions needed for implementation. Record an edition,
amendment/corrigendum status, verified clause, and rule applicability in a rule
catalog; do not invent clause numbers from source comments or summaries.

| Reference | Purpose | Research status |
|---|---|---|
| ISO/IEC 14496-12 | BMFF structure, sample tables, fragments, timing and extensibility | Registry identification verified; authoritative full-text rules/edition audit still needed |
| ISO/IEC 14496-14 | MP4-specific binding | Identified in MP4RA; full-text review pending |
| ISO/IEC 14496-15 | AVC/NAL-structured video carriage and sample entries | Identified in MP4RA; full-text review pending |
| ISO/IEC 14496-3 | AudioSpecificConfig and AAC behavior | Full-text/edition review pending |
| [ITU-T H.264](https://www.itu.int/rec/T-REC-H.264) | AVC syntax, VUI/SEI, picture order, decoder reference processes | Official catalogue verified; no claim of complete normative review |
| [ITU-T H.273](https://www.itu.int/rec/T-REC-H.273/en) | Primaries, transfer and matrix code points | Catalogue lists July 2024 in force; use normative text for interpretation |
| [MP4RA](https://mp4ra.org/references) | Registered brands, boxes, codecs and specification pointers | Registry, not a substitute for the referenced specification |
| [W3C MSE BMFF byte-stream note](https://www.w3.org/TR/mse-byte-stream-format-isobmff/) | A specific initialization/media-segment compatibility profile | Useful target rules, not universal BMFF validity |

Initial broad search summaries returned inconsistent ISO URLs/edition claims.
They are deliberately not used as authority here. Some publisher pages were
inaccessible during retrieval; do not turn that into a claim that all relevant
standards are unavailable or freely available. Public reference software and
FFmpeg behavior help interoperability research but cannot certify conformance.

## 3. Required malformed and unusual input coverage

### Container and timing

Implement classic sample mapping deliberately: `stsc` runs and one-based sample
description selection; constant and per-entry `stsz`; 4/8/16-bit `stz2` including
odd nibble counts; `stco`/`co64`; `stts` and version-sensitive `ctts`; `stss` and
other dependency/group signaling; multiple `stsd` entries/configuration changes.
Reconcile declared totals without erasing disagreements.

Preserve declared and available extents, unknown boxes and unreferenced payload.
Test truncated/extended/zero sizes, `uuid` headers, parent bounds, duplicate
tables, huge counts, overflow and excessive nesting. Plausible text such as
`moov` inside `mdat` is not a trustworthy new top-level box.

Fragment indexing is a separate slice: resolve `trun`/`tfhd`/`trex` defaults,
explicit zero versus absence, first-sample flags, description selection, signed
data offsets, base-offset rules, 32/64-bit `tfdt`, multiple runs/tracks,
overlap/gaps and truncated final samples. Missing init data can leave configuration
and timescale unknown. MSE's `tfdt`/addressing rules must not become unconditional
BMFF errors. Physical fragment order and presentation order remain separate.

Edit mapping uses movie-timescale durations and media-timescale positions.
Support or explicitly decline empty/repeated edits and non-unit rates. Handle
negative composition offsets, VFR, decode-only pictures and B-frame edit edges.
AAC priming, trailing padding and seek preroll are distinct; neither 1024 nor
2112 is a universal encoder delay.

### AVC and AAC

AVC in MP4 normally uses length-prefixed NALs, with length width from active
configuration. Annex B start-code scanning is not an MP4 sample parser. Validate
1/2/4-byte framing, sample bounds, multiple slices/non-VCL NALs, SPS/PPS IDs and
changes, and configuration availability. Distinguish `avc1`/`avc3` carriage rules
after verifying the relevant binding specification.

An intra picture need not be an IDR. Open GOPs, reference B pictures, long-term
references, reference-list modifications, field pictures and recovery-point
signaling make salvage boundaries and dependency graphs nontrivial. Header-level
reference lists are not proof of the references actually used. POC is not time.

MP4 AAC is normally raw access units plus AudioSpecificConfig, not an ADTS stream
with convenient sync words. Frame length, SBR/PS, sampling frequency and channel
configuration must be interpreted from supported configuration, not guessed from
the codec name. Unsupported variants remain visible rather than falsely invalid.

### Color and producer evidence

Retain `colr`/ICC, container mastering/content-light boxes, VUI/SEI values and
decoder defaults separately. Make configuration/metadata changes visible over
time. Raw code points and unknown values survive parsing. Rendering conversions
are not source evidence.

Producer clues should be separated into encoder, muxer, device, application and
last-processing hypotheses. Examine literal tags, x264 identification/options
SEI, brands/box ordering, interleaving, timescales, parameter-set choices, GOP
statistics and available vendor metadata. Values may be copied, removed or
overwritten by remuxing. Do not assert NVENC/x264 identity, presets, CRF, bitrate
mode, lookahead or hardware generation from a generic SPS/GOP pattern alone.

Research common encoder controls as possible explanatory context, not facts
necessarily recoverable from a finished stream. An encoder-options string can
be quoted as an unauthenticated claim; unsupported derivation stays unknown.

### x264 / libx264 / NVENC: what can actually be shown

x264 is a software encoder; `libx264` is FFmpeg's wrapper around it.
`h264_nvenc` uses NVIDIA's hardware encoder. Both emit AVC syntax describing
decoding requirements, not a reliable transcript of the encoding session.
Inspecting AVC produced by NVENC does not require NVIDIA hardware.

| Topic | Documented controls | Defensible inspection result |
|---|---|---|
| Rate control | libx264 bitrate, CRF, constant QP and VBV; NVENC CBR/VBR/constant QP and VBR target quality | Measure rates and parse available QP/HRD evidence; not a unique algorithm or setting. NVENC CQ is not an interchangeable x264 CRF scale |
| Preset/tune | x264 presets/tunes/overrides; NVENC P1-P7, tuning and overrides | Show actual signaled tools/profile/picture structure; do not infer a unique preset or equate encoder-specific names |
| B references/lookahead | x264 `b-pyramid`/`rc-lookahead`; capability-dependent NVENC controls | Parse supported reference-marking evidence; exact lookahead/adaptive decisions are generally unrecoverable |
| SEI/identity | x264 identification/options; NVENC wrapper user-data pass-through options | Literal unauthenticated claims can refer to an earlier encoder; absent strings prove neither origin nor absence |
| Hardware/version | NVIDIA capability queries and build/runtime constraints | Local capabilities describe the installed encoder, not which GPU/driver/SDK produced an input file |

The second-round MPEG research examined NVIDIA SDK 13.1 and FFmpeg's current
encoder documentation. For H.264 NVENC, documented tuning includes `hq`, `ll`,
`ull` and `lossless`; do not advertise HEVC/AV1-only options as AVC features.
Probe the actual installed build rather than assuming every documented option
exists. Windows 10 in an SDK guide does not establish support for every
GPU/driver/backend combination.

Encoder fixtures should retain real encode logs, vary controls independently,
and include stripped/copied SEI. Only compare inferred claims against settings
actually known; ordinary headers/GOP statistics cannot authenticate encoder
hardware or reconstruct every rate-control decision.

## 4. Recovery strategy ladder

| Class | What may be possible | Boundary |
|---|---|---|
| Readable container, packaging issue | Remux or supported faststart with explicit mappings | Can lose metadata/change semantics; preservation must be checked |
| Damaged table, redundant surviving evidence | Narrow table/offset reconstruction | Inconsistent evidence must not be "repaired" by averaging |
| Truncated/corrupt payload with known mapping | Retain supported decodable ranges, restart conservatively | Dependent pictures and A/V timing may also be lost |
| Missing metadata plus compatible reference | Reuse configuration and infer mappings/timing, including an untrunc candidate | Borrowed values are hypotheses; wrong references can look plausible |
| Missing metadata without reference | Infer bounded configuration/boundary candidates in restricted cases | Not generally possible; raw AAC/interleaving/timing greatly increase ambiguity |
| Decodable but irrecoverably damaged representation | Explicit transcode or extraction candidate | Changes representation and may encode concealed/synthesized content |

`discardcorrupt` discards packets already flagged corrupt, not all corruption;
it does not make dependent pictures safe. `genpts` operates after successful
demuxing and does not reconstruct a missing `moov`. Decoder error-recognition
settings are policies to record, not evidence that an unchecked file is valid.

Preserve the original, reference and each candidate as distinct identities.
Choose one candidate policy per approved workflow. Offer competing workflows
with evidence and expected tradeoffs rather than one unexplained "best repair."
See the architecture's preservation ledger and publication contract.

## 5. A realistic experimental recovery program

The novelty worth testing is **explainable constrained hypothesis search**, not
trying hundreds of arbitrary FFmpeg combinations or blindly recognizing magic
bytes. Build a recovery evidence graph of surviving extents, possible sample
boundaries, parameter-set state, syntax consistency and candidate associations.
Keep alternative hypotheses and an abstention outcome.

First experiment: one progressive 8-bit AVC track, known intact SPS/PPS and
NAL-length width, a bounded contiguous region, and isolated length/boundary
damage. No audio interleaving, joint timestamp search or missing-SPS inference
in this experiment. Separate configuration inference into a second experiment
on already delimited IDR data.

Compare deterministic scanning with a small bounded beam. Score hypotheses using
valid lengths, supported syntax/configuration consistency, picture continuity and
decoder observations; do not mistake high entropy or a start-code-like pattern
for proof. Decoder state is expensive and not assumed clonable; establish a
checkpoint/redecode cost model before branching. Keep raw evidence separate from
the chosen candidate. Do not derive original durations from successful decoding.

Provisional per-experiment caps: 64 MiB selected region, beam width 16, at most
1,000 decoder trials, 60 seconds, one worker, explicit memory/scratch quota and
cancellation. These are proposed stop limits, not expected performance.

Use owned intact originals, documented mutations, frozen baselines and held-out
devices/configurations. Include random/adversarial bytes, mixed-source payloads,
wrong but similar references, copied tags, absent parameters, open GOPs and VFR.
Measure sample-boundary precision, bytes/pictures correctly retained, ordering,
configuration and timing accuracy independently. Decoder acceptance alone is
not the success metric. Unknown original totals remain unknown.

Advance only for a reproducible user-valued improvement over pinned FFmpeg and
untrunc workflows on cases each baseline supports. Narrow or stop if gains
disappear on held-out data, confidently wrong boundaries/configurations are
promoted, success depends on concealment or training leakage, or execution
cannot remain bounded. No unsupported high-confidence promotion is acceptable
in the release corpus; this is not a statistical guarantee for all media.

The parameter-recovery paper primarily evaluates one extracted IDR per video,
not complete interleaved A/V restoration. Its average trial count does not
eliminate an expensive tail. Fingerprinting accuracy is dataset-specific and
not a calibrated universal probability. Neither paper justifies promising
autonomous recovery of arbitrary files.

## 6. Corpus and oracle strategy

Use three complementary sources: small hand-auditable fixtures, owned recordings
with pre-damage ground truth and mutation manifests, and legally usable
real-world incidents. Maintain valid-but-unusual controls alongside broken files.

Each check needs an oracle map: property being asserted, independently specified
expected value, tool used for corroboration, shared implementation dependencies,
and known limits. Two wrappers around libavformat are not two independent
container implementations. Evaluate a non-FFmpeg tool such as GPAC/MP4Box,
Bento4 or MP4 reference software for supported corroboration; no such executable
comparison has been performed. Tool majority vote is not truth.

Named upstream starting points inspected by the MPEG reviewer:

| FATE fixture / test | Useful property | Caution |
|---|---|---|
| `mov/invalid_elst_entry_count.mov` | Malformed declaration with bounded parsing | Reference still decodes 48 frames; decoding must not erase the defect |
| `mov/extended_atom_size_probe` | Extended-size header/probe behavior | Test expected offsets separately from implementation agreement |
| `mov/faststart-4gb-overflow.mov` | Offset promotion edge | Tiny hosted fixture, not an actual 4+ GiB I/O stress test |
| `mov/frag_overlap.mp4` | Fragment timing overlap | Preserve raw evidence separately from demux policy |
| `mov/aac-2048-priming.mov` | Priming versus seek preroll | Inspected expected values differ: 2048 versus 1024 |
| `mov-1elist-ends-last-bframe.mov` / `mov-2elist-elist1-ends-bframe.mov` | Edit boundaries and reordering | Do not collapse edits into a single offset |
| `h264/twofields_packet.mp4` | Field-picture packet relationship | Packet count is not universally frame count |
| `mov/vfr-7-12-1-sequence.mp4` | Variable timing | Do not silently synthesize CFR |

Pin definitions and expectations before importing tests. FATE guards FFmpeg
regressions, not complete format conformance or this product's recovery promises.
Its fixture service and the broader MPlayer sample archive are different.

Each asset ledger records origin, hash, consent/license, permitted redistribution
and CI use, codec/muxer settings if known, pre-damage truth, mutations and expected
findings. Public access is not permission to rehost. Keep customer media private;
faces, audio, location, device identifiers and logs can remain sensitive after
corruption. Public CI should use synthetic or explicitly redistributable assets.

## 7. Source ledger

S1-S17 and E1-E3 were examined by the MPEG specialist; P sources were examined in the
parent research. Source inspection is not executable validation.

| ID | Primary source | Claim supported / limitation |
|---|---|---|
| S1 | [untrunc README](https://github.com/anthwlock/untrunc/blob/9d86ec9ef2ffed1bf8131abe80742c0574db52b6/README.md) | Reference recovery and scanning options; not measured success rates |
| S2 | [untrunc track.cpp](https://github.com/anthwlock/untrunc/blob/9d86ec9ef2ffed1bf8131abe80742c0574db52b6/src/track.cpp), [mp4.cpp](https://github.com/anthwlock/untrunc/blob/9d86ec9ef2ffed1bf8131abe80742c0574db52b6/src/mp4.cpp), [main.cpp](https://github.com/anthwlock/untrunc/blob/9d86ec9ef2ffed1bf8131abe80742c0574db52b6/src/main.cpp) | Reference duration/composition reuse, scan behavior and speed option |
| S3 | [FFmpeg mov.c](https://github.com/FFmpeg/FFmpeg/blob/6d1bfd760916ab52814b950692d1c1635d29f3c7/libavformat/mov.c) | Real-world parsing/normalization; implementation, not normative authority |
| S4 | [W3C BMFF byte-stream format](https://www.w3.org/TR/mse-byte-stream-format-isobmff/) | MSE-specific constraints, not all MP4 files |
| S5 | [Apple AAC delay structures](https://developer.apple.com/documentation/quicktime-file-format/using_track_structures_to_represent_encode_delay_explictly) | Edit/sample-group timing; Apple-specific requirements need attribution |
| S6 | [FATE mov.mak](https://github.com/FFmpeg/FFmpeg/blob/6d1bfd760916ab52814b950692d1c1635d29f3c7/tests/fate/mov.mak), [expected results](https://github.com/FFmpeg/FFmpeg/tree/6d1bfd760916ab52814b950692d1c1635d29f3c7/tests/ref/fate), [FATE docs](https://ffmpeg.org/fate.html) | Regression definitions and selected expectations, not executed here |
| S7 | [Bitstream filters](https://ffmpeg.org/ffmpeg-bitstream-filters.html), [AVC conversion](https://github.com/FFmpeg/FFmpeg/blob/6d1bfd760916ab52814b950692d1c1635d29f3c7/libavcodec/bsf/h264_mp4toannexb.c) | Framing/configuration conversion, not forensic preservation |
| S8 | [h264_parse.c](https://github.com/FFmpeg/FFmpeg/blob/6d1bfd760916ab52814b950692d1c1635d29f3c7/libavcodec/h264_parse.c) | Stateful POC and fields, not complete dependency extraction |
| S9 | [AAC decoder](https://github.com/FFmpeg/FFmpeg/blob/6d1bfd760916ab52814b950692d1c1635d29f3c7/libavcodec/aac/aacdec.c) | Configuration-dependent AAC behavior |
| S10 | [frame.h](https://github.com/FFmpeg/FFmpeg/blob/6d1bfd760916ab52814b950692d1c1635d29f3c7/libavutil/frame.h), [h264_slice.c](https://github.com/FFmpeg/FFmpeg/blob/6d1bfd760916ab52814b950692d1c1635d29f3c7/libavcodec/h264_slice.c) | Decoder error/concealment observations; flag absence is not proof |
| S11 | [Format options](https://ffmpeg.org/ffmpeg-formats.html), [demux.c](https://github.com/FFmpeg/FFmpeg/blob/6d1bfd760916ab52814b950692d1c1635d29f3c7/libavformat/demux.c) | Scope of `genpts` and `discardcorrupt` |
| S12 | [extract_mvs.c](https://github.com/FFmpeg/FFmpeg/blob/6d1bfd760916ab52814b950692d1c1635d29f3c7/doc/examples/extract_mvs.c), [motion_vector.h](https://github.com/FFmpeg/FFmpeg/blob/6d1bfd760916ab52814b950692d1c1635d29f3c7/libavutil/motion_vector.h) | `export_mvs` plus `AV_FRAME_DATA_MOTION_VECTORS`; no exact reference-picture identity |
| S13 | [qt-faststart.c](https://github.com/FFmpeg/FFmpeg/blob/6d1bfd760916ab52814b950692d1c1635d29f3c7/tools/qt-faststart.c) | Restricted relocation utility including `co64` promotion |
| S14 | [h2645_sei.c](https://github.com/FFmpeg/FFmpeg/blob/6d1bfd760916ab52814b950692d1c1635d29f3c7/libavcodec/h2645_sei.c) | HDR bitstream metadata handling, not display verification |
| S15 | [x264 encoder/set.c](https://github.com/mirror/x264/blob/master/encoder/set.c) | Identification/options SEI; unauthenticated |
| S16 | [Video source fingerprinting research](https://arxiv.org/html/2201.02949v4) | Original dataset-specific classification study |
| S17 | [Video parameter recovery research](https://arxiv.org/html/2104.14522v3) | Original constrained IDR/configuration recovery study |
| S18 | [FATE fixture service](https://fate-suite.ffmpeg.org/mov/), [sample archive README](https://samples.ffmpeg.org/00-README) | Distinct collections; no blanket redistribution right established |
| E1 | [NVIDIA SDK 13.1 NVENC programming guide](https://docs.nvidia.com/video-technologies/video-codec-sdk/13.1/nvenc-video-encoder-api-prog-guide/index.html) | Encoder controls, capability queries and requirements; not forensic attribution |
| E2 | [FFmpeg NVENC encoders](https://ffmpeg.org/ffmpeg-codecs.html#NVENC-encoders) | Wrapper controls, runtime/build qualifications, H.264 tuning and SEI pass-through |
| E3 | [FFmpeg libx264/libx264rgb](https://ffmpeg.org/ffmpeg-codecs.html#libx264_002c-libx264rgb) | Wrapper relationship, rate control, presets/tunes, lookahead and B-pyramid |
| P1 | [MP4RA references](https://mp4ra.org/references), [MPEG reference software documentation](https://mpeggroup.github.io/isobmff/) | Registry and reference-software entry points, not full reviewed specifications |
| P2 | [FFmpeg legal guidance](https://ffmpeg.org/legal.html) | LGPL/GPL depends on build; redistribution/patent obligations need review |
| P3 | [.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core), [.NET 10 OS matrix](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md), [Windows installation](https://learn.microsoft.com/en-us/dotnet/core/install/windows) | .NET 10 LTS proposal; exact Windows edition/support and Desktop Runtime matter |
| P4 | [Single-file deployment](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview) | Single file is not necessarily small; self-contained includes runtime/framework |
| P5 | [RandomAccess](https://learn.microsoft.com/en-us/dotnet/api/system.io.randomaccess?view=net-10.0) | Offset-based file access without shared position; ownership/bounds still application work |
| P6 | [ListView virtual mode](https://learn.microsoft.com/en-us/dotnet/api/system.windows.forms.listview.virtualmode?view=windowsdesktop-10.0), [DataGridView virtual mode](https://learn.microsoft.com/en-us/dotnet/desktop/winforms/controls/virtual-mode-in-the-windows-forms-datagridview-control) | Owner-supplied cached data; hierarchy, paging and responsiveness need a spike |
| P7 | [mp4analyzer](https://github.com/andrewx-bu/mp4analyzer), [vtclab analyzer](https://github.com/vtclab/analyzer-public), [media-analyzer.pro](https://media-analyzer.pro/) | Existing inspection UX/capabilities; not implementation correctness or rights to copy UI/code |
| P8 | [untrunc COPYING](https://github.com/anthwlock/untrunc/blob/9d86ec9ef2ffed1bf8131abe80742c0574db52b6/COPYING) | Repository contains GPL version 2 license text; exact source notices/build/dependency obligations still need distribution review |

The mp4analyzer README explicitly advises its GUI works best below 250 MB:
it is inspiration, not evidence of the required 8+ GiB scalability. VTCLab's
analyzer and media-analyzer.pro are related references, not independent oracles.

## 8. Distribution and unresolved research

Keep the first inspector independent of FFmpeg installation. An adapter DLL does
not contain a decoder by itself, and process separation does not waive license
obligations. FFmpeg's license depends on its actual configuration; enabling GPL
components such as libx264 changes the applicable build license. untrunc includes
GPL version 2 text in `COPYING`; review applicable source notices and linked
dependencies before distributing it. Do not select an
application license from a casual dependency summary.

Produce a software/build/license manifest for every distributed tool, record
native ABI/CPU/OS prerequisites and sizes, and keep the application usable when
an optional capability is missing. Single-file publishing is packaging, not a
promise of a small executable; do not assume WinForms trimming/NativeAOT solves
size without compatibility evidence.

Outstanding before relevant implementation/release: normative edition/clauses;
exact Windows 10 edition/build; project/tool licensing; full metadata-preservation
inventory; selected index/UI control; target player/ingest profiles; authorized
incident corpus; calibrated fingerprints; actual recovery gain and runtime cost.

## 9. Process integration and color-consistency follow-up (2026-11-01)

The public .NET assembly API proposal is superseded by a windowless external
process contract. Internal engine modularity remains useful; it does not require
customers to load a potentially crashing native component. A reusable recipe
contains typed settings and authorization boundaries, not shell commands.

Microsoft documents multiple one-way/duplex named pipes and independent standard
handles. A Windows-subsystem program can use valid inherited stdout/stderr without
a console; it must check for missing handles. A single stdin is therefore neither
required nor a limit on available communication mechanisms. Prefer JSON job files
for batch simplicity and local named pipes for interactive GUI control. Named pipes
can be remote-capable, so explicitly restrict local IPC access.

The CreateProcessW command-line limit is 32,767 characters including the terminator;
shells can impose tighter limits. Base64 increases payload size and supplies no
confidentiality, making it a poor default compared with a request-file path.

For color, FFmpeg's `signalstats` implementation provides component statistics
and broadcast-range excursion detection across supported planar YUV depths.
QCTools demonstrates using statistics for investigation. Neither establishes that
the intended range is recoverable from extrema. Some search summaries incorrectly
suggest that 0/255 proves full range or that SDI reserved-code rules universally
make such decoded MP4 pixels invalid; do not adopt those claims.

Use the common nominal 8-bit YCbCr bounds (Y 16-235, Cb/Cr 16-240) as a
measurement reference under an applicable declaration/profile, not a universal
corruption rule. Compression and intentional excursions require false-positive
controls. A full-range low-contrast image can occupy the same interval. Always
distinguish metadata conflict, measured excursion and inferred mislabeling.
Review the applicable normative quantization/transfer rules before implementing
profile-specific findings. No pixel experiments or thresholds have been validated.

| Source | Verified scope / limitation |
|---|---|
| [Windows named pipes](https://learn.microsoft.com/en-us/windows/win32/ipc/named-pipes) | Multiple instances and duplex IPC; local-only use needs explicit access restrictions |
| [GetStdHandle](https://learn.microsoft.com/en-us/windows/console/getstdhandle) | Windows-subsystem programs can use inherited standard handles; handles may be absent |
| [CreateProcessW](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-createprocessw) | Command-line size and direct process launch semantics |
| [FFmpeg signalstats source](https://github.com/FFmpeg/FFmpeg/blob/master/libavfilter/vf_signalstats.c) | Bounded per-frame component histograms/depth handling and range measurement capability; not an intended-range detector |
| [QCTools filter descriptions](https://mediaarea.net/QCTools/Filter_Descriptions) | Existing component-statistics/excursion analysis UX; not normative proof or universal image-quality thresholds |
