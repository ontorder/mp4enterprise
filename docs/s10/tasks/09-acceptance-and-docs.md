# Task 09 - S10 acceptance tests and documentation

| | |
| --- | --- |
| Tier | **bounded** (Opus 5.5): end-to-end tests with stated expectations, and documentation edits whose content is given. A Fable review of the whole stage follows this task |
| Depends on | tasks 01-08 |
| Blocks | closing S10 |

## Goal

Prove the two S10 acceptance rows of `docs/implementation-plan.md` (`:168` codec, `:169`
colour/provenance) end to end on real files, through the same entry point the product uses, and
bring the README and the plan in line with what S10 delivers.

## Ground rules for this repository

- Sources are CRLF and ASCII only. No `sed -i`. Warnings are errors.
- Build `dotnet build Mp4Enterprise.slnx -c Debug`; test
  `dotnet test Mp4Enterprise.slnx -c Debug --no-build --filter "Category!=Desktop"`.
- This task changes no product code. If an expectation below does not hold, do **not** adapt the
  expectation and do not patch the product: report the case, the actual result and the file. A
  failing acceptance test is the deliverable in that case.
- Documentation edits are additive and local: change only the sentences named below. If
  `README.md` has uncommitted changes, add to them without reformatting anything else.
- Do not commit or switch branches.

## Tests

New file `tests/Mp4Enterprise.Engine.Tests/S10AcceptanceTests.cs`. Open each file with
`Snapshots.Keep(file, new AnalysisOptions { Bitstream = BitstreamMode.Full }, AnalyzerRegistry.Default)`
(the pattern of `tests/Mp4Enterprise.Engine.Tests/DetailsIntegrationTests.cs:95`) unless a row says
otherwise, and assert on `Snapshot.Listed` (findings), `Snapshot.Coverage`, the analysis facts of
the track, `Snapshot.Producer`, and the file page built with `DetailsBuilder`.

Fixtures marked (08) come from task 08; if one was not produced, skip its rows with a comment
and list them in the report.

### Codec row: "Distinct sample/picture identities; unsupported dependency/configuration states explicit"

| # | File | Expected |
| --- | --- | --- |
| C1 | `avc_nal_length_2.mp4` (08) | `avc-samples` coverage Complete; fact `nal length size` is `2 bytes`; no framing finding |
| C2 | `avc_nal_length_1.mp4` (08, if produced) | the same with `1 bytes` |
| C3 | a healthy AVC fixture with 4-byte lengths and no in-band parameter sets, its `avcC` box type overwritten by `free` | one `avc.config-invalid` (Error, unmarked); `avc-samples` Partial `nal-length-size-hypothesised`; fact `nal length size` is `not declared`; a fact of group `hypothesis` says `4 bytes`; no other finding above Warning, and every other `avc.*` finding message ends with ` (parsed with a NAL length size of 4 bytes that the file does not declare)` or with the track-level form; no fact value or page row presents 4 as declared; `State` is partial |
| C3b | the file of C3 with the first four bytes of the first video sample overwritten by `FF FF FF FF` | `avc-samples` Partial `nal-length-size-undeclared`; no `avc.*` finding except `avc.config-invalid`; no `hypothesis` fact; the `nal length size` fact Meaning contains `found no size` |
| C3c | `avc_inband_param_change.mp4` (08) with its `avcC` box type overwritten by `free` | hypothesis `4 bytes`; samples are decoded from the in-band sets and their labels end with `?`; every sample-derived fact ends with `; rests on a NAL length size the file does not declare`; `color` / `metadata` is not `Complete` and names `nal-length-size-hypothesised`; any colour conflict message ends with ` (the bitstream side was found by parsing with a NAL length size the file does not declare)` |
| C3d | the file of C3c when its samples carry the x264 settings SEI, otherwise the file of C3 (say which, and whether the SEI was read); file page and JSON report | the stated `Encoder` clue from the bitstream has the `Caveat` `read from samples parsed with a NAL length size the file does not declare`; the `encoder` / `x264` hypothesis lists that clue as a support with its Source `bitstream of track 1 (SEI user data)` and the same `Caveat`, on the page (inside the parentheses after the quoted text) and in JSON (`Support[].Caveat`); the unmodified fixture has no `Caveat` anywhere |
| C3e | the file of C3c: its track page, the file page and the page of one per-sample finding, built with `DetailsBuilder` | checked on the pages, not only on the objects: a fact row's meaning ends with `; rests on a NAL length size the file does not declare`; the `avc-samples` coverage row contains `rests on that hypothesis`; the `Message` row of the finding ends with `(parsed with a NAL length size of 4 bytes that the file does not declare)`; no meaning on these pages ends with `...` |
| C4 | `avc_inband_param_change.mp4` (08) | `avc.param-set-inband-differs` raised; facts of group `history` list two configurations with spans `samples 1-30` and `samples 31-60`; two colour facts, the second naming `samples 31-60`; `avc-samples` Complete; no `avc-history` or `avc-parameter-sets` coverage entry |
| C5 | same, light mode with a byte budget small enough to sample the track (see how `AvcFixtureTests` forces sampling; if the file is too short to be sampled, state that and skip) | spans are worded `scanned sample(s) between`; `color` / `metadata` is Partial `bitstream-partially-scanned` |
| C6 | `avc_resolution_change.mp4` | two colour runs with entries 1 and 2 (via the facts or `Color`); no `changing-configuration` anywhere in coverage |
| C7 | `aac_he_real.mp4` (08) | no `aac.asc-invalid`; fact `Profile` names HE-AAC; fact `Sampling rate` shows the 48 kHz output with the 24 kHz core in its meaning; no `aac-extension` coverage entry (the extension is stated) |
| C8 | `aac_he_implicit.mp4` (08) | `aac-extension` coverage: Skipped, `implicit-extension-not-inspected`, not degrading; `Sampling rate` meaning contains `the decoded output is not stated`; `State` is `Completed`; if `aac.entry-mismatch` is raised it is Info and contains `which this tool does not verify` |
| C9 | `aac_he_esds.mp4` | analysed without Warning or Error findings from `aac.*`; no `aac-extension` entry |
| C10 | `aac_only.m4a` with the DecoderSpecificInfo tag byte (0x05) inside the esds overwritten so the descriptor is no longer found, and the object type indication set to 0x67 | coverage `no-audio-specific-config`; facts `Sampling rate`, `Channels`, `Frame length` are `not declared`; no `aac.frame-duration-unexpected`, no `aac.sample-too-large` (if this mutation cannot be made to parse as described, build the nearest equivalent and describe it) |
| C11 | every fixture that was healthy before S10 (`MovieParserTests.Fixtures()`), light and full mode | `State` as before; no coverage entry with a reason introduced by S10 except `producer` / `container-tags` Complete |

### Colour/provenance row: "Conflicts retained; no invented producer/HDR certainty"

| # | File | Expected |
| --- | --- | --- |
| P1 | `avc_10bit_hdr10.mp4` | no `color.*` finding of severity Warning or above; `color` / `metadata` Complete; no `hdr-metadata` entry |
| P2 | `avc_10bit_hdr10.mp4` with one `colr` primaries byte changed to 1 | one `color.metadata-conflict` whose message contains both `declares 1` and `declares 9`; coverage `metadata` Complete (a conflict does not reduce coverage) |
| P3 | `avc_inband_param_change.mp4` (08), if its container has a `colr` box | `color.metadata-conflict` findings whose messages name `samples 31-60` (or 1-30, whichever side differs from the box); the message does not contain `takes precedence` |
| P4 | `avc_10bit_hdr10.mp4` with one byte of the `mdcv` maximum luminance changed | one `color.hdr-metadata-conflict`; message contains both luminance values |
| P4b | `avc_10bit_hdr10.mp4` with the `mdcv` payload made shorter than 24 bytes (shrink the box and turn the freed bytes into a `free` box), bitstream Full | the scan is complete (`avc-samples` Complete) **and** coverage `color` / `hdr-metadata` is Partial `container-hdr-unreadable` naming `mdcv` and sample entry 1; no `color.hdr-metadata-conflict` for `mdcv`; no `color.hdr-incomplete`; `State` is partial |
| P5 | `avc_hdr_sei_change.mp4` (08) | facts of group `hdr`: two `mastering display, ...` facts and two `content light level, ...` facts with different values and spans; no `color.hdr-incomplete` (mastering SEI is present) |
| P6 | `avc_10bit_hdr10.mp4` with `mdcv` and `clli` overwritten by `free`, bitstream Full | no `color.hdr-incomplete` (SEI 137 is in the stream); no HDR conflict |
| P7 | `avc_sei_stripped.mp4` (08) | no clue with a Source starting with `bitstream`; no hypothesis `encoder` / `x264`; the file page has the note `No encoder text was found in the video bitstream.`; nothing on the page or in `Producer` contains `x264` |
| P8 | `avc_aac_faststart.mp4`, bitstream Off | the file page has `The video bitstream was not scanned, so encoder text inside it was not looked for.` and not the unqualified sentence |
| P9 | `tags_rewritten.mp4` (08) | stated clues `HandBrake 1.7.3` (group `Tool`), `Custom Handler`, `AVC Coding`, and the x264 text from the bitstream, each with its Source; hypotheses `application` / `HandBrake` and `encoder` / `x264` both present; **no** `muxer` hypothesis from the handler name; no finding whose rule id starts with `producer`; no row with id `producer.stated` whose meaning contains `Inferred` |
| P10 | any committed fixture (none has device tags) | no clue of group `Device`; no hypothesis with role `device`; page note `No device make or model is stated in the tag locations this tool reads.`; the JSON report has no `Producer` item with `Role` `device` |
| P11 | `avc_aac_faststart.mp4` cut inside `moov/udta` or with the `udta` size enlarged past the end | coverage `producer` / `container-tags` Partial `tags-unreadable`; the page uses the qualified notes (`... in the metadata that could be read.`) |
| P12 | the JSON report of P9 (`MediaInspection` facade, as `tests/Mp4Enterprise.Tests/ContractAndOutputTests.cs` does) | `Producer` items with `Kind` `Stated` carry `Source`; items with `Kind` `Inferred` carry `Role`, `Identity` and a non-empty `Support` list whose items each have a `Source`; no item has `Kind` `Stated` and a non-null `Role` |
| P13 | `avc_aac_faststart.mp4` unmodified, bitstream Full (an ordinary FFmpeg file: default handler names, a `Lavf` tool tag, `Lavc` compressor name, x264 SEI) | exactly **one** hypothesis with role `muxer` (Identity `ffmpeg-libavformat`, three supports); two with role `encoder` (`ffmpeg-libavcodec`, `x264`); the page and the JSON report contain neither `disagree` nor `contradict` except in the fixed opening note of the hypotheses section |
| P14 | a committed fixture long enough to be sampled, light mode with a byte budget small enough to sample the video track, when the scanned samples carry no encoder text (if they do, or if no fixture can be sampled, state that and skip) | page note `No encoder text was found in the samples that were scanned.` |

### Negative checks over the whole corpus

One theory over every fixture (old and new), full mode:

- no producer clue with Basis `Stated` or `Observed` has a `Role`, an `Identity` or a support, and
  every clue with Basis `Inferred` has a `Role`, an `Identity` and at least one support with a
  `Source`;
- no two `Inferred` clues of one file have the same `Role` and `Identity`;
- every `Stated` clue has a `Source`;
- for every track whose facts contain a fact of group `hypothesis`: every clue built from that
  track's facts has a `Caveat`, and so has every support that quotes such a clue;
- no examined sample of any file has a generation number that names parameter sets other than
  those the walker used for it (assert through the sample page of the last sample of
  `avc_inband_param_change.mp4`: it shows the SPS of the second half, not the first);
- every coverage entry that is not `Complete` and whose reason is one of the S10 reasons listed
  under Documentation below has a non-empty `Detail`;
- every coverage reason matches `^[a-z0-9]+(-[a-z0-9]+)*$`.

## Documentation

- `README.md`
  - the sentence near line 76 that says producer hints are not implemented: split it so that it
    says producer **evidence** (literal claims and unranked hypotheses) is reported, while producer
    hints as an input to recovery, and recovery settings, are not implemented.
  - near line 171: keep "Producer clues are not authenticated identities." and add one sentence:
    `Stated texts are quoted from the file, hypotheses are guesses of this tool from those texts, and neither proves who wrote the file.`
  - add, where the README describes coverage or partial results, one short paragraph listing the
    S10 reason codes and their meaning in one line each: `nal-length-size-undeclared`,
    `nal-length-size-hypothesised`,
    `history-limit`, `parameter-set-limit`, `sps-limit`, `vui-cut`, `sei-unparsed`,
    `no-audio-specific-config`, `channel-count-undeclared`, `entry-limit`,
    `implicit-extension-not-inspected`, `extension-signalling-not-read`,
    `container-color-unreadable`,
    `bitstream-color-unreadable`, `parameter-sets-unresolved`, `bitstream-partially-scanned`,
    `container-hdr-unreadable`, `ambiguous-container-hdr`, `tags-unreadable`, `tag-limit`. Take
    each meaning from `docs/s10/design.md`; do not reword it into something stronger. Say also
    that `state-budget` (an existing code) now covers the history of parameter sets, colour and
    SEI values and the producer claims: when the memory budget is used up, collecting stops and
    what was collected is kept.
- `docs/implementation-plan.md`: mark S10 the way S01-S09 are marked when done, and add a link to
  `docs/s10/README.md` in the S10 row or in the status section the earlier stages use. Change
  nothing else in the plan.
- `docs/s10/README.md`: fill in the "Outcome" section (which tasks landed, which fixtures could
  not be produced, deviations from the specs and why).

## Files

May change: the new test file, `README.md`, `docs/implementation-plan.md`, `docs/s10/README.md`.

Must not change: anything under `src/`, `tools/`, `tests/Fixtures/`, other tests.

## Done

- The non-desktop suite passes, or every failing acceptance row is listed in the report with the
  actual result.
- The report lists skipped rows (missing fixtures), deviations, and the documentation sentences
  changed, quoted before and after.
