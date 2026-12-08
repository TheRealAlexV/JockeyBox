# aec-loopback.ps1
# Measures the real output-to-mic lag once on the operator's rig, so the AEC
# reference delay can be checked against hardware instead of guessed.
#
# What it does:
#   1. records from one input device,
#   2. half a second later plays a short 1 kHz click on one output device,
#   3. finds the click in the recording and prints the round-trip lag in ms.
#
# The number covers output device buffering, the acoustic path and input
# buffering: the delay AecReference.TryRead must be given, minus the mic strip's
# own ledger (which the app already knows). Run it three times and take the
# median. Device buffering dominates; scheduling jitter is small.
#
# It is a rig check, not a calibrated measurement: both sides go through the
# Windows wave APIs with their own buffers, so read it as +/- a few ms.
#
# Usage (PowerShell, from the repo root):
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\aec-loopback.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\aec-loopback.ps1 -In "USB" -Out "Speakers"
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\aec-loopback.ps1 -List
#
# NAudio is loaded from the app's build output (the dev bin, not the single-file
# publish, which embeds it). Pass -NAudio <folder> when the build lives elsewhere.
#
# Exit codes: 0 printed a lag, 2 bad arguments / no NAudio, 3 click not captured.

param(
    [string]$In = '',
    [string]$Out = '',
    [string]$NAudio,
    [switch]$List,
    [double]$Seconds = 3.0
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$root = Split-Path -Parent $here

function Find-NAudioFolder {
    if ($NAudio) { return $NAudio }
    $candidates = @(
        (Join-Path $root 'src\JockeyBox\bin\Debug\net8.0-windows'),
        (Join-Path $root 'src\JockeyBox\bin\Release\net8.0-windows')
    )
    foreach ($dir in $candidates) {
        if (Test-Path (Join-Path $dir 'NAudio.Core.dll')) { return $dir }
    }
    return $null
}

$folder = Find-NAudioFolder
if (-not $folder -or -not (Test-Path (Join-Path $folder 'NAudio.Core.dll'))) {
    Write-Host "aec-loopback: NAudio not found. Build the app first (dotnet build src\JockeyBox) or pass -NAudio <folder>."
    exit 2
}

# NAudio 2.x is several assemblies; load the whole family from the same folder.
Get-ChildItem -Path $folder -Filter 'NAudio*.dll' | ForEach-Object {
    try { Add-Type -Path $_.FullName } catch { }
}

$outRate = 48000
$thresholdFraction = 0.30   # onset = first sample above 30% of the peak
$floor = 0.02               # ignore a recording that never got above this

function Get-InputNames {
    $names = @()
    for ($i = 0; $i -lt [NAudio.Wave.WaveInEvent]::DeviceCount; $i++) {
        $names += [NAudio.Wave.WaveInEvent]::GetCapabilities($i).ProductName
    }
    return $names
}

function Get-OutputNames {
    $names = @()
    foreach ($device in $enumerator.EnumerateAudioEndPoints(
            [NAudio.CoreAudioApi.DataFlow]::Render,
            [NAudio.CoreAudioApi.DeviceState]::Active)) {
        $names += $device.FriendlyName
    }
    return $names
}

function Get-OutputDevice([string]$want) {
    if ([string]::IsNullOrWhiteSpace($want)) {
        return $enumerator.GetDefaultAudioEndpoint(
            [NAudio.CoreAudioApi.DataFlow]::Render,
            [NAudio.CoreAudioApi.Role]::Console)
    }
    foreach ($device in $enumerator.EnumerateAudioEndPoints(
            [NAudio.CoreAudioApi.DataFlow]::Render,
            [NAudio.CoreAudioApi.DeviceState]::Active)) {
        if ($device.FriendlyName -like "*$want*") { return $device }
    }
    return $null
}

$enumerator = New-Object NAudio.CoreAudioApi.MMDeviceEnumerator

if ($List) {
    Write-Host 'Input devices:'
    $i = 0; Get-InputNames | ForEach-Object { Write-Host ("  [{0}] {1}" -f $i, $_); $i++ }
    Write-Host 'Output devices (WASAPI render endpoints):'
    $i = 0; Get-OutputNames | ForEach-Object { Write-Host ("  [{0}] {1}" -f $i, $_); $i++ }
    exit 0
}

function Resolve-Device([string]$want, [string[]]$names) {
    if ([string]::IsNullOrWhiteSpace($want)) { return 0 }
    for ($i = 0; $i -lt $names.Count; $i++) {
        if ($names[$i] -like "*$want*") { return $i }
    }
    return -1
}

$ins = @(Get-InputNames)
$inIndex = Resolve-Device $In $ins
$outDevice = Get-OutputDevice $Out
if ($inIndex -lt 0) { Write-Host "aec-loopback: no input device matches '$In' (use -List)"; exit 2 }
if (-not $outDevice) { Write-Host "aec-loopback: no output device matches '$Out' (use -List)"; exit 2 }

# --- the click: 5 ms 1 kHz tone with a short fade, 16-bit stereo ------------
$clickFrames = [int]($outRate * 0.005)
$click = New-Object byte[] ($clickFrames * 4)
for ($f = 0; $f -lt $clickFrames; $f++) {
    $fade = [Math]::Min(1.0, [Math]::Min($f / 48.0, ($clickFrames - 1 - $f) / 48.0))
    $v = [int16]([Math]::Sin(2 * [Math]::PI * 1000 * $f / $outRate) * 0.8 * 32767 * $fade)
    $b = [BitConverter]::GetBytes($v)
    [Array]::Copy($b, 0, $click, $f * 4, 2)
    [Array]::Copy($b, 0, $click, $f * 4 + 2, 2)
}

# --- capture ----------------------------------------------------------------
# 48 kHz mono 16-bit is the common case; fall back to 44.1 kHz when a device
# refuses it. The recording's own rate is what the onset frame is divided by.
$samples = New-Object System.Collections.Generic.List[float]
$handler = {
    param($sender, $e)
    $count = [int]($e.BytesRecorded / 2)
    for ($i = 0; $i -lt $count; $i++) {
        $samples.Add([BitConverter]::ToInt16($e.Buffer, $i * 2) / 32768.0)
    }
}

$capture = New-Object NAudio.Wave.WaveInEvent
$capture.DeviceNumber = $inIndex
$capture.BufferMilliseconds = 50
$capture.WaveFormat = New-Object NAudio.Wave.WaveFormat($outRate, 16, 1)
$capture.add_DataAvailable($handler)

try {
    $capture.StartRecording()
} catch {
    $capture.Dispose()
    $capture = New-Object NAudio.Wave.WaveInEvent
    $capture.DeviceNumber = $inIndex
    $capture.BufferMilliseconds = 50
    $capture.WaveFormat = New-Object NAudio.Wave.WaveFormat(44100, 16, 1)
    $capture.add_DataAvailable($handler)
    try {
        $capture.StartRecording()
    } catch {
        Write-Host "aec-loopback: input device could not start at 48k or 44.1k mono: $($_.Exception.Message)"
        exit 2
    }
}

$inRate = $capture.WaveFormat.SampleRate
$inChannels = $capture.WaveFormat.Channels
$captureStart = [System.Diagnostics.Stopwatch]::GetTimestamp()

# Let the recording settle, then play the click and stamp the same clock.
Start-Sleep -Milliseconds 500
$pcm = New-Object System.IO.MemoryStream
$pcm.Write($click, 0, $click.Length)
$pcm.Position = 0
$stream = New-Object NAudio.Wave.RawSourceWaveStream(
    $pcm, (New-Object NAudio.Wave.WaveFormat($outRate, 16, 2)))
$player = New-Object NAudio.Wave.WasapiOut(
    $outDevice,
    [NAudio.CoreAudioApi.AudioClientShareMode]::Shared,
    $false,
    100)
$player.Init($stream)
$playStart = [System.Diagnostics.Stopwatch]::GetTimestamp()
$player.Play()

$deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
while ([DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }

$player.Stop()
$player.Dispose()
$stream.Dispose()
$pcm.Dispose()
$capture.StopRecording()
$capture.Dispose()

# --- find the click ---------------------------------------------------------
$peak = 0.0
foreach ($s in $samples) { if ([Math]::Abs($s) -gt $peak) { $peak = [Math]::Abs($s) } }
if ($peak -lt $floor) {
    Write-Host "aec-loopback: no click captured (peak $([Math]::Round($peak,4)); wrong input device or muted mic?)"
    exit 3
}

$threshold = $peak * $thresholdFraction
$onsetFrame = -1
for ($i = 0; $i -lt $samples.Count; $i++) {
    if ([Math]::Abs($samples[$i]) -gt $threshold) { $onsetFrame = [int][Math]::Floor($i / $inChannels); break }
}

$tick = [System.Diagnostics.Stopwatch]::Frequency
$onsetMs = $onsetFrame * 1000.0 / $inRate
$playDelayMs = ($playStart - $captureStart) * 1000.0 / $tick
$lagMs = $onsetMs - $playDelayMs

Write-Host ("in '{0}'  out '{1}'  peak {2}" -f $ins[$inIndex], $outDevice.FriendlyName, [Math]::Round($peak, 3))
Write-Host ("lag_ms {0:0.0}" -f $lagMs)
