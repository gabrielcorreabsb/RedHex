<#
.SYNOPSIS
    Summarises one benchmark run: frame times (PresentMon CSV and/or the
    runtime's own frame-time CSV) and the per-frame log lines of a run.

.DESCRIPTION
    Reads any of:
      -PresentMon  CSV written by PresentMon 2.x (FrameTime, CPUBusy, GPUBusy,
                   DisplayedTime) or 1.x (MsBetweenPresents).
      -FrameTimes  CSV written by the runtime with REDHEX_FRAME_TIMES_FILE
                   (elapsed_s,dt_ms,draws).
      -Log         Log written with REDHEX_LOG_FILE.

    The first -SkipSeconds of every source are dropped (warm-up).

    Log lines are grouped into families: the text with every number replaced
    by '#'. For each family the script reports how often it appeared and the
    mean and p95 of every number in it, so it keeps working when a log line
    gains or loses a field. The families named in $KeyPatterns are printed in
    the Markdown summary; every family goes to <Out>-log.csv.

    Writes <Out>.md (summary table) and <Out>-log.csv. Nothing leaves the
    machine; keep raw captures out of the repository (docs/asset-policy.md).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\measure-parse.ps1 `
        -Label "base" -PresentMon run1-pm.csv -Log run1.log -Out results\base-1
#>
[CmdletBinding()]
param(
    [string]$Label = "run",
    [string]$PresentMon,
    [string]$FrameTimes,
    [string]$Log,
    [double]$SkipSeconds = 60,
    [string]$ProcessName = "redhex.exe",
    [Parameter(Mandatory = $true)][string]$Out
)

$ErrorActionPreference = "Stop"
$inv = [System.Globalization.CultureInfo]::InvariantCulture

# Families shown in the summary (regex over the family text).
$KeyPatterns = @(
    '^# fps, # ms/frame',
    '^present pacing:',
    '^preparing per frame, the submitting thread',
    '^the sending thread''s part of the preparing',
    '^the thread that sends prepared submissions',
    '^submissions sent ahead per frame',
    '^of the waiting for the card in settles',
    '^the relay per frame',
    '^write-watch askings',
    '^memory: ',
    '^memory owners:',
    '^memory let go since the start'
)

function Get-Stats([double[]]$v) {
    if (-not $v -or $v.Count -eq 0) { return $null }
    $s = [double[]]($v | Sort-Object)
    $n = $s.Count
    $pct = { param($p) $s[[math]::Min($n - 1, [math]::Max(0, [math]::Ceiling($p * $n) - 1))] }
    $mean = ($s | Measure-Object -Average).Average
    [pscustomobject]@{
        N    = $n
        Mean = $mean
        P50  = & $pct 0.50
        P95  = & $pct 0.95
        P99  = & $pct 0.99
        Max  = $s[$n - 1]
    }
}

function Format-Num([double]$x, [int]$d = 2) { $x.ToString("F$d", $inv) }

function Get-FrameSummary([double[]]$ms, [string]$source) {
    $st = Get-Stats $ms
    if (-not $st) { return $null }
    [pscustomobject]@{
        Source   = $source
        Frames   = $st.N
        AvgFps   = 1000.0 / $st.Mean
        MeanMs   = $st.Mean
        P50Ms    = $st.P50
        P95Ms    = $st.P95
        P99Ms    = $st.P99
        Low1Fps  = 1000.0 / $st.P99
        MaxMs    = $st.Max
        Over50   = @($ms | Where-Object { $_ -gt 50 }).Count
        Over100  = @($ms | Where-Object { $_ -gt 100 }).Count
    }
}

function Get-Column($rows, [string[]]$names) {
    if (-not $rows) { return $null }
    $have = $rows[0].PSObject.Properties.Name
    foreach ($n in $names) { if ($have -contains $n) { return $n } }
    return $null
}

function ConvertTo-Doubles($rows, [string]$col) {
    $out = New-Object System.Collections.Generic.List[double]
    foreach ($r in $rows) {
        $d = 0.0
        if ([double]::TryParse([string]$r.$col, [System.Globalization.NumberStyles]::Float, $inv, [ref]$d) -and $d -gt 0) {
            $out.Add($d)
        }
    }
    return $out.ToArray()
}

$dir = Split-Path -Parent $Out
if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }

$md = New-Object System.Collections.Generic.List[string]
$md.Add("# Measurement: $Label")
$md.Add("")
$md.Add("Warm-up dropped: first $SkipSeconds s of each source.")
$md.Add("")
$frameRows = @()
$busyRows = @()

# --- PresentMon ---------------------------------------------------------
if ($PresentMon) {
    $rows = @(Import-Csv -LiteralPath $PresentMon)
    $appCol = Get-Column $rows @('Application', 'ProcessName')
    if ($appCol) { $rows = @($rows | Where-Object { $_.$appCol -ieq $ProcessName }) }
    $timeCol = Get-Column $rows @('CPUStartTime', 'TimeInSeconds')
    if ($timeCol -and $rows.Count -gt 0) {
        $t0 = [double]::Parse($rows[0].$timeCol, $inv)
        # CPUStartTime is in ms in PresentMon 2.x, TimeInSeconds in s in 1.x.
        $scale = if ($timeCol -eq 'CPUStartTime') { 1000.0 } else { 1.0 }
        $rows = @($rows | Where-Object { ([double]::Parse($_.$timeCol, $inv) - $t0) / $scale -ge $SkipSeconds })
    }
    $ftCol = Get-Column $rows @('FrameTime', 'MsBetweenPresents')
    if ($ftCol) {
        $frameRows += Get-FrameSummary (ConvertTo-Doubles $rows $ftCol) "PresentMon $ftCol"
    }
    $dispCol = Get-Column $rows @('DisplayedTime', 'MsBetweenDisplayChange')
    if ($dispCol) {
        $frameRows += Get-FrameSummary (ConvertTo-Doubles $rows $dispCol) "PresentMon $dispCol"
    }
    foreach ($c in @('CPUBusy', 'CPUWait', 'GPUBusy', 'GPUWait', 'GPUTime')) {
        if (Get-Column $rows @($c)) {
            $st = Get-Stats (ConvertTo-Doubles $rows $c)
            if ($st) { $busyRows += [pscustomobject]@{ Metric = $c; Mean = $st.Mean; P95 = $st.P95 } }
        }
    }
}

# --- Runtime frame-time CSV ---------------------------------------------
if ($FrameTimes) {
    $rows = @(Import-Csv -LiteralPath $FrameTimes | Where-Object { [double]::Parse($_.elapsed_s, $inv) -ge $SkipSeconds })
    $frameRows += Get-FrameSummary (ConvertTo-Doubles $rows 'dt_ms') "runtime dt_ms"
    $st = Get-Stats (ConvertTo-Doubles $rows 'draws')
    if ($st) { $busyRows += [pscustomobject]@{ Metric = 'draws/frame'; Mean = $st.Mean; P95 = $st.P95 } }
}

if ($frameRows.Count -gt 0) {
    $md.Add("## Frame times")
    $md.Add("")
    $md.Add("| Source | Frames | Avg FPS | Mean ms | p50 ms | p95 ms | p99 ms | 1% low FPS | Max ms | >50 ms | >100 ms |")
    $md.Add("|---|---|---|---|---|---|---|---|---|---|---|")
    foreach ($r in $frameRows) {
        $md.Add("| $($r.Source) | $($r.Frames) | $(Format-Num $r.AvgFps 1) | $(Format-Num $r.MeanMs) | $(Format-Num $r.P50Ms) | $(Format-Num $r.P95Ms) | $(Format-Num $r.P99Ms) | $(Format-Num $r.Low1Fps 1) | $(Format-Num $r.MaxMs 1) | $($r.Over50) | $($r.Over100) |")
    }
    $md.Add("")
}
if ($busyRows.Count -gt 0) {
    $md.Add("| Metric | Mean | p95 |")
    $md.Add("|---|---|---|")
    foreach ($r in $busyRows) { $md.Add("| $($r.Metric) | $(Format-Num $r.Mean) | $(Format-Num $r.P95) |") }
    $md.Add("")
}

# --- Log families -------------------------------------------------------
if ($Log) {
    $prefix = [regex]'^(?<ts>\d{4}-\d\d-\d\dT[\d:.]+Z?)\s+(?<lvl>TRACE|DEBUG|INFO|WARN|ERROR)\s+(?<target>[\w:]+):\s(?<msg>.*)$'
    $number = [regex]'(?<![A-Za-z_\d.])-?\d+(?:\.\d+)?'
    $families = @{}
    $order = New-Object System.Collections.Generic.List[string]
    $t0 = $null
    foreach ($line in [System.IO.File]::ReadLines((Resolve-Path -LiteralPath $Log))) {
        $m = $prefix.Match($line)
        if (-not $m.Success) { continue }
        $ts = [datetime]::MinValue
        if ([datetime]::TryParse($m.Groups['ts'].Value, $inv, [System.Globalization.DateTimeStyles]::AdjustToUniversal, [ref]$ts)) {
            if ($null -eq $t0) { $t0 = $ts }
            if (($ts - $t0).TotalSeconds -lt $SkipSeconds) { continue }
        }
        $msg = $m.Groups['msg'].Value
        $key = $number.Replace($msg, '#')
        $values = @($number.Matches($msg) | ForEach-Object { [double]::Parse($_.Value, $inv) })
        if (-not $families.ContainsKey($key)) {
            $families[$key] = New-Object System.Collections.Generic.List[object]
            $order.Add($key)
        }
        $families[$key].Add($values)
    }

    $csv = New-Object System.Collections.Generic.List[object]
    foreach ($key in $order) {
        $samples = $families[$key]
        $width = ($samples | ForEach-Object { $_.Count } | Measure-Object -Maximum).Maximum
        $means = @(); $p95s = @()
        for ($i = 0; $i -lt $width; $i++) {
            $col = [double[]]@($samples | Where-Object { $_.Count -gt $i } | ForEach-Object { $_[$i] })
            $st = Get-Stats $col
            $means += (Format-Num $st.Mean)
            $p95s += (Format-Num $st.P95)
        }
        $csv.Add([pscustomobject]@{
            Count  = $samples.Count
            Family = $key
            Mean   = ($means -join ' ')
            P95    = ($p95s -join ' ')
        })
    }
    $csv | Export-Csv -LiteralPath "$Out-log.csv" -NoTypeInformation -Encoding UTF8

    $md.Add("## Per-frame log lines")
    $md.Add("")
    $md.Add("Each family's numbers in order of appearance: mean (p95). Full list: ``$(Split-Path -Leaf "$Out-log.csv")``.")
    $md.Add("")
    foreach ($row in $csv) {
        if (-not ($KeyPatterns | Where-Object { $row.Family -match $_ })) { continue }
        $means = $row.Mean -split ' '
        $p95s = $row.P95 -split ' '
        $pieces = $row.Family -split '#'
        $sb = New-Object System.Text.StringBuilder
        for ($k = 0; $k -lt $pieces.Count; $k++) {
            [void]$sb.Append($pieces[$k])
            if ($k -lt $pieces.Count - 1) { [void]$sb.Append("$($means[$k]) ($($p95s[$k]))") }
        }
        $filled = $sb.ToString()
        $md.Add("- ($($row.Count)x) $filled")
    }
    $md.Add("")
}

$md | Out-File -LiteralPath "$Out.md" -Encoding utf8
Write-Host "Wrote $Out.md"
if ($Log) { Write-Host "Wrote $Out-log.csv" }
