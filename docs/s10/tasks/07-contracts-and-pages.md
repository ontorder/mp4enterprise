# Task 07 - Contract and file page: stated, observed and inferred producer evidence

| | |
| --- | --- |
| Tier | **plumbing** (Sonnet 5.5): maps existing records to a DTO and a page; every section title, field id, sentence and condition is given below. It is plumbing only because nothing here decides anything: if a rule seems to need judgement, stop and ask |
| Depends on | tasks 02, 05 and 06 (and 04 for R5) |
| Blocks | task 09 |
| Runs in parallel with | 08 |

## Goal

Show the three kinds of producer evidence apart on the file page and in the JSON report, say
explicitly what is **not** stated in the file, qualify that statement when the tool could not look
everywhere, and fix the wording of coverage entries that do not degrade the result.

## Ground rules for this repository

- Sources are CRLF and ASCII only. No `sed -i`. Warnings are errors.
- Build `dotnet build Mp4Enterprise.slnx -c Debug`; test
  `dotnet test Mp4Enterprise.slnx -c Debug --no-build --filter "Category!=Desktop"`.
- Copy the sentences below exactly. Do not merge, shorten or "improve" them: tests assert them
  and they encode the difference between "the file does not say" and "the tool did not look".
- Do not decide anything about a clue here (no new grouping, no ranking, no hiding). The records
  arrive finished from `ProducerClues`.
- Each rule needs a test that fails without the change and passes with it.
- Do not commit or switch branches; touch only the files listed.

## What is there now

- `src/Mp4Enterprise.Engine/Features/OpenMedia/ProducerClues.cs` (after task 06):
  `ClueBasis { Stated, Observed, Inferred }`; `ProducerClue(Group, Name, Value, Basis, Meaning)`
  with optional `Source`, `Caveat`, `Role`, `Identity`, `Support` (a list of
  `ClueSupport(Name, Value, Source, Note, Caveat)`), `SupportOmitted`,
  `SupportOmittedWithCaveat`, and one function that renders the supports of a hypothesis as text
  (the "support text"; reuse it, do not write a second one). Groups in use: `Brand`, `Encoder`,
  `Tool`, `Device`, `Layout`, `Fingerprint`, `Hypothesis`. The `Source` of a claim that comes from
  the video bitstream starts with `bitstream`. A `Caveat` is a qualification of the evidence (a
  cut text; a text read from samples parsed under a guessed NAL length size): it must reach the
  page and the JSON report wherever the clue or a hypothesis resting on it is shown.
- Coverage (after tasks 02-06): `CoverageEntry(Stage, Track, Scope, State, Reason, Degrades)`;
  producer tags are stage `producer`, scope `container-tags`; bitstream scans are stage
  `bitstream`, scope `avc-samples` or `aac-samples`, per track.
- `src/Mp4Enterprise.Engine/Details/FilePage.cs`: `RecordProducer` (`:151-163` before task 06),
  `PageText.CoverageMeaning` (`:48-52`).
- `src/Mp4Enterprise.Engine/Details/DetailsHelp.cs` `ProducerEntries` (`:64-68`).
- `src/Mp4Enterprise.Contracts/InspectionModels.cs:50`:
  `ProducerDto(string Kind, string Name, string Value, string? Detail)`.
- `src/Mp4Enterprise.Engine/MediaInspection.cs:182`: the mapping.

## Rules

### R1. JSON contract

```csharp
public sealed record ProducerDto(string Kind, string Name, string Value, string? Detail)
{
    public string? Group { get; init; }
    public string? Role { get; init; }
    public string? Identity { get; init; }
    public string? Source { get; init; }
    public string? Caveat { get; init; }
    public IReadOnlyList<ProducerSupportDto>? Support { get; init; }
    public int SupportOmitted { get; init; }
    public int SupportOmittedWithCaveat { get; init; }
}

public sealed record ProducerSupportDto(string Name, string Value, string Source, string? Note, string? Caveat);
```

Mapping in `MediaInspection`: `Kind` = `Stated`, `Observed` or `Inferred` (the enum name);
`Name`, `Value` as today; `Detail` = the clue's Meaning (null when it has none; no synthetic
text: remove the interim texts task 06 put there, `Inferred from: ...` and
` Qualification: ...`); `Group`, `Role`, `Identity`, `Source`, `Caveat` and every member of every
support copied through the same cleaning function the other strings use; the two counts copied.

- Inferred clue: `Role`, `Identity` and `Support` are never null and `Support` is never empty.
- Stated and observed clues: `Role`, `Identity` and `Support` are null; `Caveat` is the clue's.
- A support's `Source` is never null and its `Caveat` is copied, never dropped: this is how a
  hypothesis that rests on a qualified text stays qualified in JSON.
- Nothing is flattened into one string: no member holds supports joined as text.

### R2. File page sections

Replace the per-group sections with three sections, in this order. A section without rows and
without notes is omitted.

| Section title | Rows | Row order | Field id | Name | Value | Meaning |
| --- | --- | --- | --- | --- | --- | --- |
| `Producer: stated in the file` | clues with Basis `Stated` | groups in the order `Brand`, `Tool`, `Device`, `Encoder`, then any other; inside a group the order of the list | `producer.stated` | `{Group}: {Name}` | Value | `Stated in the file at {Source}.` or, without a Source, `Stated in the file.`; then a space and the clue's Meaning when it has one; then, when the clue has a Caveat, a space and `Qualification: {Caveat}.` |
| `Producer: observed by this tool` | Basis `Observed` | list order | `producer.observed` | `{Group}: {Name}` | Value | `Observed by this tool in the structure.`; then a space and the Meaning when present; then, when the clue has a Caveat, a space and `Qualification: {Caveat}.` |
| `Producer: hypotheses` | Basis `Inferred` | list order | `producer.inferred` | the Role | Value | `Inferred by this tool from: {support text}. Not a fact of the file.`; then a space and the clue's Meaning when it has one |

`{support text}` comes from the function task 06 provides. It writes each listed support as
`{Name} "{Value}" ({Source}{; Note}{; Caveat})`, joins them with `; `, and ends with
` and {n} more` or ` and {n} more, {k} of them with a qualification` when supports were omitted.
Do not rebuild it here and do not shorten it: the source and the caveat inside the parentheses
are the only place where a hypothesis says how good its evidence is.

Names and values go through `PageText.Safe` as today; meanings go through `PageText.Sentence`
(R6), so that a source or a caveat at the end of a long meaning is never cut off.

The hypotheses section starts with this note (before its rows):

`Guesses from the texts named with each one. Such texts are easily copied, rewritten or removed; none of this identifies who made the file. Several guesses for one role are not a contradiction: one tool can drive another, and a file can pass through more than one tool.`

There is no other note in this section. In particular the page never says that hypotheses
disagree or contradict each other, and nothing on the page is decided by comparing the Role,
Value or any other text of two hypotheses: a normal FFmpeg file has two `encoder` hypotheses
(the libavcodec wrapper and x264) that are both true. Rows are shown in list order, as they
arrive.

### R3. What is not stated

At the end of the stated section, one note per row of this table whose "missing" condition holds
(the section exists whenever a note is written, even with no rows):

| Missing when | Plain note | Qualified note | The qualified note is used when |
| --- | --- | --- | --- |
| no clue of group `Tool` | `No writing tool or encoder tag is stated in the tag locations this tool reads.` | `No writing tool or encoder tag was found in the metadata that could be read.` | the `producer` / `container-tags` coverage entry is missing or not `Complete` |
| no clue of group `Device` | `No device make or model is stated in the tag locations this tool reads.` | `No device make or model was found in the metadata that could be read.` | same |
| the file has a video track and no `Stated` clue has a Source starting with `bitstream` | `No encoder text was found in the video bitstream.` | (a) `The video bitstream was not scanned, so encoder text inside it was not looked for.` (b) `No encoder text was found in the samples that were scanned.` | (a) every video track's `bitstream` coverage is `Skipped`, or there is none; (b) otherwise, when any video track has a `bitstream` coverage entry that is not `Complete` |

No note for the bitstream row when the file has no video track.

The "tag locations this tool reads" are the six containers and the tag allow-list of the
producer collector. A file-level `meta` box, `uuid` boxes and XMP are not read for producer
claims, which is why the plain notes do not say "in the file".

### R4. Help entries

`DetailsHelp.ProducerEntries`:

- `producer.stated`: keep the existing text and append ` The place the text was read from is named with it.`
- `producer.observed`: unchanged.
- add `producer.inferred`: `A guess of this tool about the encoder, muxer, application or device, made from a text the file carries. The text it rests on is quoted with it, together with where it was read and any qualification of it. Guesses are not ranked and are never a finding. Several guesses for one role can all be true (one tool driving another, or a file processed more than once), and a copied or rewritten tag produces a confident-looking guess that is wrong; the tool cannot tell these apart.`

### R5. Wording of entries that do not degrade the result

`PageText.CoverageMeaning` (`FilePage.cs:48-52`): the suffix for an entry that is not `Complete`
and has `Degrades == false` changes from ` (requested; it does not make the analysis partial)` to
` (it does not make the analysis partial)`. Reason: such entries are no longer only operator
requests (`decoded-pixels`, `aac-extension`).

### R6. The tool's own sentences are not cut

The marks that say "this rests on a guess", "this was cut" or "from the samples scanned" sit at
the end of fact meanings, coverage details and finding messages. Today the page cuts every text
at 240 characters (`FilePage.cs:14-16`) and the JSON mapping at 1,024
(`MediaInspection.cs:245-246`), so a long sentence loses its mark.

- Add `PageText.Sentence(string text)`: the same cleaning as `Safe`, cut only at 2,048
  characters. The sentences the engine composes are bounded at 1,500 characters where they are
  composed, so they never reach this cut.
- Use it for: the meaning of fact rows (`Details/TrackPage.cs:207`, the third argument only);
  the detail of coverage rows (`PageText.CoverageMeaning`, `FilePage.cs:50`); the `Message` row
  of a finding page (`Details/FindingPage.cs:23`; the page title at `:43` stays `Safe`, because
  a title is a label and the row below it has the whole message); the meaning of every producer
  row of R2.
- JSON (`MediaInspection.cs`): the meaning of `FactDto` (`:174`), the detail of `CoverageDto`
  (`:177`), the finding message (`:242`), and `ProducerDto.Detail`, `Caveat` and every
  `ProducerSupportDto.Note` and `Caveat` are cleaned with a limit of 2,048 instead of 1,024.
- Names and values, which can be text of the file, keep `Safe` (240) on pages and 1,024 in JSON.

## Files

May change:

- `src/Mp4Enterprise.Contracts/InspectionModels.cs` (`ProducerDto` and the new
  `ProducerSupportDto` only)
- `src/Mp4Enterprise.Engine/MediaInspection.cs` (the producer mapping, and the cleaning limit of
  the members named in R6)
- `src/Mp4Enterprise.Engine/Details/FilePage.cs` (`RecordProducer`, the one suffix,
  `PageText.Sentence` and its use in `CoverageMeaning`)
- `src/Mp4Enterprise.Engine/Details/TrackPage.cs` (the one argument at `:207`, R6)
- `src/Mp4Enterprise.Engine/Details/FindingPage.cs` (the one call at `:23`, R6)
- `src/Mp4Enterprise.Engine/Details/DetailsHelp.cs` (`ProducerEntries` only)
- `tests/Mp4Enterprise.Tests/ContractAndOutputTests.cs`
- new `tests/Mp4Enterprise.Engine.Tests/ProducerPageTests.cs`
- existing tests that assert the old section titles or the old suffix (list each in the report)

Must not change: `ProducerClues.cs`, `ProducerTags.cs`, `ProducerHypotheses.cs`, `ColorChecks.cs`,
`Codecs/*`, the rest of `Details/TrackPage.cs` and `Details/FindingPage.cs`, the WinForms and Worker projects (the page reaches the UI as
rows; if a UI test fails, report it, do not edit the UI), `README.md`, `docs/`.

## Test cases

Pages are built with `DetailsBuilder` as in
`tests/Mp4Enterprise.Engine.Tests/DetailsIntegrationTests.cs:128-130`. Files: committed fixtures
and byte mutations of them.

| # | Input | Expected |
| --- | --- | --- |
| 1 | `avc_aac_faststart.mp4`, bitstream Full | sections `Producer: stated in the file`, `Producer: observed by this tool`, `Producer: hypotheses` exist in that order; no section title starts with `Producer clues:` |
| 2 | same | a row with id `producer.stated` whose name starts with `Tool: ` and whose meaning starts with `Stated in the file at moov/udta/meta/ilst.` |
| 3 | same | every row under the hypotheses section has id `producer.inferred` and a meaning that starts with `Inferred by this tool from: ` and ends with `Not a fact of the file.`; the section's first element is the "Guesses from the texts" note |
| 4 | same | no `producer.stated` or `producer.observed` row has a meaning containing `Inferred` |
| 5 | same | notes: `No device make or model is stated in the tag locations this tool reads.` present; the tool note and the bitstream note absent |
| 6 | same, bitstream Off | note `The video bitstream was not scanned, so encoder text inside it was not looked for.`; no `encoder` / `x264` hypothesis |
| 6b | a snapshot whose video track has a `bitstream` coverage entry that is Partial (`sampled`) and no clue with a Source starting with `bitstream` | note `No encoder text was found in the samples that were scanned.`; neither of the other two bitstream notes |
| 7 | the file cut inside `moov/udta` so that the tool tag is lost | note `No writing tool or encoder tag was found in the metadata that could be read.` (qualified form), and not the plain form |
| 8 | a file whose tool tag says `HandBrake 1.7.3` while the handler names are FFmpeg's (byte mutation as in task 06 case 4) | rows `application` / `HandBrake` and `muxer` / `FFmpeg libavformat` both shown; the `muxer` row's meaning names both handler names, each followed by `(track {n}, hdlr; default handler name of FFmpeg; other writers copy it)` |
| 9 | a mutated file giving two `muxer` hypotheses with different identities (one handler renamed to start with `GPAC`, as in task 06 case 22) | two `muxer` rows, `GPAC (MP4Box)` and `FFmpeg libavformat`, in list order; the page contains neither `disagree` nor `contradict` outside the fixed opening note (which contains `not a contradiction`) |
| 9b | `avc_aac_faststart.mp4` unmodified, bitstream Full (a default FFmpeg file) | **exactly one** row whose name is `muxer`; its meaning lists three supports (two handler names, one tool tag with `(moov/udta/meta/ilst)`); two rows named `encoder`; the page contains neither `disagree` nor `contradict` outside the opening note |
| 10 | `aac_only.m4a` | no bitstream note at all (no video track) |
| 11 | JSON report of case 1 | exactly one `Producer` item with `Kind` `Inferred` and `Role` `muxer`; it has `Identity` `ffmpeg-libavformat` and three `Support` items, each with a non-null `Source`; a `Stated` item with `Group` `Tool` and `Source` `moov/udta/meta/ilst`; stated items have null `Role`, `Identity` and `Support`; no `Detail` starts with `Inferred from` |
| 12 | JSON round trip of `ProducerDto` with and without the optional members, including a `Support` list with a `Note` and a `Caveat` | members survive; an old four-member payload still deserialises |
| 12b | a snapshot whose video analysis is a stub with a `producer` fact `x264 core 165` and a fact of group `hypothesis` (task 06 case 19), page and JSON | page: the stated `Encoder` row's meaning ends with `Qualification: read from samples parsed with a NAL length size the file does not declare.`; the `encoder` / `x264` row's meaning contains `(bitstream of track 1 (SEI user data); read from samples parsed with a NAL length size the file does not declare)`. JSON: the stated item has that `Caveat`; the inferred item's `Support[0].Caveat` is the same text |
| 12c | case 12b without the `hypothesis` fact | neither the page nor the JSON contains `does not declare` in the producer part (the pair to 12b) |
| 12d | a tool tag of 400 characters starting with `HandBrake` (task 06 case 13) | the `application` row's meaning contains `; first 256 characters of 400)`; JSON `Support[0].Caveat` is `first 256 characters of 400` |
| 12e | six tracks with the default handler name (task 06 case 23) | the `muxer` row's meaning ends its support list with ` and 2 more`; JSON `SupportOmitted` is 2 |
| 13 | any file with bitstream Full | the `decoded-pixels` row's meaning ends with `(it does not make the analysis partial)` and does not contain `requested` |
| 14 | help | `producer.inferred` has a help entry; the help inventory tests pass |
| 15 | a stub analysis with a fact whose Meaning is 300 characters long and ends with `; rests on a NAL length size the file does not declare` | the fact row on the track page has a meaning that ends with that text; the `FactDto` meaning in JSON too |
| 16 | a coverage entry whose Detail has three sentences and 400 characters | the coverage row on the file page contains the last sentence whole; the `CoverageDto` detail too |
| 17 | a finding whose message is 300 characters long and ends with ` (parsed with a NAL length size of 4 bytes that the file does not declare)` | the `Message` row of its page ends with that text; the JSON message too |
| 18 | a hypothesis with four supports whose Values are 256 characters each, one of them with a Caveat | the row's meaning contains the parenthesis of every support whole (Source, and the Caveat where there is one), quotes each Value as 80 characters and `...`, and ends with `Not a fact of the file.` |
| 19 | a stated clue whose Value is 256 characters | the row's value is cut at 240 characters as today (text of the file keeps the old limit) |

Regression pairs: 1-9, 6b, 9b, 11, 12, 12b, 12d, 12e, 13-18 fail before the change. 10, 12c and 19
pin negatives. 9 and 9b must also be shown, once by hand, to fail against a page that compares
hypothesis texts and adds a note when they differ; say so in the report.

## Done

- The non-desktop suite passes; run the desktop suite once if the environment allows and report
  the result either way.
- The strings `Producer clues: ` and `requested; it does not` no longer occur under `src`; the
  words `disagree` and `Inferred from: ` do not occur in the producer code of `src`.
- Every hypothesis row and every inferred JSON item shows the source of each listed support, and
  the caveat of each support that has one.
- The report lists changed expectations in existing tests and anything seen outside the file list.
- No fact meaning, coverage detail, finding message or producer meaning is cut at 240 characters
  on a page or at 1,024 in JSON.
