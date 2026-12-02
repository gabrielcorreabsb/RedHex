<#
.SYNOPSIS
    Builds redhex.exe with profile-guided optimization (PGO), in three stages:
    -Stage instrument, -Stage merge, -Stage optimize.

.DESCRIPTION
    PGO needs three builds/steps, in this order:

    1) -Stage instrument
       cargo build --release --locked -p redhex with
       -Cprofile-generate=<repo>\runs\pgo\raw in RUSTFLAGS (whatever RUSTFLAGS
       already holds is kept and this is appended to it), into its own
       CARGO_TARGET_DIR (<repo>\target\pgo-instr) so the shared target\ release
       build is not invalidated. Play the fixed scenario, quit the game
       normally, then go to stage 2.

    2) -Stage merge
       llvm-profdata merge -o runs\pgo\merged.profdata runs\pgo\raw\*.profraw,
       with llvm-profdata taken from the active toolchain
       (<sysroot>\lib\rustlib\x86_64-pc-windows-msvc\bin\llvm-profdata.exe),
       so its LLVM version matches rustc's.

    3) -Stage optimize
       The same release build again with -Cprofile-use=<...>\merged.profdata
       -Cllvm-args=-pgo-warn-mismatch, into <repo>\target\pgo-opt. The result is
       copied to runs\pgo\redhex-pgo.exe and the number of PGO mismatch
       warnings in the build output is reported.

    The two builds must use the same code, the same [profile.release] settings
    and the same target features, or the profile no longer matches the code and
    PGO degrades (or LLVM reports mismatches). The instrumented build is slower
    and bigger than the normal release build; that is expected and does not
    affect the optimized one.

.INPUTS
    None.

.OUTPUTS
    runs\pgo\raw\*.profraw, runs\pgo\merged.profdata, runs\pgo\redhex-pgo.exe,
    and the build logs runs\pgo\instrument-build.log /
    runs\pgo\optimize-build.log. `runs/` is in .gitignore (never commit
    .profraw/.profdata).

.NOTES
    Interaction with [profile.release] in the workspace Cargo.toml
    (debug = "line-tables-only", lto = "thin", codegen-units = 1):
      - PGO works with thin LTO and codegen-units = 1; both are good for PGO
        (PGO decisions survive better into the final code than with fat LTO
        across many units, and codegen-units = 1 gives one inlining context).
        Nothing in the profile needs changing for them.
      - debug = "line-tables-only" does not interfere with PGO: it only adds
        line tables for sampling/profiling tools. Keep it.
      - The instrumented and the optimized builds must come from the SAME
        source revision and the SAME flags (target-cpu/target-feature come from
        whatever RUSTFLAGS/.cargo/config.toml provide, unchanged here). A
        changed function or a changed flag shows up as a mismatch warning.
      - The instrumented build is noticeably slower and larger (profiling
        counters in every edge); never ship it.

    .cargo/config.toml: this repository's only entry is the `xtask` alias - no
    build.rustflags, no target-cpu/target-feature - so both stages inherit the
    same default target features. If the file grows rustflags, RUSTFLAGS from
    the environment (used here) overrides build.rustflags, while
    target.*.rustflags would override RUSTFLAGS; the script prints what it
    found and warns, so instrument and optimize stay consistent.

    Where to put redhex-pgo.exe: it is a drop-in replacement for the release
    redhex.exe - same DLLs and data files (the title, FidelityFX, the
    installer's package layout), same command line. Back up the packaged
    redhex.exe and copy redhex-pgo.exe over it (or copy it into the package
    as redhex.exe), then measure it with the protocol in docs/measurement.md
    (native FPS vs displayed FPS, p95/p99, peak VRAM, Windows commit) against
    the normal release build. Keep the backup: the next cargo build overwrites
    the file in the package folder.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\build-pgo.ps1 -Stage instrument
    Then play the fixed scenario for 5-10 minutes and quit the game normally.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\build-pgo.ps1 -Stage instrument -Clean
    Deletes the .profraw files of an earlier collection before building, so a
    new collection is not merged with profiles of another revision.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\build-pgo.ps1 -Stage merge
    Merges runs\pgo\raw\*.profraw into runs\pgo\merged.profdata.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\build-pgo.ps1 -Stage optimize
    Builds the optimized exe and copies it to runs\pgo\redhex-pgo.exe.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\build-pgo.ps1 -Stage instrument -DryRun
    Prints the directories, the rustc flags and the cargo command; builds nothing.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet('instrument', 'merge', 'optimize')]
    [string]$Stage,

    [switch]$DryRun,

    # instrument: delete runs\pgo\raw\*.profraw left by an earlier collection.
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'

# --- Paths, all derived from the repository (no machine-specific paths) -----
$repoRoot    = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$runsDir     = Join-Path (Join-Path $repoRoot 'runs') 'pgo'
$rawDir      = Join-Path $runsDir 'raw'
$mergedProf  = Join-Path $runsDir 'merged.profdata'
$pgoExe      = Join-Path $runsDir 'redhex-pgo.exe'
$instrTarget = Join-Path (Join-Path $repoRoot 'target') 'pgo-instr'
$optTarget   = Join-Path (Join-Path $repoRoot 'target') 'pgo-opt'
$instrExe    = Join-Path (Join-Path $instrTarget 'release') 'redhex.exe'
$optExe      = Join-Path (Join-Path $optTarget 'release') 'redhex.exe'
$instrLog    = Join-Path $runsDir 'instrument-build.log'
$optLog      = Join-Path $runsDir 'optimize-build.log'
$profListFile = Join-Path $runsDir 'profraw-inputs.txt'
$cargoConfig = Join-Path (Join-Path $repoRoot '.cargo') 'config.toml'

# True only when the real work may happen: -DryRun and -WhatIf don't touch the disk.
$willRun = (-not $DryRun) -and (-not $WhatIfPreference)

$flagSep = [string][char]0x1f

# The inherited flags as cargo reads them: CARGO_ENCODED_RUSTFLAGS (split on
# 0x1f) wins over RUSTFLAGS (split on whitespace, quotes not removed).
function Get-InheritedRustFlags {
    if ($env:CARGO_ENCODED_RUSTFLAGS) {
        return @($env:CARGO_ENCODED_RUSTFLAGS.Split([char]0x1f) | Where-Object { $_ -ne '' })
    }
    if ($env:RUSTFLAGS) {
        return @($env:RUSTFLAGS -split '\s+' | Where-Object { $_ -ne '' })
    }
    return @()
}

# One argument per element, passed through CARGO_ENCODED_RUSTFLAGS: a path
# with spaces stays whole (RUSTFLAGS cannot carry one, quoted or not).
function Join-RustFlags {
    param([string[]]$Extra)
    return @(Get-InheritedRustFlags) + @($Extra | Where-Object { $_ })
}

function Test-InheritedProfileFlag {
    return ((@(Get-InheritedRustFlags) -join ' ') -match '(?i)-C\s*(profile-generate|profile-use)')
}

function Stop-WithMessage {
    param([string]$Message)
    Write-Host $Message -ForegroundColor Red
    exit 1
}

function Test-Precondition {
    param([bool]$Ok, [string]$Message)
    if ($Ok) { return $true }
    if ($DryRun -or $WhatIfPreference) {
        Write-Warning "$Message (dry run: the real run would stop here)"
        return $false
    }
    Stop-WithMessage $Message
}

function Show-CargoCommand {
    param([string]$TargetDir, [string[]]$RustFlags)
    Write-Host "    CARGO_TARGET_DIR        = $TargetDir"
    Write-Host "    CARGO_ENCODED_RUSTFLAGS = $(($RustFlags | ForEach-Object { "[$_]" }) -join ' ')"
    Write-Host "    cargo build --release --locked -p redhex"
}

function Invoke-PgoBuild {
    param(
        [string]$Purpose,
        [string]$TargetDir,
        [string[]]$RustFlags,
        [string]$LogPath
    )
    Write-Host "`n==> $Purpose" -ForegroundColor Cyan
    if ($DryRun) {
        Show-CargoCommand -TargetDir $TargetDir -RustFlags $RustFlags
        return
    }
    if (-not $PSCmdlet.ShouldProcess($repoRoot, "cargo build --release --locked -p redhex ($Purpose)")) {
        Write-Host "    Skipped (-WhatIf/-Confirm)." -ForegroundColor Yellow
        return
    }
    New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null
    New-Item -ItemType Directory -Force -Path $runsDir | Out-Null
    $savedRustFlags = $env:RUSTFLAGS
    $savedEncoded = $env:CARGO_ENCODED_RUSTFLAGS
    $savedTargetDir = $env:CARGO_TARGET_DIR
    $savedEap = $ErrorActionPreference
    # (The inherited flags are already in $RustFlags.)
    $env:RUSTFLAGS = $null
    $env:CARGO_ENCODED_RUSTFLAGS = ($RustFlags -join $flagSep)
    $env:CARGO_TARGET_DIR = $TargetDir
    $code = 1
    try {
        Push-Location $repoRoot
        try {
            # cargo writes warnings to stderr; under 'Stop' PowerShell 5.1 would turn
            # the first one into a terminating NativeCommandError. Continue here, then
            # judge by the exit code, and stringify so the log holds the plain lines.
            $ErrorActionPreference = 'Continue'
            & cargo build --release --locked -p redhex 2>&1 |
                ForEach-Object { "$_" } |
                Tee-Object -FilePath $LogPath
            $code = $LASTEXITCODE
        } finally {
            $ErrorActionPreference = $savedEap
            Pop-Location
        }
    } finally {
        # $null removes a variable that was not set before.
        $env:RUSTFLAGS = $savedRustFlags
        $env:CARGO_ENCODED_RUSTFLAGS = $savedEncoded
        $env:CARGO_TARGET_DIR = $savedTargetDir
    }
    if ($code -ne 0) {
        Stop-WithMessage "cargo build failed with exit code $code ($Purpose). See $LogPath."
    }
}

function Find-LlvmProfdata {
    $sysroot = $null
    try { $sysroot = (& rustc --print sysroot 2>$null) } catch { $sysroot = $null }
    $sysroot = @($sysroot) | Select-Object -First 1
    if (-not $sysroot) { return $null }
    $sysroot = ([string]$sysroot).Trim()
    if (-not (Test-Path -LiteralPath $sysroot)) { return $null }
    $candidate = Join-Path $sysroot 'lib\rustlib\x86_64-pc-windows-msvc\bin\llvm-profdata.exe'
    if (Test-Path -LiteralPath $candidate) { return $candidate }
    # Fallback when the host triple in the directory name differs.
    $rustlib = Join-Path $sysroot 'lib\rustlib'
    if (Test-Path -LiteralPath $rustlib) {
        $alt = @(Get-ChildItem -LiteralPath $rustlib -Directory -ErrorAction SilentlyContinue |
            ForEach-Object { Join-Path (Join-Path $_.FullName 'bin') 'llvm-profdata.exe' } |
            Where-Object { Test-Path -LiteralPath $_ })
        if ($alt.Count -gt 0) { return $alt[0] }
    }
    return $null
}

# --- Banner -----------------------------------------------------------------
Write-Host "RedHex profile-guided build" -ForegroundColor Green
Write-Host "  repository: $repoRoot"
Write-Host "  stage:      $Stage"
if ($DryRun) { Write-Host "  mode:       dry run, commands printed only" -ForegroundColor Yellow }

if (Test-Path -LiteralPath $cargoConfig) {
    $configFlags = @(Get-Content -LiteralPath $cargoConfig |
        Where-Object { $_ -match '\S' -and $_ -notmatch '^\s*#' } |
        Where-Object { $_ -match '(?i)rustflags|target-cpu|target-feature' })
    if ($configFlags.Count -gt 0) {
        Write-Host "  .cargo\config.toml sets build flags that take part in both builds:" -ForegroundColor Yellow
        foreach ($line in $configFlags) { Write-Host "    $line" }
        Write-Host "  RUSTFLAGS from the environment (used here) overrides build.rustflags; target.*.rustflags would override RUSTFLAGS instead." -ForegroundColor Yellow
    } else {
        Write-Host "  .cargo\config.toml has no rustflags/target-cpu entries: both stages inherit the same target features."
    }
}

$running = @(Get-Process -Name 'redhex' -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    Write-Warning "redhex.exe is running. Close it before building (AGENTS.md: never run cargo while the title runs)."
}
if ($env:LLVM_PROFILE_FILE) {
    Write-Warning "LLVM_PROFILE_FILE is set to '$env:LLVM_PROFILE_FILE'. It overrides -Cprofile-generate and sends .profraw files elsewhere: remove it for the collection run."
}

# --- Stage: instrument ------------------------------------------------------
if ($Stage -eq 'instrument') {
    $rustFlags  = Join-RustFlags @("-Cprofile-generate=$rawDir")
    if (Test-InheritedProfileFlag) {
        Write-Warning "The inherited RUSTFLAGS already carry a profile flag; it is kept and may conflict with this stage."
    }

    Write-Host "`n  profile dir: $rawDir" -ForegroundColor Cyan
    $stale = @(Get-ChildItem -LiteralPath $rawDir -Filter '*.profraw' -File -ErrorAction SilentlyContinue)
    if ($stale.Count -gt 0) {
        if ($Clean -and $willRun) {
            $stale | Remove-Item -Force
            Write-Host "    removed $($stale.Count) .profraw file(s) of an earlier collection" -ForegroundColor Yellow
        } elseif ($Clean) {
            Write-Host "    (not removed: -DryRun/-WhatIf) $($stale.Count) .profraw file(s) of an earlier collection"
        } else {
            Write-Warning "$rawDir already holds $($stale.Count) .profraw file(s); -Stage merge merges all of them, and a profile of another revision skews the new one. Rerun with -Clean to delete them first."
        }
    }
    if ($willRun) {
        New-Item -ItemType Directory -Force -Path $rawDir | Out-Null
    } else {
        Write-Host "    (not created: -DryRun/-WhatIf) mkdir $rawDir"
    }

    Invoke-PgoBuild -Purpose "instrumented build (PGO counters on)" -TargetDir $instrTarget -RustFlags $rustFlags -LogPath $instrLog

    if (-not $willRun) { return }

    Write-Host "`n==> Instrumented executable" -ForegroundColor Cyan
    if (Test-Path -LiteralPath $instrExe) {
        Write-Host "    $instrExe"
    } else {
        Write-Host "    expected at $instrExe (build skipped or failed)" -ForegroundColor Yellow
    }
    Write-Host @"

==> Collect a profile (5-10 minutes, once)
    Run the fixed scenario of docs/measurement.md with the instrumented
    executable, from this repository's root:

        $instrExe run <path of your own copy's executable> --execute

    (scripts\play.ps1 only points at target\diag or target\release, so start the
    instrumented exe directly and apply the same REDHEX_* settings yourself.)
    Cover, in one continuous session: driving through the city, on foot,
    interiors, and night. 5-10 minutes is plenty - more does not help much.

    QUIT THE GAME NORMALLY (menu -> Quit, or the same clean exit you use for
    measurements). The .profraw files are written when the process exits
    normally: closing the window or killing the process throws the profile away.

    Files land in: $rawDir
    Then run: powershell -ExecutionPolicy Bypass -File scripts\build-pgo.ps1 -Stage merge
"@ -ForegroundColor Gray
    return
}

# --- Stage: merge -----------------------------------------------------------
if ($Stage -eq 'merge') {
    $profRaw = @()
    if (Test-Path -LiteralPath $rawDir) {
        $profRaw = @(Get-ChildItem -LiteralPath $rawDir -Filter '*.profraw' -File -ErrorAction SilentlyContinue |
            Sort-Object Name)
    }
    $llvmProfdata = Find-LlvmProfdata

    Write-Host "  inputs:  $rawDir ($($profRaw.Count) .profraw file(s))"
    Write-Host "  output:  $mergedProf"
    if ($llvmProfdata) {
        Write-Host "  tool:    $llvmProfdata"
    } else {
        Write-Host "  tool:    llvm-profdata.exe not found under the rustc sysroot" -ForegroundColor Yellow
    }
    Write-Host "  command: llvm-profdata merge -o `"$mergedProf`" <inputs>"
    if ($profRaw.Count -gt 0) {
        Write-Host "  example: $(Split-Path -Leaf $profRaw[0].FullName)$(if ($profRaw.Count -gt 1) { " (+$($profRaw.Count - 1) more)" })"
    }
    Write-Host ""

    $ok = $true
    if (-not (Test-Precondition ($profRaw.Count -gt 0) "No .profraw files in $rawDir. Run -Stage instrument, play the fixed scenario of docs/measurement.md for 5-10 minutes, quit the game normally (the profile is only written on a clean exit), then run this stage again.")) { $ok = $false }
    if (-not (Test-Precondition ($null -ne $llvmProfdata) "llvm-profdata.exe not found at <sysroot>\lib\rustlib\x86_64-pc-windows-msvc\bin\llvm-profdata.exe. Run: rustup component add llvm-tools (the tool must come from the toolchain that built redhex.exe, so its LLVM version matches).")) { $ok = $false }

    if ($DryRun) {
        Write-Host "    llvm-profdata merge -o `"$mergedProf`" `"$rawDir\*.profraw`"" -ForegroundColor Yellow
    }
    if (-not $ok) { return }

    # A long list of inputs can overflow the command line; llvm-profdata reads one per line from -f.
    $useListFile = ($profRaw.Count -gt 200)
    if ($DryRun) {
        if ($useListFile) { Write-Host "    (would write $($profRaw.Count) paths to $profListFile and use llvm-profdata merge -f)" -ForegroundColor Yellow }
        return
    }
    if (-not $PSCmdlet.ShouldProcess($mergedProf, "llvm-profdata merge $($profRaw.Count) .profraw file(s)")) {
        Write-Host "    Skipped (-WhatIf/-Confirm)." -ForegroundColor Yellow
        return
    }

    New-Item -ItemType Directory -Force -Path $runsDir | Out-Null
    $savedEap = $ErrorActionPreference
    $mergeCode = 1
    try {
        # llvm-profdata writes its progress to stderr; keep it as text, judge the exit code.
        $ErrorActionPreference = 'Continue'
        if ($useListFile) {
            # UTF-8 without a BOM: the paths may hold any character.
            [IO.File]::WriteAllLines($profListFile, [string[]]@($profRaw.FullName), (New-Object Text.UTF8Encoding $false))
            & $llvmProfdata merge -o $mergedProf -f $profListFile
        } else {
            & $llvmProfdata merge -o $mergedProf @($profRaw.FullName)
        }
        $mergeCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $savedEap
    }
    if ($mergeCode -ne 0) {
        Stop-WithMessage "llvm-profdata merge failed with exit code $mergeCode (inputs: $rawDir)."
    }
    if (-not (Test-Path -LiteralPath $mergedProf)) {
        Stop-WithMessage "llvm-profdata reported success but $mergedProf was not written."
    }
    $sizeMb = [math]::Round((Get-Item -LiteralPath $mergedProf).Length / 1MB, 2)
    Write-Host "`n==> Merged $($profRaw.Count) .profraw file(s) into $mergedProf ($sizeMb MB)" -ForegroundColor Green
    Write-Host "    Next: powershell -ExecutionPolicy Bypass -File scripts\build-pgo.ps1 -Stage optimize"
    Write-Host "    (If the code changed since -Stage instrument, redo instrument+merge instead.)" -ForegroundColor Gray
    return
}

# --- Stage: optimize --------------------------------------------------------
if ($Stage -eq 'optimize') {
    $hasProfile = Test-Path -LiteralPath $mergedProf
    Write-Host "`n  profile: $mergedProf"
    if (-not $hasProfile) {
        Write-Host "    missing" -ForegroundColor Yellow
    }

    $rustFlags  = Join-RustFlags @("-Cprofile-use=$mergedProf", '-Cllvm-args=-pgo-warn-mismatch')
    if (Test-InheritedProfileFlag) {
        Write-Warning "The inherited RUSTFLAGS already carry a profile flag; it is kept and may conflict with this stage."
    }

    if (-not (Test-Precondition $hasProfile "No merged profile at $mergedProf. Run -Stage merge first (after collecting .profraw with -Stage instrument).")) {
        if ($DryRun -or $WhatIfPreference) {
            Invoke-PgoBuild -Purpose "optimized build (PGO)" -TargetDir $optTarget -RustFlags $rustFlags -LogPath $optLog
        }
        return
    }

    Invoke-PgoBuild -Purpose "optimized build (PGO)" -TargetDir $optTarget -RustFlags $rustFlags -LogPath $optLog

    if (-not $willRun) {
        Write-Host "`n    copy `"$optExe`" -> `"$pgoExe`"" -ForegroundColor Yellow
        return
    }

    # Mismatch warnings: the profile was recorded from different code or different flags.
    # rustc prints e.g. "warning: ... function control flow change detected (hash mismatch)".
    $mismatches = @()
    $rebuilt = $false
    if (Test-Path -LiteralPath $optLog) {
        $logLines = @(Get-Content -LiteralPath $optLog)
        $mismatches = @($logLines | Where-Object {
            $_ -match '(?i)^\s*warning:.*(hash mismatch|control flow|profile data|pgo)'
        })
        $rebuilt = @($logLines | Where-Object { $_ -match '(?i)^\s*Compiling redhex($|-)' }).Count -gt 0
    }
    Write-Host "`n==> PGO mismatch warnings: $($mismatches.Count)" -ForegroundColor $(if ($mismatches.Count -gt 0) { 'Yellow' } else { 'Green' })
    if ($mismatches.Count -gt 0) {
        foreach ($line in ($mismatches | Select-Object -First 5)) { Write-Host "    $line" }
        if ($mismatches.Count -gt 5) { Write-Host "    ... $($mismatches.Count - 5) more in $optLog" }
        Write-Host "    The profile does not describe this code/flags: rerun -Stage instrument + merge on the current revision." -ForegroundColor Yellow
    } elseif (-not $rebuilt) {
        Write-Host "    (nothing was recompiled: a cached build emits no warnings, so this count proves nothing. Delete $optTarget to force one.)" -ForegroundColor Gray
    }

    if (-not (Test-Path -LiteralPath $optExe)) {
        Stop-WithMessage "Expected $optExe after the build, not found (see $optLog)."
    }
    if ($PSCmdlet.ShouldProcess($pgoExe, "Copy the optimized redhex.exe")) {
        New-Item -ItemType Directory -Force -Path $runsDir | Out-Null
        Copy-Item -LiteralPath $optExe -Destination $pgoExe -Force
        $sizeMb = [math]::Round((Get-Item -LiteralPath $pgoExe).Length / 1MB, 2)
        Write-Host "`n==> Wrote $pgoExe ($sizeMb MB)" -ForegroundColor Green
    } else {
        Write-Host "`n    Skipped copy (-WhatIf/-Confirm); the build is at $optExe." -ForegroundColor Yellow
    }

    Write-Host @"

==> Using it
    redhex-pgo.exe is a drop-in replacement for the release redhex.exe: same
    DLLs, same data files, same command line. Back up the packaged redhex.exe
    and copy redhex-pgo.exe over it, then measure per docs/measurement.md
    (native FPS vs displayed FPS, p95/p99, peak VRAM, Windows commit) against
    the normal release build. Keep the backup - the next cargo build overwrites
    the packaged file.
"@ -ForegroundColor Gray
    return
}
