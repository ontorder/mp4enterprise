# Task 01 - AVC: undeclared NAL length size - trial, hypothesis, and analysis under it

| | |
| --- | --- |
| Tier | **hard** (Fable): a guessed value is allowed to drive parsing, so the guess has to stay visible in every consumer (findings, facts, pages, coverage, colour evidence); that is exactly the kind of code where the S09 review found its defects |
| Depends on | nothing. Q1 was decided by the user on 2026-12-08: trial-walk, and analyse under the hypothesis |
| Blocks | task 02 (same files) |
| Runs in parallel with | 03, 04, 06, 08 |

## Goal

Today the H.264 analyzer walks the samples of a sample entry even when the file does not declare
how long the NAL length prefix is, with a number the file never stated (4 when there is no `avcC`,
1 when the `avcC` is too short), reports the results as plain findings and facts, and can still
report complete coverage.

After this task a length size is one of three things: **declared** by the `avcC`; a
**hypothesis** found by a bounded trial, under which the samples are analysed with the guess
visible in everything computed from them; or **unknown**, in which case the samples are not
parsed. Nothing computed under a hypothesis is presented as a fact of the file.

## Ground rules for this repository

- Sources are CRLF and ASCII only. Do not use `sed -i` (it breaks CRLF); use the editor tools.
- Warnings are errors. Build with `dotnet build Mp4Enterprise.slnx -c Debug`, test with
  `dotnet test Mp4Enterprise.slnx -c Debug --no-build --filter "Category!=Desktop"`.
- There is no default length size anywhere. A length size is read only through the framing state
  of its entry.
- Every output computed from samples of a hypothesised entry carries the mark defined in R4. If
  you add or find an output that R4 does not list, mark it and name it in the report; do not let
  it through unmarked.
- Every rule below needs a test that fails without the change and passes with it.
- Do not commit, do not switch branches, do not touch files outside the list below.

## What is there now (read these first)

- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcAnalyzer.cs`
  - `AvcEntryState.LengthSize` starts at 4 (`:29`).
  - `LoadConfig` (`:222-255`): with no `avcC` child it reports `avc.config-invalid` and returns, so
    the 4 stays; otherwise `entry.LengthSize = config.LengthSize` (`:246`) whatever the record
    looks like.
  - `ScanSegment` (`:297-332`) walks with `entry.LengthSize` and the entry's parameter sets
    (`:305`); `ScanSample` reports the walker's issues (`:356-357`).
  - `Finish` (`:539-593`) builds the `avc-samples` coverage entry; `CoverageText` (`:595-617`)
    builds its `Detail`.
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcDecoderConfig.cs`
  - `ParseRecord` (`:132-179`) reads `lengthSizeMinusOne` through `ReadPacked`, which returns 0 when
    the record is too short (`:192-198`), so a 4-byte `avcC` yields length size 1.
  - A `configurationVersion` other than 1 is reported (`:156-157`) but the rest of the record is
    still read as if it were version 1.
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcTrackScanner.Rules.cs`: the track-level rules
  (`RunTrackRules`) with their own `findings.Report` / `Hit` / `Example` calls.
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcFacts.cs`: `AddContainer` (`:365-411`) builds
  `container / nal length size` from `config.LengthSize` (`:375-376`, `:383-384`); the other
  builders produce the stream, gop, vui, hdr, producer and fingerprint facts.
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcTrackAnalysis.cs`: `KindLabel` (`:46`), `Summary`
  (`:61`), `DescribeEpoch` (`:93-121`), `DescribeSample` (`:178`).
- `src/Mp4Enterprise.Core/Vocabulary.cs:3`: `Severity { Info, Warning, Error }`.
- Test support: `tests/Mp4Enterprise.Engine.Tests/AvcTestSupport.cs`: `AvcTest.Sample(lengthSize,
  nals)`, `AvcTest.AvcC(sps, pps, lengthSize, version, extension)`, `AvcTestTrack`
  (`WithEntry(byte[]? avcC, type, width, height)`, `Add(sample, sync, cto, duration, entry)`,
  `Run(mode, budget, byteBudget, overrideBytes)`), `AvcRun.Coverage`.

## Rules

### R1. Framing state of a sample entry

| State | When |
| --- | --- |
| **Declared** | the entry has an `avcC` child, at least 5 bytes of its payload were read, and byte 0 (`configurationVersion`) is 1 |
| **Hypothesised(L, t)** | not Declared, and the trial (R2) finds exactly one size `L` using `t` trial samples |
| **Unknown(t, why)** | not Declared, and the trial finds no size, or more than one |

Remove the default 4 from `AvcEntryState`; make the state the only way to obtain a length size.

Declared entries behave exactly as today, including: `lengthSizeMinusOne` 2 raises
`avc.length-size-reserved` and is walked with 3-byte lengths; a record cut after byte 4 has a
declared size and unreliable parameter sets.

The entry's `avc.config-invalid` finding is raised exactly as today in all three states, once per
entry, unchanged text, unchanged severity. It is a declared defect and gets no mark.

An entry that is not Declared takes **no parameter sets from its `avcC`**, also when the box
exists with an unknown version (the layout of such a record is undefined; sets read from it would
be a second guess). The walker starts with empty sets, the entry is treated as non-strict, and
missing parameter sets are not reported (`ReportMissing` false), whatever the sample entry type.

### R2. The trial

- Candidates: 4, 2, 1 bytes, in that order. 3 is never tried.
- Trial samples: from the first segment of the entry that the scan reaches, the first samples (at
  most 32) with a size above 0 that lie wholly inside the source. If that segment has fewer, use
  what it has. The trial runs once per entry; its result holds for the whole scan.
- A candidate **frames a sample cleanly** when, walking length prefixes of that size from the
  start of the sample, all of these hold:
  1. every length is at least 1;
  2. prefixes plus lengths add up to exactly the sample size (no overrun, no bytes left);
  3. every NAL header byte has `forbidden_zero_bit` 0 and `nal_unit_type` 1 to 23;
  4. at least one NAL unit has type 1 or 5;
  5. the sample has at most 16,384 NAL units (the walker's `MaxNalsPerSample`).
- The trial reads only prefixes and header bytes, through the analyzer's reader and budget. If the
  budget stops it, the scan stops with the budget's reason as usual and the trial has **no
  result**: the entry is neither Hypothesised nor Unknown (call it Untried), its samples are not
  examined, like any sample after a stop, and they are **not** counted in `undeclared`.
- Result: Hypothesised(L, t) when `t >= 1` and exactly one candidate frames **all** `t` trial
  samples cleanly. Otherwise Unknown, with `why` = `no size` or `more than one size`; with `t` = 0 (no
  sample of the entry could be read) Unknown with `why` = `no sample to try`. One trial
  sample that no candidate frames makes the entry Unknown; there is no majority vote.

### R3. What happens to the samples

- Declared: as today.
- Hypothesised: walked with `L`, recorded as examined, epochs created as for any entry.
- Unknown: not read, not walked, no epoch; the samples are added to a counter `undeclared`.

### R4. The mark: where a hypothesis must be visible

`L` and `t` are those of the sample's entry.

| # | Output | Rule |
| --- | --- | --- |
| M1 | findings reported for a sample of a Hypothesised entry (the walker's issues, and any other per-sample report in the analyzer) | severity `min(severity, Warning)`; message + ` (parsed with a NAL length size of {L} bytes that the file does not declare)` |
| M2 | findings raised by the track rules, when the track has at least one Hypothesised entry | severity `min(severity, Warning)`; message + ` (some samples were parsed with a NAL length size the file does not declare)`. This applies to every track-rule finding of that track, also when the samples it names belong to a Declared entry |
| M3 | fact `container / nal length size` | one item per handled entry in entry order, without duplicates: `{n} bytes` for Declared, `not declared` otherwise. For an Unknown entry the Meaning gets `; trying 4, 2 and 1 bytes on {t} sample(s) found {why} that frames them, so the samples of sample entry {k} were not parsed` (`{why}` is `no size` or `more than one size`); when `t` is 0 the clause is `; sample entry {k} has no sample that could be read to try 4, 2 and 1 bytes, so its samples were not parsed`; for an Untried entry (R2) it is `; the trial for sample entry {k} did not finish because the analysis budget ran out, so its samples were not parsed`. One clause per entry, for the first 4 Unknown or Untried entries, then `; and {m} more sample entr(y/ies) whose samples were not parsed for the same reason` |
| M4 | new fact, group `hypothesis`, one per Hypothesised entry, for the first 4 such entries | Name `nal length size, sample entry {k}`; Value `{L} bytes`; Meaning `Not declared by the file. Of 4, 2 and 1 bytes, only {L} frames all {t} sample(s) tried without leftover bytes. Everything reported for the samples of this entry rests on this guess.` When there are more than 4, one closing fact: Name `nal length size, further sample entries`, Value `{m} more`, Meaning `These sample entries do not declare a NAL length size either; their samples were parsed with a size found by trial and are not listed one by one.` A track with a Hypothesised entry therefore always has at least one fact of group `hypothesis`: other stages rely on that to know that facts of this track rest on a guess |
| M5 | every other fact of the track that is computed from samples (all groups except `container / sample entry`, `container / nal length size` and `hypothesis`), when the track has a Hypothesised entry | Meaning + `; rests on a NAL length size the file does not declare` |
| M6 | `KindLabel(sample)` for a sample of a Hypothesised entry | the label + `?` (`IDR?`, `P?`); `?` stays `?` |
| M7 | `Summary(sample)` for such a sample | `assumed framing; ` + the summary |
| M8 | `DescribeSample` for such a sample | first a note: `This sample was parsed with a NAL length size of {L} bytes that the file does not declare; what follows rests on that guess.` |
| M9 | `DescribeEpoch` for an epoch of such an entry | a note after the opening note: `The samples of this entry were parsed with an undeclared NAL length size of {L} bytes.` |
| M10 | the colour information the analyzer hands to `ColorChecks` (`BitstreamColorInfo` today; task 02 replaces it) | when the track has a Hypothesised entry, `Color` is **null** in this task (the colour stage then reports its existing `no-bitstream-color`); task 02 turns this into evidence that carries the hypothesis |
| M11 | the summary finding the sink writes when a rule has more than 10 occurrences in a track (`src/Mp4Enterprise.Engine/Assessment/FindingSink.cs:151`, `:252-266`): today it has only the rule's title, so occurrences 11 and later lose the mark | every report covered by M1 or M2 is passed to the sink with `underHypothesis: true`, a new optional parameter of `Hit`, `Example` and `Report` (default false); the sink counts them per rule and track; when the count `h` is above 0 the summary message, after its final period, continues with ` {h:N0} of them rest on a hypothesis of this tool, not on a declaration of the file; the coverage of the track says which.` and its evidence gets the item `under-hypothesis` = `h`. The summary keeps the worst counted severity: hypothesised occurrences were counted at their capped severity |

Sample navigation reads `KindLabel` and `Summary` only for display
(`src/Mp4Enterprise.Engine/Navigation/RowFormatter.cs:183`,
`src/Mp4Enterprise.Engine/Details/SamplePages.cs:85`, `:160`); confirm that before relying on it.

### R5. Coverage

The single entry with stage `bitstream`, scope `avc-samples`:

- is `Complete` only if, in addition to today's conditions, no entry is Unknown or Hypothesised;
- otherwise is `Partial` with the first reason that applies:

| Order | Reason | Condition |
| --- | --- | --- |
| 1 | the stop reason (`time-budget`, `read-budget`, `state-budget`) | a stop reason is set |
| 2 | `sampled` | fewer samples were planned than the track has |
| 3 | `samples-unreadable` | samples lie beyond the end of the file |
| 4 | **`nal-length-size-undeclared`** | `undeclared > 0` |
| 5 | **`nal-length-size-hypothesised`** | samples of a Hypothesised entry were walked |
| 6 | `unsupported-entry` | samples of an entry that is not H.264 |
| 7 | `sampled` | anything else |

`CoverageText` appends, after the "beyond the end of the file" clause and before the "not H.264"
clause, whichever apply (one clause per entry for the second, for the first 4 Hypothesised
entries):

- `; {n:N0} sample(s) were not parsed because their sample entry does not declare a NAL length size and the trial gave no single size for them`
- `; {n:N0} sample(s) were parsed with a NAL length size of {L} bytes that the file does not declare (it frames all {t} sample(s) tried); everything reported for them rests on that hypothesis`
- when more than 4 entries are Hypothesised, once, after the fourth clause: `; {m:N0} more sample entr(y/ies) with {n:N0} sample(s) were parsed under a hypothesised NAL length size too`

A track can have 1,024 sample entries
(`src/Mp4Enterprise.Engine/Formats/IsoBmff/Movie/SampleEntryParser.cs:18`); no text of this task
may grow with that number.

The trial keeps nothing but the state of the entry (a size, a count, a reason), which lives in
the per-entry state the analyzer already has; it needs no state reservation. Its reads go through
the analyzer's reader and are charged to the read budget like any other read.

Reason codes and sentences are contract: tests assert them literally.

## Files

May change:

- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcAnalyzer.cs`
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcDecoderConfig.cs`
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcTrackScanner.Rules.cs` (M2, M10)
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcFacts.cs` (M3-M5)
- `src/Mp4Enterprise.Engine/Codecs/Avc/AvcTrackAnalysis.cs` (M6-M9)
- `src/Mp4Enterprise.Engine/Assessment/FindingSink.cs` (M11 only: the optional parameter, the
  counter, the clause and the evidence item)
- new `src/Mp4Enterprise.Engine/Codecs/Avc/AvcFramingTrial.cs`
- `tests/Mp4Enterprise.Engine.Tests/AvcTestSupport.cs` (test support only)
- new `tests/Mp4Enterprise.Engine.Tests/AvcTrackFramingTests.cs`
- existing tests whose expectation changes because of R1-R5 (list each in the report)

Must not change: `AvcAccessUnitWalker.cs` and `AvcSei.cs` (the walker is told a length size as
before; if it turns out to need a change, say why in the report), `AvcEpochs.cs`, `AvcRules.cs`
(no rule is added), `Codecs/CodecContracts.cs`, anything under `Features/`, `Details/`,
`Navigation/`, `Codecs/Aac/`, the Contracts project, `README.md`, `docs/`.

## Test cases

Synthetic, built with `AvcTestTrack`. "Valid samples" are built with `AvcTest.Sample(n, ...)`
from slices that decode with the SPS/PPS named; "in-band" means the sample also carries that SPS
and PPS.

### Trial

| # | Input | Expected |
| --- | --- | --- |
| 1 | avc1 entry **without** `avcC`; 3 valid samples framed with 4 bytes | state Hypothesised(4, 3); fact `hypothesis / nal length size, sample entry 1` = `4 bytes`, Meaning contains `only 4 frames all 3 sample(s) tried` |
| 2 | the same framed with 2 bytes; then with 1 byte | Hypothesised(2, 3); Hypothesised(1, 3) |
| 3 | `avcC` payload `01 64 00 1F` (4 bytes); samples framed with 4 bytes | Hypothesised(4, ...) (today: walked with 1-byte lengths) |
| 4 | a well-formed `avcC` whose first byte is 2, length size field saying 2; samples framed with 4 bytes | Hypothesised(4, ...); the 2 of the record is not used anywhere |
| 5 | no `avcC`; 40 samples, sample 10 (zero-based) has two extra bytes appended | Unknown, `why` = `no size`; `t` = 32 |
| 6 | no `avcC`; 40 samples, only sample 35 is damaged | Hypothesised(4, 32); sample 35 gets framing findings, marked (M1) |
| 7 | no `avcC`; one sample built so that both 2-byte and 1-byte prefixes frame it cleanly (construct the bytes by hand and assert the precondition in the test) | Unknown, `why` = `more than one size` |
| 8 | no `avcC`; samples that start with an Annex B start code | Unknown |
| 9 | no `avcC`; all samples of size 0 or beyond the end of the source | Unknown with `t` = 0 and `why` = `no sample to try`; the fact Meaning contains `has no sample that could be read to try 4, 2 and 1 bytes` and does not contain `found no size` |
| 10 | no `avcC`; a valid 4-byte sample whose only NAL units are SEI (no type 1 or 5) | Unknown |
| 11 | no `avcC`; the budget is exhausted during the trial | coverage reason is the budget's; no exception; the entry is Untried: the fact Meaning contains `did not finish because the analysis budget ran out`, the coverage Detail does not contain `the trial gave no single size`, and no sample is counted as undeclared |

### Analysis under the hypothesis

| # | Input | Expected |
| --- | --- | --- |
| 12 | case 1 with in-band SPS/PPS in the first sample (IDR) followed by P slices | samples examined; `KindLabel` gives `IDR?`, `P?`; `Summary` starts with `assumed framing; `; `DescribeSample` opens with the M8 note; every fact outside the three exempt ones ends with `; rests on a NAL length size the file does not declare`; `Color` is null |
| 13 | case 12 with a slice that triggers a per-sample Error rule under a Declared entry (reuse a walker test that yields an Error, for example the IDR slice with `nal_ref_idc` 0) | the same rule is raised with severity Warning and the M1 suffix naming `4 bytes` |
| 14 | the same sample set under a **Declared** entry | severity Error, no suffix (the pair to case 13) |
| 15 | case 12 arranged so that a track rule fires (reuse the setup of an existing track-rule test) | the finding has the M2 suffix and is at most Warning; the same setup with a Declared entry has neither |
| 15b | case 12 with 25 samples that each trigger the per-sample rule of case 13 | 10 findings with the M1 suffix and one summary finding of severity Warning whose message ends with `25 of them rest on a hypothesis of this tool, not on a declaration of the file; the coverage of the track says which.` and whose evidence has `under-hypothesis` = `25` |
| 15c | entry 1 Declared with 12 such samples, entry 2 Hypothesised with 5 | the summary finding has severity Error and its message ends with `5 of them rest on a hypothesis of this tool, not on a declaration of the file; the coverage of the track says which.` |
| 15d | 25 such samples under a Declared entry | the summary message does not contain `hypothesis` (the pair to case 15b) |
| 16 | no `avcC`, no in-band parameter sets | samples examined at NAL level; no "missing SPS/PPS" finding; coverage as R5 |
| 17 | unknown-version `avcC` that contains SPS/PPS; samples without in-band sets | the sets of the record are **not** used: slices are not decoded (same outcome as case 16) |
| 18 | `DescribeEpoch` of the entry of case 12 | contains `The samples of this entry were parsed with an undeclared NAL length size of 4 bytes.` |

### Coverage and facts

| # | Input | Expected |
| --- | --- | --- |
| 19 | case 1 | exactly one `avc.config-invalid` (Error, unmarked); coverage Partial `nal-length-size-hypothesised`; Detail contains `3 sample(s) were parsed with a NAL length size of 4 bytes that the file does not declare (it frames all 3 sample(s) tried)`; fact `nal length size` = `not declared` |
| 20 | case 5 | coverage Partial `nal-length-size-undeclared`; Detail contains `40 sample(s) were not parsed because their sample entry does not declare a NAL length size and the trial gave no single size for them`; no finding except `avc.config-invalid`; `SamplesAnalyzed == 0`; fact Meaning contains `trying 4, 2 and 1 bytes on 32 sample(s) found no size` |
| 21 | two entries: entry 1 Declared (2 samples), entry 2 without `avcC` and hypothesisable (3 samples) | reason `nal-length-size-hypothesised`; fact `4 bytes, not declared`; findings of entry 1 samples unmarked, of entry 2 samples marked |
| 22 | entry 1 Unknown, entry 2 Hypothesised | reason `nal-length-size-undeclared`; Detail has both clauses |
| 23 | case 21 plus a sample of entry 1 beyond the end of the source | reason `samples-unreadable`; Detail has all applicable clauses |
| 24 | Declared entry, an `hvc1` entry, a Hypothesised entry | reason `nal-length-size-hypothesised` (it precedes `unsupported-entry`) |
| 24b | six entries without `avcC`, each hypothesisable, one sample each | 4 `hypothesis` facts naming entries 1-4 and one closing fact `nal length size, further sample entries` = `2 more`; the coverage Detail has four per-entry clauses and ends the list with `2 more sample entries with 2 sample(s) were parsed under a hypothesised NAL length size too`; findings of all six entries' samples are marked (the cap limits texts, never the mark) |
| 24c | six entries without `avcC`, none hypothesisable | the `nal length size` Meaning names entries 1-4 and ends with `and 2 more sample entries whose samples were not parsed for the same reason` |

### Unchanged behaviour (must pass before and after)

| # | Input | Expected |
| --- | --- | --- |
| 25 | `avcC` cut after byte 4 (`01 64 00 1F FF`) | Declared with 4 bytes; no trial; no mark |
| 26 | `avcC` with length size 1, then 2, samples framed accordingly | coverage `Complete`; facts `1 bytes` / `2 bytes`; no `hypothesis` fact |
| 27 | `lengthSizeMinusOne` 2, samples framed with 3 bytes | `avc.length-size-reserved`; walked; `Complete` |
| 28 | one Declared entry, one sample beyond the end of the source | reason `samples-unreadable` |
| 29 | every committed healthy fixture (`AvcFixture.HealthyNames`), light and full | coverage, findings and facts unchanged; no `hypothesis` fact |

Regression pairs: 1-13, 15, 15b, 15c, 16-24, 24b, 24c fail before the change. 14, 15d and 25-29 pin behaviour that
must not move.

## Done

- All tests above exist and pass; the non-desktop suite passes.
- `grep -n "LengthSize = 4" src/Mp4Enterprise.Engine/Codecs/Avc` finds nothing.
- The report lists: files changed; every existing test whose expectation changed and why; every
  output computed from samples that you found and how it is marked (the M-table plus anything it
  missed); anything seen outside the allowed files.
