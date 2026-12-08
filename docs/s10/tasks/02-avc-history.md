# Task 02 - AVC: parameter-set, colour, HDR SEI and encoder-text history

| | |
| --- | --- |
| Tier | **hard** (Fable): changes the walker, the SEI path, the epoch bookkeeping and a shared interface at once; the run rules interact with sampled scans and state budgets |
| Depends on | task 01 (same files) |
| Blocks | tasks 05 and 07 |
| Runs in parallel with | 03, 04, 06, 08 |

## Goal

Today the analyzer keeps one colour declaration, the first HDR SEI values and the first encoder
text per track, stores undeclared colour values as the number 2, drops SEI data it could not read
without a trace, and loses parameter-set history beyond "first used by sample N". After this task
the analyzer records **where each value applies** as runs over the scanned samples, keeps
undeclared values as "not declared", and reports every limit and every unread SEI through
coverage.

## Ground rules for this repository

- Sources are CRLF and ASCII only. No `sed -i`. Warnings are errors.
- Build `dotnet build Mp4Enterprise.slnx -c Debug`; test
  `dotnet test Mp4Enterprise.slnx -c Debug --no-build --filter "Category!=Desktop"`.
- Never store, show or compare a value the stream does not declare.
- Each rule needs a test that fails without the change and passes with it.
- Do not commit or switch branches; touch only the files listed.

## What is there now

- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcAnalyzer.cs`: `AvcTrackTotals.AddSei` keeps first values
  with `??=` (`:94-105`); `EpochsTruncated` is written at `:420` and never read; `RecordSample`
  (`:361-387`) has the sample number, the entry, the epoch and `AvcSampleResult`; `Finish`
  (`:539-593`) builds coverage and calls `BuildColor`.
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcAccessUnitWalker.cs`: `AvcSampleResult.Sps` is the SPS of
  the first picture of the sample (`:111-142`); `OnSei` (`:529-555`) cuts the NAL at
  `MaxSeiBytes` (`:157`), merges per sample with "last wins" (`:548-551`) and merges
  `sampleSei.Truncated` (`:540`), which nothing reads.
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcSei.cs`: `Truncated` is set for the message cap
  (`:75-79`), a message size beyond the data (`:89-93`) and a payload shorter than its syntax
  (`:101-105`).
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcEpochs.cs`: `MaxEpochs` (`:29`), `Overflowed` (`:36`),
  `Derive` reuses an equal earlier derivation (`:53-77`). **When no generation can be created a
  stale one stands in:** `Derive` returns the parent (`:60-64`, and `:65-70` for a refused
  reservation), `AddRoot` returns the last epoch of whatever entry came before (`:42-47`); the
  caller only stops when the result is negative (`AvcAnalyzer.cs:306-313`) or the reservation was
  refused (`:415-419`), so at the count limit the following samples are recorded with the old
  number (`AvcAnalyzer.cs:368`).
- Readers of the per-sample generation number: `AvcObservationStore` holds it as 16 bits
  (`AvcObservations.cs:19`, `:60`); `CheckReorderDepth` and `ReportOrder` take an SPS from it
  (`AvcTrackScanner.Rules.cs:207`, `:340`); `DescribeSample` rebuilds the parameter sets of a
  sample from it, and uses the entry's base generation for a sample that was not examined
  (`AvcTrackAnalysis.cs:210-227`); the replay is limited to `MaxChain` = 4,096 changes (`:13`,
  `:217-226`, and `:126`, `:156-157` on the configuration page).
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcCatalog.cs`: at most 256 SPS (`:18`), `Truncated`
  (`:24`, `:51-55`), read only by one fact (`AvcFacts.cs:193`). The level and frame-rate checks
  walk the catalog (`AvcTrackScanner.Rules.cs:411`, `:427`).
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcSps.cs`: a VUI that ends early is tolerated and sets
  `VuiTruncated` (`:83`, `:300-305`), which nothing reads; fields after the cut keep their initial
  values.
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcSei.cs`: an x264 text is cut at `MaxText` = 4,096
  characters without a trace (`:65`, `:208-211`).
- A slice whose parameter sets are not known makes the sample incomplete and is a finding only
  for an entry whose sets are certain (`AvcAccessUnitWalker.cs:708-730`); the sample still counts
  as examined, and the coverage can be `Complete` (`AvcAnalyzer.cs:568`).
- State budget: `AnalysisBudget.TryReserveState` (`src/Mp4Enterprise.Engine/Common/AnalysisBudget.cs:45`);
  the limit is the user's and may be as small as one byte
  (`src/Mp4Enterprise.Contracts/InspectionModels.cs:9`, `:18`). The analyzer stops with
  `state-budget` when a reservation is refused (`AvcAnalyzer.cs:368-372`, `:415-419`).
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcTrackScanner.Rules.cs` `BuildColor` (`:491-526`) and
  `SameColour` (`:528-538`).
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcFacts.cs`: `AddVui` (`:415-467`) uses catalog item 0;
  `AddHdr` (`:471-493`) and `AddProducer` (`:497-517`) use the first values.
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcTrackAnalysis.cs` `DescribeEpoch` (`:93-121`).
- `src/Mp4Enterprise.Engine/Codecs/CodecContracts.cs`: `BitstreamColorInfo` (`:43-61`),
  `ITrackAnalysis.Color` (`:105`).
- Consumers of `Color`: `src/Mp4Enterprise.Engine/Features/OpenMedia/ColorChecks.cs` (`:19`,
  `:25`, `:48-49`, `:60-79`), `src/Mp4Enterprise.Engine/Codecs/Aac/AacTrackAnalysis.cs` (returns
  null), test stubs in `tests/Mp4Enterprise.Engine.Tests/OpenMediaPipelineTests.cs:31` and
  `NavigationTestSupport.cs`, and `tests/Mp4Enterprise.Engine.Tests/AvcFixtureTests.cs:254-272`.

## Rules

### R1. Runs

A run is a maximal sequence of **scanned** samples, in decode order and within one sample entry,
that share one key. It records `First`, `Last` (zero-based sample indexes) and `Scanned` (the
number of examined samples in it). Unscanned samples between two scanned samples with the same key
do not end the run; a change of sample entry always does.

| List | Key | Which samples take part |
| --- | --- | --- |
| Colour | the VUI colour declaration, bit depths and chroma format of `AvcSampleResult.Sps` | every scanned sample with a resolved SPS |
| Parameter sets | the epoch number | every scanned sample |
| Mastering display (SEI 137) | the ten values, compared element by element | samples carrying the message |
| Content light (SEI 144) | both values | samples carrying the message |
| Alternative transfer (SEI 147) | the code | samples carrying the message |
| x264 settings text | the text | samples carrying the message |

Scanned samples that join no colour run:

- a sample without a slice (no picture): not counted anywhere; it does not end a run;
- a sample with at least one slice whose PPS, or the SPS that PPS names, is not known (the
  walker's `MissingPps` / missing-SPS slice status): increments `UnresolvedSamples`.

A sample whose SPS has a VUI that ends before its colour fields joins a run like any other; the
`VuiColour` of that run has `Cut` set (R3).

For the SEI lists `Scanned` is the number of carrying samples. Two messages of one type with
different values in one sample give two runs on that sample, in bitstream order (replace the
per-sample "last wins" merge). Hand each value to its list as it is parsed: no per-sample buffer
may hold more values than the list can still take (a sample can carry thousands of SEI
messages). What the SEI parser holds for one sample while that sample is parsed is transient and
bounded (at most 64 messages, `AvcSei.cs:64`, each text at most 4,096 characters, `:65`): reserve
524,288 bytes for it once, before the scan, and release it where `Run` releases the NAL buffer.
If that reservation is refused the scan does not start: `StopFor("state-budget")`.

Foreign `user_data_unregistered` UUIDs: the distinct set with first sample and count, at most 8.

Span text used in facts and notes (sample numbers shown one-based):

- `Scanned == Last - First + 1` and more than one sample: `samples {First+1}-{Last+1}`
- one sample: `sample {First+1}`
- otherwise: `{Scanned} scanned sample(s) between sample {First+1} and sample {Last+1}`

### R2. Limits and the state budget

Each list holds at most 64 runs. When a 65th run would start, the list stops: its truncation flag
is set, the sample number is remembered, and later samples are not recorded in that list. The last
run must not absorb them.

The caps bound one list of one track, not the job, so everything the history keeps is reserved
against the state budget (`budget.TryReserveState`) **before** it is kept:

| Kept item | Reserve |
| --- | --- |
| a run that starts, in any of the six lists | 1,024 bytes |
| an encoder text, in addition to its run | 4 bytes per character |
| a UUID added to the set | 1,024 bytes |

Make the three numbers named constants. The reservations are never released: the history lives
as long as the analysis result (unlike the NAL buffer, which `Run` releases).

Order inside `RecordSample`: reserve for every run and UUID the sample would start, then record
the sample in the observation store. When a reservation is refused:

- the sample is **not** recorded (it stays "not examined") and none of its values is kept;
- the scan stops with `StopFor("state-budget")`, the path a refused observation block takes
  today;
- everything recorded before stays: the runs are true for their samples;
- `ScanComplete` is false, no truncation flag is set (no list reached its cap), and the
  `avc-samples` coverage is Partial `state-budget` with its existing clause.

### R3. Not declared

`VuiColour` (below) carries `null` for every member the SPS does not declare:

- no VUI: `VuiPresent` false, everything else null/false;
- VUI without `video_signal_type`: `VideoFormat` and `FullRange` null;
- signal type without colour description: `Primaries`, `Transfer`, `Matrix` null.

The numbers 2 and 5 that `AvcVui` holds as initial values (`AvcSps.cs:40-45`) must never reach the
evidence, a fact or a comparison when the corresponding presence flag is false.

**A VUI that ends early.** Make the VUI parser record the last part it read without the reader
failing: `AvcVui.ReadThrough`, an ordered value

`None < AspectRatio < Overscan < SignalType < ChromaLocation < Timing < Hrd < PicStruct < Restriction`

set after each part of `ParseVuiCore` (`AvcSps.cs:307-391`) while `bits.Failed` is still false.
It is one position, not one flag per consumer: every field of the VUI belongs to a part, and a
field is used only when `ReadThrough` has reached its part. Fields after the cut keep initial
values that say "absent" or 0; none of those may be shown or tested.

| Consumer | Part it needs | When the part was not read |
| --- | --- | --- |
| `VuiColour` | `SignalType` | `Cut = true`, `VuiPresent = true`, every other member false or null |
| fact `sample aspect ratio` (`AvcFacts.cs:434-438`) | `AspectRatio` | Value `not readable` |
| the colour facts (`AvcFacts.cs:440-452`); fingerprint item `vui colour` (`AvcFingerprint.cs:42`) | `SignalType` | Value `not readable` |
| fact `chroma sample location` (`AvcFacts.cs:458-459`) | `ChromaLocation` | Value `not readable` |
| fact `frame rate` (`AvcFacts.cs:429-432`); fingerprint item `vui timing` (`AvcFingerprint.cs:41`); `CheckVuiFrameRate` (`AvcTrackScanner.Rules.cs:409-423`) | `Timing` | Value `not readable`; the check skips the SPS |
| the HRD fact (`AvcFacts.cs:463`); fingerprint item `vui hrd` (`AvcFingerprint.cs:43`) | `Hrd` | Value `not readable`, never `absent` or `none` |
| the `pic_struct` fact (`AvcFacts.cs:465`); fingerprint item `vui pic_struct` (`AvcFingerprint.cs:45`) | `PicStruct` | Value `not readable` |
| picture timing SEI (`AvcSei.cs:164-176`): its syntax needs the HRD lengths and the picture structure flag | `PicStruct` | the message is not parsed for samples that use this SPS, and nothing is derived from it |
| the bitstream restriction fact (`AvcFacts.cs:461-462`); the reorder fact (`AvcFacts.cs:353`); fingerprint item `vui restriction` (`AvcFingerprint.cs:44`); `CheckReorderDepth` (`AvcTrackScanner.Rules.cs:207-208`); the `max_dec_frame_buffering` part of `CheckLevels` (`AvcTrackScanner.Rules.cs:439`) | `Restriction` | Value `not readable`; the checks are not evaluated for that SPS |

Every `not readable` fact has the Meaning `the VUI of this SPS ends before this field`. The
fingerprint items become producer clues in another stage; `not readable` is the tool's statement
there too.

Coverage `vui-cut` (R5) is emitted whenever an SPS used by a scanned sample has `VuiTruncated`.

### R4. Model (in `Codecs/CodecContracts.cs`; replaces `BitstreamColorInfo`)

```csharp
internal readonly record struct SampleSpan(int First, int Last, int Scanned);

internal sealed record VuiColour(bool VuiPresent, bool SignalTypePresent, int? VideoFormat, bool? FullRange,
    bool DescriptionPresent, int? Primaries, int? Transfer, int? Matrix)
{
    /// The VUI ends before its colour fields were read (R3): nothing is known, nothing is compared.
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
    public bool ScanComplete { get; init; }
    public int UnresolvedSamples { get; init; }
    public int SeiUnparsedSamples { get; init; }
    public bool RunsTruncated { get; init; }
    /// Sample entries parsed with a NAL length size the file does not declare (task 01, R9 below).
    public IReadOnlyList<int> HypothesisedEntries { get; init; } = [];
}
```

`Entry` is the one-based sample description index. `ScanComplete` is true exactly when the
`avc-samples` coverage entry is `Complete`. `RunsTruncated` is true when any of the four lists
above stopped at its limit. `ITrackAnalysis.Color` becomes `BitstreamColorEvidence?`.

`MasteringDisplay` contains arrays: compare element by element, never with record equality.

### R5. Coverage

Stage `bitstream`, the track's ordinal, default `Degrades`. Each entry is added only when its
condition holds. The `avc-samples` entry changes only through the two stops of R2 and R10.

| Scope | State | Reason | Condition | Detail |
| --- | --- | --- | --- | --- |
| `avc-history` | Partial | `history-limit` | a run list or the UUID set stopped at its limit | `More than 64 changes of {names} were found in the samples scanned; changes after sample {n} are not listed.` where `{names}` joins, with `, `, the affected ones of `colour`, `parameter sets`, `mastering display`, `content light level`, `alternative transfer`, `encoder text`, `user data identifiers`, and `{n}` is the smallest stop sample, one-based (for the UUID set the limit in the sentence is still worded as 64 changes; add ` (8 identifiers)` after `user data identifiers`) |
| `avc-parameter-sets` | Partial | `sps-limit` | `AvcCatalog.Truncated` | `More than 256 different SPS were found in the samples scanned. The stream facts, the level check and the frame-rate check cover the first 256 only.` |
| `avc-parameter-sets` | Partial | `parameter-sets-unresolved` | `UnresolvedSamples > 0` | `{n} scanned sample(s) use parameter sets that are neither in the sample entry nor in the samples read before them; their slices were not decoded.` |
| `avc-parameter-sets` | Partial | `vui-cut` | an SPS used by a scanned sample has `VuiTruncated` | `The VUI of {n} SPS ends before its last field. The fields after the cut were not read, and the checks that use them were not made.` |
| `avc-sei` | Partial | `sei-unparsed` | `SeiUnparsedSamples > 0` | `{n} sample(s) carry SEI data that was not read completely ({a} cut by the read window, {b} malformed, {c} with more than 64 messages); colour, HDR and encoder messages in them may be missing.` (a sample counts once per cause it has) |

One entry per row that applies (up to three entries share the scope `avc-parameter-sets`).

The full epoch table has no row here because it is a stop of the scan, not a note next to a
complete scan: see R10.

### R6. New rule `avc.sei-malformed`

| | |
| --- | --- |
| Id | `avc.sei-malformed` |
| Severity / basis | Warning / Spec |
| Title | `SEI message is cut or shorter than its syntax` |
| Explanation | `An SEI message says it is longer than the NAL unit that holds it, or its payload is shorter than the fields its type requires. Decoders skip such messages, so colour, HDR or caption data in them is lost.` |
| What to check | `Look at the tool that wrote or edited the SEI; re-encoding or re-muxing from the source is the only repair.` |

Raised once per sample (hit/example like the other per-sample AVC rules) when a parsed SEI NAL unit
was available **in full** and the parser stopped for a size beyond the data or a payload shorter
than its syntax. When the NAL unit was cut by `MaxSeiBytes`, by the light-mode read window, or by
the end of the file, the cause is "cut by the read window" and no finding is raised. The message
cap (64) is a tool limit: coverage only. The SEI parser itself keeps raising nothing; it has to
tell the walker which of the three causes stopped it (replace the single `Truncated` flag with a
cause).

Add the rule to `AvcRules.All` and to the help inventory so `RuleCatalogTests` and the AVC help
tests pass.

### R7. Facts and configurations

- Exactly one colour run: the `vui` facts keep their names and are built from the run's SPS, not
  from catalog item 0. Colour description when the signal type is absent: Value `not declared`,
  Meaning `video_signal_type_present_flag is 0: the stream declares neither colour description nor
  range. H.264 tells decoders to treat the colour as unspecified and the range as limited; that is
  a decoder rule, not a statement of this file.` When the signal type is present without a
  description: Value `not declared`, Meaning unchanged.
- Several colour runs: the other `vui` facts describe the first run and say so in their Meaning;
  colour gets one fact per run: group `vui`, Name `colour, {span text}`, Value
  `{primaries name}; {transfer name}; {matrix name}; {full|limited} range` with `not declared` in
  place of each undeclared part.
- `hdr`: with one run per list the existing three facts stay. With more, one fact per run named
  `mastering display, {span text}`, `content light level, {span text}`,
  `alternative transfer, {span text}`.
- New group `history`: one fact per parameter-set run, Name `configuration {epoch + 1}`, Value the
  span text, Meaning `parameter-set generation in force for these samples; see the configurations
  below`. Only emitted when there is more than one run.
- `producer`: the existing facts (`producer`, `revision`, `options` and the `x264` settings)
  describe the first encoder-text run. With more than one run each of them ends its Meaning with
  `; from the first of {n} encoder texts, {span text}`, so that no setting reads as valid for the
  whole track. Each further run adds a fact
  Name `producer, {span text}`, Value as the existing `producer` fact for that text, same Meaning.
  The SEI parser must report when it cut a text at 4,096 characters (`AvcSei.cs:208`); every
  `producer` and `x264` fact built from a cut text ends its Meaning with
  `; the text is longer than 4,096 characters and was cut`.
- A colour run whose `VuiColour` has `Cut`: Value `not readable`, Meaning `the VUI of this SPS
  ends before this field`.
- `container / user data`: all recorded UUIDs, comma separated, with ` and more` when truncated.
- When the scan was not complete, every fact above ends its Meaning with
  `; from the samples scanned`.
- `DescribeEpoch`: the opening note lists the runs of the configuration (`used by {span text}`,
  joined by `, `, at most 8 then `and {n} more`) instead of only the first sample. A configuration
  that was never used keeps the existing wording.

### R8. Keep `ColorChecks` behaviour (mechanical adaptation only)

`ColorChecks` is rewritten by task 05. Here it only has to compile and behave as before:

- more than one sample entry, more than one colour run, more than one run in any SEI list, or
  `RunsTruncated`: the existing Partial `changing-configuration` entry;
- no colour run at all: treat as a stream that declares nothing (no comparison, no conflict);
- otherwise compare the single run exactly as today, using only declared (non-null) values, and
  evaluate `color.hdr-incomplete` with `container?.Transfer ?? run.Vui.Transfer` and
  `Mastering.Count == 0`.

### R9. Entries parsed under a hypothesised NAL length size (task 01)

Task 01 lets the analyzer parse the samples of an entry whose NAL length size is not declared,
when exactly one size fits, and marks everything computed from them. This task keeps the marks:

- `BitstreamColorEvidence.HypothesisedEntries` lists the description indexes of such entries.
  Task 01 returned a null `Color` for such a track; now the evidence is returned and carries the
  list. `ScanComplete` is false for such a track (its `avc-samples` coverage is not `Complete`).
- Every fact this task builds or changes (R7) is computed from samples: when the track has a
  hypothesised entry its Meaning ends with task 01's suffix
  `; rests on a NAL length size the file does not declare`. Where both suffixes apply,
  `; from the samples scanned` comes first.
- `avc.sei-malformed` for a sample of such an entry goes through the same marking as every other
  per-sample finding: message +
  ` (parsed with a NAL length size of {L} bytes that the file does not declare)`, severity at most Warning,
  and reported to the sink with `underHypothesis: true` (the optional parameter task 01 adds), so
  that the sink's summary after the tenth occurrence still counts it.
- The runs of such an entry are recorded like any other; nothing in a run says "hypothesised"
  except the entry number being in the list.
- R8 (the temporary `ColorChecks` adaptation): a track whose evidence has a non-empty
  `HypothesisedEntries`, or any colour run with `Cut`, gets the existing Partial
  `changing-configuration` entry and no comparison. Task 05 replaces this.

### R10. No stand-in configuration when a generation cannot be created

Nothing may stand in for a parameter-set generation that could not be created.

- `AvcEpochTable.Derive` and `AddRoot` return a negative number when the table is full or the
  reservation is refused; they never return the parent, the last epoch or any other existing
  number in that case. Remove the sentence "the last epoch then stands in for the following ones"
  and the behaviour it describes. Keep apart "full" and "refused".
- The analyzer stops the scan at that sample: `StopFor("parameter-set-limit")` when the table is
  full, `StopFor("state-budget")` when the reservation was refused. The sample that needed the new
  generation is not recorded in the observation store; `curEpoch` is not changed.
- `avc-samples` coverage: `parameter-set-limit` is a stop reason and takes the place of the other
  stop reasons in the precedence chain (first position). `CoverageText` appends
  `; the scan stopped at sample {n:N0} because more than 65,535 parameter-set configurations were found in this track`
  (`{n}` one-based).
- `EpochsTruncated` and `Overflowed` lose their meaning; remove them or make them mean "the scan
  stopped at the limit". No coverage entry with scope `avc-parameter-sets` is emitted for this.
- Make the limit injectable for tests (an internal constructor parameter); the production value
  stays 65,535.

Why stop rather than go on with "configuration unknown": the per-sample record holds one 16-bit
generation number, and five places read it without an "unknown" case (the two track rules, the
sample page, the first-sample bookkeeping and the catalog). A sample after a stop is "not
examined", which all of them already handle. What each consumer shows for those samples:
`KindLabel` `?`, empty `Summary`, a sample page that says `not examined` and opens with the note
of R11, no run, no fact, `ScanComplete` false, and no track rule sees them.

### R11. Pages never show a configuration as in force unless it is known

In `AvcTrackAnalysis`:

- `DescribeSample` for a sample that was **not examined** opens with the note
  `This sample was not examined by the scan. It is decoded here with the parameter sets of its sample entry only; parameter sets that arrived inside earlier samples are not applied, so slice fields may be wrong or missing.`
  Always, without conditions. (For a hypothesised entry the note of task 01 comes first.)
- When the replay is cut at `MaxChain`, the existing note
  `only the 4,096 most recent parameter set changes are replayed to read this sample` continues
  `; a parameter set that last changed before those is shown as the sample entry has it, or is missing, and may not be the one in force`.
- `DescribeEpoch` with a cut chain: the sentence `parameter sets that arrived inside the samples and are in force in this generation (the latest of each id)`
  becomes `parameter sets that arrived inside the samples in the 4,096 most recent changes (older changes are not replayed, so this list may be incomplete)`.

## Files

May change:

- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcAnalyzer.cs`, `AvcAccessUnitWalker.cs`, `AvcSei.cs`,
  `AvcEpochs.cs`, `AvcSps.cs` (only the `ReadThrough` position of R3),
  `AvcTrackScanner.Rules.cs`, `AvcTrackAnalysis.cs`, `AvcFacts.cs`, `AvcRules.cs`,
  `AvcHelp.cs` and the other `AvcHelp*.cs` files, `AvcFingerprint.cs` (the VUI items of R3, and
  any field you replace), new `AvcHistory.cs`
- `src/Mp4Enterprise.Engine/Codecs/CodecContracts.cs`
- `src/Mp4Enterprise.Engine/Features/OpenMedia/ColorChecks.cs` (R8 only)
- `src/Mp4Enterprise.Engine/Codecs/Aac/AacTrackAnalysis.cs` (the type of `Color` only)
- tests: `AvcTestSupport.cs`, `AvcFixtureTests.cs`, `AvcHelpInventory.cs`, `AvcWalkerTests.cs`,
  `AvcParserTests.cs`, the `Color` member of the stubs in `OpenMediaPipelineTests.cs` and
  `NavigationTestSupport.cs` (that one line each, nothing else in those files), new
  `AvcHistoryTests.cs`, new `AvcSeiTests.cs`

Must not change: `Codecs/Aac/*` other than the one line above, `Features/OpenMedia/ColorRules.cs`,
`ProducerClues.cs`, `OpenMediaPipeline.cs`, `Details/*`, `MediaInspection.cs`, the Contracts
project, `README.md`, `docs/`.

## Test cases

Synthetic, built with `AvcTestTrack` and the SEI builders in `AvcTestSupport.cs`
(`AvcTest.MasteringDisplay`, `ContentLight`, `AlternativeTransfer`, `X264Banner`, `UserData`,
`Sei`). "Gen A/B" are SPS/PPS pairs that differ in VUI colour.

| # | Input | Expected |
| --- | --- | --- |
| 1 | avc3; samples 0-2 use in-band gen A, 3-5 gen B | 2 colour runs `[0-2]`, `[3-5]` with the declared values of A and B; 2 parameter-set runs; 2 `history` facts; 2 `colour, samples ...` facts |
| 2 | A, B, A (2 samples each) | 3 colour runs, 3 parameter-set runs, `EpochCount` 2 or 3 as the table gives; the note of the A configuration lists two spans |
| 3 | SEI 137 value X at sample 0, value Y at sample 3 | 2 mastering runs with `Scanned` 1 each; facts `mastering display, sample 1` and `mastering display, sample 4` |
| 4 | the same value at samples 0 and 3 | 1 run, `First` 0, `Last` 3, `Scanned` 2; the single existing fact |
| 5 | two SEI 137 with different values in sample 0 | 2 runs, both on sample 0, in bitstream order |
| 6 | SEI 144 change and SEI 147 change | as case 3 for their lists |
| 7 | 65 alternating colour runs | 64 runs, `RunsTruncated`, coverage `avc-history` / `history-limit`, Detail names `colour` and the stop sample |
| 8 | a complete SEI NAL whose message size runs past the NAL end | finding `avc.sei-malformed` on that sample; coverage `avc-sei` / `sei-unparsed`, Detail `1 sample(s)` and `1 malformed`; `SeiUnparsedSamples == 1` |
| 9 | SEI 137 with payload size 10 | as case 8; no mastering run |
| 10 | light mode, an SEI NAL larger than the light read window | coverage `sei-unparsed` with `1 cut by the read window`; **no** `avc.sei-malformed` |
| 11 | one SEI NAL with 65 messages | coverage `sei-unparsed` with `1 with more than 64 messages`; no finding |
| 12 | SPS without VUI | one colour run, `VuiPresent` false, all nullable members null |
| 13 | VUI with `video_signal_type`, no colour description | `FullRange` has a value; `Primaries`/`Transfer`/`Matrix` null; fact Value `not declared` |
| 14 | VUI without `video_signal_type` | `FullRange` null; fact Value `not declared` with the "decoder rule" Meaning |
| 15 | non-strict entry, a slice that names an SPS id that was never sent | `UnresolvedSamples == 1`; that sample in no colour run |
| 16 | light mode on a track long enough to be sampled | `ScanComplete` false; span text of the colour run uses the `scanned sample(s) between` form; facts end with `; from the samples scanned` |
| 17 | epoch limit lowered to a small number for the test; 10 samples, each bringing parameter sets that differ from all before; let `k` be the zero-based sample for which no generation can be created | the scan stops there: `SamplesAnalyzed == k`; `avc-samples` is Partial `parameter-set-limit` and its Detail contains `the scan stopped at sample {k+1} because more than`; `HeadAt(s).Examined` is false, `KindLabel(s)` is `?` and `Summary(s)` is empty for every `s >= k`; no run and no `history` fact names a sample from `k` on; the generation number stored for sample `k-1` is its own, and no stored number is shared by two samples that brought different sets; `ScanComplete` false; no coverage entry with scope `avc-parameter-sets` |
| 17b | case 17, sample page of sample `k+1` | opens with the R11 "was not examined" note |
| 17c | two sample entries; the state budget refuses the root generation of the second | the scan stops with `state-budget`; no sample of entry 2 is examined; entry 2's samples are never recorded with a generation of entry 1 |
| 18 | x264 text A at sample 0, text B at sample 3 | two encoder-text runs; an extra `producer, sample 4` fact |
| 19 | 9 different foreign UUIDs | 8 listed with ` and more`; coverage `history-limit` naming `user data identifiers` |
| 20 | two entries with different VUI (`avc_resolution_change.mp4`, or synthetic) | one colour run per entry with `Entry` 1 and 2 |
| 21 | `avc_10bit_hdr10.mp4`, full mode | one colour run declaring 9/16/9; one mastering run; one content-light run; `ScanComplete`; no new coverage entry; no `avc.sei-malformed` |
| 22 | every healthy fixture, light and full mode | coverage identical to before this task; no `avc.sei-malformed` |
| 23 | `DetailsIntegrationTests.Container_color_conflicts_are_found_without_opening_a_details_page` | passes unmodified (R8) |

| 24 | an entry without `avcC` whose samples one size frames (task 01), with in-band SPS/PPS carrying a VUI | `Color` is not null; `HypothesisedEntries` is `[1]`; `ScanComplete` false; the colour run exists; the `vui` facts end with `; rests on a NAL length size the file does not declare` |
| 25 | case 8 (malformed SEI) inside such an entry | `avc.sei-malformed` is raised and its message ends with the hypothesis suffix naming the size |
| 26 | case 24 through the pipeline | `color` / `metadata` is Partial `changing-configuration` (R8), no colour finding |

State budget, unresolved sets, cut VUI, cut text, pages:

| # | Input | Expected |
| --- | --- | --- |
| 27 | case 1 run twice: once with an unlimited budget, reading `budget.StateBytes` at the end, once with the same input and no history (one generation) | the first run reserved at least 2 x 1,024 bytes more per list that got a second run (assert on the difference, not on an absolute number) |
| 28 | case 3 (mastering value changes at sample 3) with a state budget that is exactly large enough for everything up to sample 2 and refuses the next history reservation (find the number by running once with an unlimited budget and reading the budget after sample 2; make the hook for that part of the test support) | the scan stops: `avc-samples` Partial `state-budget`; sample 3 is **not** examined; exactly one mastering run, `[0-0]`; `ScanComplete` false; `RunsTruncated` false; no `avc-history` entry |
| 29 | two x264 texts of 3,000 characters each at samples 0 and 3 | the state reserved grows by at least 4 x 3,000 bytes per text beyond the run cost |
| 30 | a state budget of 1 byte | no exception; coverage Partial `state-budget`; no run, no history fact |
| 31 | a non-strict entry (avc3); sample 2 has a slice that names a PPS nobody sent | `UnresolvedSamples == 1`; coverage `avc-parameter-sets` / `parameter-sets-unresolved` with `1 scanned sample(s)`; `avc-samples` unchanged |
| 32 | a sample that holds only an SEI NAL (no slice) between two samples of one colour run | it is in no run, the run is not split, `UnresolvedSamples == 0`, no `parameter-sets-unresolved` entry |
| 33 | an SPS NAL cut inside its colour description (bits end after `colour_primaries`), used by the samples | the colour run has `Vui.Cut`; every other `VuiColour` member is false or null; fact Value `not readable`; coverage `vui-cut` with `1 SPS`; through the pipeline `color` / `metadata` is not `Complete` and no `color.metadata-conflict` is raised |
| 34 | an SPS NAL cut inside its bitstream restriction block; samples whose reorder depth is 2 | `avc.reorder-exceeds-vui` (the rule `AvcRules.ReorderExceedsVui`) is **not** raised; coverage `vui-cut`; colour is read normally (`Cut` false) |
| 35 | the same samples with the complete SPS declaring `max_num_reorder_frames` 0 | the rule **is** raised (the pair to case 34) |
| 36 | an x264 text of 5,000 characters | the `producer` facts end with `; the text is longer than 4,096 characters and was cut` |
| 37 | a full scan, then the sample page of a sample that was examined; a light-mode scan of a long track, then the page of a sample outside the windows | first page: no "was not examined" note; second page: opens with it |
| 38 | `MaxChain` lowered for the test (injectable) and exceeded | the sample page note contains `may not be the one in force`; the configuration page contains `this list may be incomplete` |
| 39 | an SPS NAL cut inside its NAL HRD parameters (timing readable), used by the samples | fact `frame rate` as declared; the HRD fact has Value `not readable`, not `absent`; fingerprint items `vui hrd`, `vui pic_struct` and `vui restriction` are `not readable`, not `none` or `no`; coverage `vui-cut` |
| 40 | the same SPS complete, without HRD (the pair to case 39) | HRD fact and fingerprint items as today; no `vui-cut` |
| 41 | an SPS cut before `pic_struct_present_flag`; samples that carry a picture timing SEI | the message is not parsed and no value derived from `pic_struct` exists for those samples; with the complete SPS the value is there |
| 42 | two different x264 texts at samples 0 and 3 | the facts `producer` and `options` and every fact of group `x264` end their Meaning with `; from the first of 2 encoder texts, sample 1`; with a single text none of them contains `from the first of` |
| 43 | a state budget below 524,288 bytes | the scan does not start; `avc-samples` Partial `state-budget`; no exception |

Regression pairs: 1-11, 13-20, 24-36, 38, 39 and 41-43 fail before the change (the members or behaviours do
not exist or differ; 17, 17c: today the old generation stands in; 34: today the check runs on a
value that was not read). 12, 21-23, 40 and the first half of 37 pin behaviour that must not move.

## Done

- The non-desktop suite passes; `RuleCatalogTests` and the AVC help inventory accept the new rule.
- `grep -n "?? 2" src/Mp4Enterprise.Engine/Codecs/Avc` finds nothing in colour code.
- The SEI truncation cause and every limit reach a coverage entry.
- No code path returns an existing generation number in place of one that could not be created,
  and no list, text or identifier is kept without a state reservation.
- Every consumer of a VUI field asks `ReadThrough` first (R3); no VUI field is shown or tested
  for a part that was not read.
- The report lists changed expectations in existing tests and anything seen outside the file list.
