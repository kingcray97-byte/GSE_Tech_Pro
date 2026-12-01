<#
.SYNOPSIS
    Phase 7.5d voice check on the stand-in tablet (Panasonic CF-33 in place of the Dell Latitude 7220).

.DESCRIPTION
    Two modes, both offline:

    -Mode Record   Records real spoken clips from the tablet's default microphone (16 kHz 16-bit mono WAV, the same
                   format the app sends) into -ClipsDir: one clip per test phrase plus 3 s of room noise. Each clip
                   gets a .txt with the words that were meant to be said. Record one set per condition
                   (quiet room, shop noise, gloves on, another speaker...).

    -Mode Run      Starts the pinned llama-server with the chat model and projector (or attaches to one already
                   listening on -Port), measures load time and RAM, then sends every clip through the same
                   "Perform ASR." turn the AI service uses (ai-service/voice/transcribe.py) and times it. Clips made
                   with the Windows offline voices are added as a speed baseline unless -SkipTtsClips. An optional
                   -Image is timed through the photo-inspection prompt (7.4). Results go to -OutDir as
                   results.json and summary.md.

    The silence (-45 dBFS) and runaway-transcript rules mirror the AI service so the numbers match what the app
    would do. Nothing is sent anywhere but 127.0.0.1.

.EXAMPLE
    .\Invoke-VoiceCheck.ps1 -Mode Record -ClipsDir .\clips\quiet-bare-hands

.EXAMPLE
    .\Invoke-VoiceCheck.ps1 -Mode Run -LlamaServer C:\GSE\llama\llama-server.exe `
        -Model C:\GSE\models\LFM3-Omni-2B-Q4_K_M.gguf -Mmproj C:\GSE\models\mmproj-LFM3-Omni-2B-Q8_0.gguf `
        -ClipsDir .\clips -Image .\plate.jpg -Label "CF-33, on AC, quiet room"
#>
[CmdletBinding()]
param(
    [ValidateSet('Record', 'Run')] [string]$Mode = 'Run',
    [string]$ClipsDir,
    [string]$LlamaServer,
    [string]$Model,
    [string]$Mmproj,
    [int]$Port = 8091,
    [int]$Threads = 0,
    [int]$CtxSize = 8192,
    [string[]]$ExtraArgs = @(),
    [string]$Image,
    [string]$Label = '',
    [switch]$SkipTtsClips,
    [int]$LoadTimeoutSec = 300,
    [int]$RequestTimeoutSec = 180,
    [string]$OutDir
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot '..\..') -ErrorAction SilentlyContinue
if (-not $OutDir) { $OutDir = Join-Path $PSScriptRoot ("results\" + (Get-Date -Format 'yyyyMMdd-HHmmss')) }

# Same values as ai-service/voice/transcribe.py; change them there first, then here.
$SilenceDbfs = -45.0
$MinSeconds = 0.3
$MaxSeconds = 30.0
$MaxWordsPerSecond = 5.0
$WordSlack = 6

# The test phrases: every voice command kind from 7.5b plus a Tech Chat question. Numbers are written as the
# speech to text should write them (digits). These are test sentences, not specs.
$Phrases = @(
    @{ Name = '01-next-step';     Text = 'Next step.' },
    @{ Name = '02-reading-psi';   Text = 'Reading is 2300 psi.' },
    @{ Name = '03-reading-volts'; Text = 'Reading is 12.4 volts at the battery.' },
    @{ Name = '04-reading-temp';  Text = 'Reading is 180 degrees Fahrenheit.' },
    @{ Name = '05-reading-amps';  Text = 'Reading is 35 amps.' },
    @{ Name = '06-reading-flow';  Text = 'Reading is 7.5 liters per minute.' },
    @{ Name = '07-add-note';      Text = 'Add note hydraulic hose is chafed near the boom pivot.' },
    @{ Name = '08-question';      Text = 'What is the main relief valve pressure on the 600i?' },
    @{ Name = '09-yes';           Text = 'Yes.' },
    @{ Name = '10-no';            Text = 'No.' }
)
$RoomNoiseName = '99-room-noise'
$RoomNoiseSeconds = 3

$helper = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;

public static class GseVoiceCheck
{
    public class WavInfo { public int Rate; public int Channels; public int Bits; public double Seconds; public double LoudestDbfs; public string Error; }

    // Mirrors parse_wav + loudest_window_dbfs in ai-service/voice/transcribe.py.
    public static WavInfo ReadWav(byte[] d)
    {
        WavInfo w = new WavInfo();
        if (d.Length < 44 || Encoding.ASCII.GetString(d, 0, 4) != "RIFF" || Encoding.ASCII.GetString(d, 8, 4) != "WAVE") { w.Error = "not a WAV file"; return w; }
        int pos = 12, fmtAt = -1, dataAt = -1, dataLen = 0;
        while (pos + 8 <= d.Length)
        {
            string id = Encoding.ASCII.GetString(d, pos, 4);
            int size = BitConverter.ToInt32(d, pos + 4);
            int body = pos + 8;
            if (id == "fmt " && size >= 16) fmtAt = body;
            else if (id == "data") { dataAt = body; dataLen = Math.Min(size, d.Length - body); break; }
            if (size < 0) break;
            pos = body + size + (size & 1);
        }
        if (fmtAt < 0 || dataAt < 0) { w.Error = "incomplete WAV"; return w; }
        int format = BitConverter.ToUInt16(d, fmtAt);
        w.Channels = BitConverter.ToUInt16(d, fmtAt + 2);
        w.Rate = BitConverter.ToInt32(d, fmtAt + 4);
        w.Bits = BitConverter.ToUInt16(d, fmtAt + 14);
        if ((format != 1 && format != 0xFFFE) || w.Bits != 16 || w.Channels < 1 || w.Channels > 2 || w.Rate < 8000 || w.Rate > 48000)
        { w.Error = "must be 16-bit PCM WAV, mono or stereo, 8-48 kHz"; return w; }
        w.Seconds = dataLen / (double)(w.Rate * w.Channels * 2);
        int n = Math.Max(1, (int)(w.Rate * w.Channels * 0.1));
        int count = dataLen / 2;
        double best = 0;
        for (int start = 0; start < count; start += n)
        {
            int end = Math.Min(count, start + n);
            double sum = 0;
            for (int i = start; i < end; i++) { double v = BitConverter.ToInt16(d, dataAt + 2 * i); sum += v * v; }
            double mean = sum / (end - start);
            if (mean > best) best = mean;
        }
        w.LoudestDbfs = best <= 0 ? -120.0 : 10.0 * Math.Log10(best / (32768.0 * 32768.0));
        return w;
    }

    public class StreamResult { public List<string> Data = new List<string>(); public double FirstChunkMs = -1; public double TotalMs; public int Status; public string Error; }

    // POST an OpenAI-style streaming request and collect the SSE "data:" payloads with timings.
    public static StreamResult PostSse(string url, string json, int timeoutSec)
    {
        StreamResult r = new StreamResult();
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json";
            req.Proxy = null;
            req.Timeout = timeoutSec * 1000;
            req.ReadWriteTimeout = timeoutSec * 1000;
            byte[] body = Encoding.UTF8.GetBytes(json);
            req.ContentLength = body.Length;
            using (Stream s = req.GetRequestStream()) { s.Write(body, 0, body.Length); }
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            {
                r.Status = (int)resp.StatusCode;
                using (StreamReader rd = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string line;
                    while ((line = rd.ReadLine()) != null)
                    {
                        if (!line.StartsWith("data:")) continue;
                        string p = line.Substring(5).Trim();
                        if (p == "[DONE]") break;
                        if (r.FirstChunkMs < 0) r.FirstChunkMs = sw.Elapsed.TotalMilliseconds;
                        r.Data.Add(p);
                    }
                }
            }
        }
        catch (WebException ex)
        {
            HttpWebResponse er = ex.Response as HttpWebResponse;
            if (er != null)
            {
                r.Status = (int)er.StatusCode;
                using (StreamReader rd = new StreamReader(er.GetResponseStream())) { r.Error = rd.ReadToEnd(); }
            }
            else r.Error = ex.Message;
        }
        r.TotalMs = sw.Elapsed.TotalMilliseconds;
        return r;
    }

    public static int GetStatus(string url, int timeoutMs)
    {
        try
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Proxy = null;
            req.Timeout = timeoutMs;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse()) { return (int)resp.StatusCode; }
        }
        catch (WebException ex)
        {
            HttpWebResponse er = ex.Response as HttpWebResponse;
            return er != null ? (int)er.StatusCode : 0;
        }
    }

    // Words for the word error rate: lower case, "2,300" -> "2300", punctuation dropped, decimal points kept.
    public static string[] Words(string s)
    {
        if (s == null) return new string[0];
        s = s.ToLowerInvariant();
        s = Regex.Replace(s, @"(?<=\d),(?=\d{3}\b)", "");
        s = Regex.Replace(s, @"\.(?!\d)", " ");
        s = Regex.Replace(s, @"[^a-z0-9.\s]", " ");
        return s.Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
    }

    public static double WordErrorRate(string expected, string got)
    {
        string[] a = Words(expected), b = Words(got);
        if (a.Length == 0) return b.Length == 0 ? 0.0 : 1.0;
        int[,] dp = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) dp[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) dp[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
                dp[i, j] = Math.Min(Math.Min(dp[i - 1, j] + 1, dp[i, j - 1] + 1), dp[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return dp[a.Length, b.Length] / (double)a.Length;
    }

    // The numbers in order, e.g. "12.4|35". A reading is only right when these match exactly.
    public static string Numbers(string s)
    {
        List<string> found = new List<string>();
        foreach (string w in Words(s)) foreach (Match m in Regex.Matches(w, @"\d+(?:\.\d+)?")) found.Add(m.Value);
        return string.Join("|", found.ToArray());
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int mciSendString(string command, StringBuilder ret, int retLen, IntPtr hwnd);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern bool mciGetErrorString(int error, StringBuilder text, int len);

    public static void Mci(string command)
    {
        int rc = mciSendString(command, null, 0, IntPtr.Zero);
        if (rc != 0)
        {
            StringBuilder sb = new StringBuilder(256);
            mciGetErrorString(rc, sb, sb.Capacity);
            throw new InvalidOperationException("Recording failed (" + command.Split(' ')[0] + "): " + sb.ToString());
        }
    }
}
'@
if (-not ('GseVoiceCheck' -as [type])) { Add-Type -TypeDefinition $helper -Language CSharp }

function Format-Num([double]$v, [int]$digits = 1) { return [math]::Round($v, $digits).ToString([Globalization.CultureInfo]::InvariantCulture) }

function Read-ClipInfo([string]$path) {
    return [GseVoiceCheck]::ReadWav([IO.File]::ReadAllBytes($path))
}

# --------------------------------------------------------------------------------------------- Record mode
function Start-Recording {
    [GseVoiceCheck]::Mci('open new type waveaudio alias gsevc')
    [GseVoiceCheck]::Mci('set gsevc time format ms bitspersample 16 channels 1 samplespersec 16000 bytespersec 32000 alignment 2')
    [GseVoiceCheck]::Mci('record gsevc')
}
function Stop-Recording([string]$path) {
    try {
        [GseVoiceCheck]::Mci('stop gsevc')
        [GseVoiceCheck]::Mci("save gsevc `"$path`"")
    } finally {
        try { [GseVoiceCheck]::Mci('close gsevc') } catch { }
    }
}

function Show-Level([string]$path) {
    $w = Read-ClipInfo $path
    if ($w.Error) { Write-Host "  Not usable: $($w.Error)" -ForegroundColor Red; return }
    $msg = "  {0} s, {1} kHz, loudest 100 ms = {2} dBFS" -f (Format-Num $w.Seconds), ($w.Rate / 1000), (Format-Num $w.LoudestDbfs)
    if ($w.LoudestDbfs -le -119) { Write-Host "$msg  <- DIGITAL SILENCE: microphone muted or the wrong default device" -ForegroundColor Red }
    elseif ($w.LoudestDbfs -lt $SilenceDbfs) { Write-Host "$msg  <- below $SilenceDbfs dBFS: the app would say 'No speech was heard'" -ForegroundColor Yellow }
    else { Write-Host $msg -ForegroundColor Green }
}

function Invoke-Record {
    if (-not $ClipsDir) { throw 'Give -ClipsDir: a new folder for this set of clips, e.g. .\clips\shop-noise-gloves' }
    New-Item -ItemType Directory -Force -Path $ClipsDir | Out-Null
    $dir = (Resolve-Path $ClipsDir).Path
    Write-Host "Recording into $dir from the DEFAULT recording device (Settings > System > Sound > Input)."
    Write-Host 'Hold the tablet the way a technician would. Say each line in your own words for the numbers ("twenty-three hundred" is fine).'
    Write-Host ''
    foreach ($p in $Phrases) {
        $wav = Join-Path $dir ($p.Name + '.wav')
        while ($true) {
            Write-Host "Say:  $($p.Text)" -ForegroundColor Cyan
            [void](Read-Host 'Press Enter, then speak')
            Start-Recording
            [void](Read-Host 'Recording... press Enter when you have finished')
            Stop-Recording $wav
            Show-Level $wav
            $again = Read-Host 'Enter = keep, r = record again, q = stop here'
            if ($again -eq 'q') { Set-Content -Path ([IO.Path]::ChangeExtension($wav, '.txt')) -Value $p.Text -Encoding UTF8; return }
            if ($again -ne 'r') { break }
        }
        Set-Content -Path ([IO.Path]::ChangeExtension($wav, '.txt')) -Value $p.Text -Encoding UTF8
    }
    $wav = Join-Path $dir ($RoomNoiseName + '.wav')
    Write-Host "Last: $RoomNoiseSeconds s of the room with NOBODY speaking (keep the shop noise going if that is the condition)." -ForegroundColor Cyan
    [void](Read-Host 'Press Enter to start')
    Start-Recording
    Start-Sleep -Seconds $RoomNoiseSeconds
    Stop-Recording $wav
    Show-Level $wav
    Set-Content -Path ([IO.Path]::ChangeExtension($wav, '.txt')) -Value '' -Encoding UTF8
    Write-Host "Done. Write the condition (room, noise source, gloves, speaker) in $dir\CONDITION.txt."
}

# --------------------------------------------------------------------------------------------- Run mode
function Get-MachineInfo {
    $cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
    $cs = Get-CimInstance Win32_ComputerSystem
    $os = Get-CimInstance Win32_OperatingSystem
    $bat = Get-CimInstance Win32_Battery -ErrorAction SilentlyContinue | Select-Object -First 1
    $power = 'no battery reported'
    if ($bat) { if ($bat.BatteryStatus -eq 2) { $power = 'on AC' } else { $power = "on battery ($($bat.EstimatedChargeRemaining) %)" } }
    $scheme = (powercfg /getactivescheme 2>$null) -join ' '
    return [ordered]@{
        computer        = "$($cs.Manufacturer) $($cs.Model)".Trim()
        cpu             = $cpu.Name.Trim()
        cores           = $cpu.NumberOfCores
        logical         = $cpu.NumberOfLogicalProcessors
        ram_gb          = [math]::Round($cs.TotalPhysicalMemory / 1GB, 1)
        free_ram_gb     = [math]::Round($os.FreePhysicalMemory * 1KB / 1GB, 2)
        os              = "$($os.Caption) $($os.Version)"
        power           = $power
        power_plan      = ($scheme -replace '^.*\(', '' -replace '\).*$', '')
    }
}

function Get-ListenerProcess([int]$port) {
    $c = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($c) { return Get-Process -Id $c.OwningProcess -ErrorAction SilentlyContinue }
    return $null
}

function Get-StreamText($result) {
    $text = New-Object System.Text.StringBuilder
    $timings = $null
    foreach ($d in $result.Data) {
        try { $j = $d | ConvertFrom-Json } catch { continue }
        if ($j.PSObject.Properties['timings']) { $timings = $j.timings }
        if ($j.PSObject.Properties['choices'] -and $j.choices) {
            $delta = $j.choices[0].delta
            if ($delta -and $delta.PSObject.Properties['content'] -and $delta.content) { [void]$text.Append($delta.content) }
        }
    }
    return @{ Text = $text.ToString(); Timings = $timings }
}

# Same cleanup as clean_transcript in transcribe.py.
function Format-Transcript([string]$t) {
    $t = (($t -split '\s+') | Where-Object { $_ }) -join ' '
    $t = $t -replace '^(?i:transcript(?:ion)?\s*:\s*)', ''
    $quotes = '"''' + [char]0x201C + [char]0x201D + [char]0x2018 + [char]0x2019
    if ($t.Length -ge 2 -and $quotes.Contains($t[0]) -and $quotes.Contains($t[$t.Length - 1])) { $t = $t.Substring(1, $t.Length - 2).Trim() }
    return $t
}

function New-TtsClips([string]$dir) {
    Add-Type -AssemblyName System.Speech
    $synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
    $fmt = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(16000, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen, [System.Speech.AudioFormat.AudioChannel]::Mono)
    $clips = @()
    $voices = @($synth.GetInstalledVoices() | Where-Object { $_.Enabled -and $_.VoiceInfo.Culture.Name -like 'en-*' })
    foreach ($v in $voices) {
        $synth.SelectVoice($v.VoiceInfo.Name)
        $short = ($v.VoiceInfo.Name -replace '^Microsoft\s+', '' -replace '\s+Desktop$', '' -replace '\W+', '-')
        foreach ($p in $Phrases) {
            $path = Join-Path $dir ("tts-$short-" + $p.Name + '.wav')
            $synth.SetOutputToWaveFile($path, $fmt)
            $synth.Speak($p.Text)
            $synth.SetOutputToNull()
            $clips += [pscustomobject]@{ Path = $path; Expected = $p.Text; Source = "windows voice: $short" }
        }
    }
    $synth.Dispose()
    return $clips
}

function Get-RealClips([string]$dir) {
    $clips = @()
    foreach ($wav in Get-ChildItem -Path $dir -Filter *.wav -Recurse | Sort-Object FullName) {
        $txt = [IO.Path]::ChangeExtension($wav.FullName, '.txt')
        $expected = $null
        if (Test-Path $txt) { $expected = ([IO.File]::ReadAllText($txt)).Trim() }
        $set = $wav.Directory.Name
        $clips += [pscustomobject]@{ Path = $wav.FullName; Expected = $expected; Source = "real: $set" }
    }
    return $clips
}

function Invoke-Run {
    New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
    $OutDir = (Resolve-Path $OutDir).Path
    $baseUrl = "http://127.0.0.1:$Port"
    $asrPrompt = 'Perform ASR.'
    if ($RepoRoot -and (Test-Path (Join-Path $RepoRoot 'ai-service\prompts\asr.md'))) { $asrPrompt = ([IO.File]::ReadAllText((Join-Path $RepoRoot 'ai-service\prompts\asr.md'))).Trim() }

    $machine = Get-MachineInfo
    Write-Host ("Machine: {0}, {1} ({2} cores / {3} threads), {4} GB RAM, {5}, {6}" -f $machine.computer, $machine.cpu, $machine.cores, $machine.logical, $machine.ram_gb, $machine.os, $machine.power)

    $files = [ordered]@{}
    foreach ($f in @(@('model', $Model), @('mmproj', $Mmproj))) {
        if ($f[1]) {
            if (-not (Test-Path $f[1])) { throw "$($f[0]) file not found: $($f[1])" }
            $fi = Get-Item $f[1]; $files[$f[0]] = [ordered]@{ name = $fi.Name; mb = [math]::Round($fi.Length / 1MB, 1) }
        }
    }

    # Start llama-server like the AI service does (ADR-012), or attach.
    $proc = $null; $started = $false; $loadSeconds = $null
    if ($LlamaServer) {
        if (Get-ListenerProcess $Port) { throw "Port $Port is already in use. Stop the AI service / llama-server first, or omit -LlamaServer to attach to it." }
        if (-not $Model -or -not $Mmproj) { throw 'Starting llama-server needs -Model and -Mmproj (speech to text needs the projector).' }
        $llamaArgs = @('--model', "`"$Model`"", '--mmproj', "`"$Mmproj`"", '--host', '127.0.0.1', '--port', $Port, '--ctx-size', $CtxSize, '--alias', 'lfm3-omni', '--reasoning', 'off')
        if ($Threads -gt 0) { $llamaArgs += @('--threads', $Threads) }
        $llamaArgs += $ExtraArgs
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $proc = Start-Process -FilePath $LlamaServer -ArgumentList $llamaArgs -PassThru -WindowStyle Hidden `
            -RedirectStandardOutput (Join-Path $OutDir 'llama-server.out.log') -RedirectStandardError (Join-Path $OutDir 'llama-server.err.log')
        $started = $true
        Write-Host "Started llama-server (pid $($proc.Id)); waiting for the model to load..."
        while ($true) {
            if ($proc.HasExited) { throw "llama-server exited with code $($proc.ExitCode). See $OutDir\llama-server.err.log" }
            if ([GseVoiceCheck]::GetStatus("$baseUrl/health", 2000) -eq 200) { break }
            if ($sw.Elapsed.TotalSeconds -gt $LoadTimeoutSec) { throw "The model did not load within $LoadTimeoutSec s." }
            Start-Sleep -Milliseconds 250
        }
        $loadSeconds = $sw.Elapsed.TotalSeconds
        Write-Host ("Model ready after {0} s" -f (Format-Num $loadSeconds))
    } else {
        if ([GseVoiceCheck]::GetStatus("$baseUrl/health", 3000) -ne 200) { throw "Nothing ready on $baseUrl. Give -LlamaServer, -Model and -Mmproj to start one." }
        $proc = Get-ListenerProcess $Port
        Write-Host "Attached to the server on port $Port (load time not measured)."
    }

    $results = @()
    $minFreeMb = [double]::MaxValue
    $wsAfterLoadMb = $null
    try {
        if ($proc) { $proc.Refresh(); $wsAfterLoadMb = [math]::Round($proc.WorkingSet64 / 1MB, 1) }

        $clips = @()
        if (-not $SkipTtsClips) {
            $ttsDir = Join-Path $OutDir 'tts-clips'; New-Item -ItemType Directory -Force -Path $ttsDir | Out-Null
            $clips += New-TtsClips $ttsDir
        }
        if ($ClipsDir) { $clips += Get-RealClips $ClipsDir }
        if (-not $clips) { throw 'No clips: give -ClipsDir with recorded clips, or drop -SkipTtsClips.' }

        # One warm-up turn so the first clip is not charged for cold caches.
        $warm = $clips[0]
        $b64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($warm.Path))
        $body = @{ model = 'lfm3-omni'; temperature = 0; stream = $true; messages = @(@{ role = 'system'; content = $asrPrompt }, @{ role = 'user'; content = @(@{ type = 'input_audio'; input_audio = @{ data = $b64; format = 'wav' } }) }) } | ConvertTo-Json -Depth 8 -Compress
        Write-Host 'Warm-up turn...'
        $wr = [GseVoiceCheck]::PostSse("$baseUrl/v1/chat/completions", $body, $RequestTimeoutSec)
        $warmSeconds = $wr.TotalMs / 1000.0
        if ($wr.Status -ne 200) { throw "The server refused the audio turn ($($wr.Status)): $($wr.Error)" }

        $i = 0
        foreach ($c in $clips) {
            $i++
            $w = Read-ClipInfo $c.Path
            $row = [ordered]@{
                clip = [IO.Path]::GetFileNameWithoutExtension($c.Path); source = $c.Source; expected = $c.Expected
                seconds = $null; level_dbfs = $null; outcome = $null; transcript = $null; model_s = $null; first_chunk_s = $null
                rtf = $null; wer = $null; numbers_expected = $null; numbers_got = $null; numbers_ok = $null; prompt_tokens = $null; predicted_tokens = $null
            }
            if ($w.Error) { $row.outcome = "not usable: $($w.Error)"; $results += [pscustomobject]$row; continue }
            $row.seconds = [math]::Round($w.Seconds, 2); $row.level_dbfs = [math]::Round($w.LoudestDbfs, 1)
            if ($w.Seconds -lt $MinSeconds) { $row.outcome = 'refused: too short' }
            elseif ($w.Seconds -gt $MaxSeconds + 0.5) { $row.outcome = 'refused: too long' }
            elseif ($w.LoudestDbfs -lt $SilenceDbfs) { $row.outcome = 'no speech heard (below silence level, not sent)'; $row.transcript = '' }
            else {
                $b64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($c.Path))
                $body = @{ model = 'lfm3-omni'; temperature = 0; stream = $true; messages = @(@{ role = 'system'; content = $asrPrompt }, @{ role = 'user'; content = @(@{ type = 'input_audio'; input_audio = @{ data = $b64; format = 'wav' } }) }) } | ConvertTo-Json -Depth 8 -Compress
                $r = [GseVoiceCheck]::PostSse("$baseUrl/v1/chat/completions", $body, $RequestTimeoutSec)
                $row.model_s = [math]::Round($r.TotalMs / 1000.0, 2)
                if ($r.FirstChunkMs -ge 0) { $row.first_chunk_s = [math]::Round($r.FirstChunkMs / 1000.0, 2) }
                $row.rtf = [math]::Round(($r.TotalMs / 1000.0) / $w.Seconds, 2)
                if ($r.Status -ne 200) { $row.outcome = "error $($r.Status): $($r.Error)" }
                else {
                    $st = Get-StreamText $r
                    if ($st.Timings) {
                        if ($st.Timings.PSObject.Properties['prompt_n']) { $row.prompt_tokens = $st.Timings.prompt_n }
                        if ($st.Timings.PSObject.Properties['predicted_n']) { $row.predicted_tokens = $st.Timings.predicted_n }
                    }
                    $t = Format-Transcript $st.Text
                    $row.transcript = $t
                    if (-not $t) { $row.outcome = 'empty transcript' }
                    elseif (($t -split '\s+').Count -gt ($MaxWordsPerSecond * $w.Seconds + $WordSlack)) { $row.outcome = 'refused: runaway transcript (the model answered)' }
                    else { $row.outcome = 'transcribed' }
                }
            }
            if ($null -ne $c.Expected) {
                $got = ''; if ($row.outcome -eq 'transcribed') { $got = $row.transcript }
                if ($c.Expected -eq '') {
                    # Room noise: anything at all is the model hearing words that were not said.
                    $row.numbers_ok = ($got -eq '')
                    if ($got -ne '') { $row.outcome = 'HEARD WORDS IN ROOM NOISE' }
                } else {
                    $row.wer = [math]::Round([GseVoiceCheck]::WordErrorRate($c.Expected, $got), 2)
                    $row.numbers_expected = [GseVoiceCheck]::Numbers($c.Expected)
                    $row.numbers_got = [GseVoiceCheck]::Numbers($got)
                    $row.numbers_ok = ($row.numbers_expected -eq $row.numbers_got)
                }
            }
            $free = (Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1KB
            if ($free -lt $minFreeMb) { $minFreeMb = $free }
            $results += [pscustomobject]$row
            $mark = ''; if ($row.numbers_ok -eq $false) { $mark = '  <- NUMBERS WRONG' }
            Write-Host ("[{0}/{1}] {2,-34} {3,5} s audio  {4,6} s model  {5}: {6}{7}" -f $i, $clips.Count, $row.clip, $row.seconds, $row.model_s, $row.outcome, $row.transcript, $mark)
        }

        # Optional photo-inspection timing (7.4), shrunk to 1024 px like the app does.
        $vision = $null
        if ($Image) {
            Add-Type -AssemblyName System.Drawing
            $img = [Drawing.Image]::FromFile((Resolve-Path $Image).Path)
            try {
                $scale = [math]::Min(1.0, 1024.0 / [math]::Max($img.Width, $img.Height))
                $bmp = New-Object Drawing.Bitmap ([int]($img.Width * $scale)), ([int]($img.Height * $scale))
                $g = [Drawing.Graphics]::FromImage($bmp); $g.InterpolationMode = 'HighQualityBicubic'; $g.DrawImage($img, 0, 0, $bmp.Width, $bmp.Height); $g.Dispose()
                $ms = New-Object IO.MemoryStream; $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Jpeg); $bmp.Dispose()
                $jpeg = $ms.ToArray()
            } finally { $img.Dispose() }
            $visionPrompt = 'Describe what this photo shows.'
            if ($RepoRoot -and (Test-Path (Join-Path $RepoRoot 'ai-service\prompts\vision.md'))) { $visionPrompt = [IO.File]::ReadAllText((Join-Path $RepoRoot 'ai-service\prompts\vision.md')) }
            $body = @{ model = 'lfm3-omni'; temperature = 0; stream = $true; messages = @(@{ role = 'system'; content = $visionPrompt }, @{ role = 'user'; content = @(@{ type = 'image_url'; image_url = @{ url = 'data:image/jpeg;base64,' + [Convert]::ToBase64String($jpeg) } }, @{ type = 'text'; text = 'Describe this photo.' }) }) } | ConvertTo-Json -Depth 8 -Compress
            Write-Host 'Photo inspection turn...'
            $r = [GseVoiceCheck]::PostSse("$baseUrl/v1/chat/completions", $body, $RequestTimeoutSec)
            $st = Get-StreamText $r
            $vision = [ordered]@{ image = (Split-Path $Image -Leaf); jpeg_kb = [math]::Round($jpeg.Length / 1KB); status = $r.Status; total_s = [math]::Round($r.TotalMs / 1000.0, 1); first_chunk_s = [math]::Round($r.FirstChunkMs / 1000.0, 1); text = $st.Text; error = $r.Error }
            Write-Host ("  {0} s, status {1}" -f $vision.total_s, $vision.status)
            $free = (Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1KB
            if ($free -lt $minFreeMb) { $minFreeMb = $free }
        }

        $peakMb = $null; $wsEndMb = $null
        if ($proc) { $proc.Refresh(); $peakMb = [math]::Round($proc.PeakWorkingSet64 / 1MB, 1); $wsEndMb = [math]::Round($proc.WorkingSet64 / 1MB, 1) }
    } finally {
        if ($started -and $proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
    }

    # ---- Summary
    $sent = @($results | Where-Object { $null -ne $_.model_s -and $_.outcome -eq 'transcribed' })
    function Get-Median($vals) { $s = @($vals | Sort-Object); if (-not $s) { return $null }; $m = [int][math]::Floor($s.Count / 2); if ($s.Count % 2) { return $s[$m] }; return ($s[$m - 1] + $s[$m]) / 2 }
    $real = @($results | Where-Object { $_.source -like 'real:*' })
    $summary = [ordered]@{
        label = $Label; when = (Get-Date).ToString('yyyy-MM-dd HH:mm'); machine = $machine; files = $files
        llama = [ordered]@{ started_here = $started; load_s = $(if ($null -ne $loadSeconds) { [math]::Round($loadSeconds, 1) } else { $null }); threads = $(if ($Threads -gt 0) { $Threads } else { 'llama.cpp default' }); ctx_size = $CtxSize
                            working_set_after_load_mb = $wsAfterLoadMb; working_set_end_mb = $wsEndMb; peak_working_set_mb = $peakMb }
        min_free_ram_mb = $(if ($minFreeMb -lt [double]::MaxValue) { [math]::Round($minFreeMb) } else { $null })
        warmup_s = [math]::Round($warmSeconds, 1)
        asr = [ordered]@{
            clips = $results.Count; transcribed = $sent.Count
            median_model_s = $(if ($sent) { [math]::Round((Get-Median ($sent | ForEach-Object { $_.model_s })), 2) } else { $null })
            max_model_s = $(if ($sent) { ($sent | Measure-Object model_s -Maximum).Maximum } else { $null })
            median_rtf = $(if ($sent) { [math]::Round((Get-Median ($sent | ForEach-Object { $_.rtf })), 2) } else { $null })
            numbers_wrong = @($results | Where-Object { $_.numbers_ok -eq $false } | ForEach-Object { $_.clip + ' (' + $_.source + ')' })
            real_clips = $real.Count
            real_median_wer = $(if ($real) { $w = @($real | Where-Object { $null -ne $_.wer } | ForEach-Object { $_.wer }); if ($w) { [math]::Round((Get-Median $w), 2) } else { $null } } else { $null })
        }
        vision = $vision
        clips = $results
    }
    $summary | ConvertTo-Json -Depth 8 | Set-Content -Path (Join-Path $OutDir 'results.json') -Encoding UTF8

    $md = New-Object System.Collections.Generic.List[string]
    $md.Add("# 7.5d voice check - $($summary.when)"); $md.Add('')
    if ($Label) { $md.Add("Condition: $Label"); $md.Add('') }
    $md.Add("- Machine: $($machine.computer), $($machine.cpu) ($($machine.cores) cores / $($machine.logical) threads), $($machine.ram_gb) GB RAM, $($machine.os), $($machine.power), plan: $($machine.power_plan)")
    foreach ($k in $files.Keys) { $md.Add("- $k`: $($files[$k].name) ($($files[$k].mb) MB)") }
    $loadText = 'not measured (attached)'; if ($null -ne $summary.llama.load_s) { $loadText = "$($summary.llama.load_s) s" }
    $md.Add("- llama-server: load $loadText, working set after load $wsAfterLoadMb MB, peak $peakMb MB; lowest free RAM during the run $($summary.min_free_ram_mb) MB; threads $($summary.llama.threads)")
    $md.Add("- Speech to text: $($sent.Count) of $($results.Count) clips transcribed; median $($summary.asr.median_model_s) s per clip (max $($summary.asr.max_model_s) s), median $($summary.asr.median_rtf) x the clip length; warm-up $($summary.warmup_s) s")
    if ($real) { $md.Add("- Real clips: $($real.Count), median word error rate $($summary.asr.real_median_wer)") }
    if ($summary.asr.numbers_wrong.Count) { $md.Add("- **Numbers wrong:** " + ($summary.asr.numbers_wrong -join ', ')) } else { $md.Add('- Numbers: every clip with a number came back with the same number') }
    if ($vision) { $md.Add("- Photo inspection: $($vision.image) ($($vision.jpeg_kb) KB JPEG) took $($vision.total_s) s (status $($vision.status))") }
    $md.Add(''); $md.Add('| Clip | Source | Audio s | Level dBFS | Model s | x audio | WER | Numbers | Outcome | Transcript |'); $md.Add('|---|---|---|---|---|---|---|---|---|---|')
    foreach ($r in $results) {
        $num = ''; if ($r.numbers_ok -eq $true) { $num = 'ok' } elseif ($r.numbers_ok -eq $false) { $num = "**$($r.numbers_got) (want $($r.numbers_expected))**" }
        $md.Add(("| {0} | {1} | {2} | {3} | {4} | {5} | {6} | {7} | {8} | {9} |" -f $r.clip, $r.source, $r.seconds, $r.level_dbfs, $r.model_s, $r.rtf, $r.wer, $num, $r.outcome, ($r.transcript -replace '\|', '/')))
    }
    if ($vision) { $md.Add(''); $md.Add('## Photo inspection answer'); $md.Add(''); $md.Add($vision.text) }
    $md | Set-Content -Path (Join-Path $OutDir 'summary.md') -Encoding UTF8
    Write-Host ''
    Write-Host "Results: $OutDir\summary.md and results.json"
}

if ($Mode -eq 'Record') { Invoke-Record } else { Invoke-Run }
