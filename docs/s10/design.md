# S10 semantic design

This document fixes the meaning of everything S10 adds: record kinds, rules, coverage reason codes,
"not declared" handling, limits and presentation. The task specs in `tasks/` repeat the rules they
implement, so each spec can be read alone; where a spec and this document disagree, this document
wins and the spec has a defect.

The choices that belonged to the user were decided on 2026-12-08. They are marked **Decided (Qn)**
here and listed with their answers in `README.md`.

## 1. Record kinds

S10 keeps four kinds of record apart. No record may change kind on its way to the user.

| Kind | What it is | Carries | May it be a finding? | May it change coverage or the result state? |
| --- | --- | --- | --- | --- |
| **Declaration** | A value the file states, copied literally | the value, the source (box or syntax element) and where it applies (sample entry, sample range) | no | no |
| **Not declared** | The explicit state "the file does not state this" | the source that was looked at | no | only when a check could not run because of it (then a coverage entry says so) |
| **Conflict** | Two declarations of the same thing that differ | both values, both sources, the sample range | **yes**, always | no |
| **Hypothesis** | Something the tool infers from declarations | the inference, and the evidence it rests on, quoted | **never** (findings computed under the one used hypothesis are marked and capped, rule 5) | producer hypotheses never; the used NAL length hypothesis always makes its scope Partial |

A fifth record, the **coverage entry**, says that evidence could exist where the tool did not or
could not look. It always has a stable reason code and a `Detail` sentence written for the user
(`src/Mp4Enterprise.Engine/Details/FilePage.cs:48-52` shows the reason code with dashes replaced by
spaces when `Detail` is missing; S10 never relies on that fallback).

Rules that follow from the kinds:

1. **No substituted value.** A field that is not declared is stored as "not declared" (a nullable
   value or an explicit flag), is shown with the words `not declared`, and takes part in no
   comparison. A default defined by a standard for decoders may be named in the explanatory text of
   a fact, never in its value, and never in a comparison.
2. **"Not observed" is not "absent".** When the scan was partial, cut, or hit a limit, the words
   are "not found in the part that was read", and a coverage entry exists for the part that was
   not.
3. **A limit of the tool is never reported as a property of the file**, and malformed input is
   never reported as an unsupported feature. They get different reason codes.
4. **Conflicts are retained, not resolved.** The tool does not pick a winner. A finding message
   names both values and both sources. (The existing message says "The container takes
   precedence"; task 05 removes that sentence because precedence depends on the player.)
5. **Hypotheses are quoted, unranked and optional reading.** Each one names the evidence it
   comes from. A hypothesis is never itself a finding and never proves anything.
   Producer hypotheses (section 6) go no further: nothing is computed from them.
   One hypothesis is **used**, by the user's decision (Q1): an undeclared NAL length size that
   exactly one candidate fits (section 2). Samples are then parsed with it, and the rule is that
   the guess stays visible in everything computed from those samples: findings are capped at
   Warning and say so in their message, facts and sample pages say so, and the coverage of the
   scan is never `Complete`.
6. **Healthy files do not change.** Every committed fixture that is `Complete` today stays
   `Complete`; a new coverage entry appears only when its condition holds. The one exception is the
   new always-present `producer` / `container-tags` entry (section 6.5).
7. **Nothing stands in after a limit.** When a table, a list or a budget cannot take another
   item, what was recorded stays true for what it was recorded for, and nothing is recorded for
   what follows: no "last one", no first one, no default. The consumer sees "unknown" or "not
   examined", and a coverage entry names the limit.
8. **Retained state is charged.** A cap per list bounds one list of one track, not the job. Every
   item S10 keeps for the lifetime of the result (runs, texts, identifiers, tag claims,
   hypotheses) is reserved against the job's state budget
   (`src/Mp4Enterprise.Engine/Common/AnalysisBudget.cs:45`) before it is kept. The budget is set
   by the user and may be small (`src/Mp4Enterprise.Contracts/InspectionModels.cs:9`, `:18`). A
   refused reservation is a stop with reason `state-budget`, never an exception and never a
   silent drop.
9. **A check that was not made is said.** Whenever a comparison or a check is skipped because one
   of its inputs is cut, ambiguous, unreadable, over a limit or not known, a coverage entry says
   so. That entry never depends on whether some *other* input was complete.
10. **A qualification travels with the evidence.** Whatever is derived from evidence that was
    read under a hypothesis, cut, or read in part carries that qualification to every output:
    finding, fact, page row, producer clue, producer hypothesis and JSON member. A derived record
    that quotes evidence quotes its source and its qualification with it.
11. **Texts that grow with the file are capped.** A sentence that names sample entries, boxes or
    runs names at most 4 of them and then says `and {n} more`; a track can have 1,024 sample
    entries (`src/Mp4Enterprise.Engine/Formats/IsoBmff/Movie/SampleEntryParser.cs:18`).
12. **No renderer cuts the tool's own sentence.** Fact meanings, coverage details, finding
    messages and producer qualifications are composed by the tool, and the marks of rules 5 and 10
    sit at their end. Today the page cuts every text at 240 characters
    (`src/Mp4Enterprise.Engine/Details/FilePage.cs:14-16`; fact meanings at
    `src/Mp4Enterprise.Engine/Details/TrackPage.cs:207`, coverage details at `FilePage.cs:50`,
    finding messages at `src/Mp4Enterprise.Engine/Details/FindingPage.cs:23`) and the JSON report
    at 1,024 (`src/Mp4Enterprise.Engine/MediaInspection.cs:245-246`), so a long sentence loses its
    mark. Composed sentences are bounded where they are composed (lists capped by rule 11, file
    text cut where it is embedded, with the cut marked): none is longer than 1,500 characters. The
    page and the report clean them and cut them only at 2,048 characters (task 07). The
    240-character limit stays for texts of the file (names and values) and for page titles.
13. **A summary keeps the count of what was marked.** The finding sink lists 10 findings per rule
    and track and folds the others into one summary that has only the rule's title
    (`src/Mp4Enterprise.Engine/Assessment/FindingSink.cs:151`, `:252-266`). Occurrences reported
    under a hypothesis are counted, and the summary says how many of all occurrences they are
    (task 01; used by tasks 02 and 05 too).

Decision kept from the current code, not reopened: a colour value equal to 2 ("unspecified") on
either side is never a conflict (`src/Mp4Enterprise.Engine/Features/OpenMedia/ColorChecks.cs:70-75`),
and a missing `video_signal_type` is never compared with the container range flag
(`ColorChecks.cs:77`).

## 2. AVC NAL framing (task 01)

Decided by the user on 2026-12-08 (Q1): when the length size is not declared the analyzer tries to
find it, and when exactly one size fits it analyses the samples **under that hypothesis**, with the
hypothesis visible in everything that rests on it.

### 2.1 Three framing states of a sample entry

| State | When | What happens to the samples of the entry |
| --- | --- | --- |
| **Declared** | the entry has an `avcC` child, at least 5 bytes of its payload were read, and `configurationVersion` (byte 0) is 1 | walked with the declared size, as today |
| **Hypothesised** | not declared, and the trial of 2.2 finds exactly one size | walked with that size; everything derived from them is marked (2.3) |
| **Unknown** | not declared, and the trial finds no size or more than one | not read, not walked; counted as `undeclared` |

A declared `lengthSizeMinusOne` of 2 stays as it is today: `avc.length-size-reserved` is raised and
the samples are walked with 3-byte lengths, because 3 is what the file declares.

In every state the entry's own `avc.config-invalid` finding is raised exactly as today.

An entry that is not Declared takes **no parameter sets from its `avcC` box**, also when the box
exists with an unknown version: the layout of such a record is not defined, so sets read from it
would be a second guess. Only parameter sets found inside the samples are used, and missing sets
are not reported (as for any entry whose sets are unreliable).

### 2.2 The trial

- Candidates: 4, 2 and 1 bytes, in that order. 3 is not tried (no file can declare it validly).
- Trial samples: the first samples of the first scanned segment of the entry, at most 32, that
  have a size above 0 and lie wholly inside the file. Fewer than 32 are used when the segment is
  shorter. The result is fixed for the entry for the rest of the scan.
- A candidate **frames a sample cleanly** when, walking length prefixes of that size from the
  start of the sample: every length is at least 1; the lengths and prefixes add up to exactly the
  sample size (no overrun, no bytes left); every NAL header has `forbidden_zero_bit` 0 and a
  `nal_unit_type` from 1 to 23; and at least one NAL unit has type 1 or 5. At most 16,384 NAL
  units per sample are followed (the walker's existing limit); more means "does not frame".
- The trial reads only the prefixes and the header bytes, through the normal reader and budget.
- Result: **Hypothesised(L)** when exactly one candidate frames **all** trial samples cleanly and
  there is at least one trial sample; **Unknown** otherwise. A single trial sample that fits no
  candidate makes the entry Unknown: the trial does not vote.

### 2.3 Where the hypothesis must be visible

Let `L` be the hypothesised size and `t` the number of trial samples.

| Consumer | Rule |
| --- | --- |
| Coverage | `avc-samples` is never `Complete` when an entry is Hypothesised: Partial, reason **`nal-length-size-hypothesised`** (2.4) |
| Per-sample findings | every finding for a sample of a Hypothesised entry has its severity capped at Warning and its message extended by ` (parsed with a NAL length size of {L} bytes that the file does not declare)` |
| Track-level findings | when the track has a Hypothesised entry, every finding raised by the track rules has its severity capped at Warning and its message extended by ` (some samples were parsed with a NAL length size the file does not declare)` |
| Finding summaries | a rule with more than 10 occurrences in a track gets one summary finding from the sink; when `h` of the occurrences were reported under the hypothesis, its message ends with ` {h} of them rest on a hypothesis of this tool, not on a declaration of the file; the coverage of the track says which.` (rule 13 of section 1) |
| Facts | `container / nal length size` lists `not declared` for the entry. A fact of the new group `hypothesis`, Name `nal length size, sample entry {k}`, Value `{L} bytes`, Meaning `Not declared by the file. Of 4, 2 and 1 bytes, only {L} frames all {t} sample(s) tried without leftover bytes. Everything reported for the samples of this entry rests on this guess.` Every other fact of the track that is built from samples ends its Meaning with `; rests on a NAL length size the file does not declare` |
| Sample pages and navigation | `Summary(sample)` starts with `assumed framing; `, `KindLabel(sample)` ends with `?`, and `DescribeSample` opens with the note `This sample was parsed with a NAL length size of {L} bytes that the file does not declare; what follows rests on that guess.` |
| Configurations | `DescribeEpoch` of an epoch of that entry adds the note `The samples of this entry were parsed with an undeclared NAL length size of {L} bytes.` |
| Colour evidence | `BitstreamColorEvidence.HypothesisedEntries` lists the entries (3.4); `ScanComplete` is false; colour and HDR findings that use their runs say so (5.2) |
| Producer | every clue built from the facts of such a track gets a `Caveat` (6.2), and every hypothesis that rests on such a clue quotes the clue with its source and that caveat, on the page and in JSON (6.3, 6.6). The Meaning suffix alone is not enough: a hypothesis does not copy the Meaning of its supports |

For an Unknown entry the fact `container / nal length size` lists `not declared` and its Meaning
gets `; trying 4, 2 and 1 bytes on {t} sample(s) found {no size / more than one size} that frames
them, so the samples of sample entry {k} were not parsed`. Two cases have their own clause,
because nothing was tried or the trial has no result. No sample of the entry could be read:
`; sample entry {k} has no sample that could be read to try 4, 2 and 1 bytes, so its samples were
not parsed`. The budget stopped the trial:
`; the trial for sample entry {k} did not finish because the analysis budget ran out, so its
samples were not parsed`; such an entry has no framing state, the scan has stopped, and its
samples are "not examined", not "undeclared".

A finding that rests on a guessed framing is never an Error: if the guess is wrong the finding is
wrong, and the declared defect (`avc.config-invalid`, an Error) is already reported.

### 2.4 Coverage

Stage `bitstream`, scope `avc-samples`. Reason precedence for the single entry (first match wins;
this extends the chain at `src/Mp4Enterprise.Engine/Codecs/Avc/AvcAnalyzer.cs:574-578`):

1. the stop reason (`time-budget`, `read-budget`, `state-budget`, and from task 02
   `parameter-set-limit`, section 3.3)
2. `sampled` when fewer samples were planned than exist
3. `samples-unreadable`
4. **`nal-length-size-undeclared`** (samples of Unknown entries)
5. **`nal-length-size-hypothesised`** (samples of Hypothesised entries)
6. `unsupported-entry`
7. `sampled`

`Complete` additionally requires that no entry is Unknown or Hypothesised. Clauses appended to the
existing `Detail` text:

- `; {n} sample(s) were not parsed because their sample entry does not declare a NAL length size and the trial gave no single size for them`
- `; {n} sample(s) were parsed with a NAL length size of {L} bytes that the file does not declare (it frames all {t} sample(s) tried); everything reported for them rests on that hypothesis`

The second clause is written once per Hypothesised entry for the first 4 such entries; when there
are more, one closing clause follows: `; {m} more sample entr(y/ies) with {n} sample(s) were
parsed under a hypothesised NAL length size too`. The per-entry texts of 2.3 are capped the same
way: at most 4 `hypothesis` facts, then one fact Name `nal length size, further sample entries`,
Value `{m} more`, Meaning `These sample entries do not declare a NAL length size either; their
samples were parsed with a size found by trial and are not listed one by one.`; the Meaning of
`container / nal length size` names at most 4 Unknown entries, then `and {m} more`.

## 3. AVC history and bitstream evidence (task 02)

### 3.1 Runs

A **run** is a maximal sequence of scanned samples, in decode order and within one sample entry,
that share one value. A run records `First` and `Last` (zero-based sample indexes, shown one-based)
and `Scanned` (how many samples of the run were actually examined). Unscanned samples between two
scanned samples with the same value do not break a run, but nothing is claimed about them:

- `Scanned == Last - First + 1`: shown as `samples 1-48`.
- otherwise: shown as `48 scanned sample(s) between sample 1 and sample 9000`.

Run lists, all filled only from samples that were examined:

| List | Key (what makes a new run) | Element |
| --- | --- | --- |
| Colour | sample entry + the VUI colour declaration + bit depths + chroma format of the SPS active for the first picture of the sample (`AvcSampleResult.Sps`) | `ColourRun` |
| Parameter sets | sample entry + epoch number | `EpochRun` |
| Mastering display (SEI 137) | sample entry + the ten values, compared element by element | `SeiRun<MasteringDisplay>` |
| Content light level (SEI 144) | sample entry + both values | `SeiRun<ContentLightLevel>` |
| Alternative transfer (SEI 147) | sample entry + the code | `SeiRun<int>` |
| x264 settings text | sample entry + the text | `SeiRun<string>` |

For the four SEI lists only samples that **carry** the message take part: a run is a sequence of
carrying samples with equal values, `Scanned` is the number of carrying samples, and the tool does
not state how long a message persists. When one sample carries two messages of one type with
different values, both are recorded in order (today the last one silently wins,
`src/Mp4Enterprise.Engine/Codecs/Avc/AvcAccessUnitWalker.cs:548-551`).

Three kinds of scanned sample join no colour run:

- a sample without a slice (no picture): it is not counted anywhere and does not end a run;
- a sample with a slice whose PPS, or the SPS that PPS names, is not known: counted in
  `UnresolvedSamples`;
- a sample whose SPS has a VUI that ends before its colour fields were read: it joins a run whose
  `VuiColour` says `Cut` (3.4), so the tool neither compares nor shows values it did not read.

The values of one sample are handed to the lists as they are parsed. No per-sample buffer may
hold more values than a list can still take. What the SEI parser holds for one sample while that
sample is parsed (at most 64 messages, each text at most 4,096 characters) is transient: 524,288
bytes are reserved for it once, before the scan, and released with the NAL buffer.

Other user-data UUIDs: the distinct set, each with first sample and count, at most 8.

### 3.2 Limits and the state budget

| Limit | Value | When hit |
| --- | --- | --- |
| Runs per list | 64 | the list stops growing, its `Truncated` flag is set, later samples are not recorded in that list (the last run does not absorb them); coverage `history-limit` |
| Distinct foreign UUIDs | 8 | `Truncated` flag; coverage `history-limit` |
| Encoder text per message | 4,096 characters (existing, `src/Mp4Enterprise.Engine/Codecs/Avc/AvcSei.cs:65`, `:208`) | the text is kept cut **and marked**: the run and every fact built from it say that the text is longer and was cut |
| Epoch table | 65,535 (existing, `src/Mp4Enterprise.Engine/Codecs/Avc/AvcEpochs.cs:29`) | **the scan stops** (3.3); nothing stands in for the missing configuration |
| SPS catalog | 256 (existing, `src/Mp4Enterprise.Engine/Codecs/Avc/AvcCatalog.cs:18`) | coverage `sps-limit`, see 3.3 |
| SEI NAL bytes parsed | 65,536 full mode, 8,192 light mode (existing) | coverage, see 3.3 |
| SEI messages per NAL | 64 (existing, `AvcSei.cs:64`) | coverage, see 3.3 |

**The state budget.** The caps bound one list of one track. A job has several lists per track and
several tracks, and the state budget is a limit the user sets, down to one byte
(`src/Mp4Enterprise.Contracts/InspectionModels.cs:9`, `:18`). So every item the history keeps is
reserved with `AnalysisBudget.TryReserveState` before it is kept:

| Kept item | Reserved |
| --- | --- |
| a run that starts, in any list | 1,024 bytes (the run and the facts built from it) |
| an encoder text, in addition | 4 bytes per character (the text is held by the run and by its facts) |
| a UUID added to the set | 1,024 bytes |

The reservation is made **before** the sample is recorded in the observation store. When it is
refused: the sample is not recorded (it stays "not examined"), the scan stops with stop reason
`state-budget` exactly as it does today when the observation store or the epoch table is refused
(`src/Mp4Enterprise.Engine/Codecs/Avc/AvcAnalyzer.cs:368-372`, `:415-419`), every run recorded so
far is kept because it is true for its samples, `ScanComplete` is false, and the `avc-samples`
coverage entry is Partial `state-budget` with its existing clause `; the memory budget for
observations ran out`. Reservations are not released when the scan ends: the history lives as
long as the result, like the observation store.

### 3.3 Coverage and the one new AVC rule

**No stand-in configuration.** Today a new parameter-set generation that cannot be created is
replaced by an old one: `Derive` returns the parent (`AvcEpochs.cs:60-64`), `AddRoot` returns the
last epoch of whatever entry came before (`AvcEpochs.cs:42-47`), and the samples that follow are
recorded with that number (`AvcAnalyzer.cs:368`, `:412-421`). Every consumer of the per-sample
number then presents an obsolete configuration as the actual one: the sample page replays its
parameter sets from it (`src/Mp4Enterprise.Engine/Codecs/Avc/AvcTrackAnalysis.cs:210-227`), and
two track rules read its SPS (`src/Mp4Enterprise.Engine/Codecs/Avc/AvcTrackScanner.Rules.cs:207`,
`:340`). S10 removes that behaviour: a generation that cannot be created is never replaced.

The choice between "keep scanning and mark the configuration unknown in every consumer" and "stop
recording" is made for **stopping** (to be confirmed by the user, `README.md` D1): the per-sample
record has room for one 16-bit generation number and five consumers read it without an "unknown"
case, so marking would add an untested branch to each; a stopped scan is a state every consumer
already handles (the sample is "not examined"), and it is the path a refused state reservation
takes today. The limit is 65,535 different generations in one track.

- When the table is full, or its reservation is refused, the sample that needs the new generation
  is not recorded and the scan stops: stop reason **`parameter-set-limit`** for the full table,
  `state-budget` for the refusal. `avc-samples` is Partial with that reason; the `Detail` gets the
  clause `; the scan stopped at sample {n} because more than 65,535 parameter-set configurations
  were found in this track`.
- What each consumer shows for the samples after the stop: they are not examined. `KindLabel` is
  `?`, `Summary` is empty, the sample page says `not examined` and follows 3.6, no run and no
  fact covers them, colour evidence has `ScanComplete` false, and the track rules do not see them.

All other entries: stage `bitstream`, the track's ordinal, `Degrades` true.

| Scope | State | Reason | Condition | Detail |
| --- | --- | --- | --- | --- |
| `avc-history` | Partial | `history-limit` | any run list or the UUID set is truncated | `More than 64 changes of {list names} were found in the samples scanned; changes after sample {n} are not listed.` |
| `avc-parameter-sets` | Partial | `sps-limit` | the SPS catalog is truncated | `More than 256 different SPS were found in the samples scanned. The stream facts, the level check and the frame-rate check cover the first 256 only.` |
| `avc-parameter-sets` | Partial | `parameter-sets-unresolved` | `UnresolvedSamples > 0` | `{n} scanned sample(s) use parameter sets that are neither in the sample entry nor in the samples read before them; their slices were not decoded.` |
| `avc-parameter-sets` | Partial | `vui-cut` | an SPS used by a scanned sample has a VUI that ends before its last field | `The VUI of {n} SPS ends before its last field. The fields after the cut were not read, and the checks that use them were not made.` |
| `avc-sei` | Partial | `sei-unparsed` | at least one scanned sample has an SEI NAL unit that was not read to its end | `{n} sample(s) carry SEI data that was not read completely ({a} cut by the read window, {b} malformed, {c} with more than 64 messages); colour, HDR and encoder messages in them may be missing.` |

One entry per reason; a track can have up to three entries with scope `avc-parameter-sets`.

`parameter-sets-unresolved` closes a gap in the existing coverage: a slice that names a parameter
set nobody sent makes the sample incomplete (`src/Mp4Enterprise.Engine/Codecs/Avc/AvcAccessUnitWalker.cs:708-730`),
raises a finding only for an entry whose sets are certain (`:721`), and the sample still counts as
examined, so `avc-samples` can be `Complete` (`AvcAnalyzer.cs:568`) for samples whose slices were
never decoded.

`vui-cut`: the parser tolerates a VUI that ends early and remembers it in `VuiTruncated`
(`src/Mp4Enterprise.Engine/Codecs/Avc/AvcSps.cs:83`, `:300-305`), which nothing reads; the fields
after the cut keep their initial values and are used as if the stream declared them. S10 records
the last part of the VUI that was read without the reader failing (aspect ratio, overscan, signal
type, chroma location, timing, HRD, picture structure flag, bitstream restriction: one position,
not one flag per consumer) and lets each consumer use a field only when its part was read: colour
(3.4), the frame-rate check (`AvcTrackScanner.Rules.cs:409-423`), the reorder and buffering checks
(`:207-208`, `:439`), the `vui` facts and the fingerprint items
(`src/Mp4Enterprise.Engine/Codecs/Avc/AvcFingerprint.cs:40-45`), which show `not readable` for a
field after the cut and never `absent` or `none`, and the picture timing SEI, whose syntax needs
the HRD lengths and the picture structure flag (`AvcSei.cs:164-176`) and which is not parsed
without them.

New rule **`avc.sei-malformed`** (Warning, basis Spec): "An SEI message is longer than its NAL
unit or shorter than its syntax". Raised per sample (through the sink's hit/example mechanism, as
other per-sample AVC rules are) only when the SEI NAL unit was available in full, so the defect is
the file's and not a read window's. The parser's statement that malformed SEI never produces a
finding (`AvcSei.cs:6`) stays true for the parser; the walker classifies the cause.

### 3.4 The colour evidence model

`BitstreamColorInfo` (`src/Mp4Enterprise.Engine/Codecs/CodecContracts.cs:43-61`) is replaced by:

```csharp
/// First and Last are zero-based sample indexes; Scanned counts the examined samples of the run.
internal readonly record struct SampleSpan(int First, int Last, int Scanned);

/// What one SPS declares about colour. A null member is not declared by the stream.
internal sealed record VuiColour(
    bool VuiPresent,
    bool SignalTypePresent,
    int? VideoFormat,          // declared only when SignalTypePresent
    bool? FullRange,           // declared only when SignalTypePresent
    bool DescriptionPresent,
    int? Primaries,            // declared only when DescriptionPresent
    int? Transfer,
    int? Matrix)
{
    /// The VUI ends before its colour fields were read. Every other member is then false or null:
    /// the tool does not know what the stream declares. Never compared, shown as "not readable".
    public bool Cut { get; init; }
}

internal sealed record ColourRun(int Entry, SampleSpan Span, VuiColour Vui,
    int BitDepthLuma, int BitDepthChroma, int ChromaFormatIdc);

internal sealed record SeiRun<T>(int Entry, SampleSpan Span, T Value);

internal sealed record BitstreamColorEvidence
{
    public IReadOnlyList<ColourRun> Colour { get; init; } = [];
    public IReadOnlyList<SeiRun<MasteringDisplay>> Mastering { get; init; } = [];
    public IReadOnlyList<SeiRun<ContentLightLevel>> ContentLight { get; init; } = [];
    public IReadOnlyList<SeiRun<int>> PreferredTransfer { get; init; } = [];
    /// True when every sample of the track was examined (the avc-samples coverage is Complete).
    public bool ScanComplete { get; init; }
    /// Scanned samples with a slice whose PPS, or the SPS that PPS names, is not known.
    public int UnresolvedSamples { get; init; }
    /// Scanned samples with SEI data that was not read completely.
    public int SeiUnparsedSamples { get; init; }
    /// True when any of the four lists stopped at its limit.
    public bool RunsTruncated { get; init; }
    /// Sample entries whose samples were parsed with a NAL length size the file does not declare (2.3).
    public IReadOnlyList<int> HypothesisedEntries { get; init; } = [];
}
```

`Entry` is the sample description index (one-based, `SampleEntryInfo.DescriptionIndex`).
`ITrackAnalysis.Color` becomes `BitstreamColorEvidence?`. `ScanComplete` is false whenever
`HypothesisedEntries` is not empty.

Bit depth and chroma format stay plain numbers: for profiles without the chroma syntax the values
8, 8 and 4:2:0 are fixed by the profile the SPS declares (`profile_idc`), so they are declared, not
assumed.

`MasteringDisplay` holds arrays (`src/Mp4Enterprise.Engine/Common/ColorMetadata.cs:10`); record
equality compares them by reference. Every comparison of two `MasteringDisplay` values in S10 is
element by element.

### 3.5 Facts and configurations

- One colour run: the `vui` facts keep their names. The fact for a stream without
  `video_signal_type` becomes Value `not declared`, Meaning `video_signal_type_present_flag is 0:
  the stream declares neither colour description nor range. H.264 tells decoders to treat the
  colour as unspecified and the range as limited; that is a decoder rule, not a statement of this
  file.` When the type is present but the description is not: Value `not declared` (today `not
  described`).
- Several colour runs: one fact per run, group `vui`, Name `colour, {span text}`, Value the three
  code names and the range, or `not declared`.
- Group `hdr`: one fact per SEI run when a list has more than one run, Name
  `mastering display, {span text}` and so on; unchanged names when there is exactly one run.
- Group `history`: one fact per parameter-set run, Name `configuration {epoch + 1}`, Value the span
  text. A configuration that returns later appears once per run. Only emitted when there is more
  than one run.
- Group `producer`: when more than one x264 text run exists, the existing facts describe the first
  and say so (their Meaning ends with `; from the first of {n} encoder texts, {span text}`), and
  one extra fact per further run is added, Name `producer, {span text}`.
- Every fact built from a sampled scan ends its Meaning with `; from the samples scanned`.
- An encoder text that the parser cut at 4,096 characters: every `producer` fact built from it
  ends its Meaning with `; the text is longer than 4,096 characters and was cut`.
- A colour run whose `VuiColour` is `Cut`: Value `not readable`, Meaning `the VUI of this SPS ends
  before this field`.
- `DescribeEpoch` adds the runs of the configuration to its opening note.

### 3.6 Pages never show a configuration as in force unless it is known

The sample page re-reads a sample and decodes it with parameter sets it rebuilds. Two cases
rebuild them from something that may not be what was in force, and say nothing today:

| Case | Today | S10 |
| --- | --- | --- |
| the sample was not examined (light mode, a stop, a limit) | decoded with the sets of the sample entry only (`AvcTrackAnalysis.cs:211`) | the page opens with `This sample was not examined by the scan. It is decoded here with the parameter sets of its sample entry only; parameter sets that arrived inside earlier samples are not applied, so slice fields may be wrong or missing.` Written for every sample that was not examined, without conditions |
| more than 4,096 parameter-set changes precede the sample (`AvcTrackAnalysis.cs:13`, `:217-226`) | the oldest changes are skipped with the note "only the 4,096 most recent parameter set changes are replayed" | the note continues `; a parameter set that last changed before those is shown as the sample entry has it, or is missing, and may not be the one in force` |

The configuration page has the same replay limit (`AvcTrackAnalysis.cs:126`, `:156-157`): when
the chain is cut, the sentence "parameter sets ... in force in this generation" becomes
`parameter sets that arrived inside the samples in the 4,096 most recent changes (older changes
are not replayed, so this list may be incomplete)`.

## 4. AAC configuration (tasks 03 and 04)

### 4.1 MPEG-2 AAC entry without AudioSpecificConfig (task 03)

**Decided (Q11): treated as not declared.** When the esds names MPEG-2 AAC (object type
indication 0x66-0x68) and holds no DecoderSpecificInfo, the profile is declared by the object type
indication and nothing else is:

- no expected frame duration, no frame size limit: `aac.frame-duration-unexpected` and
  `aac.sample-too-large` are not evaluated for that entry; the comparisons of the sample entry
  and of the media timescale with the configuration are not made either (they are skipped today,
  `src/Mp4Enterprise.Engine/Codecs/Aac/AacEpoch.cs:160`, without a coverage entry);
- facts: `Sampling rate`, `Channels` and `Frame length` have Value `not declared`; the Meaning of
  the first two names the sample entry value as the sample entry's (`The esds holds no
  AudioSpecificConfig. The sample entry says 44100 Hz.`);
- coverage: stage `bitstream`, scope `aac-samples`, Partial, reason
  **`no-audio-specific-config`**, Detail `{n} of {count} samples use an MPEG-2 AAC sample entry
  whose esds holds no AudioSpecificConfig; frame duration and frame size were not checked, and the
  sample entry and the media timescale were not compared with a configuration.`

### 4.2 Channel count (task 03)

The frame size limit uses only the channel count of the AudioSpecificConfig. When that is 0
(channel configuration 0 whose program config element lists no channel elements) there is no limit
and the
coverage gets Partial **`channel-count-undeclared`**, Detail `{n} of {count} samples use a sample
entry whose AudioSpecificConfig gives no channel count; frame sizes were not checked, and the
channel count of the sample entry was not compared.` (The comparison is skipped today for a count
of 0, `src/Mp4Enterprise.Engine/Codecs/Aac/AacConsistency.cs:29`.)

### 4.3 Entry limit and unreadable frames (task 03)

- mp4a entries beyond the 32nd: reason **`entry-limit`** (state as for the other unanalysed
  groups), Detail `{n} of {count} samples use an mp4a sample entry beyond the first 32; those
  entries were not analysed.` `other-sample-entry` keeps meaning "not an mp4a entry, or no declared
  entry".
- Frames whose first bytes could not be read (`AacAnalyzer.cs:261-265`, today counted as examined
  at `:310-312`): Partial **`samples-unreadable`**, Detail `{n} frame(s) lie beyond the end of the
  file, wholly or in part.`

### 4.4 Extension signalling (task 04)

**Decided (Q2): report, do not parse audio frames in S10.** An AudioSpecificConfig can leave
open whether SBR or PS is used ("implicit signalling"); the answer is then only in the audio
frames, which S10 does not parse. The tool says so instead of guessing either way.

"Extension not stated" holds for an analysed entry when the parsed configuration has
`SbrPresent == null`, or `SbrPresent == true` with `PsPresent == null` and a declared channel count
of 1. One case is kept apart: with an error protection configuration of 2 or 3 the parser stops
before the place where a backward-compatible extension would be signalled
(`src/Mp4Enterprise.Engine/Codecs/Aac/AudioSpecificConfig.cs:192`), so a null `SbrPresent` then
means "not looked for", not "not stated". Such an entry gets the same coverage entry with reason
**`extension-signalling-not-read`** and the Detail `The AudioSpecificConfig of {n} sample
entr(y/ies) has an error protection configuration this tool does not read past, so whether SBR or
PS is signalled was not looked for, and audio frames are not parsed: the decoded sampling rate and
channel count may differ from the declared ones.`

- Coverage: stage `bitstream`, scope **`aac-extension`**, state Skipped, reason
  **`implicit-extension-not-inspected`**, Detail `The AudioSpecificConfig of {n} sample entr(y/ies)
  does not state whether SBR or PS is used, and audio frames are not parsed: the decoded sampling
  rate and channel count may differ from the declared ones.` **Decided (Q3):**
  `Degrades = false`, because the entry would otherwise mark most AAC-LC files from encoders other
  than FFmpeg as partial for a check the product does not have (precedent: `decoded-pixels`,
  `ColorChecks.cs:54-55`).
- Facts: the Meaning of `Sampling rate` ends with `declared by the AudioSpecificConfig; the
  decoded output is not stated (SBR may double the rate)`; that of `Channels`, for a declared
  channel count of 1, with `declared by the AudioSpecificConfig; the decoded output is not stated
  (PS may turn mono into stereo)`. For the "not read" case the middle part is `whether SBR is
  signalled was not read` and `whether PS is signalled was not read`.
- The Info variant of `aac.entry-mismatch` changes its parenthesis from `(the usual result of
  implicit HE-AAC signalling)` to `(consistent with implicit SBR or PS signalling, which this tool
  does not verify)`.

FFmpeg's native encoder writes an explicit "no SBR" sync extension (AudioSpecificConfig
`12 08 56 E5 00`, asserted at `tests/Mp4Enterprise.Engine.Tests/AacAnalyzerFixtureTests.cs:137`),
so the committed fixtures get no new entry.

## 5. Colour and HDR checks (task 05)

All work happens in `ColorChecks.Run`; its signature does not change. Per video track with colour
evidence, per sample entry `e` of the track:

### 5.1 Container side

| Container state of entry `e` | Consequence |
| --- | --- |
| no `colr` child | nothing to compare; not a coverage matter |
| a `colr` child is cut, has no payload, or parses as truncated | reason `container-color-unreadable`; that box is not compared |
| exactly one readable `colr` with colour codes (nclx/nclc) | compared |
| two or more readable `colr` with colour codes | reason `ambiguous-container-color`; none compared |
| a readable `colr` without colour codes (ICC or unknown type) | reason `unsupported-container-color`; other boxes of the entry are still compared |

The HDR boxes of entry `e` have their own state, per box type (`mdcv`, then `clli`):

| `mdcv` (or `clli`) children of entry `e` | Consequence |
| --- | --- |
| none | nothing to compare; not a coverage matter |
| one that is cut, has no payload, has fewer than 24 (`clli`: 4) payload bytes, or does not parse | reason `container-hdr-unreadable`; that box is not compared |
| exactly one readable | compared |
| two or more readable | reason `ambiguous-container-hdr`; none compared |

### 5.2 Comparisons and findings

**`color.metadata-conflict`** (existing, Warning, Interop). For every colour run of entry `e` and
the one comparable `colr`:

- primaries, transfer, matrix: a conflict when the run declares the value
  (`DescriptionPresent`), neither side is 2, and they differ;
- range: a conflict when the `colr` has a range flag, the run has `SignalTypePresent`, and they
  differ;
- a run whose `VuiColour` is `Cut` is not compared at all; reason `bitstream-color-unreadable`
  (5.3).

One finding per entry, field and pair of differing values (runs with the same VUI value share a
finding). Message: `{Field}: the colr box of sample entry {e} declares {outer}; the SPS VUI
declares {inner} in {span text}[ and {k} more range(s)]. Decoded pixel values were not checked.`
Offset and field path as today.

**`color.hdr-metadata-conflict`** (new; **decided (Q6)**: Warning, Interop). Title
"Container HDR metadata differs from the bitstream SEI". For entry `e`:

- the one comparable `mdcv` child (5.1) against every mastering-display run of `e`: a conflict
  when any of the ten values differs;
- the one comparable `clli` child against every content-light run of `e`: a conflict when either
  value differs.

One finding per entry, box and distinct SEI value. Message: `Mastering display: the mdcv box of
sample entry {e} declares {container}; SEI message 137 declares {sei} in {span text}[ and {k} more range(s)].`
(and the same shape for `clli` / SEI 144; runs with the same SEI value share a finding). Values are compared literally; an all-zero box is a
declaration like any other.

A `color.metadata-conflict` or `color.hdr-metadata-conflict` finding that uses a run of an entry
listed in `HypothesisedEntries` ends its message with ` (the bitstream side was found by parsing
with a NAL length size the file does not declare)`. Both rules are Warnings, so the cap of 2.3
needs nothing more. `color.hdr-incomplete` cannot be raised for such a track because its evidence
is never complete.

SEI 147 (alternative transfer) is never a conflict: it states a preference next to the VUI by
design. It stays a fact.

**`color.hdr-incomplete`** (existing, Info, Heuristic). Raised for entry `e` when the one comparable
`colr` of `e` or any colour run of `e` declares transfer 16, there is no mastering-display run in `e`, entry `e`
has **no `mdcv` child at all** (an unreadable or ambiguous box is not "no box"), **and** the
bitstream evidence is complete (`ScanComplete`, `SeiUnparsedSamples == 0`,
`RunsTruncated == false`). Whenever the finding is held back because a box is unreadable or
ambiguous, or because the evidence is not complete, the `hdr-metadata` coverage entry below
exists and says why. A `colr` that is not comparable (unreadable or ambiguous) is not used by
this rule either; the `metadata` entry then ends its Detail with `The check for missing HDR
metadata (color.hdr-incomplete) did not use these colr boxes either.`

### 5.3 Coverage

Stage `color`. `changing-configuration` no longer exists (**decided (Q5)**).

One entry per track with scope `metadata`. Its reason is the first that applies; its `Detail` is
the sentences of **all** that apply, in this order, joined by a space:

| Order | State | Reason | Detail sentence |
| --- | --- | --- | --- |
| 1 | Partial | `container-color-unreadable` | `The colr box of sample entry {e} is cut or truncated and was not compared.` |
| 2 | Partial | `ambiguous-container-color` | `Sample entry {e} has {n} colr boxes with colour codes; none was compared with the bitstream.` |
| 3 | Partial | `parameter-sets-unresolved` | `{n} scanned sample(s) refer to parameter sets that were not found; their colour declaration is unknown.` |
| 3b | Partial | `bitstream-color-unreadable` | `The VUI of the SPS used in {span text} ends before its colour fields; it was not compared.` |
| 4 | Partial | `history-limit` | `More colour or HDR changes were found than are recorded; later ones were not compared.` |
| 4b | Partial | `nal-length-size-hypothesised` | `Sample entry {e} was parsed with a NAL length size the file does not declare; comparisons that use it rest on that guess.` |
| 5 | Partial | `bitstream-partially-scanned` | `The bitstream scan of this track is not complete; colour was compared for the samples scanned only.` |
| 6 | Skipped | `unsupported-container-color` | `Sample entry {e} has a colr box of type {type} (ICC profile or unknown); its content is not interpreted.` |
| - | Complete | | |

Unchanged: `no-bitstream-color` (Skipped, not degrading) when the track has no colour evidence;
scope `decoded-pixels`, Skipped `decoder-not-implemented`, emitted whenever the track has colour
evidence.

A sentence that is written once per sample entry, box or run is written for the first 4 and then
closed with `and {n} more` (rule 11 of section 1).

Scope **`hdr-metadata`**: one entry per track, emitted when HDR is in play for the track (a `mdcv`
or `clli` child in any entry, any SEI 137/144 run, or transfer 16 declared by a comparable `colr` or a colour
run) and **at least one row below applies**. Each row stands alone: a container row applies
whether or not the bitstream evidence is complete, and a bitstream row applies whether or not the
boxes are readable. The reason is the first row that applies; the `Detail` is the sentences of all
rows that apply, in this order, joined by a space. State Partial, `Degrades` true.

| Order | Reason | Row applies when | Detail sentence |
| --- | --- | --- | --- |
| 1 | `container-hdr-unreadable` | a `mdcv` or `clli` child of an entry is unreadable (5.1) | `The {type} box of sample entry {e} is cut or shorter than its syntax and was not compared with the SEI messages.` (`{type}` is `mdcv` or `clli`) |
| 2 | `ambiguous-container-hdr` | an entry has two or more readable `mdcv`, or two or more readable `clli` | `Sample entry {e} has {n} {type} boxes; none was compared with the SEI messages.` |
| 3 | `sei-unparsed` | `SeiUnparsedSamples > 0` | `{n} sample(s) carry SEI data that was not read completely; HDR metadata in them was not compared.` |
| 4 | `bitstream-partially-scanned` | `ScanComplete` is false or `RunsTruncated` | `The bitstream scan of this track is not complete; HDR SEI messages outside the scanned samples were not seen.` |

When the track has no colour evidence at all (`Color` is null) nothing of this is emitted: the
existing `metadata` Skipped `no-bitstream-color` entry already says that no comparison was made.

## 6. Producer evidence (tasks 06 and 07)

### 6.1 Three bases

`ClueBasis` gains a third value:

| Basis | Kind (section 1) | Example |
| --- | --- | --- |
| `Stated` | declaration: literal text of the file | handler name `VideoHandler` |
| `Observed` | declaration measured by the tool in the structure | movie box before the media data |
| `Inferred` | hypothesis | muxer: FFmpeg libavformat |

`ProducerClue` gains these optional members:

- `Source`: where a stated text is (`ftyp`, `track 1, hdlr`, `moov/udta/meta/ilst`,
  `track 1, sample entry 1`, `bitstream of track 1 (SEI user data)`). Every `Stated` clue has one;
- `Caveat`: a qualification of the evidence itself, apart from the explanation of the field:
  the text was cut, or it was read from samples parsed under a hypothesised NAL length size
  (6.2). Null when there is none;
- `Role`: for hypotheses only, one of `encoder`, `muxer`, `application`, `device`
  (`docs/research.md:109` also names "last-processing"; S10 has no evidence that separates it and
  does not emit it);
- `Identity`: for hypotheses only, the stable key of what is guessed (`ffmpeg-libavformat`). Two
  hypotheses are the same guess exactly when role and identity are equal; display texts are never
  compared;
- `Support`: for hypotheses only, the list of clues it rests on. Each element is a record
  `ClueSupport(Name, Value, Source, Note, Caveat)`: the supporting clue's name, literal value and
  source, the note of the table row that matched (why this clue is weak evidence, when the row
  has one), and the supporting clue's own `Caveat`. A hypothesis therefore never quotes evidence
  without where it was read and how it was qualified (rule 10 of section 1);
- `SupportOmitted` and `SupportOmittedWithCaveat`: how many further supporting clues are not
  listed, and how many of those carry a caveat.

The `Meaning` of a `Stated` or `Observed` clue explains the field or the measurement. It never
names a product the file does not name. The attributions that live there today
(`src/Mp4Enterprise.Engine/Features/OpenMedia/ProducerClues.cs:136-162`) move to hypotheses.

### 6.2 Literal claims collected

| Claim | Source | Group |
| --- | --- | --- |
| brands | `ftyp` (existing) | `Brand` |
| handler name of each track | `hdlr` (existing) | `Encoder` |
| compressor name of **every** visual sample entry, at most 16 per track | sample entry | `Encoder` |
| encoder text in the bitstream (facts of group `producer`) | analyzer facts (existing) | `Encoder` |
| tool tags | see below | `Tool` |
| device tags | see below | `Device` |

Tag containers read: `moov/udta`, `moov/udta/meta/ilst`, `moov/meta/ilst`, and the same three under
each `trak`. **Decided (Q10)** (this allow-list only; other tags stay visible on the box
pages but are not copied into producer clues or the JSON report, because they can hold personal
data such as titles, names or locations):

| Tag | Group |
| --- | --- |
| QuickTime text atoms and `ilst` items `\u00A9too`, `\u00A9swr`, `\u00A9enc` | `Tool` |
| `\u00A9mak`, `\u00A9mod`, `manu`, `modl` | `Device` |
| `mdta` keys `com.apple.quicktime.software`, `com.android.version` | `Tool` |
| `mdta` keys `com.apple.quicktime.make`, `com.apple.quicktime.model`, `com.android.manufacturer`, `com.android.model` | `Device` |

A value is copied literally, at most 256 characters (the existing cap,
`src/Mp4Enterprise.Engine/Formats/IsoBmff/Boxes/MetadataBoxes.cs:54`); a longer value is cut and
the clue's `Caveat` says `first 256 characters of {n}`. The Value of a stated clue is only ever
text of the file, so the display string of the existing parser (quoted, cut at the first NUL,
`MetadataBoxes.cs:74-103`) is not used for claims. A tag that is present but empty, or whose value
is not text, is a claim with an empty Value and the Caveat `the tag is present and empty` or
`the tag is present but its value is not text ({type name}, {n} bytes)`; a text with a NUL
character is quoted up to the NUL with the Caveat `the value continues after a NUL character`.
An item that was not read to its end (read limit, end of file) gives no claim, because a text read
in part must not be matched against the hypothesis table; coverage says that something is missing
(6.5).

**Caveats of clues that come from the bitstream.** The clues built from the analyzer facts of a
track (groups `producer` and `fingerprint`,
`src/Mp4Enterprise.Engine/Features/OpenMedia/ProducerClues.cs:31-37`) get the `Caveat`
`read from samples parsed with a NAL length size the file does not declare` when the facts of that
track contain a fact of group `hypothesis` (task 01 emits one whenever an entry of the track was
parsed under a hypothesised size). The fact's Meaning, which carries task 01's own suffix, is
still copied verbatim. The rule is keyed on the fact group, the same way the collector already
selects facts, so it needs neither a text match nor a compile-time dependency on task 01.

### 6.3 Hypotheses

**Decided (Q9):** unranked, table-driven, only from a literal claim that is present.
A hypothesis is emitted only when a row of the match table matches a stated clue. Nothing is
inferred from the absence of a clue.

What is guessed (the identity) and why a clue points to it (the row) are separate tables, so that
two rows for the same product produce the same guess whatever their wording.

Identities:

| Identity | Role | Value (display) | About (the hypothesis' Meaning) |
| --- | --- | --- | --- |
| `ffmpeg-libavformat` | muxer | `FFmpeg libavformat` | - |
| `apple-core-media` | muxer | `Apple Core Media` | `Used by iPhone, iPad and macOS recordings and exports.` |
| `apple-quicktime-classic` | muxer | `classic QuickTime or older Apple software` | - |
| `gpac` | muxer | `GPAC (MP4Box)` | - |
| `l-smash` | muxer | `an L-SMASH based muxer` | - |
| `bento4` | muxer | `Bento4` | - |
| `mainconcept` | muxer | `a MainConcept encoder or SDK` | `Used by Adobe Media Encoder, Premiere exports and others.` |
| `google` | muxer | `Google` | `Seen in YouTube downloads and Chrome based recorders.` |
| `handbrake` | application | `HandBrake` | - |
| `ffmpeg-libavcodec` | encoder | `an encoder driven through FFmpeg libavcodec` | - |
| `x264` | encoder | `x264` | - |
| `device:{make}\|{model}` (the literal values, either may be empty) | device | `{make} {model}` (the parts that exist) | - |

Match rows (ordinal, case-sensitive; the first matching row of a clue wins):

| Stated clue | Match | Identity | Note carried by the support |
| --- | --- | --- | --- |
| handler name | equals `VideoHandler`, `SoundHandler` or `SubtitleHandler` | `ffmpeg-libavformat` | `default handler name of FFmpeg; other writers copy it` |
| handler name | starts with `Core Media` | `apple-core-media` | - |
| handler name | starts with `Apple ` | `apple-quicktime-classic` | - |
| handler name | contains `GPAC` | `gpac` | - |
| handler name | starts with `L-SMASH` | `l-smash` | - |
| handler name | starts with `Bento4` | `bento4` | - |
| handler name | starts with `Mainconcept` | `mainconcept` | - |
| handler name | starts with `ISO Media file produced by Google` | `google` | - |
| tool tag | starts with `Lavf` | `ffmpeg-libavformat` | - |
| tool tag | starts with `HandBrake` | `handbrake` | - |
| compressor name | starts with `Lavc` | `ffmpeg-libavcodec` | - |
| bitstream fact `producer` | starts with `x264` | `x264` | - |
| device tags of one container | make and/or model present | `device:{make}\|{model}` | - |

Merging: hypotheses with equal role **and identity** are one record whose `Support` lists every
supporting clue in order (the first 4; the rest counted in `SupportOmitted`). A file written by
FFmpeg has the default handler names and a `Lavf` tool tag: that is **one** `muxer` hypothesis
with three supports, two of which carry the note of their row.

Hypotheses with the same role and different identities are all kept, in the order their first
support appears, unranked. **Several guesses for one role are not a contradiction and are never
called one:** an encoder is driven by a library (`Lavc` in the compressor name and `x264` in the
SEI of the same FFmpeg file), and a file is remuxed or re-tagged after it was encoded. The tool
has no evidence that tells successive processing steps from a copied text, so it shows the
guesses side by side, says once that several guesses for a role can all be true (6.6), and raises
no finding.

### 6.4 Limits and the state budget

| Limit | Value | When hit |
| --- | --- | --- |
| Bytes read per tag container | 65,536 | coverage `tag-limit` |
| Children examined per container | 256 | coverage `tag-limit` |
| Tag claims kept in total | 64 | coverage `tag-limit` |
| Compressor-name claims per track | 16 | coverage `tag-limit` (the names of later sample entries are not collected) |
| Characters per value | 256 | the clue's `Caveat` |
| Supports listed per hypothesis | 4 | `SupportOmitted` |

Charged to the state budget before it is kept (rule 8 of section 1): each tag claim,
compressor-name claim and hypothesis reserves 512 bytes plus 2 bytes per character of its texts
(for a hypothesis: its identity, its value and the names and values of its listed supports);
the buffer a tag container is read into is reserved while it is in use and released afterwards.
When a reservation is refused, reading stops, the claims and hypotheses kept so far stay, no
hypothesis is built from a claim that was not kept, and the coverage entry is Partial
`state-budget` (6.5).

### 6.5 Coverage

Stage **`producer`**, track 0, scope **`container-tags`**, always emitted when the file has a
`moov` box:

| State | Reason | Condition (first that applies) | Detail |
| --- | --- | --- | --- |
| Partial | the budget's reason, else `time-budget` | the analysis budget ran out while reading tags | `The analysis budget ran out while reading metadata tags; producer tags may be missing.` |
| Partial | `state-budget` | a state reservation of 6.4 was refused | `The memory budget ran out while producer claims were collected; tags, compressor names and hypotheses after that point are missing.` |
| Partial | `tags-unreadable` | a tag container lies partly beyond the end of the file, its children do not parse, or an `ilst` addresses its items through a `keys` box that is missing, cut or does not parse | `{n} metadata container(s) are cut or malformed; producer tags in them may be missing.` |
| Partial | `tag-limit` | a limit of 6.4 was hit | `Producer claims beyond the limits were not collected ({limits}); some may be missing.` |
| Complete | | | |

No `moov` box: Skipped `no-moov` (the reason the movie stage already uses).

Encoder text inside the bitstream is covered by the bitstream stage; the producer stage adds
nothing for it. The page qualifies its "none found" sentence instead (6.6).

Producer evidence never raises a finding.

### 6.6 Presentation (task 07)

File page, three sections in this order, replacing `Producer clues: {group}`:

| Section | Rows | Field id | Meaning text |
| --- | --- | --- | --- |
| `Producer: stated in the file` | `Stated` clues, in group order | `producer.stated` | `Stated in the file at {Source}.` (or `Stated in the file.`), then the clue's Meaning, then `Qualification: {Caveat}.` when the clue has a caveat |
| `Producer: observed by this tool` | `Observed` clues | `producer.observed` | `Observed by this tool in the structure.`, then the Meaning, then `Qualification: {Caveat}.` when present |
| `Producer: hypotheses` | `Inferred` clues; name is the role | `producer.inferred` | `Inferred by this tool from: {support text}. Not a fact of the file.`, then the hypothesis' Meaning (the identity's "About") when it has one |

Support text: the listed supports joined by `; `, each written
`{Name} "{Value}" ({Source}{; Note}{; Caveat})` (the note and the caveat only when present; a Value
longer than 80 characters is quoted as its first 80 characters followed by `...`, the whole value
being in the stated row and in JSON), then,
when supports were omitted, ` and {n} more` or ` and {n} more, {k} of them with a qualification`.
Example for a default FFmpeg file:
`1 (video): handler name "VideoHandler" (track 1, hdlr; default handler name of FFmpeg; other writers copy it); 2 (audio): handler name "SoundHandler" (track 2, hdlr; default handler name of FFmpeg; other writers copy it); Encoding tool "Lavf63.1.102" (moov/udta/meta/ilst)`.

The hypotheses section opens with the note: `Guesses from the texts named with each one. Such
texts are easily copied, rewritten or removed; none of this identifies who made the file. Several
guesses for one role are not a contradiction: one tool can drive another, and a file can pass
through more than one tool.` It is omitted when there is no hypothesis. The page never says that
hypotheses disagree: it has no evidence for that, and unequal texts are not such evidence.

The stated section ends with one note for each kind of claim that is missing:

| Missing | Note | Qualified form |
| --- | --- | --- |
| no clue of group `Tool` | `No writing tool or encoder tag is stated in the tag locations this tool reads.` | when the `container-tags` coverage is not Complete: `No writing tool or encoder tag was found in the metadata that could be read.` |
| no clue of group `Device` | `No device make or model is stated in the tag locations this tool reads.` | `No device make or model was found in the metadata that could be read.` |
| no stated clue whose Source starts with `bitstream` | `No encoder text was found in the video bitstream.` | when a video track's `bitstream` coverage is not Complete: `No encoder text was found in the samples that were scanned.`; when the bitstream was not scanned at all: `The video bitstream was not scanned, so encoder text inside it was not looked for.` |

The plain notes say "in the tag locations this tool reads" and not "in the file": only the
containers and tags of 6.2 are read; a file-level `meta` box, `uuid` boxes and XMP are not.

Meanings of producer rows, like every sentence the tool composes, are not cut at 240 characters
on the page (rule 12 of section 1); names and values are.
JSON contract: `ProducerDto` keeps its four positional members and gains optional `Group`, `Role`,
`Identity`, `Source`, `Caveat`, `Support` (a list of `ProducerSupportDto(Name, Value, Source,
Note, Caveat)`), `SupportOmitted` and `SupportOmittedWithCaveat`. `Kind` is `Stated`, `Observed`
or `Inferred`. Nothing of a clue is flattened into one string on the way to JSON.

The suffix that `PageText.CoverageMeaning` adds to entries that do not degrade the result,
`(requested; it does not make the analysis partial)` (`FilePage.cs:51`), is wrong for
`decoded-pixels` today and would be wrong for `aac-extension`. Task 07 changes it to `(it does not
make the analysis partial)`.

Structured colour evidence in the JSON contract: **decided (Q7)** (not in S10; the facts
carry it as text, and S13 defines the export contract).

## 7. What S10 leaves out

| Item | Why | Where it goes |
| --- | --- | --- |
| `pasp` versus VUI sample aspect ratio (**decided (Q8)**: deferred) | geometry, not colour or provenance | a later stage |
| Parsing AAC frames for implicit SBR/PS | needs a raw_data_block parser (hard) | a later task (Q2) |
| Encoder text in AAC fill elements | same parser | with the above |
| HDR10+, Dolby Vision, other ITU-T T.35 payloads | not in the acceptance row | later |
| Fingerprint-based producer hypotheses and their ranking | `docs/product-plan.md:45` puts them after literal metadata | later |
| The analyzer being chosen by the first sample entry of a track | existing limitation, unrelated | follow-up |
| Structured colour DTO | decided (Q7) | S13 |
