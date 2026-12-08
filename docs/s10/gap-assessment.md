# S10 gap assessment

Stage S10 in `docs/implementation-plan.md:98`: "AVC/AAC configuration, color/HDR and producer
evidence - NAL framing and parameter history, ASC variants, raw color/SEI evidence/conflicts,
literal producer claims distinct from inferred hypotheses". Its acceptance rows are
`docs/implementation-plan.md:168` (codec) and `:169` (color/provenance).

This document states what exists today and what is missing. Every statement about code or tests
carries a `file:line` reference that was read for this assessment. Where a file was only searched
(not read in full) the text says "by search".

Status words used below:

- **done+tested**: implemented and covered by at least one test that would fail without it.
- **done, untested**: implemented, no test exercises it at the level named.
- **partial**: implemented for some cases; the missing cases are listed.
- **absent**: no implementation.

## 1. How observations reach the user today

| Path | Where | Note |
| --- | --- | --- |
| Findings | `FindingSink` via `RuleInfo` lists registered in `src/Mp4Enterprise.Engine/Features/OpenMedia/RuleCatalog.cs:41-44` (`BoxDescriberRules.All`, `AvcRules.All`, `AacRules.All`, `ColorRules.All`) | A new rule only needs to be added to its `All` list. |
| Coverage | `CoverageEntry(Stage, Track, Scope, State, Reason, Degrades){Detail}` in `src/Mp4Enterprise.Engine/Assessment/Coverage.cs:22-28` | The user reads `Detail` when present, else the reason code with dashes replaced by spaces (`src/Mp4Enterprise.Engine/Details/FilePage.cs:48-52`). |
| Facts | `AnalysisFact(Group, Name, Value, Meaning)` (`src/Mp4Enterprise.Engine/Codecs/CodecContracts.cs:40`), shown per group on the track page (`src/Mp4Enterprise.Engine/Details/TrackPage.cs:200-208`) and exported as `FactDto` (`src/Mp4Enterprise.Engine/MediaInspection.cs:174`) | Strings only. |
| Configurations | `ITrackAnalysis.EpochCount` / `DescribeEpoch` (`CodecContracts.cs:101-103`), at most 8 shown (`TrackPage.cs:17`, `:210-221`) | |
| Colour | `ITrackAnalysis.Color` of type `BitstreamColorInfo` (`CodecContracts.cs:43-61`, `:105`), consumed only by `ColorChecks` (`src/Mp4Enterprise.Engine/Features/OpenMedia/ColorChecks.cs:19`) | No DTO. |
| Producer | `ProducerClue(Group, Name, Value, Basis, Meaning)` (`src/Mp4Enterprise.Engine/Features/OpenMedia/ProducerClues.cs:12`), file page (`FilePage.cs:151-163`), `ProducerDto(Kind, Name, Value, Detail)` (`src/Mp4Enterprise.Contracts/InspectionModels.cs:50`, mapped at `MediaInspection.cs:182`) | The DTO drops `Group`. |
| Desktop UI | The WinForms project shows outline rows and details pages only; a search for `Producer`, `.Facts` and `Tracks` in `src/Mp4Enterprise.WinForms` and `src/Mp4Enterprise.Worker` found nothing (by search, `MainForm.cs` not read in full) | Anything put on a details page reaches the UI without UI work. |

## 2. NAL framing

| Item | Status | Evidence |
| --- | --- | --- |
| avcC `lengthSizeMinusOne` 0, 1, 3 accepted; 2 reported as reserved | done+tested | `src/Mp4Enterprise.Engine/Codecs/Avc/AvcDecoderConfig.cs:145-161`; `tests/Mp4Enterprise.Engine.Tests/AvcParserTests.cs:579-594` |
| Walking 1-, 2- and 4-byte length prefixes gives the same result | done+tested (walker level) | `tests/Mp4Enterprise.Engine.Tests/AvcWalkerTests.cs:649-651` |
| Overrun, tail bytes, zero-length NAL | done+tested (walker level) | `src/Mp4Enterprise.Engine/Codecs/Avc/AvcAccessUnitWalker.cs:394-417`; `AvcWalkerTests.cs:342-356` |
| Forbidden bit, reserved NAL types, `nal_ref_idc` | done+tested | `AvcAccessUnitWalker.cs:436-493`; `AvcWalkerTests.cs:243`, `:254`, `:269`, `:292` |
| Annex B start codes inside MP4 samples | done+tested | `AvcWalkerTests.cs:322`, `:333` |
| Emulation prevention and trailing zero bytes (full mode only) | done+tested | `AvcAccessUnitWalker.cs:503-513`; `AvcWalkerTests.cs:301` |
| Truncated and bit-flipped samples never throw | done+tested | `AvcWalkerTests.cs:669` |
| Samples beyond the end of the file, samples of a non-AVC entry | done; one test | `src/Mp4Enterprise.Engine/Codecs/Avc/AvcAnalyzer.cs:339-353`, `:297-303`, `:574-578`; only `tests/Mp4Enterprise.Engine.Tests/FragmentIndexTests.cs:791` asserts `unsupported-entry`; nothing asserts `samples-unreadable` (by search) |
| **Length size when the file does not declare one** | **defect (substituted value)** | See G-F1 |
| Track-level framing (scanner, coverage) with 1- and 2-byte lengths | done, untested | `AvcTestTrack` is used by one walker test and the help inventory only (`AvcWalkerTests.cs:137`, `tests/Mp4Enterprise.Engine.Tests/AvcHelpInventory.cs:90`, by search) |
| Real fixture with 1- or 2-byte lengths | absent | every committed fixture and every FFmpeg output tried has 4-byte lengths (section 7) |

### G-F1. The NAL length size is used even when the file does not declare it

- `AvcEntryState.LengthSize` starts at 4 (`AvcAnalyzer.cs:29`).
- With no avcC box the entry gets a finding and returns; the 4 stays (`AvcAnalyzer.cs:226-231`).
- With an avcC shorter than 5 bytes `ReadPacked` returns 0 on a failed read
  (`AvcDecoderConfig.cs:192-198`), so `LengthSize` becomes 1; `LoadConfig` copies it without
  looking at `Truncated` (`AvcAnalyzer.cs:246`).
- With `configurationVersion != 1` the layout of the record is not defined, yet byte 4 is still
  taken as the length size (`AvcDecoderConfig.cs:145-157`, `AvcAnalyzer.cs:246`).
- `ScanSegment` then walks every sample of that entry with the undeclared size
  (`AvcAnalyzer.cs:305`) and reports the framing findings the walk produces
  (`AvcAnalyzer.cs:356-357`).
- `Finish` can still report `Complete` (`AvcAnalyzer.cs:568-570`): nothing in the coverage says the
  framing was assumed.

This is a value the file does not declare, presented as fact and driving findings. It is the same
class of defect as the S09 review findings.

## 3. Parameter-set history

| Item | Status | Evidence |
| --- | --- | --- |
| Epoch table: one root per sample entry, one derived epoch per in-band change, equal derivations reused | done; untested at track level | `src/Mp4Enterprise.Engine/Codecs/Avc/AvcEpochs.cs:27-108`, `AvcAnalyzer.cs:361-423`; tests only read epoch 0 of healthy fixtures (`tests/Mp4Enterprise.Engine.Tests/AvcFixtureTests.cs:281-285`) |
| In-band set differs from / is missing in avcC (avc1/avc2) | done+tested (walker level) | `AvcAccessUnitWalker.cs:635-648`; `AvcWalkerTests.cs:475-494` |
| In-band replacement in avc3/avc4 | done+tested (walker level) | `AvcWalkerTests.cs:499-510` |
| Parameter-set events remember whether they followed a picture | done+tested | `AvcWalkerTests.cs:513-526` |
| Resolution change inside a window | done+tested | `AvcWalkerTests.cs:459-472` |
| Two sample entries on one track | fixture exists, analyzer not asserted on it | `avc_resolution_change.mp4` is used by container oracle tests only (`tests/Mp4Enterprise.Engine.Tests/FixtureOracleSpecialTests.cs:164-166`, `FixtureOracleTests.cs:65`, by search) |
| **Where each configuration applies (history)** | **absent** | An epoch stores only `FirstSample` (`AvcEpochs.cs:24`, set at `AvcAnalyzer.cs:373-374`); a reused derived epoch (`AvcEpochs.cs:56`) keeps its first sighting only. Facts give a count of different SPS (`src/Mp4Enterprise.Engine/Codecs/Avc/AvcFacts.cs:191-195`) and "also inside N sample(s)" (`AvcFacts.cs:386-389`). |
| **Epoch table overflow is silent** | **defect** | `totals.EpochsTruncated` is written (`AvcAnalyzer.cs:420`) and never read (by search over `Codecs/Avc`); after an overflow "the last epoch then stands in for the following ones" (`AvcEpochs.cs:36`, `:60-64`). Coverage is unaffected. |
| SPS catalog limit (256 distinct SPS) | partial | only a fact says "or more" (`AvcFacts.cs:193`); no coverage entry |
| In-band versus sample-entry origin | done | catalog items carry `InBand`; VUI fact names the origin (`AvcFacts.cs:420`) |
| Real fixture with a mid-stream parameter-set change inside one sample entry | absent | can be generated (section 7) |

## 4. AAC configuration (AudioSpecificConfig variants)

| Item | Status | Evidence |
| --- | --- | --- |
| Object type escape, rate index table, explicit rate, reserved values invalid, channel configurations | done+tested (parser) | `src/Mp4Enterprise.Engine/Codecs/Aac/AudioSpecificConfig.cs:114-141`; `tests/Mp4Enterprise.Engine.Tests/AacConfigTests.cs:84-191` |
| Explicit hierarchical SBR (AOT 5) and PS (AOT 29) | done+tested (parser) | `AudioSpecificConfig.cs:149-168`; `AacConfigTests.cs:230-259` |
| Backward-compatible sync extension 0x2B7 / 0x548 | done+tested (parser) | `AacConfigTests.cs:271-298` |
| Extension of another type leaves SBR unknown (`SbrPresent == null`) | done+tested (parser) | `AacConfigTests.cs:301-307`; `AudioSpecificConfig.cs:49-51` |
| Unsupported variants stay visible: AOT 29 in the MP3-on-MP4 draft layout, AOT 39 (frame length only), every non-GA type, core type 5/29 | done+tested (parser) | `AudioSpecificConfig.cs:144-148`, `:167`, `:171-184`; `AacConfigTests.cs:179`, `:193`, `:262-268` |
| Error-protection config `epConfig >= 2` stops the read without a status | partial | `AudioSpecificConfig.cs:187-192`: the sync extension is not looked for and nothing records that |
| esds descriptor chain, caps, versions | done+tested | `tests/Mp4Enterprise.Engine.Tests/AacEsdsTests.cs:25-391` |
| **Analyzer behaviour for anything but AAC-LC** | **done, untested** | The analyzer tests run on five AAC-LC fixtures only (`tests/Mp4Enterprise.Engine.Tests/AacAnalyzerFixtureTests.cs:17-20`). No test names `EntryMismatch`, `CompareEntry`, `AscUnsupported`, `ObjectTypeMp3` or `EsdsMissing`, and no test asserts the coverage reasons `no-decoder-config`, `invalid-decoder-config`, `unsupported-codec`, `unsupported-esds-version`, `other-sample-entry`, `unsupported-profile`, `sample-table-truncated` (by search over `tests`). `aac_he_esds.mp4` is used by a container oracle test only (`FixtureOracleSpecialTests.cs:138-160`). |
| **Implicit SBR/PS** | **absent** | The frame pass reads 8 bytes per frame and marks the frame examined without parsing it (`src/Mp4Enterprise.Engine/Codecs/Aac/AacAnalyzer.cs:252-260`). The only traces are a hedge in a fact (`AudioSpecificConfig.cs:96`) and a cause asserted in a finding message: "(the usual result of implicit HE-AAC signalling)" (`src/Mp4Enterprise.Engine/Codecs/Aac/AacConsistency.cs:49`). Coverage is `Complete` for such a track (`AacAnalyzer.cs:321`). |
| **MPEG-2 AAC entry without AudioSpecificConfig** | **defect (substituted values)** | G-A1 |
| **Channel count fallback** | **defect (substituted value)** | G-A2 |
| **More than 32 mp4a entries** | **defect (wrong reason)** | G-A3 |
| **Frames that could not be read** | **defect (counted as examined)** | G-A6 |

### G-A1. A configuration is invented when the esds has none

`FromObjectType` (`src/Mp4Enterprise.Engine/Codecs/Aac/AacEpoch.cs:140-156`) builds an
`AudioSpecificConfig` with `Status = Ok`, `FrameLength = 1024`, and rate and channel count copied
from the sample entry. `Judge` then derives the expected frame duration and the largest frame size
from it (`AacEpoch.cs:169-173`), so `aac.frame-duration-unexpected` and `aac.sample-too-large` can
be raised from values no AudioSpecificConfig declares. The facts label only the profile as derived
(`src/Mp4Enterprise.Engine/Codecs/Aac/AacFacts.cs:69`); the frame length fact is printed as usual
(`AacFacts.cs:83-87`). No coverage entry. No test (by search for `FromObjectType`).

### G-A2. Channel count falls back to the sample entry

`AacEpoch.cs:169`: when the configuration gives no channel count the sample entry's count is used
for the frame size limit. The limit then rests on a field of another layer.

### G-A3. Entries beyond the limit are reported as "another codec"

`AacAnalyzer.cs:97` skips mp4a entries after the 32nd (`AacAnalyzer.cs:18`). Their samples are
counted as `unmapped` (`AacAnalyzer.cs:133-136`) and reported with reason `other-sample-entry` and
the text "use a sample entry that is not an analysed mp4a entry" (`AacAnalyzer.cs:295-296`). A
limit of the tool is reported as a property of the file.

### G-A6. Frames whose first bytes cannot be read count as examined

The frame pass marks a frame `Incomplete` when its first bytes could not be read, and also when
its size is 0 (`AacAnalyzer.cs:253-265`). The coverage adds `Incomplete` to the examined count
(`AacAnalyzer.cs:310-312`) and has no entry for it, so an audio track whose frames lie beyond the
end of the file can end with `Complete` coverage for `aac-samples` (`AacAnalyzer.cs:321`). The
H.264 analyzer reports the same situation as `samples-unreadable` (`AvcAnalyzer.cs:574-578`).

## 5. Colour, HDR and SEI evidence

| Item | Status | Evidence |
| --- | --- | --- |
| `colr` nclx/nclc/ICC parse and box rules | done+tested | `tests/Mp4Enterprise.Engine.Tests/BoxAacColorTests.cs:14-144` |
| `mdcv`, `clli` parse and box rules | done+tested | `BoxAacColorTests.cs:157-219` |
| `pasp` parse and rule | done | `src/Mp4Enterprise.Engine/Formats/IsoBmff/Boxes/VisualBoxes.cs:14-39` |
| VUI parse | done+tested | `src/Mp4Enterprise.Engine/Codecs/Avc/AvcSps.cs:307-391`; `AvcParserTests.cs:212` |
| SEI 137, 144, 147 parse | done; fixture-level test for 137/144, none for 147 or for malformed SEI | `src/Mp4Enterprise.Engine/Codecs/Avc/AvcSei.cs:148-158`; `AvcFixtureTests.cs:254-272`; `AvcSeiParser` is not referenced by any test (by search) |
| Container `colr` versus VUI: range flag | done+tested | `ColorChecks.cs:77-78`; `tests/Mp4Enterprise.Engine.Tests/DetailsIntegrationTests.cs:87-101` |
| Container `colr` versus VUI: primaries, transfer, matrix | done, untested | `ColorChecks.cs:68-76` |
| `color.hdr-incomplete` | done, untested; see G-C5 | `ColorChecks.cs:48-52` |
| Coverage reasons `no-bitstream-color`, `changing-configuration`, `ambiguous-container-color`, `unsupported-container-color` | done, untested | `ColorChecks.cs:22-45`; none appears in a test (by search) |
| **Undeclared values stored as numbers** | **defect** | G-C1 |
| **Colour that changes over the track** | **absent** (reported as Partial) | G-C2 |
| **HDR SEI that changes** | **absent and silent** | G-C3 |
| **`mdcv`/`clli` versus SEI 137/144** | **absent** | `ColorChecks.cs:49-50` only tests that an `mdcv` child exists |
| **Malformed or cut SEI** | **absent and silent** | G-C4 |
| SEI 147 versus VUI/`colr` | evidence only (fact at `AvcFacts.cs:488-492`); by design not a conflict, see design section 5 | |
| `pasp` versus VUI sample aspect ratio | absent | neither `ColorChecks` nor any other consumer compares them (by search for `PaspInfo`) |

### G-C1. "Not declared" and "declared as 2" are the same number

- `AvcVui` initialises primaries, transfer and matrix to 2 (`AvcSps.cs:43-45`).
- `BitstreamColorInfo` initialises the same three to 2, the bit depths to 8 and chroma to 1
  (`CodecContracts.cs:48-54`).
- `BuildColor` writes `?? 2` and turns a missing range into `false`
  (`src/Mp4Enterprise.Engine/Codecs/Avc/AvcTrackScanner.Rules.cs:514-517`); `SameColour` compares
  with the same substitutions (`AvcTrackScanner.Rules.cs:528-538`).
- `ColorChecks.cs:48` reads `color.TransferCharacteristics` as the effective transfer when the
  container declares none, without asking whether the VUI declared it.
- The fact for a missing signal type says "decoders assume unspecified colour and limited range"
  (`AvcFacts.cs:456`), which mixes the stream's silence with a decoder default.

Today the comparisons are guarded by `HasColourDescription` / `HasVideoSignalType`
(`ColorChecks.cs:68`, `:77`), so no wrong finding was found, but the model lets any new consumer
read a number the stream never declared.

### G-C2. One declaration stands for the whole track

`BuildColor` picks the first SPS that has a VUI (`AvcTrackScanner.Rules.cs:496-503`) and reduces
every difference to one boolean (`:506-508`, `:524`). The facts use catalog item 0
(`AvcFacts.cs:418`). When the track has more than one sample entry or the boolean is set,
`ColorChecks` compares nothing and reports Partial `changing-configuration`
(`ColorChecks.cs:25-29`). So the acceptance case "Container/VUI conflicts" is not checked exactly
where it is most likely (spliced material).

### G-C3. Only the first HDR SEI value is kept

`AvcTrackTotals.AddSei` keeps the first mastering display, content light level, preferred transfer,
x264 banner and foreign user-data UUID with `??=` (`AvcAnalyzer.cs:100-104`). A later, different
value is dropped. The acceptance case "changing HDR SEI" is neither detected nor mentioned, and the
coverage can be `Complete`. Inside one sample the last message wins
(`AvcAccessUnitWalker.cs:548-551`).

### G-C4. A cut SEI message disappears

The parser sets `Truncated` on a message that runs past the NAL unit, on a payload shorter than its
syntax and after 64 messages (`AvcSei.cs:75-79`, `:89-93`, `:101-105`). The walker merges the flag
(`AvcAccessUnitWalker.cs:540`) and nobody reads it (by search). The walker also parses at most
65,536 bytes of an SEI NAL unit (`AvcAccessUnitWalker.cs:157`, `:532`) and the light mode reads at
most 8,192 (`AvcAnalyzer.cs:126`, `:441`). A message beyond those windows is "not seen", which the
rest of the product treats as "absent".

### G-C5. `color.hdr-incomplete` treats "not observed" as "absent"

`ColorChecks.cs:49-52` raises the finding when no mastering display was seen, without asking
whether the bitstream scan was complete. In light mode on a long file the SEI may sit in a sample
that was not scanned.

### G-C6. Malformed container colour is reported as "ambiguous" or "unsupported"

`ColorChecks.cs:33` uses `ambiguous-container-color` both for several `colr` boxes and for a `colr`
whose payload is cut; `ColorChecks.cs:41` uses `unsupported-container-color` both for an ICC
profile and for a truncated nclx. Malformed input and a limit of the tool share a reason code.

## 6. Producer evidence

| Item | Status | Evidence |
| --- | --- | --- |
| Brands, layout observations, handler name, compressor name of the first entry | done; two tests | `ProducerClues.cs:42-99`; `tests/Mp4Enterprise.Engine.Tests/OpenMediaPipelineTests.cs:213-229` |
| x264 banner as facts `producer`, `revision`, `options` and per-setting facts | done+tested on fixtures | `AvcFacts.cs:497-517`; `AvcFixtureTests.cs:158-167` |
| `Stated` / `Observed` distinction | done | `ProducerClues.cs:9` |
| **Inferred attribution inside a stated clue** | **defect** | G-P1 |
| **Literal tool, encoder and device tags of `udta` / `meta` / `ilst`** | **absent** | The atoms are named and described for details pages (`src/Mp4Enterprise.Engine/Formats/IsoBmff/Boxes/MetadataBoxes.cs:11-29`, `BoxDescribers.cs:141-149`) but `ProducerClues` never reads them (`ProducerClues.cs:21-40`), and the movie model keeps no user data (search for `udta` in `Formats/IsoBmff/Movie` found nothing). FFmpeg writes its muxer name there (section 7). |
| Compressor name of later sample entries | absent | `ProducerClues.cs:88` reads `Entries[0]` only |
| Second, different x264 banner; other user-data UUIDs | absent | first value only (G-C3) |
| Hypothesis as its own record kind | absent | `ClueBasis` has two values (`ProducerClues.cs:9`) |
| Group in the JSON contract | absent | `MediaInspection.cs:182` |
| Coverage for producer evidence | absent | `ProducerClues.Collect` returns clues only (`ProducerClues.cs:21`) |
| README | says producer hints are not implemented (`README.md:76-77`) and that clues are not authenticated (`README.md:171-172`) | |

### G-P1. A hypothesis is displayed as part of a statement of the file

`HandlerMeaning` returns sentences such as "Written by GPAC (MP4Box)." and "Written by Apple's Core
Media framework: iPhone, iPad and macOS recordings and exports." (`ProducerClues.cs:151-162`). They
become the `Meaning` of a clue whose basis is `Stated` (`ProducerClues.cs:85-86`), and the file
page prints "Stated in the file. Written by GPAC (MP4Box)." (`FilePage.cs:158-160`). `BrandMeaning`
does the same for brands (`ProducerClues.cs:136-149`). The S10 requirement "literal producer claims
distinct from inferred hypotheses" is not met.

## 7. Fixtures: what exists and what real FFmpeg can add

Committed fixtures (`tests/Fixtures/fixtures-provenance.txt:18-278`): 23 media files, all from
FFmpeg 9.0.2 with x264 core 165 (`fixtures-provenance.txt:2-3`) or built around real x264/AAC
access units by `tools/Mp4FixtureTool`. Relevant to S10:

| Fixture | What it gives S10 | What it does not give |
| --- | --- | --- |
| `avc_10bit_hdr10.mp4` | VUI BT.2020/PQ, SEI 137 and 144, `colr` + `mdcv` + `clli`, all agreeing (`fixtures-provenance.txt:95-100`) | no conflict, no change |
| `avc_resolution_change.mp4` | two avc1 entries on one track (`fixtures-provenance.txt:267-273`) | no in-band change |
| `aac_he_esds.mp4` | explicit HE-AAC signalling in the esds | the frames are plain AAC-LC ("STRUCTURAL stand-in", `fixtures-provenance.txt:255-260`) |
| ten healthy AVC files | x264 banner, 4-byte lengths | no stripped or copied tags, no other length size |

Generation was tried with the real tools in `artifacts\tools\ffmpeg\bin` (FFmpeg
9.0.2-essentials). The commands and outputs lived in the session scratch folder and are not part of
the repository; the results below were read from the produced files with a box dump and with
`ffprobe`.

| Missing fixture | Can real FFmpeg produce it? | Verified result |
| --- | --- | --- |
| In-band SPS/PPS that differ from the avcC mid-stream | **yes**: encode two elementary streams with different x264 settings, concatenate the `.h264` files, remux with `-c copy` | avcC holds the first SPS/PPS; samples 0, 25, 30 and 55 carry SPS+PPS, the second pair differing. The remux prints "Timestamps are unset in a packet" warnings, also with `-fflags +genpts`; the fixture script is strict about stderr (`fixtures-provenance.txt:9`; `tools/New-Fixtures.ps1` has a per-job allow-list, by search), so the mux step has to go through `Mp4FixtureTool` (as `avc_resolution_change.mp4` does) or a narrow allow-list entry. |
| Changing HDR SEI | **yes**: same recipe with two `mastering-display`/`cll` values | SEI 137 and 144 with the first values in samples 0 and 25, with the second values in samples 30 and 55; the `-c copy` remux writes `colr` but no `mdcv`/`clli` |
| Container colour versus VUI conflict | **yes**: `-c copy -bsf:v h264_metadata=colour_primaries=...` rewrites the SPS in the avcC and leaves `colr` as it was | avcC bytes changed, `colr` unchanged; prints "4 bytes left at end of AVCC header" (a warning). Flipping bytes of `avc_10bit_hdr10.mp4` in the test, as `DetailsIntegrationTests.cs:93` already does, needs no new file. |
| Stripped encoder SEI | **yes**: `-c copy -bsf:v filter_units=remove_types=6` | no SEI left in any sample; same AVCC warning |
| Copied or rewritten tool tags | **yes**: `-c copy -metadata encoding_tool=... -metadata:s:v handler_name=... -metadata:s:v encoder=...` | the `ilst` tool item, the handler name and the compressor name carry the given texts while the x264 SEI is untouched. Default outputs carry `Lavf63.1.102` as tool item and `Lavc63.1.102 libx264` as compressor name. |
| avc3 sample entry | **yes**: `-tag:v avc3` | entry type avc3; the avcC still holds SPS/PPS |
| Repeated in-band headers equal to the avcC | **yes**: `-x264-params repeat-headers=1` | SPS/PPS in key frames |
| Real HE-AAC | **yes on this machine, with a caveat**: `-c:a aac_mf -b:a 32k -ac 2` at 48 kHz | `ffprobe` reports profile HE-AAC; the AudioSpecificConfig is `2B 11 88 00` (object type 5, 24 kHz core, stereo, extension rate 48 kHz, core type 2). The encoder is the Windows Media Foundation one: output depends on the Windows build and cannot be regenerated elsewhere. The native `aac` encoder rejects `-profile:a aac_he` ("Profile not supported!"), and this build has no libfdk_aac. |
| Implicit HE-AAC | **by construction**: take the real HE-AAC frames above and rewrite the AudioSpecificConfig to plain AAC-LC at 24 kHz with `Mp4FixtureTool` | not tried |
| HE-AAC v2 (PS) | unknown | not tried |
| 1- or 2-byte NAL length prefixes | **no** with FFmpeg (always 4); **yes** with `Mp4FixtureTool` re-framing real x264 access units; synthetic tests can use `AvcTest.Sample(lengthSize, ...)` (`tests/Mp4Enterprise.Engine.Tests/AvcTestSupport.cs:464-473`) and `Mp4AvcEntry.LengthSize` (`tests/Shared/Mp4SampleEntries.cs:86`, `:186-194`) | not tried |
| Device make/model tags | not tried with FFmpeg; no committed fixture has them (that is the "unknown device" case); tests can build them synthetically | not tried |

## 8. Summary of gaps

| Id | Gap | Kind | Task |
| --- | --- | --- | --- |
| G-F1 | NAL length size used when not declared | defect | 01 |
| G-F2 | Track-level framing and coverage untested | tests | 01 |
| G-H1 | No parameter-set history (ranges) | absent | 02 |
| G-H2 | Epoch overflow and catalog limit silent | defect | 02 |
| G-C1 | Undeclared colour values stored as numbers | defect | 02 (model), 05 (checks) |
| G-C2 | One colour declaration per track | absent | 02, 05 |
| G-C3 | First HDR SEI / banner only | absent | 02 |
| G-C4 | Cut SEI silent | defect | 02 |
| G-C5 | hdr-incomplete ignores scan coverage | defect | 05 |
| G-C6 | Malformed container colour shares reason codes | defect | 05 |
| G-C7 | `mdcv`/`clli` never compared with SEI | absent | 05 |
| G-A1 | Configuration invented from the sample entry | defect | 03 |
| G-A2 | Channel count fallback | defect | 03 |
| G-A3 | Entry limit reported as another codec | defect | 03 |
| G-A4 | Analyzer rules and coverage reasons untested | tests | 03 |
| G-A5 | Implicit SBR/PS: silence, asserted cause | absent | 04 |
| G-A6 | Unreadable frames counted as examined | defect | 03 |
| G-P1 | Hypothesis inside stated clue | defect | 06 |
| G-P2 | Literal container tags not collected | absent | 06 |
| G-P3 | No hypothesis record kind, no producer coverage, DTO drops group | absent | 06, 07 |
| G-X1 | Missing fixtures | fixtures | 08 |
| G-X2 | README and plan still describe the old state | docs | 09 |

### 8b. Gaps added by the review of 2026-12-08

Found when the first version of the specs was reviewed and the code behind them was read again.
Each is a place where the current code presents something it does not know.

| Id | Gap | Where | Task |
| --- | --- | --- | --- |
| G-H3 | A parameter-set generation that cannot be created is replaced by an old one, and the samples that follow are recorded with it: `Derive` returns the parent, `AddRoot` returns the last epoch of another entry | `src/Mp4Enterprise.Engine/Codecs/Avc/AvcEpochs.cs:42-47`, `:60-70`; recorded at `src/Mp4Enterprise.Engine/Codecs/Avc/AvcAnalyzer.cs:368`; read by `src/Mp4Enterprise.Engine/Codecs/Avc/AvcTrackScanner.Rules.cs:207`, `:340` and `src/Mp4Enterprise.Engine/Codecs/Avc/AvcTrackAnalysis.cs:210-227` | 02 (R10) |
| G-H4 | A sample that was not examined is decoded on its page with the parameter sets of its sample entry only, and the page does not say so; the replay of in-band sets is cut at 4,096 changes with a note that does not say the result may be wrong | `AvcTrackAnalysis.cs:211`, `:13`, `:217-226`, `:126`, `:156-157` | 02 (R11) |
| G-H5 | A VUI that ends early is tolerated and flagged, the flag is read by nobody, and the fields after the cut are used with their initial values (colour, frame rate, reorder depth, buffering) | `src/Mp4Enterprise.Engine/Codecs/Avc/AvcSps.cs:83`, `:300-305`; users at `AvcTrackScanner.Rules.cs:207-208`, `:409-423`, `:439`, `:491-526` | 02 (R3) |
| G-H6 | A sample whose slices name parameter sets nobody sent counts as examined; for an entry whose sets are not certain there is no finding either, so the coverage can be `Complete` for slices that were never decoded | `src/Mp4Enterprise.Engine/Codecs/Avc/AvcAccessUnitWalker.cs:708-730`; `AvcAnalyzer.cs:568` | 02 (R5) |
| G-H7 | An x264 text longer than 4,096 characters is cut without a trace | `src/Mp4Enterprise.Engine/Codecs/Avc/AvcSei.cs:65`, `:208-211` | 02 (R7) |
| G-H8 | The SPS catalog stops at 256 and only one fact says so; the level and frame-rate checks silently skip the rest | `src/Mp4Enterprise.Engine/Codecs/Avc/AvcCatalog.cs:18`, `:51-55`; `src/Mp4Enterprise.Engine/Codecs/Avc/AvcFacts.cs:193`; `AvcTrackScanner.Rules.cs:411`, `:427` | 02 (R5) |
| G-A7 | For a configuration derived from the object type, the comparisons with the sample entry and the timescale are skipped without a coverage entry; the channel comparison is skipped for a channel count of 0 | `src/Mp4Enterprise.Engine/Codecs/Aac/AacEpoch.cs:160`; `src/Mp4Enterprise.Engine/Codecs/Aac/AacConsistency.cs:29` | 03 (R1, R2) |
| G-C8 | A `mdcv` or `clli` box that is cut or too short is simply not counted as present; nothing says that a comparison was not made | `src/Mp4Enterprise.Engine/Features/OpenMedia/ColorChecks.cs:49-50` | 05 (R1b, R5) |
| G-P1 | The page cuts every text at 240 characters and the JSON report at 1,024, also the sentences the tool composes; a mark at the end of a long meaning, detail or message is lost | `src/Mp4Enterprise.Engine/Details/FilePage.cs:14-16`, `:50`; `src/Mp4Enterprise.Engine/Details/TrackPage.cs:207`; `src/Mp4Enterprise.Engine/Details/FindingPage.cs:23`; `src/Mp4Enterprise.Engine/MediaInspection.cs:245-246` | 07 (R6) |
| G-P2 | After 10 findings per rule and track the sink writes one summary with the rule's title only; whatever the later messages said is gone | `src/Mp4Enterprise.Engine/Assessment/FindingSink.cs:151`, `:252-266` | 01 (M11) |
| G-H9 | A VUI that ends early leaves "absent" or 0 in every later field; the HRD fact, the fingerprint items and the picture timing SEI parser use them | `src/Mp4Enterprise.Engine/Codecs/Avc/AvcSps.cs:307-391`; `src/Mp4Enterprise.Engine/Codecs/Avc/AvcFacts.cs:461-465`; `src/Mp4Enterprise.Engine/Codecs/Avc/AvcFingerprint.cs:40-45`; `src/Mp4Enterprise.Engine/Codecs/Avc/AvcSei.cs:164-176` | 02 (R3) |
| G-A8 | With an error protection configuration of 2 or 3 the AudioSpecificConfig parser stops before the sync extension, so a null `SbrPresent` means "not looked for" | `src/Mp4Enterprise.Engine/Codecs/Aac/AudioSpecificConfig.cs:192` | 04 (R1, R2) |
| G-T1 | The metadata value parser returns a display string (quoted, cut at the first NUL, with a length note), not the text of the file | `src/Mp4Enterprise.Engine/Formats/IsoBmff/Boxes/MetadataBoxes.cs:74-103` | 06 (R4) |

Not changed in S10 and listed so it is not lost: the existing producer clues (brands, handler
names, layout) are kept without a state reservation. They hold strings the movie model already
keeps in memory, or short texts built from them.

Read in full: the files under `src/Mp4Enterprise.Engine/Codecs/Avc` and `Codecs/Aac` named in this
document (except those listed below), `Codecs/CodecContracts.cs`, `Features/OpenMedia/ColorChecks.cs`,
`ColorRules.cs`, `ProducerClues.cs`, the stage sequence of `OpenMediaPipeline.cs`,
`Formats/IsoBmff/Boxes/BoxDescriberRules.cs`, `BoxDescribers.cs`, `MetadataBoxes.cs`,
`VisualBoxes.cs`, `HdrBoxes.cs`, `Contracts/InspectionModels.cs`, `Details/SampleEntryFields.cs`,
`tests/Fixtures/fixtures-provenance.txt`, and the test files cited with line numbers.

Only searched or read in part (statements about them say "by search" or cite the lines read):
`AvcPps.cs`, `AvcSlice.cs`, `AvcObservations.cs`, `AvcNames.cs`, `AvcCatalog.cs`, the `AvcHelp*.cs`
files, `Details/SamplePages.cs`, `Details/DetailsHelp.cs`, `Details/TrackPage.cs`,
`Details/FilePage.cs`, `MediaInspection.cs`, `Contracts/Protocol.cs`, the WinForms and Worker
projects, `tools/New-Fixtures.ps1`, `tools/Mp4FixtureTool`, `tests/Shared/Mp4Mutations.cs`.

"No test asserts X" statements come from a text search of `tests/` for the reason code, rule id or
member name; a test that reaches the same behaviour through another name would not have been
found.

Not in S10 (listed so they are not lost): `pasp` versus VUI sample aspect ratio; parsing AAC
frames for implicit SBR/PS; the encoder string FFmpeg puts in the first AAC fill element
(`AacAnalyzerFixtureTests.cs:250-259` shows it exists); HDR10+ and other ITU-T T.35 payloads
(`AvcSei.cs:178-193` recognises only ATSC captions); the analyzer being chosen by the first sample
entry only (`src/Mp4Enterprise.Engine/Features/OpenMedia/OpenMediaPipeline.cs:139`, from the
earlier full read of that file).
