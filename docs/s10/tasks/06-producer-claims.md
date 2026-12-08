# Task 06 - Producer: literal claims, separate hypotheses, tag coverage

| | |
| --- | --- |
| Tier | **bounded** (Opus 5.5): a bounded tag reader plus a fixed hypothesis table; every claim source, limit, reason code and text is stated below |
| Depends on | nothing. Q9 and Q10 were decided on 2026-12-08 |
| Blocks | task 07 |
| Runs in parallel with | 01, 02, 03, 04, 05, 08 |

Decided on 2026-12-08: Q9 = "unranked, table-driven hypotheses, only from a literal claim that is
present" and Q10 = "allow-listed tool and device tags only".

## Goal

The producer clues mix two things: what the file literally says, and what the tool guesses from
it. A handler name clue is labelled "Stated in the file" and then explains "Written by GPAC
(MP4Box)". The tool, encoder and device tags that most files carry in their user data are not
collected at all. After this task literal claims and inferred hypotheses are different records,
the tags are read within fixed limits, and a coverage entry says how completely they were read.

## Ground rules for this repository

- Sources are CRLF and ASCII only (write the copyright-sign atoms as `\u00A9too` and so on). No
  `sed -i`. Warnings are errors.
- Build `dotnet build Mp4Enterprise.slnx -c Debug`; test
  `dotnet test Mp4Enterprise.slnx -c Debug --no-build --filter "Category!=Desktop"`.
- A claim is the file's literal text. Never normalise, complete or correct it, and never put a
  product name into the explanation of a claim unless the claim's own text contains it.
- A hypothesis exists only because a claim that is present matches a row of the table below.
  Nothing is inferred from a missing tag.
- Producer evidence never raises a finding.
- Each rule needs a test that fails without the change and passes with it.
- Do not commit or switch branches; touch only the files listed.

## What is there now

- `src/Mp4Enterprise.Engine/Features/OpenMedia/ProducerClues.cs` (163 lines): `ClueBasis { Stated,
  Observed }` (`:9`), `ProducerClue(Group, Name, Value, Basis, Meaning)` (`:12`), `Collect(movie,
  tree, index, bitstreams)` (`:21-40`), `AddTrack` (`:80-99`, compressor name of `Entries[0]`
  only), `BrandMeaning` (`:136-149`) and `HandlerMeaning` (`:151-162`) with attributions.
- `src/Mp4Enterprise.Engine/Features/OpenMedia/OpenMediaPipeline.cs`: coverage is assembled at
  `:57-69`, `Producer = ProducerClues.Collect(...)` at `:84`, `State = MediaSnapshot.Judge(coverage,
  ...)` at `:87`. `source` and `budget` are in scope.
- `src/Mp4Enterprise.Engine/Formats/IsoBmff/Boxes/MetadataBoxes.cs`: `MetadataAtoms` (names of
  the atoms, `:9-29`), `MetadataValues.TextCap = 256` (`:54`), `IlstItemBox.Parse` (`:159`),
  `IlstDataBox.Parse` (`:126`), `QtTextAtomBox.Parse` (`:228`), `KeysBox.Parse` (`:275`).
- `src/Mp4Enterprise.Engine/Formats/IsoBmff/BoxNode.cs`: `BoxTree` with `FindChild(parent, type)`,
  `FindChildren`, `Children(index)`.
- Consumers: `src/Mp4Enterprise.Engine/Details/FilePage.cs:151-163` (`RecordProducer`),
  `src/Mp4Enterprise.Engine/MediaInspection.cs:182`.
- Existing tests: `tests/Mp4Enterprise.Engine.Tests/OpenMediaPipelineTests.cs:212-229`.

## Rules

### R1. Record

```csharp
internal enum ClueBasis : byte { Stated, Observed, Inferred }

internal sealed record ProducerClue(string Group, string Name, string Value, ClueBasis Basis, string? Meaning = null)
{
    /// Where a stated text is in the file. Every stated clue has one; null for observed and inferred clues.
    public string? Source { get; init; }
    /// A qualification of the evidence itself (the text was cut; it was read under a hypothesised
    /// NAL length size). Not an explanation of the field. Null when there is none.
    public string? Caveat { get; init; }
    /// Inferred clues only: encoder, muxer, application or device.
    public string? Role { get; init; }
    /// Inferred clues only: the stable key of what is guessed. Role + Identity decide whether two
    /// hypotheses are the same guess; display texts are never compared.
    public string? Identity { get; init; }
    /// Inferred clues only: the stated clues this rests on (the first 4).
    public IReadOnlyList<ClueSupport> Support { get; init; } = [];
    /// Inferred clues only: supporting clues beyond those listed, and how many of them have a caveat.
    public int SupportOmitted { get; init; }
    public int SupportOmittedWithCaveat { get; init; }
}

/// One clue a hypothesis rests on, quoted with where it was read and how it is qualified.
/// Note is the note of the table row that matched (why this clue is weak evidence), Caveat is the
/// supporting clue's own Caveat.
internal sealed record ClueSupport(string Name, string Value, string Source, string? Note, string? Caveat);
```

A hypothesis never holds a supporting clue as bare text: the source and the qualification of
each support stay with it, into the JSON report and onto the page (task 07).

### R2. Stated claims

| Claim | Group | Name | Source | Meaning |
| --- | --- | --- | --- | --- |
| brands (existing three clues) | `Brand` | unchanged | `ftyp` | see R3 |
| handler name, every track | `Encoder` | unchanged (`{n} ({label}): handler name`) | `track {n}, hdlr` | `A free text field of the handler box. Writers put a fixed or a user-chosen name here.` |
| compressor name, **every** visual sample entry with a non-empty name, at most 16 per track | `Encoder` | first entry: unchanged (`{n} ({label}): compressor name`); later entries: `{n} ({label}): compressor name, sample entry {k}` | `track {n}, sample entry {k}` | unchanged |
| analyzer facts of group `producer` (existing) | `Encoder` | unchanged | `bitstream of track {n} (SEI user data)` | the fact's Meaning, verbatim. Another task may have ended it with a note that the samples were parsed with a NAL length size the file does not declare; that note must reach the clue unchanged. See also R2b |
| tool tag (R4) | `Tool` | `{label of the atom or key}` (for example `Encoding tool`), prefixed with `track {n}: ` for a tag under a `trak` | the path of the container, for example `moov/udta/meta/ilst` | `Metadata tag {tag}. Free text written by a tool or a user.` |
| device tag (R4) | `Device` | same scheme | same | same |

Existing `Observed` clues (layout, timescales, chunking, fingerprint) are unchanged, except for
R2b. Give the existing brand clues the Source `ftyp`.

### R2b. Caveats

`Caveat` is set in exactly these cases (joined by `; ` when more than one holds):

| Case | Caveat text |
| --- | --- |
| a tag value was cut (R4) | `first 256 characters of {n}` |
| a tag is present and its value is empty (R4) | `the tag is present and empty` |
| a tag is present and its value is not text (R4) | `the tag is present but its value is not text ({type name}, {n} bytes)` |
| a text value contains a NUL character (R4) | `the value continues after a NUL character` |
| the clue is built from the analyzer facts of a track (groups `producer` and `fingerprint`, `ProducerClues.cs:31-37`) and the facts of that track contain at least one fact of group `hypothesis` | `read from samples parsed with a NAL length size the file does not declare` |

The second case is how the AVC analyzer tells that it parsed samples with a guessed NAL length
size: it emits a fact of group `hypothesis` per such sample entry (another task; in this task
test it with a stub analysis whose facts contain such a fact, the stub pattern is in
`tests/Mp4Enterprise.Engine.Tests/OpenMediaPipelineTests.cs:20-44`, used read-only). Key the rule
on the fact group only; do not look for words in a Meaning.

### R3. No attribution in the Meaning of a stated clue

`HandlerMeaning` is removed; its eight attributions become hypothesis rows (R5). `BrandMeaning`
keeps only what the brand is defined to mean:

| Brand | Meaning |
| --- | --- |
| `qt  ` | `QuickTime movie file brand.` |
| `isom` | unchanged |
| `iso2`, `iso4`, `iso5`, `iso6` | unchanged |
| `mp41`, `mp42` | `MP4 file format, version 1 or 2 (ISO/IEC 14496-14).` |
| `M4V `, `M4A `, `M4B `, `M4P ` | `Apple-style MP4 variants (video, audio, audiobook, protected).` |
| `3gp4`, `3gp5`, `3gp6`, `3g2a` | `3GPP or 3GPP2 mobile file.` |
| `f4v `, `F4V ` | unchanged |
| `dash`, `msdh`, `msix` | unchanged |
| `cmfc`, `cmf2` | unchanged |
| `avc1` | `AVC file format brand (ISO/IEC 14496-15).` |

### R4. Tag reader

Containers, looked up in the box tree: `moov/udta`, `moov/udta/meta/ilst`, `moov/meta/ilst`, and
`udta`, `udta/meta/ilst`, `meta/ilst` under each `trak`.

Tags taken (everything else in those containers is ignored and never copied):

| Where | Tag | Group | Label |
| --- | --- | --- | --- |
| text atom directly in `udta`, or `ilst` item | `\u00A9too` | `Tool` | the name `MetadataAtoms` gives |
| same | `\u00A9swr` | `Tool` | same |
| same | `\u00A9enc` | `Tool` | same |
| same | `\u00A9mak` | `Device` | same |
| same | `\u00A9mod` | `Device` | same |
| atom directly in `udta` | `manu`, `modl` | `Device` | same |
| `ilst` item addressed through the `keys` box of its `meta` | key `com.apple.quicktime.software`, `com.android.version` | `Tool` | the key |
| same | key `com.apple.quicktime.make`, `com.apple.quicktime.model`, `com.android.manufacturer`, `com.android.model` | `Device` | the key |

Value: the decoded text of the tag, literally, at most 256 characters. The Value of a stated clue
is only ever text of the file, never a text of this tool:

- The existing `MetadataValues.Describe` returns a display string: quoted, cut at the first NUL,
  and for a long text followed by `... ({length} characters)`
  (`src/Mp4Enterprise.Engine/Formats/IsoBmff/Boxes/MetadataBoxes.cs:74-103`). Do not use it for
  claims. Add next to it a function that returns the decoded text of a text value (data types 1,
  2, 4 and 5) whole and unquoted, and null for every other type; decode the QuickTime text atoms
  of `udta` the same way.
- A text longer than 256 characters is cut to 256 and the clue's `Caveat` is
  `first 256 characters of {n}` (`{n}` counts decoded characters).
- A text with a NUL character: Value is the text before the first NUL, Caveat
  `the value continues after a NUL character`.
- An empty value: Value is the empty string, Caveat `the tag is present and empty`.
- A value that is not text: Value is the empty string, Caveat
  `the tag is present but its value is not text ({type name}, {n} bytes)`, with `{type name}`
  from `MetadataValues.TypeName`.
- An item that was not read to its end (it crosses the 65,536-byte limit or the end of the file)
  gives **no** claim: a text read in part must not be matched against the hypothesis table.
  Coverage says that something is missing (R6).

A clue with an empty Value matches no row of R5. Reuse the box parsers in `MetadataBoxes.cs`; add
small functions next to them rather than a second implementation elsewhere.

An `ilst` whose items are addressed through a `keys` box (numeric item types) needs that box: when
the `keys` box of its `meta` is missing, cut or does not parse, the container counts as
unreadable (R6) and none of its items is guessed at.

Limits: 65,536 bytes read per container; 256 children examined per container; 64 tag claims in
total; 16 compressor-name claims per track; reads go through the analysis budget
(`budget.ShouldStop()` checked per container).

State budget. The caps bound one container or one track, not the job, and the user may set the
state budget very low (`src/Mp4Enterprise.Contracts/InspectionModels.cs:9`, `:18`). Reserve with
`budget.TryReserveState` (`src/Mp4Enterprise.Engine/Common/AnalysisBudget.cs:45`) before keeping:

| Kept or held | Reserve |
| --- | --- |
| each tag claim, each compressor-name claim, each hypothesis | 512 bytes + 2 bytes per character of its texts (for a hypothesis: its identity, its value and the names and values of its listed supports) |
| the buffer a container is read into | its size, while it is in use; release it with `ReleaseState` when the container is done |

When a reservation is refused: stop collecting; keep the claims and hypotheses made so far; build
no hypothesis from a claim that was not kept; coverage Partial `state-budget` (R6). Never throw.
The claims that exist today without a reservation (brands, handler names, layout) stay as they
are: they hold strings the movie model already keeps in memory, or short texts built from them.

### R5. Hypotheses

What is guessed (an **identity**) and why a clue points to it (a **match row**) are two tables.
Two rows that point to the same product must give the same guess whatever their wording, so
hypotheses are compared by role and identity and never by their texts.

Identities:

| Identity | Role | Value (display text) | About (the hypothesis' `Meaning`; null when `-`) |
| --- | --- | --- | --- |
| `ffmpeg-libavformat` | `muxer` | `FFmpeg libavformat` | - |
| `apple-core-media` | `muxer` | `Apple Core Media` | `Used by iPhone, iPad and macOS recordings and exports.` |
| `apple-quicktime-classic` | `muxer` | `classic QuickTime or older Apple software` | - |
| `gpac` | `muxer` | `GPAC (MP4Box)` | - |
| `l-smash` | `muxer` | `an L-SMASH based muxer` | - |
| `bento4` | `muxer` | `Bento4` | - |
| `mainconcept` | `muxer` | `a MainConcept encoder or SDK` | `Used by Adobe Media Encoder, Premiere exports and others.` |
| `google` | `muxer` | `Google` | `Seen in YouTube downloads and Chrome based recorders.` |
| `handbrake` | `application` | `HandBrake` | - |
| `ffmpeg-libavcodec` | `encoder` | `an encoder driven through FFmpeg libavcodec` | - |
| `x264` | `encoder` | `x264` | - |
| `device:` + make + `\|` + model (the literal values; either may be empty) | `device` | the make and model values that exist, joined by a space, literally | - |

Match rows. After all stated clues are collected, for each stated clue in order, the first
matching row gives one support for the hypothesis of its identity. Matching is ordinal and
case-sensitive, on the clue's Value.

| Stated clue | Match on Value | Identity | Note (goes into the `ClueSupport`) |
| --- | --- | --- | --- |
| handler name | equals `VideoHandler`, `SoundHandler` or `SubtitleHandler` | `ffmpeg-libavformat` | `default handler name of FFmpeg; other writers copy it` |
| handler name | starts with `Core Media` | `apple-core-media` | - |
| handler name | starts with `Apple ` | `apple-quicktime-classic` | - |
| handler name | contains `GPAC` | `gpac` | - |
| handler name | starts with `L-SMASH` | `l-smash` | - |
| handler name | starts with `Bento4` | `bento4` | - |
| handler name | starts with `Mainconcept` | `mainconcept` | - |
| handler name | starts with `ISO Media file produced by Google` | `google` | - |
| clue of group `Tool` | starts with `Lavf` | `ffmpeg-libavformat` | - |
| clue of group `Tool` | starts with `HandBrake` | `handbrake` | - |
| compressor name | starts with `Lavc` | `ffmpeg-libavcodec` | - |
| analyzer fact of group `producer` whose name is `producer` or starts with `producer, ` (another task adds one such fact per further encoder text) | starts with `x264` | `x264` | - |
| clues of group `Device` in one container | any make and/or model tag present | `device:{make}\|{model}` | - |

The record: `Group = "Hypothesis"`, `Name = Role`, `Value` = the identity's display text,
`Basis = Inferred`, `Role`, `Identity`, `Meaning` = the identity's About, `Support`,
`SupportOmitted`, `SupportOmittedWithCaveat`.

Each support is `ClueSupport(Name, Value, Source, Note, Caveat)` copied from the supporting clue
(`Name`, `Value`, `Source`, and its `Caveat` unchanged) plus the note of the matching row. A
support is never reduced to a text, and its `Caveat` is never dropped: a hypothesis that rests on
a cut tag value or on a text read under a hypothesised NAL length size says so through its
support.

- **Merge on role and identity.** All supports of one role and identity form one hypothesis, in
  the order the clues appear. The first 4 are listed; the others are counted in `SupportOmitted`,
  and those of them that have a caveat also in `SupportOmittedWithCaveat`. A file written by
  FFmpeg (default handler names and a `Lavf` tool tag) therefore has **one** `muxer` hypothesis
  with three supports, the two handler names carrying their row's note.
- **Never compare display texts**, and never decide anything from two hypotheses being unequal.
- Same role, different identities: all kept, in the order of their first supporting clue. No
  ranking, no "most likely", no finding, and **no statement that they disagree**: one tool can
  drive another (the compressor name `Lavc... libx264` and the x264 text of one FFmpeg file give
  two `encoder` hypotheses that are both true), and a file can be remuxed or re-tagged after it
  was encoded.
- The device row groups the device clues of one container into one identity (make and model of
  the same container belong together); each of those clues is one support; containers with the
  same literal make and model merge into one hypothesis.
- Do not add rows or identities. A product that is not in the tables gets no hypothesis; its
  literal claim is still shown.

### R6. Coverage

`Collect` gets the source and the budget and returns the clues and one coverage entry, which the
pipeline adds to `coverage` **before** `MediaSnapshot.Judge`:

| Stage | Track | Scope |
| --- | --- | --- |
| `producer` | 0 | `container-tags` |

| State | Reason | Applies when (first match) | Detail |
| --- | --- | --- | --- |
| Skipped | `no-moov` | the file has no `moov` box | `The file has no movie box, so no metadata tags were looked for.` |
| Partial | `budget.ExhaustedReason`, else `time-budget` | the budget said stop while tags were being read | `The analysis budget ran out while reading metadata tags; producer tags may be missing.` |
| Partial | `state-budget` | a state reservation of R4 was refused | `The memory budget ran out while producer claims were collected; tags, compressor names and hypotheses after that point are missing.` |
| Partial | `tags-unreadable` | a container lies wholly or partly beyond the end of the file, or a child box header inside it does not parse, or an item parser reports it malformed, or an `ilst` needs a `keys` box that is missing, cut or does not parse | `{n} metadata container(s) are cut or malformed; producer tags in them may be missing.` |
| Partial | `tag-limit` | one of the limits of R4 was hit | `Producer claims beyond the limits were not collected ({limits}); some may be missing.` where `{limits}` joins the ones hit: `more than 65,536 bytes in a container`, `more than 256 items in a container`, `more than 64 producer tags`, `more than 16 sample entries with a compressor name in a track` |
| Complete | | none of the above (including "no tag container exists") | |

All of these degrade (default). Items read whole before a problem are still reported as
claims; an item that was not read to its end gives none (R4).

### R7. Consumers (minimal, to keep the build and the current pages working)

- Add one function next to `ProducerClue` that renders the supports of a hypothesis as text, used
  by both consumers below and by task 07: the listed supports joined by `; `, each written
  `{Name} "{Value}" ({Source}{; Note}{; Caveat})` (note and caveat only when present; a Value
  longer than 80 characters is written as its first 80 characters followed by `...`, the whole
  value being in the stated clue and in the structured support), then, when
  `SupportOmitted > 0`, ` and {n} more` or, when `SupportOmittedWithCaveat > 0`,
  ` and {n} more, {k} of them with a qualification`.
- `FilePage.RecordProducer`: inferred clues are shown under their group (`Hypothesis`) with field
  id `producer.observed` and the basis text `Inferred by this tool from: {support text}. Not a
  fact of the file.` Stated and observed clues are shown as today, with ` Qualification:
  {Caveat}.` appended when the clue has a caveat. Task 07 replaces this layout.
- `MediaInspection.cs:182`: `Kind` becomes `Inferred` through `ToString()`; `Detail` for an
  inferred clue is `Inferred from: {support text}`; for a stated or observed clue with a caveat
  the `Detail` is the Meaning followed by ` Qualification: {Caveat}.` (so that the qualification
  reaches JSON before task 07 adds the structured members).

## Files

May change:

- `src/Mp4Enterprise.Engine/Features/OpenMedia/ProducerClues.cs`
- new `src/Mp4Enterprise.Engine/Features/OpenMedia/ProducerTags.cs` (tag reader) and
  `ProducerHypotheses.cs` (the table)
- `src/Mp4Enterprise.Engine/Features/OpenMedia/OpenMediaPipeline.cs` (the `Collect` call and the
  coverage line only)
- `src/Mp4Enterprise.Engine/Formats/IsoBmff/Boxes/MetadataBoxes.cs` (only to expose a parse
  function, R4)
- `src/Mp4Enterprise.Engine/Details/FilePage.cs` (`RecordProducer` only, R7)
- `src/Mp4Enterprise.Engine/MediaInspection.cs` (the producer line only, R7)
- new `tests/Mp4Enterprise.Engine.Tests/ProducerCluesTests.cs`
- existing tests that enumerate every coverage stage of a report, if any breaks because of the new
  `producer` entry (list each in the report)

Must not change: `tests/Mp4Enterprise.Engine.Tests/OpenMediaPipelineTests.cs` (its two producer
tests must pass unmodified; another task edits that file), `ColorChecks.cs`, `Codecs/*`,
`Details/DetailsHelp.cs`, `Details/TrackPage.cs`, the Contracts project, `README.md`, `docs/`.

## Test cases

Files: the committed fixtures (FFmpeg output: tool tag `Lavf...` in `moov/udta/meta/ilst`, handler
names `VideoHandler` / `SoundHandler`, compressor name starting with `Lavc`), byte mutations of
them, and synthetic movies from `tests/Shared` (`MovieSpec`, `TrackSpec`) where a structure is
needed that no fixture has. Locate boxes through the snapshot's tree as
`DetailsIntegrationTests.cs:92` does.

| # | Input | Expected |
| --- | --- | --- |
| 1 | `avc_aac_faststart.mp4` | a `Tool` clue: Basis `Stated`, Value starts with `Lavf`, Source `moov/udta/meta/ilst`; coverage `producer` / `container-tags` Complete |
| 2 | same | the handler name clue has Meaning `A free text field of the handler box. Writers put a fixed or a user-chosen name here.`; **no** stated or observed clue has a Meaning containing `FFmpeg`, `Apple`, `GPAC`, `Written by` |
| 3 | same | **exactly one** hypothesis with role `muxer`: Identity `ffmpeg-libavformat`, Value `FFmpeg libavformat`, three supports in clue order (the two handler names, each with Source `track {n}, hdlr` and Note `default handler name of FFmpeg; other writers copy it`; the tool tag with Source `moov/udta/meta/ilst` and no note), `SupportOmitted` 0. Hypotheses with role `encoder`: Identity `ffmpeg-libavcodec`, and with bitstream analysis on also Identity `x264`; both are kept, neither has a `Meaning` that mentions the other, and no clue, Meaning or coverage text of the result contains `disagree` or `contradict` |
| 4 | same file with the bytes of the tool tag value overwritten by `HandBrake 1.7.3` padded with spaces to the same length | the `Tool` clue is the literal overwritten text (trailing spaces as the parser gives them); a hypothesis `application` / `HandBrake`; the `encoder` hypotheses from the compressor name and the SEI are still present; no finding from stage `producer` exists |
| 5 | same file with the `ilst` item type `\u00A9too` overwritten by `\u00A9nam` (a title) | no `Tool` clue; no clue anywhere contains the tag's value; no `muxer` / `FFmpeg libavformat` hypothesis from a tool tag; coverage Complete |
| 6 | same file with the handler names overwritten by `Custom Handler` (same length, padded) | no `muxer` hypothesis from handler names; the stated handler clue shows the literal text |
| 7 | the file cut in the middle of `moov/udta` (or the `udta` size field enlarged beyond the file end) | coverage Partial `tags-unreadable`; claims read before the cut are kept |
| 8 | a synthetic `udta` holding 300 small text atoms | coverage Partial `tag-limit`, Detail contains `more than 256 items in a container` |
| 9 | a synthetic `udta` larger than 65,536 bytes | coverage Partial `tag-limit`, Detail contains `more than 65,536 bytes in a container` |
| 10 | a synthetic file with `\u00A9mak` = `ACME` and `\u00A9mod` = `Cam 1` in `moov/udta` | two `Device` clues; one hypothesis `device` / `ACME Cam 1` |
| 11 | a synthetic file without `udta` | no `Tool` or `Device` clue; no `device` hypothesis; coverage Complete |
| 12 | a file without `moov` | coverage Skipped `no-moov`; no exception |
| 13 | a tool tag value of 400 characters that starts with `HandBrake` | Value is the first 256 characters; the clue's `Caveat` is `first 256 characters of 400`; the `application` hypothesis has one support whose `Caveat` is the same text |
| 14 | a budget that is already exhausted when the tags are read | coverage Partial with the budget's reason |
| 15 | `avc_resolution_change.mp4` (two visual sample entries) or a synthetic track with two entries that have different compressor names | two compressor name clues, the second named `..., sample entry 2` |
| 16 | `mdta` keys: a synthetic `moov/meta` with `keys` + `ilst` holding `com.apple.quicktime.make` = `ACME` | a `Device` clue named `com.apple.quicktime.make` |
| 17 | the two producer tests in `OpenMediaPipelineTests.cs` | pass unmodified |
| 18 | every healthy fixture through the pipeline | `State` unchanged (`Completed` where it was); the only new coverage entry is `producer` / `container-tags` Complete |
| 19 | a stub analysis for the video track whose facts are `producer` / `producer` = `x264 core 165` and one fact of group `hypothesis` | the `Encoder` clue from the fact has `Caveat` `read from samples parsed with a NAL length size the file does not declare`; the hypothesis Identity `x264` has one support with Source `bitstream of track 1 (SEI user data)` and that `Caveat`; the support text ends with `; read from samples parsed with a NAL length size the file does not declare)` |
| 20 | case 19 without the `hypothesis` fact | the clue and the support have no `Caveat` (the pair to case 19) |
| 21 | case 19 with a `fingerprint` fact | the `Fingerprint` clue has the same `Caveat` |
| 22 | one handler renamed to start with `GPAC` (byte mutation, same length), the other left as `SoundHandler` | two `muxer` hypotheses, Identities `gpac` and `ffmpeg-libavformat`, in clue order; nothing in the result says they disagree |
| 23 | a synthetic movie with 6 tracks, each with the handler name `VideoHandler` | one `muxer` hypothesis; 4 supports listed; `SupportOmitted` 2; `SupportOmittedWithCaveat` 0 |
| 24 | two containers with `\u00A9mak` = `ACME`, `\u00A9mod` = `Cam 1` (`moov/udta` and a `trak` `udta`) | one `device` hypothesis, Value `ACME Cam 1`, with four supports (make and model of each container, each with its own Source) |
| 25 | a state budget that refuses the first claim reservation (find the limit by running once with an unlimited budget and reading `budget.StateBytes` before the tags are read) | coverage Partial `state-budget`; no tag claim, no hypothesis built from a tag; brands and handler clues still present; no exception |
| 26 | an unlimited budget, a file with one 200-character tool tag | `budget.StateBytes` grew by at least 512 + 2 x 200 while the producer clues were collected, and the read buffer's reservation was released again |
| 27 | a synthetic track with 20 visual sample entries, each with a compressor name | 16 compressor-name clues; coverage Partial `tag-limit` whose Detail contains `more than 16 sample entries with a compressor name in a track` |
| 28 | a synthetic `moov/meta` whose `ilst` has an item with a numeric type and no `keys` box | no clue from that item; coverage Partial `tags-unreadable` |
| 29 | a `\u00A9too` item whose `data` child has type 21 (signed integer) and 4 value bytes | a `Tool` clue with an empty Value and the Caveat `the tag is present but its value is not text (signed integer, 4 bytes)`; no hypothesis from it |
| 30 | a `\u00A9too` whose text is `Lavf60`, a NUL byte, then `HandBrake` | Value `Lavf60`; Caveat `the value continues after a NUL character`; the `ffmpeg-libavformat` hypothesis has a support with that Caveat; no `handbrake` hypothesis |
| 31 | a synthetic `ilst` of 70,000 bytes whose last item, a `\u00A9too` starting with `HandBrake`, crosses the 65,536-byte limit | no clue and no hypothesis from that item; coverage Partial `tag-limit` |
| 32 | a `\u00A9too` with an empty value | Value is the empty string; Caveat `the tag is present and empty` |
| 33 | a stub analysis with the facts `producer` = `x264 core 165` and `producer, sample 31` = `x264 core 164` | one `x264` hypothesis with two supports |
| 34 | a hypothesis whose support has a Value of 200 characters | the support text quotes 80 characters followed by `...`; the `ClueSupport` holds all 200 |

Regression pairs: 1, 3, 4, 7-10, 13-16, 19, 21-34 fail before the change (nothing is collected;
for 3 and 22 also: a comparison by display text would give two `muxer` hypotheses in case 3). 2
fails before the change (attribution inside the Meaning). 5, 6, 11, 12, 17, 18, 20 pin the
negative side: for 5 and 6 show once by hand that the test fails when the allow-list or the table
is loosened, and say so in the report.

If a case cannot be built as described (for example the fixture's tool tag is stored differently
than stated here), build the nearest equivalent, keep the expectation, and describe the difference
in the report.

## Done

- The non-desktop suite passes.
- `HandlerMeaning` no longer exists; no string under `Features/OpenMedia/ProducerClues.cs` that is
  used as the Meaning of a stated clue names a product.
- No code compares the display text of two hypotheses; no claim, hypothesis or read buffer is
  kept without a state reservation; no hypothesis holds a support without its source and caveat.
- The report lists changed expectations in existing tests, how each case was built, and anything
  seen outside the file list (in particular: whether a malformed `ilst` or `udta` already raises a
  structure finding during analysis; do not add one here).
