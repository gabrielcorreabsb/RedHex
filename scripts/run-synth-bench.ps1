<#
.SYNOPSIS
    Runs RedHex's synthetic benchmarks (clean-room inputs made in code) one
    at a time and writes results.json and summary.md.

.DESCRIPTION
    Each benchmark prints one or more lines of the form

      BENCH suite=<suite> name=<id> kind=<cpu|gpu|mem> baseline=<n> candidate=<n>
            unit=<u> delta_pct=<n> spread_pct=<n> ok=<true|false> note=<text>

    The runner collects them, gives each a verdict and exits 1 when any
    benchmark fails (a non-zero exit, or ok=false that is not a skip).

    Verdicts: PASS; SKIP (note=skipped_unsupported: the adapter lacks the
    feature); WARN (spread above 25 %, or with -Compare a result more than
    5 % worse than before); FAIL (ok=false).

    Synthetic gains never replace the Smoke A/B of docs/measurement.md.

.PARAMETER Suite
    all, rdna4-core, shader-v8, indirect, formats or xmem.

.PARAMETER DebugLayer
    Runs the GPU benchmarks under the D3D12 debug layer
    (REDHEX_TEST_D3D_DEBUG=1); any error it reports fails the benchmark.

.PARAMETER Compare
    A results.json of an earlier run: each candidate is compared with the
    candidate of the same suite and name there.

.PARAMETER Out
    Output folder (default runs\synth-<yyyyMMdd-HHmmss>).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\run-synth-bench.ps1 -Suite all -DebugLayer
#>
[CmdletBinding()]
param(
    [ValidateSet('all', 'rdna4-core', 'shader-v8', 'indirect', 'formats', 'xmem')]
    [string]$Suite = 'all',
    [switch]$DebugLayer,
    [string]$Compare,
    [string]$Out
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

if (-not $Out) {
    $Out = Join-Path $repo ('runs\synth-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}

# Nothing else may build or run against the shared target directory.
$busy = @(Get-Process -Name redhex, cargo, rustc -ErrorAction SilentlyContinue)
if ($busy.Count -gt 0) {
    $names = ($busy | ForEach-Object { $_.Name + '(' + $_.Id + ')' }) -join ', '
    Write-Error "refusing to run: already running: $names"
    exit 1
}

$target = $env:CARGO_TARGET_DIR
if (-not $target) {
    $target = Join-Path $repo 'target'
}

# The D3D12 Agility runtime (SDK 1.618+: GPU upload heaps, tight alignment)
# next to the release binaries; a copy in <repo>\D3D12\ is used if present.
$agility = Join-Path $target 'release\D3D12\D3D12Core.dll'
$agilityState = 'present'
if (-not (Test-Path $agility)) {
    $local = Join-Path $repo 'D3D12\D3D12Core.dll'
    if (Test-Path $local) {
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $agility) | Out-Null
        Copy-Item -Path (Join-Path $repo 'D3D12\*') -Destination (Split-Path -Parent $agility) -Force
        $agilityState = 'copied from D3D12\'
        Write-Host "Agility SDK: copied D3D12\ to $(Split-Path -Parent $agility)"
    } else {
        $agilityState = 'missing'
        Write-Warning "Agility SDK: $agility is missing; run 'cargo xtask agility' (features of SDK 1.618+ may be reported unsupported)."
    }
}
$rga = Get-Command rga.exe -ErrorAction SilentlyContinue

$dxil = Join-Path $repo '.refs\tools\dxc\bin\x64\dxil.dll'
if (Test-Path $dxil) {
    $env:REDHEX_DXIL = $dxil
}

New-Item -ItemType Directory -Force -Path $Out | Out-Null

# Metadata of the run.
function Get-GitText([string[]]$GitArgs) {
    $text = & git @GitArgs 2>$null
    if ($LASTEXITCODE -ne 0) { return '' }
    return ($text -join "`n").Trim()
}
$gpus = @(Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue)
$gpuText = ($gpus | ForEach-Object { $_.Name }) -join '; '
$driverText = ($gpus | ForEach-Object { $_.DriverVersion }) -join '; '
$os = Get-CimInstance Win32_OperatingSystem -ErrorAction SilentlyContinue
$cpu = Get-CimInstance Win32_Processor -ErrorAction SilentlyContinue | Select-Object -First 1
$status = Get-GitText @('status', '--porcelain')
$meta = [ordered]@{
    timestamp = (Get-Date).ToString('o')
    commit    = Get-GitText @('rev-parse', '--short', 'HEAD')
    dirty     = ($status.Length -gt 0)
    gpu       = $gpuText
    driver    = $driverText
    os        = if ($os) { $os.Caption + ' ' + $os.Version } else { '' }
    cpu       = if ($cpu) { $cpu.Name.Trim() } else { '' }
    suite     = $Suite
    debug     = [bool]$DebugLayer
    dxil      = [bool]$env:REDHEX_DXIL
    agility   = $agilityState
    rga       = [bool]$rga
    banner    = ''
}

# The benchmarks: suite, how they run, and whether they use the GPU.
$cargoTest = @('test', '--release', '--offline', '--locked')
$tail = @('--', '--ignored', '--nocapture', '--test-threads=1', '--exact')
$benches = @(
    @{ suite = 'formats'; gpu = $false; args = @('run', '--release', '--offline', '--locked', '-p', 'redhex-formats', '--example', 'texture_copy_bench') },
    @{ suite = 'formats'; gpu = $false; args = @('run', '--release', '--offline', '--locked', '-p', 'redhex-formats', '--example', 'texture_layout_bench') },
    @{ suite = 'shader-v8'; gpu = $false; args = @('bench', '--offline', '--locked', '-p', 'redhex-shader', '--bench', 'guard_runs') },
    @{ suite = 'indirect'; gpu = $true; args = $cargoTest + @('-p', 'redhex-gpu', '--lib', 'indirect::bench::bench_indirect_draw_barriers') + $tail },
    @{ suite = 'rdna4-core'; gpu = $false; args = $cargoTest + @('-p', 'redhex-gpu', '--lib', 'synth_bench::constring::bench_constring_ring_cpu') + $tail },
    @{ suite = 'rdna4-core'; gpu = $true; args = $cargoTest + @('-p', 'redhex-gpu', '--lib', 'synth_bench::constring::bench_constring_gpu_upload') + $tail },
    @{ suite = 'rdna4-core'; gpu = $true; args = $cargoTest + @('-p', 'redhex-gpu', '--lib', 'synth_bench::enhanced::bench_enhanced_card_list') + $tail },
    @{ suite = 'rdna4-core'; gpu = $true; args = $cargoTest + @('-p', 'redhex-gpu', '--lib', 'synth_bench::tight_alignment::bench_tight_committed_buffers') + $tail },
    @{ suite = 'rdna4-core'; gpu = $false; args = $cargoTest + @('-p', 'redhex-gpu', '--lib', 'synth_bench::tight_alignment::bench_pool_ranges_best_fit') + $tail },
    @{ suite = 'rdna4-core'; gpu = $true; args = $cargoTest + @('-p', 'redhex-gpu', '--lib', 'synth_bench::root_sig::bench_root_sig_layout') + $tail },
    @{ suite = 'shader-v8'; gpu = $true; args = $cargoTest + @('-p', 'redhex-gpu', '--lib', 'synth_bench::shader_v8::bench_shader_v8_wave_range') + $tail },
    @{ suite = 'shader-v8'; gpu = $false; args = $cargoTest + @('-p', 'redhex-gpu', '--lib', 'synth_bench::shader_v8::bench_shader_cache_key') + $tail },
    @{ suite = 'xmem'; gpu = $false; args = $cargoTest + @('-p', 'redhex-hle', '--lib', 'modules::xmem::bench_window_walk') + $tail }
)
if ($Suite -ne 'all') {
    $benches = @($benches | Where-Object { $_.suite -eq $Suite })
}

$pattern = '^BENCH suite=(\S+) name=(\S+) kind=(\S+) baseline=(\S+) candidate=(\S+) unit=(\S+) delta_pct=(\S+) spread_pct=(\S+) ok=(true|false) note=(.*)$'
$results = New-Object System.Collections.ArrayList
$failed = $false
$log = Join-Path $Out 'bench.log'
$inv = [Globalization.CultureInfo]::InvariantCulture

foreach ($b in $benches) {
    $label = $b.args -join ' '
    Write-Host "== cargo $label"
    if ($b.gpu -and $DebugLayer) {
        $env:REDHEX_TEST_D3D_DEBUG = '1'
    } else {
        Remove-Item Env:\REDHEX_TEST_D3D_DEBUG -ErrorAction SilentlyContinue
    }
    # cargo writes its progress to stderr: keep it out of the error stream.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $lines = & cargo @($b.args) 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    $ErrorActionPreference = $previous
    Add-Content -Path $log -Value (@("== cargo $label") + $lines + @("== exit $code")) -Encoding utf8
    $found = 0
    foreach ($l in $lines) {
        if (-not $meta.banner -and $l -match '(GPU .* VendorId .*)$') { $meta.banner = $Matches[1].Trim() }
        $m = [regex]::Match($l.Trim(), $pattern)
        if (-not $m.Success) { continue }
        $found++
        $r = [ordered]@{
            suite      = $m.Groups[1].Value
            name       = $m.Groups[2].Value
            kind       = $m.Groups[3].Value
            baseline   = [double]::Parse($m.Groups[4].Value, $inv)
            candidate  = [double]::Parse($m.Groups[5].Value, $inv)
            unit       = $m.Groups[6].Value
            delta_pct  = [double]::Parse($m.Groups[7].Value, $inv)
            spread_pct = [double]::Parse($m.Groups[8].Value, $inv)
            ok         = ($m.Groups[9].Value -eq 'true')
            note       = $m.Groups[10].Value.Trim()
            exit_code  = $code
        }
        [void]$results.Add($r)
    }
    if ($code -ne 0 -or $found -eq 0) {
        Write-Host "   exit $code, $found BENCH line(s): FAIL" -ForegroundColor Red
        $failed = $true
        if ($found -eq 0) {
            [void]$results.Add([ordered]@{
                suite = $b.suite; name = ($b.args[-6]); kind = 'cpu'; baseline = 0; candidate = 0; unit = 'ms'
                delta_pct = 0; spread_pct = 0; ok = $false; note = 'no_bench_line'; exit_code = $code
            })
        }
    }
}
Remove-Item Env:\REDHEX_TEST_D3D_DEBUG -ErrorAction SilentlyContinue

# An earlier run to compare with.
$before = @{}
if ($Compare) {
    $old = Get-Content -Raw -Path $Compare | ConvertFrom-Json
    foreach ($r in $old.results) {
        $before[$r.suite + '/' + $r.name] = $r
    }
}

foreach ($r in $results) {
    $verdict = 'PASS'
    $why = ''
    if ($r.note -eq 'skipped_unsupported') {
        $verdict = 'SKIP'
    } elseif (-not $r.ok -or $r.exit_code -ne 0) {
        $verdict = 'FAIL'
        $failed = $true
    } elseif ($r.spread_pct -gt 25) {
        $verdict = 'WARN'
        $why = 'spread'
    }
    $r.previous = $null
    $key = $r.suite + '/' + $r.name
    if ($before.ContainsKey($key) -and $verdict -ne 'SKIP') {
        $prev = [double]$before[$key].candidate
        $r.previous = $prev
        # Lower is better for every unit but throughput.
        if ($prev -gt 0) {
            $change = ($r.candidate - $prev) / $prev * 100
            if ($r.unit -eq 'GB/s') { $change = -$change }
            if ($change -gt 5 -and $verdict -eq 'PASS') {
                $verdict = 'WARN'
                $why = 'regressed'
            }
        }
    }
    $r.verdict = $verdict
    $r.why = $why
}

$doc = [ordered]@{ meta = $meta; results = $results }
$doc | ConvertTo-Json -Depth 5 | Set-Content -Path (Join-Path $Out 'results.json') -Encoding utf8

# summary.md and the console table.
$md = New-Object System.Collections.ArrayList
[void]$md.Add('# Synthetic benchmarks')
[void]$md.Add('')
[void]$md.Add("Commit $($meta.commit)$(if ($meta.dirty) { ' (dirty)' } else { '' }), $($meta.gpu) (driver $($meta.driver)), $($meta.cpu), $($meta.os), $($meta.timestamp). Suite $Suite, debug layer $($meta.debug).")
if ($meta.banner) { [void]$md.Add(''); [void]$md.Add('`' + $meta.banner + '`') }
[void]$md.Add('')
[void]$md.Add('| suite | name | kind | baseline | candidate | delta% | spread% | verdict |')
[void]$md.Add('|---|---|---|---:|---:|---:|---:|---|')
foreach ($r in $results) {
    $base = $r.baseline.ToString('0.####', $inv) + ' ' + $r.unit
    $cand = $r.candidate.ToString('0.####', $inv) + ' ' + $r.unit
    $verdict = $r.verdict
    if ($r.why) { $verdict = $verdict + ' (' + $r.why + ')' }
    [void]$md.Add("| $($r.suite) | $($r.name) | $($r.kind) | $base | $cand | $($r.delta_pct.ToString('+0.00;-0.00;0.00', $inv)) | $($r.spread_pct.ToString('0.00', $inv)) | $verdict |")
}
[void]$md.Add('')
[void]$md.Add('Synthetic results are a pre-filter: the Smoke A/B of docs/measurement.md decides (Native FPS with FG off, p95/p99, VRAM, commit).')
$md | Set-Content -Path (Join-Path $Out 'summary.md') -Encoding utf8

$results | ForEach-Object {
    [pscustomobject]@{
        suite     = $_.suite
        name      = $_.name
        kind      = $_.kind
        baseline  = $_.baseline
        candidate = $_.candidate
        unit      = $_.unit
        'delta%'  = $_.delta_pct
        'spread%' = $_.spread_pct
        verdict   = $_.verdict
    }
} | Format-Table -AutoSize | Out-String -Width 220 | Write-Host

Write-Host "results: $Out"
if ($failed) {
    Write-Host 'synthetic benchmarks: FAIL' -ForegroundColor Red
    exit 1
}
Write-Host 'synthetic benchmarks: PASS' -ForegroundColor Green
exit 0
