#requires -Version 7.0
<#
.SYNOPSIS
  Regenerates every committed MP4 test fixture with its ffprobe oracles, the fixture manifest and the provenance file.

.DESCRIPTION
  Developer-only helper. It needs an FFmpeg build (ffmpeg.exe + ffprobe.exe) that is NOT part of this repository or its package, and the
  .NET SDK: tools\Mp4FixtureTool is built once for the jobs FFmpeg cannot do (byte surgery on a real file, and builder-made files that
  wrap real x264 / AAC access units; it also verifies the HDR10 fixture byte by byte). All media is machine generated (lavfi testsrc2 /
  sine and a two-cue SRT), so the outputs carry no third-party content rights. Fixture bytes depend on the exact FFmpeg/x264 build; the
  builds used are recorded in fixtures-provenance.txt and fixtures-manifest.json, which this script writes next to the fixtures.

  Output per fixture: <stem>.packets.csv, <stem>.frames.csv, <stem>.streams.json (ffprobe's view, a development-time cross-check) and
  <stem>.raw.packets.csv (the packets read with -ignore_editlist 1: every sample of the sample tables, without edit-list shifts or trimming). Tests compare
  against the committed copies and never need ffprobe at runtime.

  The script is strict on purpose. ffmpeg runs at -loglevel warning and a job fails on a non-zero exit code, on "Error parsing option" (the
  libx264 wrapper only WARNS about an unknown -x264-params key and still exits 0: that is how the first HDR fixture silently lost its
  mastering display metadata) and on any stderr line that is not on that job's allow-list. Every oracle is read at -v warning (the CMAF
  init segment at -v error: it holds no samples, so FFmpeg reports an unspecified pixel format) and must be silent too, and every real-content
  fixture must decode with ffmpeg -v error. Nothing in -Output changes unless every job, oracle and post-condition succeeded.

  Fixture families: legacy FFmpeg encodes (arguments kept verbatim so their bytes do not change), the HDR10 fixture (two x264 passes, see
  below), further FFmpeg encodes and muxer variants, an HLS-fMP4 (CMAF) init segment with two media segments, and Mp4FixtureTool outputs.

  HDR10: FFmpeg's libx264 wrapper cannot attach mastering display metadata to the encoder directly, so pass 1 encodes with x264's own
  -x264-params (colorprim/transfer/colormatrix, mastering-display, cll) into a raw H.264 stream; pass 2 decodes that stream (the H.264
  decoder exports SEI 137/144 as frame side data) and encodes again, which makes libx264 re-emit both SEIs and the mov muxer write colr,
  mdcv and clli. The result is a real x264 bitstream with synthetic mastering metadata, a second-generation encode.

.PARAMETER FfmpegBin
  Folder containing ffmpeg.exe and ffprobe.exe.

.PARAMETER Output
  Destination folder (created if missing). The default is the committed tests\Fixtures folder.

.PARAMETER Work
  Scratch folder for intermediates and the tool build. It is created fresh and removed after a successful run; it is kept after a failure.

.PARAMETER KeepWork
  Keeps the scratch folder after a successful run as well.
#>
[CmdletBinding()]
param(
    [string] $FfmpegBin = (Join-Path $PSScriptRoot '..\artifacts\tools\ffmpeg\bin'),
    [string] $Output = (Join-Path $PSScriptRoot '..\tests\Fixtures'),
    [string] $Work = (Join-Path $PSScriptRoot '..\artifacts\fixture-work'),
    [switch] $KeepWork
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ffmpeg = Join-Path $FfmpegBin 'ffmpeg.exe'
$ffprobe = Join-Path $FfmpegBin 'ffprobe.exe'
if (-not (Test-Path $ffmpeg) -or -not (Test-Path $ffprobe)) { throw "ffmpeg/ffprobe not found in $FfmpegBin" }
$ffmpeg = (Resolve-Path $ffmpeg).Path
$ffprobe = (Resolve-Path $ffprobe).Path
$dotnet = (Get-Command dotnet -ErrorAction Stop).Source
$toolProject = (Resolve-Path (Join-Path $PSScriptRoot 'Mp4FixtureTool\Mp4FixtureTool.csproj')).Path
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$Work = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Work)

$workTrimmed = $Work.TrimEnd('\')
if ($workTrimmed -eq [IO.Path]::GetPathRoot($Work).TrimEnd('\') -or $workTrimmed -eq $Output.TrimEnd('\') -or $Output.StartsWith($workTrimmed + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to use '$Work' as the scratch folder."
}
if (Test-Path $Work) {
    if (-not (Test-Path (Join-Path $Work '.fixture-work')) -and @(Get-ChildItem $Work -Force).Count -gt 0) {
        throw "'$Work' exists, is not empty and was not created by this script."
    }
    Remove-Item $Work -Recurse -Force
}
$null = New-Item -ItemType Directory -Force $Work
[IO.File]::WriteAllText((Join-Path $Work '.fixture-work'), 'scratch folder of tools\New-Fixtures.ps1; safe to delete')

# ---------------------------------------------------------------------------------------------------------------------------------
# Process runner: every external call goes through Invoke-Tool, which is what makes the script strict.
# ---------------------------------------------------------------------------------------------------------------------------------
$script:Log = [System.Collections.Generic.List[string]]::new()

function Format-Command([string] $Label, [string[]] $Arguments) {
    $parts = foreach ($a in $Arguments) { if ($a -match '^[\w.:=+,/\\%@-]+$') { $a } else { '"' + $a + '"' } }
    "$Label $($parts -join ' ')"
}

function Invoke-Tool {
    param(
        [Parameter(Mandatory)] [string] $Exe,
        [Parameter(Mandatory)] [string] $Label,
        [Parameter(Mandatory)] [string[]] $Arguments,
        [string] $Record = '',
        [string[]] $AllowStderr = @(),
        [switch] $NoLog
    )

    if (-not $Record) { $Record = Format-Command $Label $Arguments }
    # An empty pattern would match every stderr line and silently disable the check.
    if (@($AllowStderr | Where-Object { [string]::IsNullOrEmpty($_) }).Count -gt 0) { throw "Empty AllowStderr pattern for: $Record" }
    $psi = [System.Diagnostics.ProcessStartInfo]::new($Exe)
    $psi.WorkingDirectory = $Work
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $psi.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
    foreach ($argument in $Arguments) { $psi.ArgumentList.Add($argument) }
    $process = [System.Diagnostics.Process]::Start($psi)
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    $stdout = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult()
    $exitCode = $process.ExitCode
    $process.Dispose()

    $problems = [System.Collections.Generic.List[string]]::new()
    if ($exitCode -ne 0) { $problems.Add("exit code $exitCode") }
    foreach ($line in ($stderr -split '\r?\n')) {
        if ($line.Trim() -eq '') { continue }
        # Never allow-listable: an unknown option is reported as a warning only, and the file is then silently wrong.
        if ($line -match 'Error parsing option|Unrecognized option|Unknown option') { $problems.Add("fatal option error: $line") }
        elseif (-not ($AllowStderr | Where-Object { $line -match $_ })) { $problems.Add("unexpected stderr: $line") }
    }
    if ($problems.Count -gt 0) { throw "Command failed: $Record`n  $($problems -join "`n  ")" }
    if (-not $NoLog) { $script:Log.Add($Record) }
    [pscustomobject]@{ Stdout = $stdout; Stderr = $stderr }
}

# The bitexact flags of the original script sit BEFORE the first -i, so they configure the lavfi input and are no-ops for the output
# (the Lavf version string is still written). They are kept verbatim for the legacy jobs so that those bytes do not change; the warning
# FFmpeg 9 prints for them is allow-listed for those jobs only. New jobs do not use them.
$commonArgs = @('-hide_banner', '-loglevel', 'warning', '-nostats', '-nostdin', '-y', '-threads', '1')
$legacyArgs = $commonArgs + @('-fflags', '+bitexact', '-flags:v', '+bitexact', '-flags:a', '+bitexact')
$legacyNoise = @('Codec AVOption flags:[av] \(\) has not been used for any stream')
$swscaleNoise = @('No accelerated colorspace conversion found from yuv420p to bgr48le')

function Invoke-Ffmpeg {
    param([Parameter(Mandatory)] [string[]] $Arguments, [string[]] $AllowStderr = @(), [switch] $Legacy)
    $prefix = if ($Legacy) { $legacyArgs } else { $commonArgs }
    $null = Invoke-Tool -Exe $ffmpeg -Label 'ffmpeg' -Arguments ($prefix + $Arguments) -AllowStderr $AllowStderr
    Write-Host "    ffmpeg -> $($Arguments[-1])"
}

$toolArtifacts = Join-Path $Work 'tool'
$toolDll = Join-Path $toolArtifacts 'bin\Mp4FixtureTool\release\Mp4FixtureTool.dll'

function Invoke-FixtureTool([string[]] $Arguments) {
    $r = Invoke-Tool -Exe $dotnet -Label 'Mp4FixtureTool' -Arguments (@($toolDll) + $Arguments) -Record (Format-Command 'Mp4FixtureTool' $Arguments)
    foreach ($line in ($r.Stdout -split '\r?\n')) { if ($line.Trim()) { Write-Host "    tool: $line" } }
}

# ---------------------------------------------------------------------------------------------------------------------------------
# Catalog: what each fixture is. Origin: real-encoder | real-encoder+surgery | builder-real-samples. Container: classic | fragmented |
# init | segment (structural kind, checked by the tests). "Synthetic" says what in the file is NOT produced by a real encoder/muxer.
# ---------------------------------------------------------------------------------------------------------------------------------
function New-Entry {
    param([string] $Container, [string] $Origin, [string] $Role, [string] $Synthetic = 'none', [string] $Init = '', [bool] $Decodes = $true)
    [ordered]@{ Container = $Container; Origin = $Origin; Role = $Role; Synthetic = $Synthetic; Init = $Init; Decodes = $Decodes; Commands = @() }
}

$catalog = [ordered]@{
    'avc_aac_bframes.mp4'        = New-Entry 'classic' 'real-encoder' 'High profile with 2 B-frames plus mono AAC-LC; moov after mdat (FFmpeg default layout)'
    'avc_aac_faststart.mp4'      = New-Entry 'classic' 'real-encoder' 'Same content as avc_aac_bframes.mp4 with moov before mdat (-movflags +faststart)'
    'avc_baseline_poc2.mp4'      = New-Entry 'classic' 'real-encoder' 'Baseline profile, no B-frames, video only'
    'avc_pyramid_multislice.mp4' = New-Entry 'classic' 'real-encoder' 'High profile, B-pyramid with 4 reference frames and 3 slices per picture, video only'
    'avc_open_gop.mp4'           = New-Entry 'classic' 'real-encoder' 'High profile, open GOP (keyint 12) with B-frames, video only'
    'avc_cavlc_main.mp4'         = New-Entry 'classic' 'real-encoder' 'Main profile with CAVLC (-coder 0) and B-frames, video only'
    'avc_interlaced_mbaff.mp4'   = New-Entry 'classic' 'real-encoder' 'High profile with interlaced coding flags (ilme+ildct, top field first), video only'
    'avc_10bit_hdr10.mp4'        = New-Entry 'classic' 'real-encoder' 'High 10 (yuv420p10le) with complete HDR10 signalling: VUI bt2020/PQ limited range, SEI 137 and 144 in the first access unit, container colr (nclx) + mdcv + clli' 'Mastering display and content light values are chosen, not measured; the bitstream is a second-generation x264 encode (x264 -> H.264 decoder side data -> x264)'
    'avc_fragmented.mp4'         = New-Entry 'fragmented' 'real-encoder' 'Fragmented MP4 (empty_moov + frag_keyframe + default_base_moof), video and audio'
    'avc_aac_quicktime.mov'      = New-Entry 'classic' 'real-encoder' 'QuickTime flavour from the mov muxer (qt brand, QuickTime sound description), video and audio'
    'avc_vfr_gaps.mp4'           = New-Entry 'classic' 'real-encoder' 'Variable frame rate with timestamp gaps (select filter, -fps_mode vfr), video only'
    'aac_only.m4a'               = New-Entry 'classic' 'real-encoder' 'Audio-only mono AAC-LC'
    'avc_negative_cts.mp4'       = New-Entry 'classic' 'real-encoder' 'B-frames with -movflags +negative_cts_offsets: ctts version 1 with negative composition offsets; no cslg (FFmpeg never writes one)'
    'avc_aac_noeditlist.mp4'     = New-Entry 'classic' 'real-encoder' '-use_editlist 0: no edts box; the first audio sample is stretched to cover the encoder delay and the video ctts starts at the B-frame delay'
    'avc_aac_cut_copy.mp4'       = New-Entry 'classic' 'real-encoder' 'Stream copy of 2.4 s taken from 1.3 s of a 4 s encode: video starts on the preceding key frame and edit lists with media_time > 0 hide the preroll'
    'avc_aac_cmaf_init.mp4'      = New-Entry 'init' 'real-encoder' 'CMAF / HLS-fMP4 initialization segment (ftyp iso5 + moov with mvex, empty sample tables), video and audio' -Decodes $false
    'avc_aac_cmaf_segment.m4s'   = New-Entry 'segment' 'real-encoder' 'First CMAF media segment (styp, 2 sidx, moof with a video and an audio traf, mdat), decode time 0; only meaningful together with the init segment' -Init 'avc_aac_cmaf_init.mp4'
    'avc_aac_cmaf_segment2.m4s'  = New-Entry 'segment' 'real-encoder' 'Second CMAF media segment: continues the first one with non-zero tfdt values' -Init 'avc_aac_cmaf_init.mp4'
    'avc_aac_multi_mdat.mp4'     = New-Entry 'classic' 'real-encoder+surgery' 'Classic file with two mdat boxes and a free box between them: avc_aac_bframes.mp4 with its mdat split at a chunk boundary' 'Container layout only; every sample is byte-identical to avc_aac_bframes.mp4'
    'avc_timecode.mov'           = New-Entry 'classic' 'real-encoder' 'QuickTime file with a timecode track (tmcd, -metadata timecode=01:00:00:00) next to video and audio'
    'avc_mov_text.mp4'           = New-Entry 'classic' 'real-encoder' 'mov_text (tx3g) subtitle track from a generated two-cue SRT, video and audio; mvhd timescale is 441000000'
    'aac_he_esds.mp4'            = New-Entry 'classic' 'builder-real-samples' 'mp4a/esds whose AudioSpecificConfig signals explicit HE-AAC v1 (AOT 5 + SBR, 24 kHz core, 48 kHz output), audio only' 'STRUCTURAL stand-in: the access units are plain AAC-LC from FFmpeg''s encoder without an SBR extension payload, so FFmpeg reports profile LC; libfdk_aac is not available in this build, hence no real HE-AAC stream'
    'avc_resolution_change.mp4'  = New-Entry 'classic' 'builder-real-samples' 'One video track whose stsd has two avc1 entries (96x64 then 128x96, different SPS and PPS); stsc switches entries mid-track; samples are real x264 pictures' 'Container written by Mp4Builder around real x264 access units (no FFmpeg muxer involved)'
}

function Register([string] $Name) {
    if (-not $catalog.Contains($Name)) { throw "Unknown fixture '$Name'" }
    if (-not (Test-Path (Join-Path $Work $Name))) { throw "The job for '$Name' did not produce it" }
    $catalog[$Name].Commands = $script:Log.ToArray()
    $script:Log.Clear()
}

# ---------------------------------------------------------------------------------------------------------------------------------
# Tool build
# ---------------------------------------------------------------------------------------------------------------------------------
Write-Host '== building tools\Mp4FixtureTool'
$null = Invoke-Tool -Exe $dotnet -Label 'dotnet' -NoLog -Arguments @('build', $toolProject, '-c', 'Release', '--artifacts-path', $toolArtifacts, '--nologo', '-v', 'q', '-nodeReuse:false', '-p:UseSharedCompilation=false')
if (-not (Test-Path $toolDll)) { throw "The tool build did not produce $toolDll" }

# ---------------------------------------------------------------------------------------------------------------------------------
# Jobs
# ---------------------------------------------------------------------------------------------------------------------------------
$video = @('-f', 'lavfi', '-i', 'testsrc2=size=96x64:rate=25:duration=2.4')
$audio = @('-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=44100:duration=2.4')
$x264 = @('-c:v', 'libx264', '-preset', 'medium', '-crf', '34', '-g', '25')
$aac = @('-c:a', 'aac', '-b:a', '24k', '-ac', '1')
$yuv = @('-pix_fmt', 'yuv420p')
$high = @('-profile:v', 'high', '-bf', '2')

$legacy = [ordered]@{
    'avc_aac_bframes.mp4'        = @($video + $audio + $x264 + @('-profile:v', 'high', '-bf', '2') + $yuv + $aac)
    'avc_aac_faststart.mp4'      = @($video + $audio + $x264 + @('-profile:v', 'high', '-bf', '2') + $yuv + $aac + @('-movflags', '+faststart'))
    'avc_baseline_poc2.mp4'      = @($video + $x264 + @('-profile:v', 'baseline', '-bf', '0') + $yuv)
    'avc_pyramid_multislice.mp4' = @($video + $x264 + @('-profile:v', 'high') + $yuv + @('-x264-params', 'bframes=3:b-pyramid=normal:ref=4:slices=3'))
    'avc_open_gop.mp4'           = @($video + $x264 + @('-profile:v', 'high', '-bf', '2') + $yuv + @('-x264-params', 'open-gop=1:keyint=12:min-keyint=12'))
    'avc_cavlc_main.mp4'         = @($video + $x264 + @('-profile:v', 'main', '-coder', '0', '-bf', '2') + $yuv)
    'avc_interlaced_mbaff.mp4'   = @($video + $x264 + @('-profile:v', 'high', '-bf', '2') + $yuv + @('-flags', '+ilme+ildct', '-x264-params', 'tff=1'))
    'avc_fragmented.mp4'         = @($video + $audio + $x264 + @('-profile:v', 'high', '-bf', '2') + $yuv + $aac + @('-movflags', 'frag_keyframe+empty_moov+default_base_moof'))
    'avc_aac_quicktime.mov'      = @($video + $audio + $x264 + @('-profile:v', 'high', '-bf', '2') + $yuv + $aac)
    'avc_vfr_gaps.mp4'           = @($video + $x264 + @('-profile:v', 'high', '-bf', '2') + $yuv + @('-vf', "select='not(mod(n,7))+not(mod(n,11))'", '-fps_mode', 'vfr'))
    'aac_only.m4a'               = @($audio + $aac)
}
# libx264 itself reports that it drops weighted prediction for interlaced coding; the encode proceeds and the bytes are unchanged.
$legacyJobNoise = @{ 'avc_interlaced_mbaff.mp4' = @('\[libx264 @ [0-9a-f]+\] interlace \+ weightp is not implemented') }
foreach ($name in $legacy.Keys) {
    Write-Host "== $name"
    $allow = @($legacyNoise) + @($legacyJobNoise[$name] | Where-Object { $_ })
    Invoke-Ffmpeg -Legacy -AllowStderr $allow -Arguments (@($legacy[$name]) + @($name))
    Register $name
}

Write-Host '== avc_10bit_hdr10.mp4 (two x264 passes)'
$hdrParams = 'colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:mastering-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1):cll=1000,400'
Invoke-Ffmpeg -AllowStderr $swscaleNoise -Arguments (@($video) + $x264 + @('-profile:v', 'high10', '-bf', '2', '-pix_fmt', 'yuv420p10le', '-x264-params', $hdrParams, '-f', 'h264', 'tmp_hdr_pass1.h264'))
Invoke-Ffmpeg -Arguments (@('-i', 'tmp_hdr_pass1.h264') + $x264 + @('-profile:v', 'high10', '-bf', '2', '-pix_fmt', 'yuv420p10le', 'avc_10bit_hdr10.mp4'))
Register 'avc_10bit_hdr10.mp4'

Write-Host '== avc_negative_cts.mp4'
Invoke-Ffmpeg -Arguments (@($video) + $audio + $x264 + $high + $yuv + $aac + @('-movflags', '+negative_cts_offsets', 'avc_negative_cts.mp4'))
Register 'avc_negative_cts.mp4'

Write-Host '== avc_aac_noeditlist.mp4'
Invoke-Ffmpeg -Arguments (@($video) + $audio + $x264 + $high + $yuv + $aac + @('-use_editlist', '0', 'avc_aac_noeditlist.mp4'))
Register 'avc_aac_noeditlist.mp4'

Write-Host '== avc_aac_cut_copy.mp4'
$longVideo = @('-f', 'lavfi', '-i', 'testsrc2=size=96x64:rate=25:duration=4')
$longAudio = @('-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=44100:duration=4')
Invoke-Ffmpeg -Arguments (@($longVideo) + $longAudio + $x264 + $high + $yuv + $aac + @('tmp_long.mp4'))
Invoke-Ffmpeg -Arguments @('-ss', '1.3', '-i', 'tmp_long.mp4', '-t', '2.4', '-c', 'copy', 'avc_aac_cut_copy.mp4')
Register 'avc_aac_cut_copy.mp4'

Write-Host '== avc_timecode.mov'
Invoke-Ffmpeg -Arguments (@($video) + $audio + $x264 + $high + $yuv + $aac + @('-metadata', 'timecode=01:00:00:00', 'avc_timecode.mov'))
Register 'avc_timecode.mov'

Write-Host '== avc_mov_text.mp4'
$srt = "1`r`n00:00:00,200 --> 00:00:01,000`r`nFirst line`r`n`r`n2`r`n00:00:01,200 --> 00:00:02,200`r`nSecond line`r`nwith two rows`r`n"
[IO.File]::WriteAllText((Join-Path $Work 'tmp_subs.srt'), $srt, [Text.UTF8Encoding]::new($false))
$script:Log.Add('write tmp_subs.srt: cue 1 0.2-1.0 s "First line", cue 2 1.2-2.2 s "Second line" / "with two rows" (CRLF, UTF-8, 110 bytes)')
Invoke-Ffmpeg -Arguments (@($video) + $audio + @('-i', 'tmp_subs.srt') + $x264 + $high + $yuv + $aac + @('-c:s', 'mov_text', 'avc_mov_text.mp4'))
Register 'avc_mov_text.mp4'

Write-Host '== avc_aac_cmaf_init.mp4, avc_aac_cmaf_segment.m4s, avc_aac_cmaf_segment2.m4s (HLS fMP4 muxer)'
Invoke-Ffmpeg -Arguments (@($video) + $audio + $x264 + $high + $yuv + $aac + @('-f', 'hls', '-hls_segment_type', 'fmp4', '-hls_time', '1', '-hls_list_size', '0', '-hls_fmp4_init_filename', 'tmp_hls_init.mp4', '-hls_segment_filename', 'tmp_hls_seg%d.m4s', 'tmp_hls_index.m3u8'))
$hlsCommands = $script:Log.ToArray()
foreach ($pair in @(@('tmp_hls_init.mp4', 'avc_aac_cmaf_init.mp4'), @('tmp_hls_seg0.m4s', 'avc_aac_cmaf_segment.m4s'), @('tmp_hls_seg1.m4s', 'avc_aac_cmaf_segment2.m4s'))) {
    Copy-Item (Join-Path $Work $pair[0]) (Join-Path $Work $pair[1])
    $script:Log.Clear()
    $catalog[$pair[1]].Commands = $hlsCommands + @("copy $($pair[0]) -> $($pair[1])")
}
$script:Log.Clear()

Write-Host '== avc_aac_multi_mdat.mp4'
Invoke-FixtureTool @('multi-mdat', 'avc_aac_bframes.mp4', 'avc_aac_multi_mdat.mp4')
Register 'avc_aac_multi_mdat.mp4'

Write-Host '== avc_resolution_change.mp4'
$rcOptions = @('-c:v', 'libx264', '-preset', 'medium', '-crf', '34', '-g', '25', '-profile:v', 'high', '-bf', '0', '-pix_fmt', 'yuv420p', '-f', 'h264')
Invoke-Ffmpeg -Arguments (@('-f', 'lavfi', '-i', 'testsrc2=size=96x64:rate=25:duration=1.2') + $rcOptions + @('tmp_rc_a.h264'))
Invoke-Ffmpeg -Arguments (@('-f', 'lavfi', '-i', 'testsrc2=size=128x96:rate=25:duration=1.2') + $rcOptions + @('tmp_rc_b.h264'))
Invoke-FixtureTool @('resolution-change', '96x64', 'tmp_rc_a.h264', '128x96', 'tmp_rc_b.h264', 'avc_resolution_change.mp4')
Register 'avc_resolution_change.mp4'

Write-Host '== aac_he_esds.mp4'
Invoke-Ffmpeg -Arguments @('-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=24000:duration=2.4', '-c:a', 'aac', '-b:a', '32k', '-ac', '2', '-f', 'adts', 'tmp_he.adts')
Invoke-FixtureTool @('he-aac', 'tmp_he.adts', 'aac_he_esds.mp4')
Register 'aac_he_esds.mp4'

# ---------------------------------------------------------------------------------------------------------------------------------
# Oracles, decode checks, facts, hashes
# ---------------------------------------------------------------------------------------------------------------------------------
$packetEntries = 'packet=stream_index,pts,dts,duration,size,pos,flags'
$frameEntries = 'frame=stream_index,pict_type,pts,pkt_dts,pkt_size,coded_picture_number,display_picture_number,key_frame,interlaced_frame,top_field_first,color_range,color_space,color_transfer,color_primaries'

function ConvertTo-CrlfText([string] $Text) {
    $trimmed = $Text.Replace("`r`n", "`n").TrimEnd("`n", "`r")
    if ($trimmed.Length -eq 0) { return '' }
    $trimmed.Replace("`n", "`r`n") + "`r`n"
}

function Invoke-Probe([string] $File, [string] $Level, [string[]] $Options, [string[]] $AllowStderr = @()) {
    (Invoke-Tool -Exe $ffprobe -Label 'ffprobe' -NoLog -AllowStderr $AllowStderr -Arguments (@('-v', $Level) + $Options + @($File))).Stdout
}

# FFmpeg has no codec for the QuickTime timecode track (codec id 0) and says so at warning level.
$probeNoise = @{ 'avc_timecode.mov' = @('^Unsupported codec with id 0 for input stream \d+$') }

function Get-Sha256([string] $Path) { (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant() }

function Get-Property($Object, [string] $Name) {
    $property = $Object.PSObject.Properties[$Name]
    if ($property) { $property.Value } else { $null }
}

function Get-TopLevelBoxes([byte[]] $Bytes) {
    $types = [System.Collections.Generic.List[string]]::new()
    $position = [int64]0
    while ($position -lt $Bytes.Length) {
        if ($position + 8 -gt $Bytes.Length) { throw "Trailing bytes at $position" }
        $size = [int64]$Bytes[$position] * 16777216 + [int64]$Bytes[$position + 1] * 65536 + [int64]$Bytes[$position + 2] * 256 + [int64]$Bytes[$position + 3]
        $type = [Text.Encoding]::Latin1.GetString($Bytes, [int]$position + 4, 4)
        if ($size -eq 1) {
            $size = [int64]0
            for ($i = 8; $i -lt 16; $i++) { $size = $size * 256 + $Bytes[$position + $i] }
        }
        elseif ($size -eq 0) { $size = $Bytes.Length - $position }
        if ($size -lt 8 -or $position + $size -gt $Bytes.Length) { throw "Box '$type' at $position has size $size" }
        $types.Add($type)
        $position += $size
    }
    , $types.ToArray()
}

function Get-X264String([string] $Path) {
    $text = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($Path))
    $at = $text.IndexOf('x264 - core')
    if ($at -lt 0) { return '(not found)' }
    $text.Substring($at).Split([char]0)[0]
}

$records = [System.Collections.Generic.List[object]]::new()
foreach ($name in $catalog.Keys) {
    $entry = $catalog[$name]
    $stem = [IO.Path]::GetFileNameWithoutExtension($name)
    Write-Host "== oracles: $name"

    $probeFile = $name
    $positionBase = 0
    $level = 'warning'
    if ($entry.Container -eq 'init') { $level = 'error' }   # no samples: FFmpeg warns "unspecified pixel format" at -v warning
    if ($entry.Init) {
        # A media segment cannot be probed alone; the oracle comes from init + segment and its pos column is relative to that file.
        $probeFile = "$stem.init-plus-segment.mp4"
        $stream = [IO.File]::Create((Join-Path $Work $probeFile))
        try {
            foreach ($part in @($entry.Init, $name)) {
                $bytes = [IO.File]::ReadAllBytes((Join-Path $Work $part))
                $stream.Write($bytes, 0, $bytes.Length)
            }
        }
        finally { $stream.Dispose() }
        $positionBase = (Get-Item (Join-Path $Work $entry.Init)).Length
    }

    $allow = @($probeNoise[$name] | Where-Object { $_ })
    $oracles = [ordered]@{
        "$stem.packets.csv"     = Invoke-Probe $probeFile $level @('-show_entries', $packetEntries, '-of', 'csv=p=0') $allow
        "$stem.frames.csv"      = Invoke-Probe $probeFile $level @('-show_entries', $frameEntries, '-of', 'csv=p=0') $allow
        "$stem.streams.json"    = Invoke-Probe $probeFile $level @('-show_streams', '-show_format', '-of', 'json') $allow
        "$stem.raw.packets.csv" = Invoke-Probe $probeFile $level @('-ignore_editlist', '1', '-show_entries', $packetEntries, '-of', 'csv=p=0') $allow
    }
    foreach ($file in $oracles.Keys) {
        $text = ConvertTo-CrlfText $oracles[$file]
        $path = Join-Path $Work $file
        if ($file.EndsWith('.json')) { [IO.File]::WriteAllText($path, $text, [Text.UTF8Encoding]::new($true)) }
        else { [IO.File]::WriteAllText($path, $text, [Text.Encoding]::ASCII) }
    }

    if ($entry.Decodes) {
        $null = Invoke-Tool -Exe $ffmpeg -Label 'ffmpeg' -NoLog -Arguments @('-hide_banner', '-nostats', '-nostdin', '-v', 'error', '-i', $probeFile, '-f', 'null', '-')
    }

    $json = [IO.File]::ReadAllText((Join-Path $Work "$stem.streams.json")) | ConvertFrom-Json
    # packets = what ffprobe delivers with the edit list applied; rawPackets = every sample of the sample tables (-ignore_editlist 1).
    # They differ when an edit list trims samples (the last gap cue of avc_mov_text.mp4).
    $counts = @{}
    $rawCounts = @{}
    foreach ($pair in @(@("$stem.packets.csv", $counts), @("$stem.raw.packets.csv", $rawCounts))) {
        foreach ($line in [IO.File]::ReadAllLines((Join-Path $Work $pair[0]))) {
            $index = $line.Split(',')[0]
            $pair[1][$index] = 1 + ($pair[1][$index] ?? 0)
        }
    }
    $streams = foreach ($s in @($json.streams)) {
        $stream = [ordered]@{
            index      = [int]$s.index
            codecType  = Get-Property $s 'codec_type'
            codecName  = Get-Property $s 'codec_name'
            codecTag   = Get-Property $s 'codec_tag_string'
            packets    = [int]($counts["$($s.index)"] ?? 0)
            rawPackets = [int]($rawCounts["$($s.index)"] ?? 0)
        }
        if ($stream.codecType -eq 'video') { $stream.width = [int](Get-Property $s 'width'); $stream.height = [int](Get-Property $s 'height') }
        if ($stream.codecType -eq 'audio') { $stream.sampleRate = [int](Get-Property $s 'sample_rate'); $stream.channels = [int](Get-Property $s 'channels') }
        $stream
    }

    $files = foreach ($item in @(@($name, 'fixture'), @("$stem.packets.csv", 'packets'), @("$stem.frames.csv", 'frames'), @("$stem.streams.json", 'streams'), @("$stem.raw.packets.csv", 'rawPackets'))) {
        $path = Join-Path $Work $item[0]
        [ordered]@{ name = $item[0]; kind = $item[1]; bytes = (Get-Item $path).Length; sha256 = Get-Sha256 $path }
    }

    $record = [ordered]@{
        name          = $name
        role          = $entry.Role
        origin        = $entry.Origin
        synthetic     = $entry.Synthetic
        container     = $entry.Container
        decodes       = $entry.Decodes
        oracleSource  = @(if ($entry.Init) { $entry.Init; $name } else { $name })
        positionBase  = $positionBase
        commands      = @($entry.Commands)
        facts         = [ordered]@{
            topLevelBoxes = (Get-TopLevelBoxes ([IO.File]::ReadAllBytes((Join-Path $Work $name))))
            streams       = @($streams)
        }
        mustNotFire   = [ordered]@{ severityAbove = 'Info'; ruleIds = @() }
        files         = @($files)
    }
    $records.Add($record)
}

# ---------------------------------------------------------------------------------------------------------------------------------
# Post-conditions of the HDR10 fixture (the reason this script is strict)
# ---------------------------------------------------------------------------------------------------------------------------------
Write-Host '== HDR10 post-conditions'
$hdrFrames = [IO.File]::ReadAllLines((Join-Path $Work 'avc_10bit_hdr10.frames.csv'))
# ffprobe prints color_range, color_space, color_primaries, color_transfer (in that order) after the first eight columns; rows may end with an empty field.
$expectedColour = 'tv,bt2020nc,bt2020,smpte2084'
$badRows = @($hdrFrames | Where-Object { $f = $_.Split(','); $f.Count -lt 12 -or ($f[8..11] -join ',') -ne $expectedColour })
if ($hdrFrames.Count -eq 0 -or $badRows.Count -gt 0) {
    throw "avc_10bit_hdr10.mp4: $($badRows.Count) of $($hdrFrames.Count) decoded frames do not report $expectedColour (range, space, primaries, transfer)."
}
$hdrStreams = [IO.File]::ReadAllText((Join-Path $Work 'avc_10bit_hdr10.streams.json'))
foreach ($sideData in 'Mastering display metadata', 'Content light level metadata') {
    if (-not $hdrStreams.Contains("`"side_data_type`": `"$sideData`"")) { throw "avc_10bit_hdr10.mp4: ffprobe reports no stream-level '$sideData' (container mdcv/clli)." }
}
Invoke-FixtureTool @('check-hdr', 'avc_10bit_hdr10.mp4')

# ---------------------------------------------------------------------------------------------------------------------------------
# Manifest and provenance
# ---------------------------------------------------------------------------------------------------------------------------------
$ffmpegVersion = (((Invoke-Tool -Exe $ffmpeg -Label 'ffmpeg' -NoLog -Arguments @('-hide_banner', '-version')).Stdout) -split '\r?\n')[0]
$ffprobeVersion = (((Invoke-Tool -Exe $ffprobe -Label 'ffprobe' -NoLog -Arguments @('-hide_banner', '-version')).Stdout) -split '\r?\n')[0]
$dotnetVersion = ((Invoke-Tool -Exe $dotnet -Label 'dotnet' -NoLog -Arguments @('--version')).Stdout).Trim()
$x264Version = Get-X264String (Join-Path $Work 'avc_aac_bframes.mp4')
$x264HdrVersion = Get-X264String (Join-Path $Work 'avc_10bit_hdr10.mp4')

$oracleCommands = [ordered]@{
    packets    = "ffprobe -v warning -show_entries $packetEntries -of csv=p=0 <file>"
    frames     = "ffprobe -v warning -show_entries $frameEntries -of csv=p=0 <file>"
    streams    = 'ffprobe -v warning -show_streams -show_format -of json <file>'
    rawPackets = "ffprobe -v warning -ignore_editlist 1 -show_entries $packetEntries -of csv=p=0 <file>"
}

$manifest = [ordered]@{
    schema    = 1
    generator = 'tools\New-Fixtures.ps1'
    note      = 'Generated file: do not edit. Hashes cover every file listed; segment oracles are read from <init>+<segment> concatenated (positionBase = init length).'
    tools     = [ordered]@{ ffmpeg = $ffmpegVersion; ffprobe = $ffprobeVersion; x264 = $x264Version; x264Hdr10 = $x264HdrVersion; dotnet = $dotnetVersion; mp4FixtureTool = 'tools\Mp4FixtureTool (built from this checkout)' }
    oracles   = $oracleCommands
    fixtures  = @($records)
}
$manifestText = (ConvertTo-Json $manifest -Depth 12) -split '\r?\n' -join "`r`n"
[IO.File]::WriteAllText((Join-Path $Work 'fixtures-manifest.json'), $manifestText + "`r`n", [Text.UTF8Encoding]::new($false))

$provenance = [System.Collections.Generic.List[string]]::new()
$provenance.Add('generator: tools\New-Fixtures.ps1')
$provenance.Add("ffmpeg: $ffmpegVersion")
$provenance.Add("x264: $x264Version")
$provenance.Add('content: lavfi testsrc2 96x64@25 and 440 Hz sine, machine generated; avc_mov_text.mp4 also carries a generated two-cue SRT')
$provenance.Add('note: bytes depend on the exact build; oracle files are ffprobe output for the matching fixture')
$provenance.Add("ffprobe: $ffprobeVersion")
$provenance.Add("x264 (avc_10bit_hdr10.mp4): $x264HdrVersion")
$provenance.Add("dotnet: $dotnetVersion")
$provenance.Add('regenerate: tools\New-Fixtures.ps1 -FfmpegBin <folder with ffmpeg.exe and ffprobe.exe>  (PowerShell 7, .NET SDK; strict: any warning on stderr aborts)')
$provenance.Add('hdr: avc_10bit_hdr10.mp4 is a real x264 bitstream with SYNTHETIC mastering metadata: SEI 137 and 144 are produced by x264 itself from -x264-params (pass 1), carried through the H.264 decoder as frame side data and re-emitted by a second x264 encode, whose mov muxer writes colr/mdcv/clli; no byte surgery. A second-generation encode.')
$provenance.Add('legacy: the arguments of the first eleven jobs are unchanged from the original script (including its ineffective bitexact flags, which sit before the first -i); their bytes are identical to the first commit of these fixtures')
foreach ($key in $oracleCommands.Keys) { $provenance.Add("oracle $key`: $($oracleCommands[$key])") }
$provenance.Add('oracle note: the CMAF init segment is probed at -v error (no samples); media segments are probed as <init>+<segment> concatenated, so their pos column is relative to that file (manifest positionBase)')
foreach ($record in $records) {
    $provenance.Add('')
    $provenance.Add("fixture: $($record.name)")
    $provenance.Add("  origin: $($record.origin)")
    $provenance.Add("  role: $($record.role)")
    $provenance.Add("  synthetic: $($record.synthetic)")
    foreach ($command in $record.commands) { $provenance.Add("  command: $command") }
    foreach ($file in $record.files) { $provenance.Add("  sha256 $($file.sha256)  $($file.name)") }
}
[IO.File]::WriteAllText((Join-Path $Work 'fixtures-provenance.txt'), ($provenance -join "`r`n") + "`r`n", [Text.Encoding]::ASCII)

# ---------------------------------------------------------------------------------------------------------------------------------
# Publish
# ---------------------------------------------------------------------------------------------------------------------------------
$null = New-Item -ItemType Directory -Force $Output
$published = [System.Collections.Generic.List[string]]::new()
foreach ($record in $records) { foreach ($file in $record.files) { $published.Add($file.name) } }
$published.Add('fixtures-manifest.json')
$published.Add('fixtures-provenance.txt')
foreach ($file in $published) { Copy-Item (Join-Path $Work $file) (Join-Path $Output $file) -Force }

Write-Host ''
foreach ($record in $records) { '{0,8:N0}  {1}' -f $record.files[0].bytes, $record.name }
Write-Host "Wrote $($published.Count) files to $Output"

if (-not $KeepWork) { Remove-Item $Work -Recurse -Force }
