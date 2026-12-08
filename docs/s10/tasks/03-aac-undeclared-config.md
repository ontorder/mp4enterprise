# Task 03 - AAC: no invented configuration, honest coverage reasons, analyzer-level tests

| | |
| --- | --- |
| Tier | **bounded** (Opus 5.5): four small rule changes in one analyzer, each with its reason code and wording given, plus characterization tests |
| Depends on | nothing. Q11 was decided on 2026-12-08: the frame length is not declared |
| Blocks | task 04 (same files) |
| Runs in parallel with | 01, 02, 06, 08 |

## Goal

The AAC analyzer currently (a) invents a frame length, sampling rate and channel count when an
MPEG-2 AAC entry has no AudioSpecificConfig, (b) borrows the channel count from the sample entry
when the configuration gives none, (c) reports sample entries beyond its own limit as "another
codec", and (d) counts frames it could not read as examined. Almost none of its coverage reasons
and entry-level rules have a test at analyzer level. This task removes the four defects and adds
the tests.

## Ground rules for this repository

- Sources are CRLF and ASCII only. No `sed -i`. Warnings are errors.
- Build `dotnet build Mp4Enterprise.slnx -c Debug`; test
  `dotnet test Mp4Enterprise.slnx -c Debug --no-build --filter "Category!=Desktop"`.
- Never show or use a value the file does not declare: no fallback to another layer's field, no
  assumed constant.
- A limit of the tool and a property of the file never share a reason code.
- Each rule needs a test that fails without the change and passes with it.
- Do not commit or switch branches; touch only the files listed.

## What is there now

- `src/Mp4Enterprise.Engine/Codecs/Aac/AacEpoch.cs`
  - `FromObjectType` (`:140-156`) builds a config with `FrameLength = 1024` and rate and channels
    copied from the sample entry; the epoch is flagged `ConfigFromObjectType` (`:107-108`).
  - `Judge` (`:158-175`): entry and timescale comparisons are skipped for a derived config
    (`:160`), but the frame size limit (`:169-171`) and the expected duration (`:172-173`) are
    still set. Line `:169` falls back to `entry.ChannelCount`.
- `src/Mp4Enterprise.Engine/Codecs/Aac/AacAnalyzer.cs`
  - `BuildEpochs` (`:88-103`) skips mp4a entries after `MaxEpochs` (32, `:18`); their samples are
    counted in `unmapped` (`:133-136`) and reported as `other-sample-entry` (`:295-296`).
  - `PeekPass` (`:223-271`) counts a frame as `Incomplete` when its first bytes could not be read
    or its size is 0 (`:253-265`); `BuildCoverage` (`:278-322`) adds `Incomplete` to the examined
    count (`:310-312`) and never mentions it.
- `src/Mp4Enterprise.Engine/Codecs/Aac/AacFacts.cs` `AddConfiguration` (`:63-100`): only the
  `Profile` fact says the config was derived (`:69`).
- Test support in `tests/Mp4Enterprise.Engine.Tests/AacKitTests.cs`: `AacKit.EsdsPayload(objectType,
  asc, bufferSize, maxBitrate, averageBitrate, ...)`, `AacKit.LcAsc(rateIndex, channelConfig,
  audioObjectType)`, `AacKit.PackBits`, `AacKit.Entry(esdsPayload, channels, rate, description,
  inWave, offset, type)`, `AacKit.Track(entries, count, size, duration, timeScale)`,
  `AacKit.Analyze(track, source, mode, ...)`, `AacKit.ZeroSource(length)`,
  `AacRunResult.CoverageOf` / `HasCoverage`.

## Rules

### R1. MPEG-2 AAC entry without AudioSpecificConfig

When the esds names object type indication 0x66, 0x67 or 0x68 and has no usable
DecoderSpecificInfo, only the profile is declared.

- The derived config has the object type from the indication (as today) and **nothing else**:
  `SamplingFrequencyIndex = -1`, `SamplingFrequency = 0`, `ChannelConfiguration = -1`,
  `ChannelCount = 0`, `FrameLength = 0`.
- `Judge` sets no frame size limit and no expected duration for it. Consequently
  `aac.sample-too-large` and `aac.frame-duration-unexpected` are not evaluated for its samples.
  `aac.sample-empty`, `aac.buffer-size-exceeded` and `aac.bitrate-mismatch` are unaffected (they
  use sizes, durations and esds fields only).
- `AacEpoch.Description` is `{ShortName} (rate and channels not declared)`.
- Facts (`AacFacts.AddConfiguration`, when `epoch.ConfigFromObjectType`), in this order:

| Name | Value | Meaning |
| --- | --- | --- |
| `Profile` | as today | as today |
| `Sampling rate` | `not declared` | `The esds holds no AudioSpecificConfig. The sample entry says {rate}.` (`{rate}` through `AacTables.RateText`); when `EntryFieldsArePlaceholders`: `The esds holds no AudioSpecificConfig, and the sample entry holds placeholder values.` |
| `Channels` | `not declared` | `The esds holds no AudioSpecificConfig. The sample entry says {n} channel(s).`; same placeholder variant |
| `Frame length` | `not declared` | `The esds holds no AudioSpecificConfig; frame duration and frame size were not checked.` |
| `Media timescale` | the timescale | `the esds declares no sampling rate to compare it with` |
| `Encoder delay` (only when the first edit has a media time above 0) | `{ms} ms` | as today |

  No `SBR / PS signalling` fact is emitted for a derived config.
- Coverage: `Partial`, reason **`no-audio-specific-config`**, Detail
  `{n} of {count} samples use an MPEG-2 AAC sample entry whose esds holds no AudioSpecificConfig; frame duration and frame size were not checked, and the sample entry and the media timescale were not compared with a configuration.`
  (`{n}` = samples of such entries, formatted like the other counts). The second half names the
  two comparisons `Judge` already skips for a derived config (`AacEpoch.cs:160`) and that no
  coverage entry mentions today.

### R2. Channel count

The frame size limit is `ChannelCount * AacRules.MaxFrameBytesPerChannel` with the channel count of
the AudioSpecificConfig only. Remove the fallback to `entry.ChannelCount`. A parsed configuration
with status Ok can have `ChannelCount == 0` when its channel configuration is 0 and the program
config element lists no channel elements (`AudioSpecificConfig.cs:219`, `:275-276`). When an
analysed, peekable entry with a parsed AudioSpecificConfig (not R1) has `ChannelCount == 0`: no
limit, and
coverage `Partial`, reason **`channel-count-undeclared`**, Detail
`{n} of {count} samples use a sample entry whose AudioSpecificConfig gives no channel count; frame sizes were not checked, and the channel count of the sample entry was not compared.`
(The channel comparison is skipped today when the configured count is 0,
`src/Mp4Enterprise.Engine/Codecs/Aac/AacConsistency.cs:29`; do not change that file, only say it
here.)

### R3. Entry limit

Samples whose description index names an mp4a entry that was skipped only because 32 entries were
already taken are counted apart from `unmapped` and reported with reason **`entry-limit`** (same
state as the neighbouring unanalysed groups: `Partial` when at least one entry was analysed, else
`Skipped`), Detail
`{n} of {count} samples use an mp4a sample entry beyond the first 32; those entries were not analysed.`
`other-sample-entry` keeps its text and now only covers entries that are not mp4a and description
indexes without an entry.

### R4. Frames that could not be read

Split `Incomplete` in `PeekPass`:

- a frame of size 0 is not a read problem (it already raises `aac.sample-empty`); it is neither
  examined nor unreadable;
- a frame whose first bytes lie beyond the end of the source (`offset < 0` or
  `offset + wanted > source.Length`) counts as `beyondEnd`;
- any other short read: if the budget says stop, stop at once with the budget's reason (do not
  wait for the next check interval); otherwise count it as `unreadable`.

Coverage when `beyondEnd + unreadable > 0`: `Partial`, reason **`samples-unreadable`**, Detail
`{beyondEnd} frame(s) lie beyond the end of the file, wholly or in part` and/or
`{unreadable} frame(s) could not be read`, joined with `; ` and ended with a full stop. The
head stored for such frames stays `Incomplete` as today. The existing `byte-budget` arithmetic
(`AacAnalyzer.cs:310-312`) must keep treating visited frames as visited.

### R5. Order of coverage entries

Keep the existing order and insert: `entry-limit` right after `other-sample-entry`;
`no-audio-specific-config` and `channel-count-undeclared` next; `samples-unreadable` after the
`byte-budget` / stop entry and before `unsupported-profile`. `Complete` is still emitted only when
no other entry was added.

## Files

May change:

- `src/Mp4Enterprise.Engine/Codecs/Aac/AacEpoch.cs`
- `src/Mp4Enterprise.Engine/Codecs/Aac/AacAnalyzer.cs`
- `src/Mp4Enterprise.Engine/Codecs/Aac/AacFacts.cs`
- `tests/Mp4Enterprise.Engine.Tests/AacKitTests.cs` (test support only)
- new `tests/Mp4Enterprise.Engine.Tests/AacAnalyzerRuleTests.cs`
- existing tests whose expectation changes because of R1-R4 (list each in the report)

Must not change: `AacTrackAnalysis.cs`, `AudioSpecificConfig.cs`, `AacConsistency.cs`,
`AacRules.cs` (no rule is added or reworded here), `Codecs/CodecContracts.cs`, `Codecs/Avc/*`,
`Features/*`, `Details/*`, the Contracts project, `README.md`, `docs/`.

## Test cases

Synthetic tracks from `AacKit`; the source can be `AacKit.ZeroSource` unless stated.

### New behaviour (fail before, pass after)

| # | Input | Expected |
| --- | --- | --- |
| 1 | esds object type 0x67, no DecoderSpecificInfo; entry says 2 channels, 44100 Hz; 10 samples of 100 bytes, durations 1024 except sample 3 with 900 | no `aac.frame-duration-unexpected`; coverage has `no-audio-specific-config` (`Partial`) with `10 of 10 samples` and a Detail that ends `and the sample entry and the media timescale were not compared with a configuration.`; no `aac.entry-mismatch` and no `aac.timescale-mismatch`; facts `Sampling rate`, `Channels`, `Frame length` are `not declared`; `Sampling rate` Meaning contains `The sample entry says 44.1 kHz` |
| 2 | as 1, one sample of 20,000 bytes | no `aac.sample-too-large` |
| 3 | as 1, `bufferSizeDB` 50 | `aac.buffer-size-exceeded` still raised |
| 4 | AAC-LC AudioSpecificConfig with channel configuration 0 and a complete program config element whose element counts are all 0 (status Ok, `ChannelCount == 0`); entry says 2 channels; one sample of 20,000 bytes | no `aac.sample-too-large`; no channel part in any `aac.entry-mismatch`; coverage `channel-count-undeclared` whose Detail ends `and the channel count of the sample entry was not compared.` |
| 5 | 33 mp4a entries, each with a valid LC esds, one sample per entry | coverage `entry-limit` with `1 of 33 samples`; no `other-sample-entry` |
| 6 | one mp4a entry and one entry of type `ac-3`, samples in both | `other-sample-entry` with its existing text; no `entry-limit` |
| 7 | valid LC entry, 4 samples, source shorter than the offset of the last sample; mode Light | coverage `samples-unreadable`, Detail `1 frame(s) lie beyond the end of the file, wholly or in part.`; not `Complete` |
| 8 | valid LC entry, one sample of size 0 among normal ones, readable source | `aac.sample-empty`; coverage `Complete` (a zero-size frame is not unreadable) |

### Existing behaviour without a test today (must pass before and after)

| # | Input | Expected |
| --- | --- | --- |
| 9 | mp4a entry without esds | `aac.esds-missing`; coverage `Skipped` / `no-decoder-config` |
| 10 | esds object type 0x40 without DecoderSpecificInfo | `aac.esds-missing`; `no-decoder-config` |
| 11 | esds object type 0x6B (MPEG-1 audio) | `aac.object-type-mp3`; `Skipped` / `unsupported-codec` |
| 12 | esds object type 0x20 (not audio) | no AAC finding; `unsupported-codec` |
| 13 | AudioSpecificConfig with sampling frequency index 13 | `aac.asc-invalid`; `invalid-decoder-config` |
| 14 | AudioSpecificConfig of object type 39 (ER AAC ELD) | `aac.asc-unsupported` (Info); coverage `Partial` / `unsupported-profile` in Light mode |
| 15 | AudioSpecificConfig of object type 22 (ER BSAC) | `aac.asc-unsupported`; `unsupported-profile` |
| 16 | LC 44100 Hz mono config, entry says 48000 Hz | `aac.entry-mismatch` |
| 17 | LC 24000 Hz mono config, no sync extension, entry says 48000 Hz stereo | `aac.entry-mismatch` with severity Info |
| 18 | LC 44100 config, media timescale 1000 | `aac.timescale-mismatch` |
| 19 | two entries, one valid LC and one without esds, samples in both | `Partial` / `no-decoder-config` with the count of the second entry |
| 20 | valid track, mode Off | `Skipped` / `payload-scan-off`, not degrading (exists; keep) |
| 21 | index whose `DeclaredCount` exceeds `Count` | `Partial` / `sample-table-truncated` |
| 22 | the five committed AAC fixtures | coverage `Complete`, unchanged |

If a case of the second table fails before your change, do not adapt the expectation: report it.

## Done

- The non-desktop suite passes.
- `grep -n "FrameLength = 1024" src/Mp4Enterprise.Engine/Codecs/Aac/AacEpoch.cs` finds nothing;
  `entry.ChannelCount` is no longer used to compute a limit.
- The report lists changed expectations in existing tests and anything seen outside the file list.
