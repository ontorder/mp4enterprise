# S10 - AVC/AAC configuration, colour/HDR and producer evidence

Working documents for stage S10 of `docs/implementation-plan.md` (row `:98`, acceptance rows `:168`
and `:169`).

| Document | What it is |
| --- | --- |
| [gap-assessment.md](gap-assessment.md) | what exists today, with `file:line` references, and what is missing per acceptance element; fixtures and what real FFmpeg can generate |
| [design.md](design.md) | the meaning of everything S10 adds: record kinds, rules, coverage reason codes, "not declared" handling, limits, presentation |
| [tasks/](tasks/) | one self-contained spec per task |

Nothing in this folder is implemented yet. All eleven questions were answered by the user on
2026-12-08; the design and the specs are written for those answers and no task is blocked.

## Decisions (answered by the user on 2026-12-08)

| # | Question | Answer | Was it the recommendation? | Affects |
| --- | --- | --- | --- | --- |
| Q1 | A sample entry does not declare a NAL length size (no `avcC`, an `avcC` shorter than 5 bytes, or an unknown `configurationVersion`). What does the analyzer do with its samples? | **Try 4, 2 and 1 bytes; when exactly one size frames the samples tried, analyse the samples under that hypothesis.** When no size or more than one fits, the samples are not parsed. | **No** (the recommendation was not to parse). Consequence accepted: a guess drives parsing, so `design.md` section 2 makes the guess visible in every consumer: findings capped at Warning with a suffix, marked facts, sample labels and pages, coverage never Complete | 01 (now hard), 02, 05, 09 |
| Q2 | AAC whose configuration does not state SBR/PS: parse audio frames, or say that it is not stated? | Report "not stated, not inspected" through coverage and facts; no frame parsing in S10 | yes | 04 |
| Q3 | Does the "extension not inspected" coverage entry make the result partial? | No: Skipped, not degrading | yes | 04, 07 |
| Q4 | Commit a real HE-AAC fixture made with the Windows Media Foundation encoder (not reproducible elsewhere)? | Yes, with a "not reproducible" provenance note, plus a derived implicit-signalling variant; the structural stand-in stays | yes | 08 |
| Q5 | Colour coverage reason codes change (`changing-configuration` removed, `container-color-unreadable` added) | Proceed with the new codes | yes | 05 |
| Q6 | Severity of `color.hdr-metadata-conflict` | Warning, basis Interop | yes | 05 |
| Q7 | Structured colour evidence in the JSON contract now? | Not in S10; S13 defines the export contract | yes | - |
| Q8 | Compare `pasp` with the VUI sample aspect ratio in S10? | Deferred | yes | - |
| Q9 | Producer hypotheses | Unranked, from a fixed table, only when a literal claim is present | yes | 06, 07 |
| Q10 | Which metadata tags become producer claims? | An allow-list of tool, encoder, make and model tags | yes | 06 |
| Q11 | MPEG-2 AAC entry without AudioSpecificConfig: frame length "not declared", or 1024? | Not declared: duration and size checks are skipped and coverage says so | yes | 03 |

Design choices made while working out Q1, confirmed by the user on 2026-12-08 (they are in
`design.md` section 2):

- a finding computed under the hypothesis is never an Error: its severity is capped at Warning;
- the trial uses at most 32 samples and all of them must fit; one that does not fit makes the
  entry "unknown" (no majority vote);
- 3-byte lengths are not tried;
- an entry whose length size is hypothesised takes no parameter sets from its `avcC`, also when
  the box exists with an unknown version; only in-band sets are used.

## Review corrections of 2026-12-08, and the decisions made in them

The first version of the specs was reviewed and five defects were found. They are corrected in
`design.md` and in every spec they touch; `design.md` section 1 now states the rules behind them
(rules 7-13) so that implementers and the final review can test against them.

| # | Defect found | Correction | Where |
| --- | --- | --- | --- |
| 1 | After the parameter-set table was full, later samples were "described with the last one recorded" | Nothing stands in: the scan stops at that sample (`parameter-set-limit`), later samples are "not examined" in every consumer | `design.md` 3.3; task 02 R10, R11, cases 17-17c |
| 2 | The history was capped per list but not charged to the state budget | Every run, text and identifier is reserved before it is kept; a refusal stops the scan with `state-budget` and keeps what was recorded. The same for producer claims | `design.md` 3.2, 6.4; task 02 R2, cases 27-30; task 06 R4, cases 25, 26 |
| 3 | A producer hypothesis quoted its supporting clue as bare text and lost the note that the clue was read under a guessed NAL length size | Clues have a `Caveat`; a hypothesis holds structured supports (name, value, source, note, caveat) into the DTO and onto the page | `design.md` 6.1-6.3, 6.6; task 06 R1, R2b, R5, cases 13, 19-21; task 07 R1, R2, cases 12b-12e; task 09 C3d |
| 4 | An ordinary FFmpeg file got two `muxer` hypotheses with unequal texts and a note that they "disagree" | Identity is separate from wording; hypotheses merge on role and identity; texts are never compared; the "disagree" note is removed | `design.md` 6.3, 6.6; task 06 R5, cases 3, 22-24; task 07 R2, R4, cases 8, 9, 9b; task 09 P13 |
| 5 | A cut or too short `mdcv`/`clli` box was not compared, and coverage said so only when the bitstream scan was incomplete too | `hdr-metadata` has container rows that stand alone (`container-hdr-unreadable`, `ambiguous-container-hdr`) and combine with the bitstream rows in one entry | `design.md` 5.1-5.3; task 05 R1b, R3, R4, R5, cases 31-36; task 09 P4b |

The same four classes were then looked for in all specs and in the code the specs rest on. What
that sweep found and changed, beyond the five:

| Class | Found | Correction |
| --- | --- | --- |
| stale or substituted after a limit | `AddRoot` hands a new sample entry the last generation of another entry when it cannot create one (`AvcEpochs.cs:42-47`) | task 02 R10, case 17c |
| | the page of a sample that was not examined decodes it with the sample entry's sets only and does not say so; the replay of in-band sets is cut at 4,096 changes | task 02 R11, cases 17b, 37, 38 |
| | an x264 text longer than 4,096 characters is cut without a trace | task 02 R7, case 36 |
| | a tag value cut at 256 characters fed a hypothesis as if whole | task 06 R2b, case 13 |
| retained state not charged | producer tag claims, compressor names, hypotheses and the read buffer | task 06 R4, cases 25, 26 |
| | texts written once per sample entry (a track can have 1,024) | capped at 4 plus "and n more": task 01 M3, M4, R5, cases 24b, 24c; task 05 R5, case 38 |
| check skipped without coverage | slices whose parameter sets were not found count as examined | new `parameter-sets-unresolved` entry in the bitstream stage: task 02 R5, cases 31, 32 |
| | the level and frame-rate checks skip SPS beyond the 256th | `sps-limit`: task 02 R5 |
| | two `mdcv` or two `clli` boxes in one entry | `ambiguous-container-hdr`: task 05 R1b, case 36 |
| | AAC: comparisons with the sample entry and the timescale skipped for a configuration without AudioSpecificConfig or without a channel count | said in the Detail of the existing new entries: task 03 R1, R2, cases 1, 4 |
| | an `ilst` whose `keys` box is missing or unreadable | counts as `tags-unreadable`: task 06 R4, case 28 |
| | the 16 compressor names per track limit had no coverage | part of `tag-limit`: task 06 R6, case 27 |
| mark lost on the way | a VUI that ends early is used with initial values (colour, frame rate, reorder depth) | `VuiColour.Cut`, `vui-cut`, `bitstream-color-unreadable`: task 02 R3, cases 33-35; task 05 R2, case 37 |
| | fingerprint clues of a track parsed under a hypothesis | get the same `Caveat`: task 06 R2b, case 21 |

A second, independent sweep of all twelve documents (a reviewer that had not written them)
confirmed the five corrections and found more of the same classes. Each was checked in the code
before it was accepted:

| Class | Found | Correction |
| --- | --- | --- |
| mark lost on the way | the page cuts every text at 240 characters and the JSON report at 1,024; marks sit at the end of meanings, details and messages (`src/Mp4Enterprise.Engine/Details/FilePage.cs:14-16`, `src/Mp4Enterprise.Engine/MediaInspection.cs:245-246`) | rule 12; task 07 R6, cases 15-19; task 09 C3e |
| | after 10 findings per rule and track the sink writes a summary with the rule's title only (`src/Mp4Enterprise.Engine/Assessment/FindingSink.cs:252-266`) | rule 13; task 01 M11, cases 15b-15d; task 02 R9; task 05 R4b, case 39 |
| | a tag read in part, a text with a NUL, an empty or non-text tag became a stated Value without a qualification, or with a text of the tool as Value | task 06 R2b, R4, cases 29-32 |
| | the `producer` and `x264` facts describe the first encoder text only and did not say so | task 02 R7, case 42 |
| stale or substituted after a limit | a VUI that ends early: three flags did not cover the HRD, the picture structure flag, chroma location and aspect ratio; the HRD fact said "absent" and the fingerprint "none" | one read position: task 02 R3, cases 39-41 |
| | a trial the budget stopped, or one with no sample to try, was reported as "found no size that frames them" | task 01 R2, M3, cases 9, 11 |
| check skipped without coverage | AAC with error protection configuration 2 or 3: the extension is not looked for, but coverage said "does not state" | `extension-signalling-not-read`: task 04 R1-R3, cases 14, 15 |
| | a `colr` that is not comparable is not used by `color.hdr-incomplete` either | closing sentence of the `metadata` Detail: task 05 R4, R5, cases 40, 41 |
| | the plain "no tool tag" note claimed the whole container; only six locations and an allow-list are read | reworded: task 07 R3, case 6b; task 09 P14 |
| retained state not charged | what the SEI parser holds for one sample; the identity text of a hypothesis | task 02 R1, case 43; task 06 R4 |

Eight contradictions between `design.md` and the specs (texts, one predicate, one condition) were
aligned; `design.md` is the reference again.

Looked at and found nothing to change, by class: stale or substituted after a limit - tasks 03,
04, 05, 07, 08, 09; retained state not charged - tasks 01, 03, 04, 05, 07, 08, 09; check skipped
without coverage - tasks 01, 02, 03, 08, 09 (after the corrections above); mark lost on the way -
tasks 03, 08. Facts, coverage and findings reach the JSON report through generic mappings
(`src/Mp4Enterprise.Engine/MediaInspection.cs:174-182`) and the track page shows every fact group
it is given (`src/Mp4Enterprise.Engine/Details/TrackPage.cs:203`), so the new groups `hypothesis`
and `history` are not dropped; their texts were cut, which rule 12 corrects.

**Decisions made in the corrections, confirmed by the user on 2026-12-08 ("Yes, they stand").**
Each correction that left a real choice was made in the direction of "do not guess". All ten
stand as written; the alternatives are kept here only as a record of what was not chosen.

| # | Choice made | Alternative | Affects |
| --- | --- | --- | --- |
| D1 | When the parameter-set table is full (65,535 generations in one track) the scan **stops**; later samples are "not examined" | Go on scanning and mark the configuration of later samples "unknown" in each of the five consumers of the per-sample number | 02 |
| D2 | A refused state reservation for the history **stops the scan** with `state-budget` (what the analyzer does for every other refused reservation) | Stop only the affected list and go on scanning | 02 |
| D3 | The page **never** says that hypotheses disagree; one fixed sentence in the opening note says that several guesses for a role can all be true | A neutral note per role that has more than one guess | 06, 07 |
| D4 | Two new coverage entries in the bitstream stage that can turn files Partial which are Complete today: `parameter-sets-unresolved` (slices whose sets were not found) and `vui-cut` (a VUI that ends early) | Leave both for a later stage and keep S10 to the five findings | 02 |
| D5 | The page of **every** sample that was not examined opens with a note that its parameter sets may not be the ones in force | Write the note only for tracks where in-band parameter sets were seen | 02 |
| D6 | With transfer 16 and an unreadable `mdcv` box, `color.hdr-incomplete` is **not** raised (the box exists; coverage says it could not be read) | Raise it and let the coverage entry qualify it | 05 |
| D7 | Sentences the tool composes (fact meanings, coverage details, finding messages, producer meanings) are **not cut** on pages and in JSON below 2,048 characters, and are bounded at 1,500 where they are composed | Keep the 240-character cut and move every mark to the front of its text | 07 (and every literal text of 01, 02, 05 if the alternative is taken) |
| D8 | The finding sink gets an optional `underHypothesis` parameter and its summary says how many occurrences rest on a hypothesis; task 01 may edit `FindingSink.cs` for this | Leave the sink alone and rely on coverage and facts to say it | 01, 02, 05 |
| D9 | A tag that is present but empty or not text is a stated clue with an **empty Value** and a Caveat; a tag item read in part gives **no** clue | Show a display text of the tool as the Value, as the box pages do | 06, 07 |
| D10 | AAC with error protection configuration 2 or 3 gets the `aac-extension` entry with its own reason `extension-signalling-not-read`, Skipped and not degrading like the entry decided in Q3 | Make it degrade, because here the tool did not read something it could have | 04 |

## Tasks

| # | Spec | Tier | Why that tier | Depends on |
| --- | --- | --- | --- | --- |
| 01 | [AVC: undeclared NAL length size - trial, hypothesis, analysis under it](tasks/01-avc-framing-declared.md) | **hard (Fable)** | a guessed value drives parsing, so the guess must stay visible in every consumer | - |
| 02 | [AVC: parameter-set, colour, HDR SEI and encoder-text history](tasks/02-avc-history.md) | **hard (Fable)** | walker, SEI path, epoch bookkeeping and a shared interface change together; run rules interact with sampled scans | 01 |
| 03 | [AAC: no invented configuration, honest coverage reasons, analyzer tests](tasks/03-aac-undeclared-config.md) | bounded (Opus 5.5) | four rule changes with given codes and wording, plus characterization tests | - |
| 04 | [AAC: say when SBR/PS use is not stated](tasks/04-aac-extension-signalling.md) | bounded (Opus 5.5) | two predicates, one coverage entry, three wordings | 03 |
| 05 | [Colour and HDR: compare per entry and per run](tasks/05-color-evidence-checks.md) | bounded (Opus 5.5) | one class against a fixed model; every comparison and precedence stated | 02 |
| 06 | [Producer: literal claims, separate hypotheses, tag coverage](tasks/06-producer-claims.md) | bounded (Opus 5.5) | bounded reader and a fixed table; limits and codes stated | - |
| 07 | [Contract and file page for producer evidence](tasks/07-contracts-and-pages.md) | plumbing (Sonnet 5.5) | maps finished records to a DTO and a page; decides nothing | 02, 04, 05, 06 |
| 08 | [Fixtures](tasks/08-fixtures.md) | bounded (Opus 5.5) | recipes tried by hand; work is reproducibility and oracles | - |
| 09 | [Acceptance tests and documentation](tasks/09-acceptance-and-docs.md) | bounded (Opus 5.5) | end-to-end expectations given; no product code | 01-08 |

After 09: a Fable review of the whole stage against `design.md`, with the S09 lesson in mind
(limits, malformed input, reason codes and "not declared" paths are where the defects were), and
with the four questions of `design.md` section 1, rules 7-10: after any limit, does something
stale stand in for what is not known? Is every kept item charged to the state budget? Is every
skipped check said in coverage, whatever the state of the other side? Does any output computed
from hypothesised, cut or partly read evidence reach a page or the JSON report without its mark?

## Order and parallel lanes

Tasks in different lanes touch disjoint files and can run at the same time. Inside a lane the
order is fixed because the tasks share files.

| Lane | Sequence | Files the lane owns |
| --- | --- | --- |
| A (AVC, colour) | 01 -> 02 -> 05 | `Codecs/Avc/*`, `Assessment/FindingSink.cs` (01 only: the optional `underHypothesis` parameter), `Codecs/CodecContracts.cs`, `Features/OpenMedia/ColorChecks.cs`, `ColorRules.cs`, AVC and colour tests; in 02 also one line each in `Codecs/Aac/AacTrackAnalysis.cs`, `OpenMediaPipelineTests.cs`, `NavigationTestSupport.cs` |
| B (AAC) | 03 -> 04 | `Codecs/Aac/AacEpoch.cs`, `AacAnalyzer.cs`, `AacFacts.cs`, `AacConsistency.cs`, AAC tests |
| C (producer) | 06 | `Features/OpenMedia/ProducerClues.cs` and new producer files, the producer lines of `OpenMediaPipeline.cs`, `FilePage.RecordProducer`, `MediaInspection.cs`, `MetadataBoxes.cs`, new producer tests |
| D (fixtures) | 08 | `tools/*`, `tests/Fixtures/*`, fixture oracle tests |
| then | 07 (after A, B, C) | Contracts `ProducerDto`, `MediaInspection.cs`, `Details/FilePage.cs`, `Details/DetailsHelp.cs`, one call each in `Details/TrackPage.cs` and `Details/FindingPage.cs` |
| last | 09, then review | acceptance tests, `README.md`, `docs/implementation-plan.md` |

Suggested start: 01 (Fable), 03, 06 and 08 together; 02 (Fable) as soon as 01 lands; 04 after 03;
05 after 02; 07 when 02, 04, 05 and 06 are in; 09 last. Lane A is now the long pole: it holds both
hard tasks in sequence.

Lanes A and C both read `OpenMediaPipeline.cs`, but only C edits it. Lane A edits one line of
`OpenMediaPipelineTests.cs` (the stub's `Color` type); lane C must leave that file alone and is
told so in its spec.

## New names introduced by S10 (index)

Rules: `avc.sei-malformed` (02), `color.hdr-metadata-conflict` (05).

Coverage:

| Stage / scope | Reason | Task |
| --- | --- | --- |
| `bitstream` / `avc-samples` | `nal-length-size-undeclared`, `nal-length-size-hypothesised` | 01 |
| `bitstream` / `avc-samples` | `parameter-set-limit` (a stop of the scan); `state-budget` (existing) now also when the history cannot be reserved | 02 |
| `bitstream` / `avc-history` | `history-limit` | 02 |
| `bitstream` / `avc-parameter-sets` | `sps-limit`, `parameter-sets-unresolved`, `vui-cut` | 02 |
| `bitstream` / `avc-sei` | `sei-unparsed` | 02 |
| `bitstream` / `aac-samples` | `no-audio-specific-config`, `channel-count-undeclared`, `entry-limit`, `samples-unreadable` | 03 |
| `bitstream` / `aac-extension` | `extension-signalling-not-read`, `implicit-extension-not-inspected` (not degrading) | 04 |
| `color` / `metadata` | `container-color-unreadable`, `parameter-sets-unresolved`, `bitstream-color-unreadable`, `history-limit`, `nal-length-size-hypothesised`, `bitstream-partially-scanned`; `ambiguous-container-color` and `unsupported-container-color` narrowed; `changing-configuration` removed | 05 |
| `color` / `hdr-metadata` | `container-hdr-unreadable`, `ambiguous-container-hdr`, `sei-unparsed`, `bitstream-partially-scanned` | 05 |
| `producer` / `container-tags` | `tags-unreadable`, `tag-limit`, `no-moov`, `state-budget`, the time and read budget reasons | 06 |

Fact groups `hypothesis` (01) and `history` (02). Meanings and exact `Detail` texts are in
`design.md`.

Records and members: `VuiColour.Cut` (02); `ProducerClue.Source`, `Caveat`, `Role`, `Identity`,
`Support`, `SupportOmitted`, `SupportOmittedWithCaveat` and the record `ClueSupport` (06);
`ProducerDto.Group`, `Role`, `Identity`, `Source`, `Caveat`, `Support`, `SupportOmitted`,
`SupportOmittedWithCaveat` and the record `ProducerSupportDto` (07); `AvcVui.ReadThrough` (02);
the optional parameter `underHypothesis` of `FindingSink.Hit`, `Example` and `Report` and the
evidence item `under-hypothesis` (01); `PageText.Sentence` (07).

## Not in S10

`pasp` versus VUI aspect ratio (Q8); AAC frame parsing for implicit SBR/PS and encoder text in
fill elements (Q2); HDR10+ and other T.35 payloads; fingerprint-based and ranked producer
hypotheses; structured colour DTOs (Q7); the analyzer being chosen by the first sample entry of a
track; trying Annex B or 3-byte framing when the NAL length size is not declared.

## Outcome

To be filled in by task 09.
