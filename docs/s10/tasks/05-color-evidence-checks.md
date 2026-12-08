# Task 05 - Colour and HDR: compare per sample entry and per run, keep conflicts, honest coverage

| | |
| --- | --- |
| Tier | **bounded** (Opus 5.5): one static class rewritten against a fixed model; every comparison, message, reason code and precedence is stated below |
| Depends on | task 02 (the `BitstreamColorEvidence` model). Q5, Q6 and Q8 were decided on 2026-12-08 |
| Blocks | task 07 |
| Runs in parallel with | 03, 04, 06, 08 |

Decided on 2026-12-08: Q5 = the new reason codes replace the old ones; Q6 = Warning, basis
Interop; Q8 = no `pasp` comparison in S10.

## Goal

`ColorChecks` compares the container's colour box with the bitstream only for a track with one
sample entry and one unchanging SPS, never compares `mdcv`/`clli` with the HDR SEI messages, gives
up with `changing-configuration` otherwise, raises `color.hdr-incomplete` even when the bitstream
was only partly read, and uses one reason code for both malformed and unsupported container
colour. After this task every sample entry is compared with every run of bitstream evidence, both
sides of a conflict are kept in the finding, and each reason code has one meaning.

## Ground rules for this repository

- Sources are CRLF and ASCII only. No `sed -i`. Warnings are errors.
- Build `dotnet build Mp4Enterprise.slnx -c Debug`; test
  `dotnet test Mp4Enterprise.slnx -c Debug --no-build --filter "Category!=Desktop"`.
- A value that is not declared (`null` in the model) takes part in no comparison. Never write
  `?? 2` or any other default.
- "Not seen in a partial scan" is never reported as "absent".
- Each rule needs a test that fails without the change and passes with it.
- Do not commit or switch branches; touch only the files listed.

## Inputs

`ColorChecks.Run(MovieModel movie, IReadOnlyList<TrackBitstream> tracks, FindingSink sink)`
(`src/Mp4Enterprise.Engine/Features/OpenMedia/ColorChecks.cs:14`); the signature stays.

Bitstream side, from `ITrackAnalysis.Color` (defined by task 02 in
`src/Mp4Enterprise.Engine/Codecs/CodecContracts.cs`):

```csharp
internal readonly record struct SampleSpan(int First, int Last, int Scanned);   // zero-based samples
internal sealed record VuiColour(bool VuiPresent, bool SignalTypePresent, int? VideoFormat, bool? FullRange,
    bool DescriptionPresent, int? Primaries, int? Transfer, int? Matrix)          // null = not declared
{ bool Cut; }   // the VUI ends before its colour fields: nothing is known, nothing is compared
internal sealed record ColourRun(int Entry, SampleSpan Span, VuiColour Vui, int BitDepthLuma, int BitDepthChroma, int ChromaFormatIdc);
internal sealed record SeiRun<T>(int Entry, SampleSpan Span, T Value);
internal sealed record BitstreamColorEvidence
{
    IReadOnlyList<ColourRun> Colour; IReadOnlyList<SeiRun<MasteringDisplay>> Mastering;
    IReadOnlyList<SeiRun<ContentLightLevel>> ContentLight; IReadOnlyList<SeiRun<int>> PreferredTransfer;
    bool ScanComplete; int UnresolvedSamples; int SeiUnparsedSamples; bool RunsTruncated;
    IReadOnlyList<int> HypothesisedEntries;   // entries parsed with an undeclared NAL length size
}
```

`Entry` is the one-based sample description index; match it with
`SampleEntryInfo.DescriptionIndex`. A run describes scanned samples only.

Container side: the children of each `SampleEntryInfo` of the track
(`ChildBoxInfo(Type, Offset, PayloadOffset, PayloadLength, Payload, Cut)`), parsed with
`ColrBox.Parse`, `MdcvBox.Parse`, `ClliBox.Parse`
(`src/Mp4Enterprise.Engine/Formats/IsoBmff/Boxes/ColrBox.cs`, `HdrBoxes.cs`). Use a private
`FindingSink` for these parses or pass none: the box rules for these boxes are already raised by
the structure pass and must not be raised twice (see
`tests/Mp4Enterprise.Engine.Tests/DetailsIntegrationTests.cs:117-132`).

`MasteringDisplay` (`src/Mp4Enterprise.Engine/Common/ColorMetadata.cs:10`) contains arrays: compare
the six primaries, the two white point values and the two luminances one by one.

Span text (sample numbers one-based):

- `Scanned == Last - First + 1` and more than one sample: `samples {First+1}-{Last+1}`
- one sample: `sample {First+1}`
- otherwise: `{Scanned} scanned sample(s) between sample {First+1} and sample {Last+1}`

## Rules

For every video track. No colour evidence (`Color` is null): the existing entry (`metadata`,
Skipped, `no-bitstream-color`, not degrading) and nothing else. Otherwise, for every sample entry
`e` of the track:

### R1. Container colour state of entry `e`

| `colr` children of `e` | Consequence |
| --- | --- |
| none | nothing to compare |
| one that is `Cut`, has no payload, or parses with `Truncated` | condition **unreadable** for `e`; that box is not compared |
| exactly one readable box with colour codes (`HasColourCodes`) | it is compared (R2) |
| two or more readable boxes with colour codes | condition **ambiguous** for `e`; none is compared |
| a readable box without colour codes (ICC or unknown type) | condition **unsupported** for `e`; a colour-code box of the same entry is still compared |

### R1b. Container HDR state of entry `e`

Decided separately for `mdcv` (minimum payload 24 bytes) and for `clli` (minimum 4 bytes):

| `mdcv` (or `clli`) children of `e` | Consequence |
| --- | --- |
| none | nothing to compare |
| any that is `Cut`, has no payload, has a payload shorter than the minimum, or does not parse | condition **HDR unreadable** for that box of `e`; it is not compared (its own box rule reports it) |
| exactly one readable | it is compared (R3) |
| two or more readable | condition **HDR ambiguous** for that box type of `e`; none is compared |

Both conditions are coverage matters whatever the state of the bitstream evidence (R5).

### R2. `color.metadata-conflict` (existing rule, id and severity unchanged)

For the comparable `colr` of `e` and each colour run of `e`:

| Field | Field path | Offset | Conflict when |
| --- | --- | --- | --- |
| Colour primaries | `colr.colour_primaries` | payload + 4 | run `DescriptionPresent`, `colr.Primaries != 2`, run value `!= 2`, values differ |
| Transfer characteristics | `colr.transfer_characteristics` | payload + 6 | same for transfer |
| Matrix coefficients | `colr.matrix_coefficients` | payload + 8 | same for matrix |
| Full range flag | `colr.full_range_flag` | payload + 10 | `colr.HasRangeFlag`, run `SignalTypePresent`, values differ |

A run whose `Vui.Cut` is true is not compared for any field (condition **bitstream colour
unreadable**, R5 row 3b); it never produces a conflict and never counts as "declares nothing".

One finding per entry, field and bitstream value: runs of `e` that declare the same value for the
field share one finding that names the first span and counts the others. Message:

`{Field}: the colr box of sample entry {e} declares {outer}; the SPS VUI declares {inner} in {span text}{more}. Decoded pixel values were not checked.`

`{more}` is empty or ` and {k} more range(s)`. The sentence "The container takes precedence" is
removed. Subject `EntityKey.Track(track)`, as today.

### R3. `color.hdr-metadata-conflict` (new rule in `ColorRules`, added to `ColorRules.All`)

| | |
| --- | --- |
| Id | `color.hdr-metadata-conflict` |
| Severity / basis | Warning / Interop |
| Title | `Container HDR metadata differs from the bitstream SEI` |
| Explanation | `The mastering display or content light level stored in the sample entry is not the one carried by the SEI messages of the video. Players read one or the other, so the same file can be tone-mapped differently. Decoded pixels were not checked.` |
| What to check | `Compare the mdcv and clli boxes with SEI messages 137 and 144 and ask the producer which is intended; a remux that copied the boxes from another source is a common cause.` |

For entry `e`:

- the one comparable `mdcv` child (R1b): compare with
  every mastering-display run of `e`. Conflict when any of the ten values differs. Field path
  `mdcv`, offset the box payload offset. Message:
  `Mastering display: the mdcv box of sample entry {e} declares {container}; SEI message 137 declares {sei} in {span text}{more}.`
  Value text: `luminance {min}-{max}, primaries ({x0},{y0}) ({x1},{y1}) ({x2},{y2}), white point ({wx},{wy})`
  with the raw integers of the record.
- the one comparable `clli` child (R1b): compare with
  every content-light run of `e`. Conflict when either value differs. Field path `clli`. Message:
  `Content light level: the clli box of sample entry {e} declares MaxCLL {a}, MaxFALL {b}; SEI message 144 declares MaxCLL {c}, MaxFALL {d} in {span text}{more}.`

One finding per entry, box and distinct SEI value. Values are compared literally; an all-zero box
is compared like any other. A box that is unreadable or ambiguous (R1b) is not compared; that
comparison was not made, and the `hdr-metadata` coverage entry of R5 says so **even when the
bitstream scan is complete**.

SEI 147 (`PreferredTransfer`) is never compared with anything.

### R4. `color.hdr-incomplete` (existing rule, unchanged id, severity and message)

Raise for the track (once) when all hold for some entry `e`:

- transfer 16 is declared for `e`: by its comparable `colr` (`Transfer == 16`) or by a colour run
  of `e` (`Vui.Transfer == 16`);
- `e` has no mastering-display run;
- `e` has no `mdcv` child at all (a readable, an unreadable and an ambiguous box all count as a
  box; an unreadable box is not "no box");
- the bitstream evidence is complete: `ScanComplete`, `SeiUnparsedSamples == 0`, `RunsTruncated`
  false.

Whenever the finding is held back because an `mdcv` child is unreadable or ambiguous, or by the
fourth condition, the `hdr-metadata` entry of R5 exists: check this as an invariant in the tests
(cases 15, 16, 32). A readable `mdcv` holds the finding back without any entry, because nothing
is missing then (case 18).

When the `colr` of `e` is not comparable (R1 unreadable or ambiguous) its transfer is not used by
this rule either, and the `metadata` entry says so (R5, closing sentence; case 40).

### R4b. Entries parsed under a hypothesised NAL length size

The analyzer may have parsed the samples of an entry with a NAL length size the file does not
declare (a guess that exactly one size fits). Such entries are listed in
`HypothesisedEntries`, and `ScanComplete` is false for the track. Their runs are compared like
any other, but the guess must stay visible:

- a `color.metadata-conflict` or `color.hdr-metadata-conflict` finding built from a run of such
  an entry ends its message with
  ` (the bitstream side was found by parsing with a NAL length size the file does not declare)`;
- both rules are Warnings and stay Warnings;
- `color.hdr-incomplete` is never raised for such a track (R4 already requires complete
  evidence);
- the coverage gets the row `nal-length-size-hypothesised` of R5.

Findings of R2 and R3 that use a run of such an entry are reported to the sink with
`underHypothesis: true` (the optional parameter task 01 adds to `FindingSink.Report`). The sink
lists 10 findings per rule and track and folds the others into a summary; with the parameter the
summary still says how many of them rest on a hypothesis (case 39).
### R5. Coverage, stage `color`

One entry per track with scope `metadata`. Reason = the first row that applies; `Detail` = the
sentences of **all** rows that apply, in this order, joined by one space. `changing-configuration`
is no longer produced.

| Order | State | Reason | Applies when | Detail sentence |
| --- | --- | --- | --- | --- |
| 1 | Partial | `container-color-unreadable` | R1 unreadable for any entry | `The colr box of sample entry {e} is cut or truncated and was not compared.` (one sentence per entry) |
| 2 | Partial | `ambiguous-container-color` | R1 ambiguous for any entry | `Sample entry {e} has {n} colr boxes with colour codes; none was compared with the bitstream.` |
| 3 | Partial | `parameter-sets-unresolved` | `UnresolvedSamples > 0` | `{n} scanned sample(s) refer to parameter sets that were not found; their colour declaration is unknown.` |
| 3b | Partial | `bitstream-color-unreadable` | any colour run has `Vui.Cut` | `The VUI of the SPS used in {span text} ends before its colour fields; it was not compared.` (one sentence per run) |
| 4 | Partial | `history-limit` | `RunsTruncated` | `More colour or HDR changes were found than are recorded; later ones were not compared.` |
| 4b | Partial | `nal-length-size-hypothesised` | `HypothesisedEntries` is not empty | `Sample entry {e} was parsed with a NAL length size the file does not declare; comparisons that use it rest on that guess.` (one sentence per entry) |
| 5 | Partial | `bitstream-partially-scanned` | `ScanComplete` is false | `The bitstream scan of this track is not complete; colour was compared for the samples scanned only.` |
| 6 | Skipped | `unsupported-container-color` | R1 unsupported for any entry | `Sample entry {e} has a colr box of type {type} (ICC profile or unknown); its content is not interpreted.` |
| - | Complete | | none of the above | |

State = the state of the first row that applies. All of these degrade (default), as today.

When row 1 or row 2 applies, the Detail ends with one more sentence, once:
`The check for missing HDR metadata (color.hdr-incomplete) did not use these colr boxes either.`

A sentence marked "one sentence per entry" (or per run, or per box) is written for the first 4 it
applies to, in entry order; when there are more, the last one is followed by ` and {n} more.`
(a track can have 1,024 sample entries).

Always, when the track has colour evidence: scope `decoded-pixels`, Skipped,
`decoder-not-implemented`, not degrading, with its existing Detail.

Scope **`hdr-metadata`**: one entry per track, emitted when HDR is in play for the track (any
`mdcv` or `clli` child in any entry, any mastering or content-light run, or transfer 16 declared
by a comparable `colr` or a colour run) **and at least one row below applies**. The rows are
independent of each other: a container row applies with a complete bitstream scan, and a
bitstream row applies with readable boxes. Reason = the first row that applies; `Detail` = the
sentences of all rows that apply, in this order, joined by one space. State Partial, degrading.

| Order | Reason | Row applies when | Detail sentence |
| --- | --- | --- | --- |
| 1 | `container-hdr-unreadable` | R1b "HDR unreadable" for any box of any entry | `The {type} box of sample entry {e} is cut or shorter than its syntax and was not compared with the SEI messages.` (`{type}` is `mdcv` or `clli`; one sentence per box) |
| 2 | `ambiguous-container-hdr` | R1b "HDR ambiguous" for any entry | `Sample entry {e} has {n} {type} boxes; none was compared with the SEI messages.` (one sentence per entry and type) |
| 3 | `sei-unparsed` | `SeiUnparsedSamples > 0` | `{n} sample(s) carry SEI data that was not read completely; HDR metadata in them was not compared.` |
| 4 | `bitstream-partially-scanned` | `ScanComplete` is false or `RunsTruncated` | `The bitstream scan of this track is not complete; HDR SEI messages outside the scanned samples were not seen.` |

No row applies: no `hdr-metadata` entry.

## Files

May change:

- `src/Mp4Enterprise.Engine/Features/OpenMedia/ColorChecks.cs`
- `src/Mp4Enterprise.Engine/Features/OpenMedia/ColorRules.cs`
- new `tests/Mp4Enterprise.Engine.Tests/ColorChecksTests.cs`
- the help text source for rules, if `RuleCatalogTests` or a help inventory test requires an entry
  for the new rule (name the file in the report)

Must not change: `Codecs/*`, `Formats/*`, `OpenMediaPipeline.cs`, `ProducerClues.cs`, `Details/*`,
`MediaInspection.cs`, the Contracts project, `DetailsIntegrationTests.cs` (its colour test must
pass unmodified), `README.md`, `docs/`.

## Test cases

Build inputs in one of two ways:

- **Container side from a real file, bitstream side from a stub.** Take
  `tests/Fixtures/avc_10bit_hdr10.mp4` (one avc1 entry with `colr` nclx 9/16/9, `mdcv` and
  `clli`; read the range flag and the HDR values from the parsed boxes in the test rather than
  hard-coding them), mutate bytes when needed, and run the pipeline with an `AnalyzerRegistry`
  holding a stub `ICodecAnalyzer` whose `ITrackAnalysis.Color` returns the evidence of the case
  (the stub pattern is in `tests/Mp4Enterprise.Engine.Tests/OpenMediaPipelineTests.cs:20-44`).
- **Everything real**: `Snapshots.Keep(file, new AnalysisOptions { Bitstream = BitstreamMode.Full },
  AnalyzerRegistry.Default)` as in `DetailsIntegrationTests.cs:86-101`.

"Agreeing evidence" = one colour run `Entry 1` whose VUI declares 9/16/9 and the same range as
the `colr` box; one mastering run and one content-light run equal to the boxes; `ScanComplete`.

| # | Container | Bitstream evidence | Expected |
| --- | --- | --- | --- |
| 1 | unmodified | agreeing | no colour finding; `metadata` Complete; `decoded-pixels` entry; no `hdr-metadata` entry |
| 2 | unmodified | real analyzer, full mode | as case 1 (guards the units and ordering of `mdcv` against SEI 137) |
| 3 | unmodified | run A `[0-29]` 9/16/9, run B `[30-59]` 1/1/1 | three `color.metadata-conflict` findings (primaries, transfer, matrix), each naming `samples 31-60`; `metadata` Complete (no `changing-configuration`) |
| 4 | unmodified | runs A, B, A, B with B = 1/1/1 | still three findings; messages contain `and 1 more range(s)` |
| 5 | unmodified | one run, description present, primaries 2 | no primaries conflict |
| 6 | `colr` primaries byte set to 2 | one run declaring 1 | no primaries conflict |
| 7 | unmodified | one run with `DescriptionPresent` false (nulls) | no conflict of primaries/transfer/matrix |
| 8 | range bit flipped (`PayloadOffset + 10 ^= 0x80`) | agreeing | one `color.metadata-conflict` with field path `colr.full_range_flag` |
| 9 | range bit flipped | one run with `SignalTypePresent` false | no range conflict |
| 10 | unmodified | mastering run with `MaxLuminance` differing from the box | one `color.hdr-metadata-conflict`, field path `mdcv`, message names both luminances and the span |
| 11 | unmodified | two mastering runs, first equal to the box, second different | one finding, naming the second span |
| 12 | unmodified | content-light run differing | one `color.hdr-metadata-conflict`, field path `clli` |
| 13 | unmodified | agreeing plus a `PreferredTransfer` run of 18 | no finding |
| 14 | `mdcv` and `clli` types overwritten with `free` | colour run 9/16/9, no SEI runs, `ScanComplete` | `color.hdr-incomplete` |
| 15 | as 14 | as 14 but `ScanComplete` false | **no** `color.hdr-incomplete`; `hdr-metadata` Partial `bitstream-partially-scanned`; `metadata` Partial `bitstream-partially-scanned` |
| 16 | as 14 | as 14 but `SeiUnparsedSamples = 2` | no `color.hdr-incomplete`; `hdr-metadata` Partial `sei-unparsed` with `2 sample(s)` |
| 17 | as 14 | as 14 plus one mastering run | no `color.hdr-incomplete` |
| 18 | unmodified (`mdcv` present) | no SEI runs, `ScanComplete` | no `color.hdr-incomplete` |
| 19 | `colr` box size shortened so its payload is cut (or the file cut inside it) | agreeing | `metadata` Partial `container-color-unreadable`; no `ambiguous-container-color` |
| 20 | `colr` colour type overwritten with `prof` | agreeing | `metadata` Skipped `unsupported-container-color`, Detail names `prof` |
| 21 | a second nclx `colr` child in the entry (synthetic entry, or `mdcv` rewritten into a second `colr` of equal size if the sizes allow; otherwise a stub movie) | agreeing | `metadata` Partial `ambiguous-container-color`; no conflict finding |
| 22 | unmodified | agreeing but `UnresolvedSamples = 3` | `metadata` Partial `parameter-sets-unresolved` |
| 23 | unmodified | agreeing but `RunsTruncated` | `metadata` Partial `history-limit`; `hdr-metadata` Partial `bitstream-partially-scanned` (row 4 applies through `RunsTruncated`) |
| 24 | case 19 container | case 22 evidence | reason `container-color-unreadable`; Detail contains both sentences |
| 25 | `tests/Fixtures/avc_resolution_change.mp4` (two entries) with the real analyzer | - | no `changing-configuration`; `metadata` Complete or a reason from the table, never an unknown code |
| 26 | any file | `Color` null (bitstream mode Off) | `metadata` Skipped `no-bitstream-color`, not degrading; no `decoded-pixels` entry (as today) |
| 27 | `DetailsIntegrationTests.Container_color_conflicts_are_found_without_opening_a_details_page` | - | passes unmodified |

| 28 | unmodified | one colour run of entry 1 declaring 1/1/1, `HypothesisedEntries = [1]`, `ScanComplete` false | three `color.metadata-conflict` findings, each a Warning whose message ends with ` (the bitstream side was found by parsing with a NAL length size the file does not declare)`; `metadata` Partial `nal-length-size-hypothesised`, Detail also contains the `bitstream-partially-scanned` sentence |
| 29 | as 14 | as 14 but `HypothesisedEntries = [1]` and `ScanComplete` false | no `color.hdr-incomplete` |
| 30 | unmodified | a differing mastering run of entry 1, `HypothesisedEntries = [1]`, `ScanComplete` false | `color.hdr-metadata-conflict` whose message ends with the same suffix |

Container HDR boxes that cannot be compared, and a VUI that was not read:

| # | Container | Bitstream evidence | Expected |
| --- | --- | --- | --- |
| 31 | the `mdcv` child has a payload of 10 bytes (shorten the box and turn the freed bytes into a `free` box, or build the entry's children by hand in a stub movie; say which in the report); `colr` says transfer 16 | a mastering run that **differs** from the original box, no other problem, `ScanComplete` | no `color.hdr-metadata-conflict` for `mdcv`; **`hdr-metadata` Partial `container-hdr-unreadable`**, Detail `The mdcv box of sample entry 1 is cut or shorter than its syntax and was not compared with the SEI messages.`; no `color.hdr-incomplete` |
| 32 | as 31 | no SEI runs at all, `ScanComplete` | no `color.hdr-incomplete` (a box exists); `hdr-metadata` Partial `container-hdr-unreadable` (the pair to case 14, where the box is absent and the finding is raised without a coverage entry) |
| 33 | the `clli` payload cut to 2 bytes | agreeing | `hdr-metadata` Partial `container-hdr-unreadable`, Detail names `clli`; the `mdcv` comparison is still made (no finding, values agree) |
| 34 | as 31 | as 31 but `SeiUnparsedSamples = 2` | reason `container-hdr-unreadable` (first row); Detail contains the `mdcv` sentence **and** the `2 sample(s) carry SEI data` sentence |
| 35 | as 31 | as 31 but `ScanComplete` false | reason `container-hdr-unreadable`; Detail contains that sentence and the `bitstream scan of this track is not complete` sentence |
| 36 | a second `mdcv` child in the entry (synthetic entry, or the `clli` rewritten into a second `mdcv` when the sizes allow; otherwise a stub movie) | a mastering run that differs from both | no `color.hdr-metadata-conflict`; `hdr-metadata` Partial `ambiguous-container-hdr`, Detail `Sample entry 1 has 2 mdcv boxes; none was compared with the SEI messages.` |
| 37 | unmodified | one colour run with `Vui.Cut` (all other members false/null), `ScanComplete` | no `color.metadata-conflict`; `metadata` Partial `bitstream-color-unreadable`; no `color.hdr-incomplete` from that run |
| 38 | a stub movie whose track has 6 sample entries, each with a cut `colr` | agreeing for entry 1 | `metadata` Partial `container-color-unreadable`; Detail names sample entries 1 to 4 and ends with `and 2 more.` |
| 39 | a stub movie with three sample entries, each with a `colr` that differs from its colour run in primaries, transfer, matrix and range | three colour runs, all three entries in `HypothesisedEntries` | 12 conflicts: 10 `color.metadata-conflict` findings with the R4b suffix and one summary finding whose message ends with `12 of them rest on a hypothesis of this tool, not on a declaration of the file; the coverage of the track says which.` |
| 40 | one entry with two `colr` boxes of type `nclx`, both with transfer 16; no `mdcv`, no `clli` | one colour run without colour description; no SEI runs; `ScanComplete` | no `color.hdr-incomplete`; `metadata` Partial `ambiguous-container-color`; Detail ends with `The check for missing HDR metadata (color.hdr-incomplete) did not use these colr boxes either.` |
| 41 | case 40 with one of the two `colr` boxes turned into `free` (the pair to case 40) | as 40 | `color.hdr-incomplete` is raised; no `ambiguous-container-color` |

Regression pairs: 3, 4, 10-12, 15, 16, 19-24, 28-40 fail before the change (31-35: today a
complete scan emits no `hdr-metadata` entry at all, whatever the boxes look like). 1, 2, 5-9, 13,
14, 17, 18, 25-27, 41 pin behaviour that must hold after; 5, 6, 7 and 9 are the "not declared is
never compared" guards and must each be shown to fail if the corresponding null/2 check is
removed (do that once by hand and say so in the report).

## Done

- The non-desktop suite passes; `RuleCatalogTests` accepts the new rule.
- The strings `changing-configuration` and `takes precedence` no longer occur under `src`.
- The report lists changed expectations in existing tests and anything seen outside the file list.
