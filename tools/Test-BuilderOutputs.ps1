<#
.SYNOPSIS
    Cross-checks the builder's variant files with ffprobe (an implementation that shares no code with the builder).

.DESCRIPTION
    Export the files first:
        $env:MP4_BUILDER_EXPORT_DIR = '<folder>'
        dotnet test tests\Mp4Enterprise.Engine.Tests -c Release --filter Variants_AreExported
    For every <name>.mp4 this script checks that
      1. ffprobe -v error exits 0 and the MP4 demuxer prints nothing (messages from the h264/aac decoders are ignored:
         the builder's payloads are random bytes and cannot decode), and
      2. per stream, the packets reported by ffprobe (edit lists ignored) equal the samples the builder recorded in
         <name>.layout.csv: pos/size/duration/pts/dts.
    FFmpeg's mov demuxer moves DTS back by the largest negative composition offset (it keeps pts - dts >= 0, a
    QuickTime convention). Variants named in -ShiftTolerant (default: the two negative-offset variants) are therefore
    compared on pos/size/duration and on pts - dts being the builder's (Cts - Dts) plus ONE constant per track.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Folder,
    [string] $FfmpegBin = (Join-Path $PSScriptRoot '..\artifacts\tools\ffmpeg\bin'),
    [string[]] $ShiftTolerant = @('ctts-v1-negative-cslg', 'fragmented-cmaf-negative-cts-tfdt64')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ffprobe = Join-Path $FfmpegBin 'ffprobe.exe'
if (-not (Test-Path -LiteralPath $ffprobe)) { throw "ffprobe.exe not found in '$FfmpegBin'." }

$failures = 0
foreach ($file in Get-ChildItem -LiteralPath $Folder -Filter '*.mp4' | Sort-Object Name) {
    $name = $file.BaseName
    $tolerant = $ShiftTolerant -contains $name
    $errFile = "$($file.FullName).stderr.txt"
    $lines = & $ffprobe -v error -ignore_editlist 1 -show_entries packet=stream_index,pos,size,pts,dts,duration -of compact=p=0 $file.FullName 2> $errFile
    $exit = $LASTEXITCODE
    $stderr = Get-Content -LiteralPath $errFile -Raw
    Remove-Item -LiteralPath $errFile
    $problems = @()
    if ($exit -ne 0) { $problems += "ffprobe exit code $exit" }

    # The payloads are random bytes, so decoders (h264, aac...) complain while avformat_find_stream_info() probes them; only the demuxer's own messages count.
    $demuxerLines = @()
    $decoderLines = 0
    $owner = ''
    foreach ($line in ($stderr -split "`r?`n")) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        if ($line -match '^\[([^\]@]+?) @ [0-9a-fA-F]+\]') { $owner = $Matches[1] } elseif (-not $owner) { $owner = 'untagged' }
        if ($owner -like 'mov,mp4*' -or $owner -eq 'untagged') { $demuxerLines += $line.Trim() } else { $decoderLines++ }
    }
    if ($demuxerLines.Count -gt 0) { $problems += 'demuxer: ' + ($demuxerLines -join ' / ') }

    $actual = @{}
    foreach ($line in @($lines)) {
        $fields = @{}
        foreach ($pair in $line.Split('|')) { $k, $v = $pair.Split('=', 2); $fields[$k] = $v }
        $stream = [int]$fields['stream_index']
        if (-not $actual.ContainsKey($stream)) { $actual[$stream] = [Collections.Generic.List[object]]::new() }
        $actual[$stream].Add([pscustomobject]@{ Pos = $fields['pos']; Size = $fields['size']; Pts = [long]$fields['pts']; Dts = [long]$fields['dts']; Duration = $fields['duration'] })
    }

    $expectedByTrack = @{}
    foreach ($row in Get-Content -LiteralPath (Join-Path $Folder "$name.layout.csv")) {
        $c = $row.Split(',')
        $track = [int]$c[0]
        if (-not $expectedByTrack.ContainsKey($track)) { $expectedByTrack[$track] = [Collections.Generic.List[object]]::new() }
        $expectedByTrack[$track].Add([pscustomobject]@{ Pos = $c[2]; Size = $c[3]; Dts = [long]$c[4]; Pts = [long]$c[5]; Duration = $c[6] })
    }

    $shifts = @()
    foreach ($track in $expectedByTrack.Keys | Sort-Object) {
        $want = $expectedByTrack[$track].ToArray()
        $got = @()
        if ($actual.ContainsKey($track)) { $got = $actual[$track].ToArray() }
        if ($want.Count -ne $got.Count) { $problems += "track ${track}: builder has $($want.Count) samples, ffprobe $($got.Count) packets"; continue }

        $deltas = [Collections.Generic.HashSet[long]]::new()
        for ($i = 0; $i -lt $want.Count; $i++) {
            $w = $want[$i]; $g = $got[$i]
            $same = ($w.Pos -eq $g.Pos) -and ($w.Size -eq $g.Size) -and ($w.Duration -eq $g.Duration)
            if (-not $tolerant) { $same = $same -and ($w.Pts -eq $g.Pts) -and ($w.Dts -eq $g.Dts) }
            if (-not $same) { $problems += "track ${track} sample ${i}: builder pos/size/dur/pts/dts $($w.Pos),$($w.Size),$($w.Duration),$($w.Pts),$($w.Dts) vs ffprobe $($g.Pos),$($g.Size),$($g.Duration),$($g.Pts),$($g.Dts)"; break }
            [void]$deltas.Add(($g.Pts - $g.Dts) - ($w.Pts - $w.Dts))
        }
        if ($tolerant) {
            if ($deltas.Count -ne 1) { $problems += "track ${track}: pts-dts differs from the builder's Cts-Dts by more than one constant ($($deltas -join ','))" }
            else { $shifts += "track ${track} shift=$($deltas | Select-Object -First 1)" }
        }
    }

    $note = "ignored decoder lines: $decoderLines" + $(if ($shifts.Count -gt 0) { '; ffmpeg dts_shift: ' + ($shifts -join ', ') } else { '' })
    if ($problems.Count -eq 0) { '{0,-44} OK  ({1})' -f $name, $note }
    else { '{0,-44} FAIL: {1}' -f $name, ($problems -join ' | '); $failures++ }
}

if ($failures -gt 0) { Write-Error "$failures variant(s) disagree with ffprobe."; exit 1 }
