# Task 04 - AAC: say when SBR/PS use is not stated instead of guessing

| | |
| --- | --- |
| Tier | **bounded** (Opus 5.5): two predicates, one coverage entry, three wordings; no frame parsing |
| Depends on | task 03 (same files). Q2 and Q3 were decided on 2026-12-08 |
| Blocks | nothing |
| Runs in parallel with | 01, 02, 05, 06, 08 |

Decided on 2026-12-08: Q2 = "report, do not parse audio frames in S10",
Q3 = "the new coverage entry does not degrade the result".

## Goal

An AudioSpecificConfig may leave open whether spectral band replication (SBR) or parametric stereo
(PS) is used ("implicit signalling"). The answer is then only inside the audio frames, which this
product does not parse. Today the analyzer reports complete coverage for such a track, shows the
declared rate and channel count without a caveat, and one finding message asserts the cause. After
this task the tool states that the extension is not stated and was not inspected.

## Ground rules for this repository

- Sources are CRLF and ASCII only. No `sed -i`. Warnings are errors.
- Build `dotnet build Mp4Enterprise.slnx -c Debug`; test
  `dotnet test Mp4Enterprise.slnx -c Debug --no-build --filter "Category!=Desktop"`.
- Do not infer SBR or PS from the sample entry's rate or channel count, in either direction.
- Each rule needs a test that fails without the change and passes with it.
- Do not commit or switch branches; touch only the files listed.

## What is there now

- `src/Mp4Enterprise.Engine/Codecs/Aac/AudioSpecificConfig.cs`: `SbrPresent` and `PsPresent` are
  `bool?` (`:50-51`); null means the configuration does not say. `SignallingText` (`:92-102`).
- `src/Mp4Enterprise.Engine/Codecs/Aac/AacAnalyzer.cs` `BuildCoverage` (`:278-322` before task 03).
- `src/Mp4Enterprise.Engine/Codecs/Aac/AacFacts.cs` `AddConfiguration`: facts `Sampling rate`,
  `Channels`, `Encoder delay`.
- `src/Mp4Enterprise.Engine/Codecs/Aac/AacConsistency.cs` `CompareEntry` (`:22-51`): returns an
  Info verdict whose text ends `(the usual result of implicit HE-AAC signalling)` (`:49`).
- The committed AAC fixtures carry an explicit "no SBR" sync extension (AudioSpecificConfig
  `12 08 56 E5 00`, `tests/Mp4Enterprise.Engine.Tests/AacAnalyzerFixtureTests.cs:137`).

## Rules

### R1. When the extension is "not stated"

For an analysed entry with a parsed AudioSpecificConfig (status Ok, not the derived config of task
03, base object type with a raw data block):

`ExtensionNotRead = EpConfig >= 2 && Signalling != Hierarchical`

`ExtensionNotStated = !ExtensionNotRead && (SbrPresent == null || (SbrPresent == true && PsPresent == null && ChannelCount == 1))`

The first predicate keeps one case apart. With an error protection configuration of 2 or 3 the
parser returns before it looks for a backward-compatible extension
(`src/Mp4Enterprise.Engine/Codecs/Aac/AudioSpecificConfig.cs:192`; `EpConfig`, `:59`), so a null
`SbrPresent` then means "not looked for", and saying "the configuration does not state it" would
be a guess.

Nothing else enters the predicate: not the sample entry, not the timescale, not frame sizes.

### R2. Coverage

When at least one entry has `ExtensionNotStated` and the track has samples, add one entry:

| Field | Value |
| --- | --- |
| Stage | `bitstream` |
| Scope | **`aac-extension`** (not `aac-samples`) |
| State | `Skipped` |
| Reason | **`implicit-extension-not-inspected`** |
| Degrades | `false` |
| Detail | `The AudioSpecificConfig of {n} sample entr{y/ies} does not state whether SBR or PS is used, and audio frames are not parsed: the decoded sampling rate and channel count may differ from the declared ones.` |

The entry is independent of the `aac-samples` entries: a track can be `Complete` for
`aac-samples` and carry this entry. `Complete` for `aac-samples` is decided as before (the new
entry must not suppress it; today `Complete` is added when the list is empty,
`AacAnalyzer.cs:321`). The entry is emitted in every bitstream mode, including Off: it describes
the configuration, not the scan.

When an entry has `ExtensionNotRead`, the same entry is emitted (same stage, scope, state and
`Degrades`) with reason **`extension-signalling-not-read`** and the Detail
`The AudioSpecificConfig of {n} sample entr{y/ies} has an error protection configuration this tool does not read past, so whether SBR or PS is signalled was not looked for, and audio frames are not parsed: the decoded sampling rate and channel count may differ from the declared ones.`
A track with entries of both kinds still has one entry: its reason is
`implicit-extension-not-inspected` and its Detail holds both sentences, joined by a space.

### R3. Facts

For the primary entry when `ExtensionNotStated`:

- `Sampling rate`: Meaning becomes (appended with `; ` to an existing meaning)
  `declared by the AudioSpecificConfig; the decoded output is not stated (SBR may double the rate)`.
- `Channels`, only when the declared channel count is 1: appended
  `declared by the AudioSpecificConfig; the decoded output is not stated (PS may turn mono into stereo)`.
- `Encoder delay`: appended `; counted at the declared sampling rate`.

For the primary entry when `ExtensionNotRead` the same three facts are changed, with these texts
for the first two:
`declared by the AudioSpecificConfig; whether SBR is signalled was not read (SBR may double the rate)`
and, for a declared channel count of 1,
`declared by the AudioSpecificConfig; whether PS is signalled was not read (PS may turn mono into stereo)`.

Values are unchanged: they are the declared ones.

### R4. Finding text

In `AacConsistency.CompareEntry`, the Info verdict's parenthesis becomes
`(consistent with implicit SBR or PS signalling, which this tool does not verify)`. Severity and
the conditions for the verdict do not change.

## Files

May change:

- `src/Mp4Enterprise.Engine/Codecs/Aac/AacAnalyzer.cs`
- `src/Mp4Enterprise.Engine/Codecs/Aac/AacFacts.cs`
- `src/Mp4Enterprise.Engine/Codecs/Aac/AacConsistency.cs` (the one string)
- `src/Mp4Enterprise.Engine/Codecs/Aac/AacEpoch.cs` (only to expose the predicate)
- new `tests/Mp4Enterprise.Engine.Tests/AacExtensionTests.cs`
- `tests/Mp4Enterprise.Engine.Tests/AacKitTests.cs` (test support only)
- existing tests that assert the old parenthesis or assert a single coverage entry for a track
  that now has two (list each in the report)

Must not change: `AudioSpecificConfig.cs`, `AacRules.cs`, `AacTrackAnalysis.cs`,
`Details/FilePage.cs` (the wording of non-degrading entries on the page is task 07), everything
outside `Codecs/Aac` and the tests named.

## Test cases

| # | AudioSpecificConfig of the only entry | Expected |
| --- | --- | --- |
| 1 | AAC-LC 24 kHz mono, no sync extension (bytes from `AacKit.LcAsc(rateIndex: 6, channelConfig: 1)`) | `aac-extension` entry: `Skipped`, `implicit-extension-not-inspected`, `Degrades == false`, Detail contains `1 sample entry does not state`; `aac-samples` still `Complete`; `Sampling rate` Meaning contains `the decoded output is not stated (SBR may double the rate)`; `Channels` Meaning contains `PS may turn mono into stereo` |
| 2 | AAC-LC 44.1 kHz stereo, no sync extension | entry present; `Channels` Meaning has no PS sentence |
| 3 | AAC-LC with sync extension 0x2B7, `sbrPresentFlag` 0 (`12 08 56 E5 00`) | no `aac-extension` entry |
| 4 | explicit hierarchical SBR (object type 5), stereo core | no entry |
| 5 | explicit hierarchical SBR (object type 5), **mono** core, no PS signalling | entry present |
| 6 | explicit hierarchical PS (object type 29) | no entry |
| 7 | backward-compatible SBR with PS extension 0x548 present | no entry |
| 8 | object type 39 (unsupported) | no `aac-extension` entry (the existing `unsupported-profile` covers it) |
| 9 | MPEG-2 AAC entry without AudioSpecificConfig (task 03 R1) | no `aac-extension` entry |
| 10 | case 1 with the entry saying 48 kHz stereo | `aac.entry-mismatch` (Info) whose message contains `consistent with implicit SBR or PS signalling, which this tool does not verify` and not `usual result` |
| 11 | case 1 in mode Off | both `payload-scan-off` and the `aac-extension` entry |
| 12 | the five committed AAC fixtures | no `aac-extension` entry; coverage unchanged |
| 13 | a pipeline run (`OpenMediaPipeline.Run`) on a synthetic file with the config of case 1 and nothing else wrong | `State` is `Completed` (the entry does not degrade) |
| 14 | ER AAC-LC (object type 17), 24 kHz mono, `epConfig` 2 | `aac-extension` entry with reason `extension-signalling-not-read`, Skipped, not degrading; Detail contains `does not read past` and not `does not state`; `Sampling rate` Meaning contains `whether SBR is signalled was not read`. If the parser gives this configuration a status other than Ok, the entry for that status is what covers it: assert that instead and say so in the report |
| 15 | the same with `epConfig` 0 and no sync extension (the pair to case 14) | reason `implicit-extension-not-inspected`; Detail contains `does not state` |

Regression pairs: 1, 2, 5, 10, 11, 13, 14, 15 fail before the change. 3, 4, 6-9, 12 pin the predicate's
negative side and must pass after; they need the entry to exist somewhere to mean anything, so
keep them in the same test class as the positive cases.

## Done

- The non-desktop suite passes.
- The string `usual result of implicit` no longer occurs under `src`.
- The report lists changed expectations in existing tests and anything seen outside the file list.
