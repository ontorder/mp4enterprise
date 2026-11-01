<#
.SYNOPSIS
  Regenerates the small, machine-generated real-encoder MP4 fixtures and their ffprobe oracle files.

.DESCRIPTION
  Developer-only helper. It needs an FFmpeg build (ffmpeg.exe + ffprobe.exe) that is NOT part of this
  repository or its package. All media is machine-generated (lavfi testsrc2 / sine), so the outputs carry
  no third-party content rights. Fixture bytes depend on the exact FFmpeg/x264 build; the build used is
  recorded in fixtures-provenance.txt, which this script writes next to the fixtures.

  The oracle files (*.packets.csv, *.frames.csv, *.streams.json) are ffprobe's view of each fixture and are
  used as a development-time cross-check of the native parser. Tests compare against committed copies and
  never need ffprobe at runtime.

.PARAMETER FfmpegBin
  Folder containing ffmpeg.exe and ffprobe.exe.

.PARAMETER Output
  Destination folder (created if missing). Use a path under artifacts\ or %TEMP%; never a drive root.
#>
param(
    [string] $FfmpegBin = (Join-Path $PSScriptRoot '..\artifacts\tools\ffmpeg\bin'),
    [string] $Output = (Join-Path $PSScriptRoot '..\artifacts\fixtures')
)

$ErrorActionPreference = 'Stop'
$ffmpeg = Join-Path $FfmpegBin 'ffmpeg.exe'
$ffprobe = Join-Path $FfmpegBin 'ffprobe.exe'
if (-not (Test-Path $ffmpeg) -or -not (Test-Path $ffprobe)) { throw "ffmpeg/ffprobe not found in $FfmpegBin" }
New-Item -ItemType Directory -Force $Output | Out-Null
$Output = (Resolve-Path $Output).Path

$video = @('-f', 'lavfi', '-i', 'testsrc2=size=96x64:rate=25:duration=2.4')
$audio = @('-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=44100:duration=2.4')
$x264 = @('-c:v', 'libx264', '-preset', 'medium', '-crf', '34', '-g', '25')
$aac = @('-c:a', 'aac', '-b:a', '24k', '-ac', '1')
$yuv = @('-pix_fmt', 'yuv420p')

$jobs = [ordered]@{
    'avc_aac_bframes.mp4'        = @($video + $audio + $x264 + @('-profile:v', 'high', '-bf', '2') + $yuv + $aac)
    'avc_aac_faststart.mp4'      = @($video + $audio + $x264 + @('-profile:v', 'high', '-bf', '2') + $yuv + $aac + @('-movflags', '+faststart'))
    'avc_baseline_poc2.mp4'      = @($video + $x264 + @('-profile:v', 'baseline', '-bf', '0') + $yuv)
    'avc_pyramid_multislice.mp4' = @($video + $x264 + @('-profile:v', 'high') + $yuv + @('-x264-params', 'bframes=3:b-pyramid=normal:ref=4:slices=3'))
    'avc_open_gop.mp4'           = @($video + $x264 + @('-profile:v', 'high', '-bf', '2') + $yuv + @('-x264-params', 'open-gop=1:keyint=12:min-keyint=12'))
    'avc_cavlc_main.mp4'         = @($video + $x264 + @('-profile:v', 'main', '-coder', '0', '-bf', '2') + $yuv)
    'avc_interlaced_mbaff.mp4'   = @($video + $x264 + @('-profile:v', 'high', '-bf', '2') + $yuv + @('-flags', '+ilme+ildct', '-x264-params', 'tff=1'))
    'avc_10bit_hdr10.mp4'        = @($video + $x264 + @('-profile:v', 'high10', '-bf', '2', '-pix_fmt', 'yuv420p10le', '-color_primaries', 'bt2020', '-color_trc', 'smpte2084', '-colorspace', 'bt2020nc', '-color_range', 'tv', '-x264-params', 'colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1):cll=1000,400'))
    'avc_fragmented.mp4'         = @($video + $audio + $x264 + @('-profile:v', 'high', '-bf', '2') + $yuv + $aac + @('-movflags', 'frag_keyframe+empty_moov+default_base_moof'))
    'avc_aac_quicktime.mov'      = @($video + $audio + $x264 + @('-profile:v', 'high', '-bf', '2') + $yuv + $aac)
    'avc_vfr_gaps.mp4'           = @($video + $x264 + @('-profile:v', 'high', '-bf', '2') + $yuv + @('-vf', "select='not(mod(n,7))+not(mod(n,11))'", '-fps_mode', 'vfr'))
    'aac_only.m4a'               = @($audio + $aac)
}

# bitexact keeps the muxer from embedding a build-specific encoder version string in container tags.
$commonOut = @('-hide_banner', '-loglevel', 'error', '-y', '-threads', '1', '-fflags', '+bitexact', '-flags:v', '+bitexact', '-flags:a', '+bitexact')
foreach ($name in $jobs.Keys) {
    & $ffmpeg @commonOut @($jobs[$name]) (Join-Path $Output $name)
    if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed for $name" }
}

# ffprobe runs inside the output folder with bare file names so the oracles never embed an absolute path.
Push-Location $Output
try {
    foreach ($name in $jobs.Keys) {
        $stem = [IO.Path]::GetFileNameWithoutExtension($name)
        & $ffprobe -v error -show_entries 'packet=stream_index,pts,dts,duration,size,pos,flags' -of 'csv=p=0' $name | Set-Content -Encoding ascii "$stem.packets.csv"
        & $ffprobe -v error -show_entries 'frame=stream_index,pict_type,pts,pkt_dts,pkt_size,coded_picture_number,display_picture_number,key_frame,interlaced_frame,top_field_first,color_range,color_space,color_transfer,color_primaries' -of 'csv=p=0' $name | Set-Content -Encoding ascii "$stem.frames.csv"
        & $ffprobe -v error -show_streams -show_format -of json $name | Set-Content -Encoding utf8 "$stem.streams.json"
    }
}
finally { Pop-Location }

$ver = (& $ffmpeg -hide_banner -version | Select-Object -First 1)
# The x264 version string is embedded in the stream (SEI user_data_unregistered); read it back from a fixture.
$sample = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes((Join-Path $Output 'avc_aac_bframes.mp4')))
$at = $sample.IndexOf('x264 - core')
$x264ver = if ($at -ge 0) { $sample.Substring($at).Split([char]0)[0] } else { '(not found)' }
Set-Content -Encoding ascii (Join-Path $Output 'fixtures-provenance.txt') @(
    'generator: tools\New-Fixtures.ps1',
    "ffmpeg: $ver",
    "x264: $x264ver",
    'content: lavfi testsrc2 96x64@25 and 440 Hz sine, machine generated',
    'note: bytes depend on the exact build; oracle files are ffprobe output for the matching fixture')
Get-ChildItem $Output -File | Where-Object { $_.Extension -in '.mp4', '.mov', '.m4a' } |
    ForEach-Object { '{0,8:N0}  {1}' -f $_.Length, $_.Name }
