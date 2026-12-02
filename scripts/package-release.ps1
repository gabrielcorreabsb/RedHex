<#
.SYNOPSIS
    Builds and packages a RedHex release zip.

.DESCRIPTION
    One command from a clean checkout to `dist\RedHex-<version>.zip`:

      1. refuses to run on a dirty working tree, or while redhex.exe, cargo or
         rustc is running (a shared build folder and a loaded GPU are not
         measured or written concurrently, see AGENTS.md);
      2. runs the release gates: `cargo test --offline --locked -p xtask` and
         `cargo xtask policy` (stops on the first failure);
      3. builds `redhex.exe` (`cargo build --release --locked -p redhex`);
      4. publishes the WPF launcher as one self-contained executable
         (`dotnet publish ... --self-contained true -p:PublishSingleFile=true`);
      5. stages the payload into `<Out>\RedHex-<version>\`;
      6. runs the asset-policy gate over the staging folder (see
         docs/asset-policy.md): allowed file types only, no binary data inside
         text, no local user paths in any text file, no captures or screenshots;
      7. writes `release-manifest.json` (version, full git commit, build UTC
         time and relative path, size and SHA-256 per file) and
         `SHA256SUMS.txt`;
      8. zips the staging folder into `<Out>\RedHex-<version>.zip` and
         prints a summary table.

    Nothing is downloaded. The D3D12 Agility SDK runtime and the AMD FidelityFX
    binaries are taken from where this checkout already has them; when a
    required input is missing the script stops and names the path it looked at.
    If they are absent, provision them once by hand first:
      * D3D12:      `cargo xtask agility` (pinned Microsoft package, hash
                    checked; writes `<target>\release\D3D12\`), or drop a copy
                    into `<repo>\D3D12\`;
      * FidelityFX: place the AMD redistributable DLLs in `<repo>\fidelityfx\`.

    Generated text files are UTF-8 without a BOM; `.bat`/`.cmd` files and
    `SHA256SUMS.txt` use CRLF line endings.

    Windows PowerShell 5.1 only: no `?.`, `??`, ternary or
    `ForEach-Object -Parallel`.

.PARAMETER Version
    Release version written into the zip name and the manifest, for example
    `2026.12.1` or `0.0.0-test`.

.PARAMETER Out
    Output folder, relative to the repository root or absolute. Default `dist`.
    It is git-ignored.

.PARAMETER SkipBuild
    Do not run `cargo build` or `dotnet publish`; take the artifacts that
    already exist. The `cargo test -p xtask` and `cargo xtask policy` gates
    still run: they are the release gate, not the build.

.PARAMETER LauncherExe
    Path of an already published launcher executable. Without it the script
    publishes one (or, with -SkipBuild, looks in the usual publish folders).

.PARAMETER D3D12Dir
    Folder holding D3D12Core.dll (and, if available, d3d12SDKLayers.dll).
    Default: the first of `<repo>\D3D12`, `<target>\release\D3D12`,
    `<target>\debug\D3D12` that has D3D12Core.dll.

.PARAMETER FidelityFXDir
    Folder holding the AMD FidelityFX redistributable DLLs
    (amd_fidelityfx_upscaler_dx12.dll, amd_fidelityfx_framegeneration_dx12.dll).
    Default `<repo>\fidelityfx`.

.PARAMETER AllowIncomplete
    Not for release. Stages what is present, prints a warning for every missing
    input and records it under "incomplete" in the manifest, instead of
    stopping. Use it to smoke-test packaging, never to publish.

.PARAMETER GateOnly
    Runs the asset-policy gate over -StagingDir and nothing else, then exits.
    Lets a reviewer re-check an existing folder (or a planted file).

.PARAMETER StagingDir
    Folder for -GateOnly. Default: `<Out>\RedHex-<version>`.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\package-release.ps1 -Version 2026.12.1 -Out dist

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\package-release.ps1 -Version 2026.12.1 -Out dist -SkipBuild

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\package-release.ps1 -GateOnly -StagingDir dist\RedHex-2026.12.1
#>
[CmdletBinding()]
param(
    [string]$Version,
    [string]$Out = 'dist',
    [switch]$SkipBuild,
    [string]$LauncherExe,
    [string]$D3D12Dir,
    [string]$FidelityFXDir,
    [switch]$AllowIncomplete,
    [switch]$GateOnly,
    [string]$StagingDir
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

# Folders the payload may use below its root; everything else is a violation.
$Script:AllowedSubdirs = @('presets', 'D3D12', 'fidelityfx', 'scripts')

# Scripts the launcher calls from <root>\scripts (the Smoke tab's parser).
$Script:ShippedScripts = @('measure-parse.ps1')

# Payload files allowed at the root of the staging folder, relative path.
# Deliberately a short allowlist: see docs/asset-policy.md.
$Script:AllowedRootFiles = @(
    'redhex.exe',
    'RedHex Launcher.exe',
    'RedHex Launcher.exe',
    'RedHex Launcher.cmd',
    'RedHex.ps1',
    'LICENSE',
    'CREDITS.md',
    'README.md',
    'profiles.json',
    'switches.json',
    'log-rules.json',
    'release-manifest.json',
    'SHA256SUMS.txt'
)

# Types that never ship, named so the message says why (docs/asset-policy.md).
$Script:ForbiddenExtensions = @{
    '.etl'  = 'event trace capture (docs/measurement.md: runs stay outside the repository)'
    '.csv'  = 'benchmark capture / run table'
    '.png'  = 'screenshot or capture'
    '.jpg'  = 'screenshot or capture'
    '.jpeg' = 'screenshot or capture'
    '.bmp'  = 'screenshot or capture'
    '.gif'  = 'screenshot or capture'
    '.dds'  = 'title texture'
    '.ktx'  = 'title texture'
    '.ktx2' = 'title texture'
    '.dxbc' = 'shader container'
    '.dxil' = 'shader container'
    '.cso'  = 'compiled shader'
    '.spv'  = 'compiled shader'
    '.rpf'  = 'title archive'
    '.pak'  = 'title archive'
    '.dat'  = 'title data'
    '.xvd'  = 'console package'
    '.xvc'  = 'console package'
    '.msixvc' = 'console package'
    '.wav'  = 'audio'
    '.xma'  = 'audio'
    '.ogg'  = 'audio'
    '.opus' = 'audio'
    '.mp3'  = 'audio'
    '.mp4'  = 'video'
    '.bik'  = 'video'
    '.bk2'  = 'video'
    '.awc'  = 'audio'
    '.pdb'  = 'debug symbols'
    '.lib'  = 'library archive'
    '.sys'  = 'kernel driver'
    '.obj'  = 'object file'
    '.exp'  = 'object file'
    '.ilk'  = 'linker log'
    '.zip'  = 'archive (nested archives hide their contents)'
    '.7z'   = 'archive'
    '.rar'  = 'archive'
    '.cab'  = 'cabinet'
    '.msi'  = 'installer package'
}

# Signatures of formats that must never be staged as text (xtask/src/policy.rs).
$Script:ForbiddenMagic = @(
    @{ Bytes = [byte[]](0x44, 0x58, 0x42, 0x43); What = 'DXBC shader container' }
    @{ Bytes = [byte[]](0x44, 0x44, 0x53, 0x20); What = 'DDS texture' }
    @{ Bytes = [byte[]](0x52, 0x49, 0x46, 0x46); What = 'RIFF (audio/video)' }
    @{ Bytes = [byte[]](0x50, 0x4B, 0x03, 0x04); What = 'zip archive' }
    @{ Bytes = [byte[]](0x37, 0x7A, 0xBC, 0xAF); What = '7-zip archive' }
    @{ Bytes = [byte[]](0x4D, 0x53, 0x43, 0x46); What = 'cabinet' }
    @{ Bytes = [byte[]](0xD0, 0xCF, 0x11, 0xE0); What = 'OLE/MSI package' }
)

$Script:Utf8NoBom = New-Object System.Text.UTF8Encoding($false)

# ---------------------------------------------------------------------------
# helpers
# ---------------------------------------------------------------------------

function Write-Step {
    param([string]$Text)
    Write-Host ''
    Write-Host "== $Text" -ForegroundColor Cyan
}

function Write-Info {
    param([string]$Text)
    Write-Host "   $Text"
}

function Stop-WithError {
    param([string]$Text)
    Write-Host ''
    Write-Host "ERROR: $Text" -ForegroundColor Red
    throw $Text
}

function Get-Sha256Hex {
    param([string]$Path)
    $hash = Get-FileHash -LiteralPath $Path -Algorithm SHA256
    return $hash.Hash.ToLowerInvariant()
}

function Write-TextFile {
    param(
        [string]$Path,
        [string]$Text
    )
    # Normalise to CRLF and write UTF-8 without a BOM.
    $normalised = $Text -replace "`r`n", "`n"
    $normalised = $normalised -replace "`n", "`r`n"
    [System.IO.File]::WriteAllText($Path, $normalised, $Script:Utf8NoBom)
}

function Get-RelativePath {
    param(
        [string]$Base,
        [string]$Path
    )
    $baseFull = [System.IO.Path]::GetFullPath($Base)
    if (-not $baseFull.EndsWith([System.IO.Path]::DirectorySeparatorChar.ToString())) {
        $baseFull = $baseFull + [System.IO.Path]::DirectorySeparatorChar
    }
    $uri = New-Object System.Uri($baseFull)
    $fileUri = New-Object System.Uri([System.IO.Path]::GetFullPath($Path))
    $relative = $uri.MakeRelativeUri($fileUri).ToString()
    return [System.Uri]::UnescapeDataString($relative).Replace('/', '\')
}

function Copy-TextPayload {
    <#
        Copies a text file into the release, normalised: UTF-8 without a BOM,
        CRLF for .bat/.cmd/.ps1. A checkout may hold LF (git's eol rules only
        force CRLF for .ps1/.cmd), and a batch file with bare LF breaks its
        labels and goto handling on Windows.
    #>
    param(
        [string]$Source,
        [string]$Destination
    )
    $ext = [System.IO.Path]::GetExtension($Source).ToLowerInvariant()
    if ($ext -ne '.bat' -and $ext -ne '.cmd' -and $ext -ne '.ps1') {
        Copy-Item -LiteralPath $Source -Destination $Destination -Force
        return
    }
    $utf8Strict = New-Object System.Text.UTF8Encoding($false, $true)
    $text = [System.IO.File]::ReadAllText($Source, $utf8Strict)
    if ($text.Length -gt 0 -and $text[0] -eq [char]0xFEFF) { $text = $text.Substring(1) }
    $text = $text -replace "`r`n", "`n"
    $text = $text -replace "`n", "`r`n"
    [System.IO.File]::WriteAllText($Destination, $text, $Script:Utf8NoBom)
}

function Test-IsTextPayload {
    param([string]$RelativePath)
    $name = [System.IO.Path]::GetFileName($RelativePath)
    $ext = [System.IO.Path]::GetExtension($name).ToLowerInvariant()
    if ($ext -eq '.ps1' -or $ext -eq '.cmd' -or $ext -eq '.bat' -or
        $ext -eq '.md' -or $ext -eq '.json' -or $ext -eq '.txt' -or
        $ext -eq '.toml' -or $ext -eq '.yml' -or $ext -eq '.yaml') {
        return $true
    }
    if ($name -eq 'LICENSE') { return $true }
    return $false
}

function Test-IsAllowedPath {
    param([string]$RelativePath)
    $relative = $RelativePath.Replace('\', '/')
    if ($relative.Contains('/')) {
        $parts = $relative.Split('/')
        $dir = $parts[0]
        if ($parts.Length -ne 2) { return $false }
        if (-not ($Script:AllowedSubdirs -contains $dir)) { return $false }
        $leaf = $parts[1]
        if ($dir -eq 'presets') { return ($leaf -match '^[A-Za-z0-9_.-]+\.bat$') }
        if ($dir -eq 'D3D12') {
            return ($leaf -eq 'D3D12Core.dll' -or $leaf -eq 'd3d12SDKLayers.dll')
        }
        if ($dir -eq 'fidelityfx') {
            # The DLLs, AMD's MIT licence that must travel with them, and the
            # VERSION.json that scripts\fetch-fidelityfx.ps1 -Verify reads.
            return ($leaf -match '^amd_fidelityfx_[A-Za-z0-9_.-]+\.dll$' -or
                $leaf -eq 'LICENSE-FidelityFX.txt' -or $leaf -eq 'VERSION.json')
        }
        if ($dir -eq 'scripts') { return ($Script:ShippedScripts -contains $leaf) }
        return $false
    }
    if ($Script:AllowedRootFiles -contains $relative) { return $true }
    if ($relative -match '^[A-Za-z0-9_.-]+\.ps1$') { return $true }
    if ($relative -match '^[A-Za-z0-9_.-]+\.cmd$') { return $true }
    if ($relative -match '^[A-Za-z0-9_.-]+\.bat$') { return $true }
    if ($relative -match '^[A-Za-z0-9_.-]+\.json$') { return $true }
    if ($relative -match '^[A-Za-z0-9_.-]+\.md$') { return $true }
    return $false
}

function Get-AssetPolicyViolations {
    <#
        Every reason the folder may not be shipped (docs/asset-policy.md).
        Extension allowlist, binary signatures, NUL bytes, long encoded runs
        and local user paths in text. Aggregates instead of throwing, so one
        run names every problem.
    #>
    param([string]$Folder)

    $violations = New-Object System.Collections.Generic.List[string]
    if (-not (Test-Path -LiteralPath $Folder)) {
        $violations.Add("staging folder does not exist: $Folder")
        return $violations
    }

    $root = (Resolve-Path -LiteralPath $Folder).Path
    # C:\Users\<name>\ and /home/<name>/ are personal paths: they must not ship.
    $userPathPatterns = @(
        '(?i)(^|[^A-Za-z0-9])[A-Z]:\\Users\\[^\\\s"''<>|]+',
        '(?i)(^|[^A-Za-z0-9])/home/[A-Za-z0-9._-]+/'
    )
    if (-not [string]::IsNullOrEmpty($env:USERNAME)) {
        $userPathPatterns += ('(?i)\\' + [regex]::Escape($env:USERNAME) + '\\')
    }

    $files = @(Get-ChildItem -LiteralPath $root -Recurse -File -Force)
    if ($files.Count -eq 0) {
        $violations.Add("staging folder is empty: $root")
        return $violations
    }

    foreach ($file in $files) {
        $relative = Get-RelativePath -Base $root -Path $file.FullName
        $name = $file.Name
        $ext = [System.IO.Path]::GetExtension($name).ToLowerInvariant()

        if ($Script:ForbiddenExtensions.ContainsKey($ext)) {
            $violations.Add("$relative : forbidden type ($ext = $($Script:ForbiddenExtensions[$ext]))")
            continue
        }
        if (-not (Test-IsAllowedPath -RelativePath $relative)) {
            $violations.Add("$relative : file type not on the release allowlist")
            continue
        }

        $isText = Test-IsTextPayload -RelativePath $relative
        $bytes = [System.IO.File]::ReadAllBytes($file.FullName)

        if ($isText) {
            foreach ($magic in $Script:ForbiddenMagic) {
                if ($bytes.Length -ge $magic.Bytes.Length) {
                    $head = New-Object byte[] $magic.Bytes.Length
                    [System.Array]::Copy($bytes, $head, $magic.Bytes.Length)
                    $same = $true
                    for ($i = 0; $i -lt $head.Length; $i++) {
                        if ($head[$i] -ne $magic.Bytes[$i]) { $same = $false; break }
                    }
                    if ($same) {
                        $violations.Add("$relative : text file starts like a $($magic.What)")
                    }
                }
            }
            foreach ($b in $bytes) {
                if ($b -eq 0) {
                    $violations.Add("$relative : binary content (NUL bytes)")
                    break
                }
            }
            $text = [System.Text.Encoding]::UTF8.GetString($bytes)
            $reportedPath = $false
            foreach ($pattern in $userPathPatterns) {
                $m = [regex]::Match($text, $pattern)
                if ($m.Success) {
                    if ($reportedPath) { continue }
                    $violations.Add("$relative : local user path in text ('$($m.Value.Trim())')")
                    $reportedPath = $true
                }
            }
            # A .bin/.dll disguised inside a small text file: long hex or base64 run.
            $encoded = [regex]::Matches($text, '[A-Za-z0-9+/=]{257,}')
            if ($encoded.Count -gt 0) {
                $violations.Add("$relative : $($encoded[0].Length)-character hex/base64 run (embedded data?)")
            }
        }
        else {
            # Binaries on the allowlist are ours or AMD's/Microsoft's: PE only.
            $pe = ($bytes.Length -ge 2 -and $bytes[0] -eq 0x4D -and $bytes[1] -eq 0x5A)
            if (-not $pe -and $ext -eq '.exe') {
                $violations.Add("$relative : .exe that is not a PE image")
            }
            if (-not $pe -and $ext -eq '.dll') {
                $violations.Add("$relative : .dll that is not a PE image")
            }
        }
    }

    return $violations
}

function Get-RedHexExePath {
    param([string]$Root)

    if (-not [string]::IsNullOrEmpty($env:CARGO_TARGET_DIR)) {
        $target = $env:CARGO_TARGET_DIR
    }
    else {
        $target = Join-Path $Root 'target'
    }
    $candidate = Join-Path $target 'release\redhex.exe'
    return $candidate
}

function Find-LauncherExe {
    param(
        [string]$Root,
        [string]$Explicit
    )

    if (-not [string]::IsNullOrEmpty($Explicit)) {
        if (-not (Test-Path -LiteralPath $Explicit -PathType Leaf)) {
            Stop-WithError "-LauncherExe does not exist: $Explicit"
        }
        return (Resolve-Path -LiteralPath $Explicit).Path
    }

    $candidates = @(
        (Join-Path $Root 'dist\.launcher-publish\RedHex Launcher.exe'),
        (Join-Path $Root 'dist\.launcher-publish\RedHex Launcher.exe'),
        (Join-Path $Root 'tools\launcher\bin\Release\net8.0-windows\win-x64\publish\RedHex Launcher.exe'),
        (Join-Path $Root 'dist\launcher\RedHex Launcher.exe'),
        (Join-Path $Root 'tools\launcher\bin\Release\net8.0-windows\win-x64\publish\RedHex Launcher.exe'),
        (Join-Path $Root 'dist\launcher\RedHex Launcher.exe')
    )
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }
    return $null
}

# ---------------------------------------------------------------------------
# -GateOnly
# ---------------------------------------------------------------------------

if ($GateOnly) {
    $gateTarget = $StagingDir
    if ([string]::IsNullOrEmpty($gateTarget)) {
        if ([string]::IsNullOrEmpty($Version)) {
            Stop-WithError '-GateOnly needs -StagingDir, or -Version and -Out to find it.'
        }
        $gateTarget = Join-Path $Out ('RedHex-' + $Version)
    }
    Write-Step "Asset-policy gate: $gateTarget"
    try {
        $problems = @(Get-AssetPolicyViolations -Folder $gateTarget)
        if ($problems.Count -gt 0) {
            foreach ($problem in $problems) {
                Write-Host "   POLICY: $problem" -ForegroundColor Red
            }
            Stop-WithError "$($problems.Count) asset-policy violation(s) in $gateTarget. See docs/asset-policy.md."
        }
        $count = @(Get-ChildItem -LiteralPath $gateTarget -Recurse -File -Force).Count
        Write-Host "   asset policy: $count files ok" -ForegroundColor Green
        exit 0
    }
    catch {
        Write-Host ''
        Write-Host "gate failed: $($_.Exception.Message)" -ForegroundColor Red
        exit 1
    }
}

# ---------------------------------------------------------------------------
# main
# ---------------------------------------------------------------------------

try {
    if ([string]::IsNullOrEmpty($Version)) {
        Stop-WithError '-Version is required, for example -Version 2026.12.1'
    }
    if ($Version -notmatch '^[0-9A-Za-z][0-9A-Za-z.+-]*$') {
        Stop-WithError "-Version '$Version' must start with a letter or digit and hold only A-Z a-z 0-9 . + -"
    }

    $root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
    if (-not (Test-Path -LiteralPath (Join-Path $root 'Cargo.toml'))) {
        Stop-WithError "scripts\package-release.ps1 must live in <repo>\scripts; the parent of $PSScriptRoot has no Cargo.toml"
    }
    if (-not [string]::IsNullOrEmpty($env:CARGO_TARGET_DIR)) {
        Write-Info "CARGO_TARGET_DIR = $($env:CARGO_TARGET_DIR)"
    }
    Write-Info "repository       = $root"

    if ([System.IO.Path]::IsPathRooted($Out)) {
        $outDir = $Out
    }
    else {
        $outDir = Join-Path $root $Out
    }
    $stage = Join-Path $outDir ('RedHex-' + $Version)
    $zipPath = Join-Path $outDir ('RedHex-' + $Version + '.zip')

    Write-Step 'Preconditions'
    Push-Location $root
    try {
        $running = @()
        foreach ($name in @('redhex', 'cargo', 'rustc', 'MSBuild')) {
            $procs = @(Get-Process -Name $name -ErrorAction SilentlyContinue)
            foreach ($proc in $procs) {
                $running += ("{0} (PID {1})" -f $name, $proc.Id)
            }
        }
        if ($running.Count -gt 0) {
            Stop-WithError ("another build or the runtime is running: " + ($running -join ', ') +
                ". A shared target folder and the GPU are used by one process at a time (AGENTS.md); close them and rerun.")
        }
        Write-Info 'no redhex.exe, cargo, rustc or MSBuild process running'

        $dirty = @(& git status --porcelain --untracked-files=normal)
        if ($LASTEXITCODE -ne 0) {
            Stop-WithError "git status failed in $root (is this a git checkout?)"
        }
        $dirty = @($dirty | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        if ($dirty.Count -gt 0) {
            $list = ($dirty | Select-Object -First 10) -join [Environment]::NewLine
            Stop-WithError ("the working tree is not clean; a release is built from a commit, not from edits. " +
                "Commit or stash first:" + [Environment]::NewLine + $list)
        }
        $commit = (& git rev-parse HEAD).Trim()
        $branch = (& git rev-parse --abbrev-ref HEAD).Trim()
        Write-Info "clean working tree at $commit ($branch)"
    }
    finally {
        Pop-Location
    }

    Write-Step 'Release gates'
    Push-Location $root
    try {
        Write-Info 'cargo test --offline --locked -p xtask'
        & cargo test --offline --locked -p xtask
        if ($LASTEXITCODE -ne 0) {
            Stop-WithError "cargo test -p xtask failed (exit $LASTEXITCODE)"
        }
        Write-Info 'cargo xtask policy'
        & cargo xtask policy
        if ($LASTEXITCODE -ne 0) {
            Stop-WithError "cargo xtask policy failed (exit $LASTEXITCODE)"
        }
    }
    finally {
        Pop-Location
    }

    if (-not $SkipBuild) {
        Write-Step 'Build the runtime'
        Push-Location $root
        try {
            Write-Info 'cargo build --release --locked -p redhex'
            & cargo build --release --locked -p redhex
            if ($LASTEXITCODE -ne 0) {
                Stop-WithError "cargo build --release failed (exit $LASTEXITCODE)"
            }
        }
        finally {
            Pop-Location
        }

        Write-Step 'Publish the WPF launcher'
        $publishDir = Join-Path $outDir '.launcher-publish'
        if (Test-Path -LiteralPath $publishDir) {
            Remove-Item -LiteralPath $publishDir -Recurse -Force
        }
        Push-Location $root
        try {
            Write-Info 'dotnet publish tools/launcher -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true'
            & dotnet publish 'tools/launcher' -c Release -r win-x64 --self-contained true '-p:PublishSingleFile=true' -o $publishDir
            if ($LASTEXITCODE -ne 0) {
                Stop-WithError "dotnet publish failed (exit $LASTEXITCODE); install the .NET 8 SDK, or pass -SkipBuild with -LauncherExe"
            }
        }
        finally {
            Pop-Location
        }
        $publishedExe = @(Get-ChildItem -LiteralPath $publishDir -Filter '*.exe' -File)
        if ($publishedExe.Count -ne 1) {
            $names = ($publishedExe | ForEach-Object { $_.Name }) -join ', '
            Stop-WithError "the publish folder has $($publishedExe.Count) .exe files ($names); expected exactly one single-file launcher"
        }
        $launcher = $publishedExe[0].FullName
    }
    else {
        Write-Step 'Artifacts (-SkipBuild)'
        $launcher = Find-LauncherExe -Root $root -Explicit $LauncherExe
        if ($null -eq $launcher) {
            Stop-WithError ("-SkipBuild needs an already published launcher. Pass -LauncherExe <path>, or run " +
                "`dotnet publish tools/launcher -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist\launcher` first.")
        }
        Write-Info "launcher = $launcher"
    }

    $redhexExe = Get-RedHexExePath -Root $root
    if (-not (Test-Path -LiteralPath $redhexExe -PathType Leaf)) {
        Stop-WithError ("redhex.exe is missing at $redhexExe. Build it with " +
            "`cargo build --release --locked -p redhex` (and check CARGO_TARGET_DIR).")
    }
    Write-Info "redhex.exe = $redhexExe"

    # --- what goes in, what is missing -------------------------------------
    Write-Step 'Resolve payload inputs'

    $missing = New-Object System.Collections.Generic.List[string]
    $incomplete = New-Object System.Collections.Generic.List[string]

    $releaseScripts = @(Get-ChildItem -LiteralPath (Join-Path $root 'release') -File |
        Where-Object { $_.Extension -eq '.ps1' -or $_.Extension -eq '.cmd' })
    if ($releaseScripts.Count -eq 0) {
        $missing.Add((Join-Path $root 'release') + '\*.ps1|*.cmd (the console launcher and its .cmd wrapper)')
    }

    $presetsDir = Join-Path $root 'presets'
    $presetFiles = @()
    if (Test-Path -LiteralPath $presetsDir -PathType Container) {
        $presetFiles = @(Get-ChildItem -LiteralPath $presetsDir -File -Filter '*.bat')
    }
    if ($presetFiles.Count -eq 0) {
        $missing.Add($presetsDir + '\*.bat (official presets)')
    }

    # profiles.json / switches.json / log-rules.json are launcher data that the
    # data-driven launcher reads; older launchers keep the same content in code.
    $dataFiles = @()
    foreach ($name in @('profiles.json', 'switches.json', 'log-rules.json')) {
        $found = $null
        foreach ($dir in @($root, (Join-Path $root 'release'), (Join-Path $root 'tools\launcher'))) {
            $candidate = Join-Path $dir $name
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { $found = $candidate; break }
        }
        if ($null -eq $found) {
            $incomplete.Add("$name (looked in <repo>, <repo>\release, <repo>\tools\launcher)")
        }
        else {
            $dataFiles += $found
        }
    }

    foreach ($name in @('LICENSE', 'CREDITS.md', 'README.md')) {
        if (-not (Test-Path -LiteralPath (Join-Path $root $name) -PathType Leaf)) {
            $missing.Add((Join-Path $root $name))
        }
    }

    # D3D12 Agility SDK runtime: already-provisioned copies only, never downloaded.
    $d3d12Source = $null
    $d3d12Candidates = @()
    if (-not [string]::IsNullOrEmpty($D3D12Dir)) {
        $d3d12Candidates += $D3D12Dir
    }
    else {
        $d3d12Candidates += (Join-Path $root 'D3D12')
        if (-not [string]::IsNullOrEmpty($env:CARGO_TARGET_DIR)) {
            $d3d12Candidates += (Join-Path $env:CARGO_TARGET_DIR 'release\D3D12')
            $d3d12Candidates += (Join-Path $env:CARGO_TARGET_DIR 'debug\D3D12')
        }
        else {
            $d3d12Candidates += (Join-Path $root 'target\release\D3D12')
            $d3d12Candidates += (Join-Path $root 'target\debug\D3D12')
        }
    }
    foreach ($candidate in $d3d12Candidates) {
        if (Test-Path -LiteralPath (Join-Path $candidate 'D3D12Core.dll') -PathType Leaf) {
            $d3d12Source = $candidate
            break
        }
    }
    if ($null -eq $d3d12Source) {
        $incomplete.Add('D3D12\D3D12Core.dll (looked in: ' + ($d3d12Candidates -join '; ') +
            ') - provision it once with `cargo xtask agility` (pinned Microsoft package, hash checked); nothing is downloaded here')
    }

    # AMD FidelityFX redistributables.
    $fidelityfxSource = $null
    $fidelityfxCandidates = @()
    if (-not [string]::IsNullOrEmpty($FidelityFXDir)) {
        $fidelityfxCandidates += $FidelityFXDir
    }
    else {
        $fidelityfxCandidates += (Join-Path $root 'fidelityfx')
    }
    # Every file the pin names (release\fidelityfx.lock.json): its DLLs, the
    # licence that must ship with them, and the VERSION.json written beside them.
    $fidelityfxLock = Get-Content -LiteralPath (Join-Path $root 'release\fidelityfx.lock.json') -Raw -Encoding UTF8 |
        ConvertFrom-Json
    $fidelityfxNames = @($fidelityfxLock.files | ForEach-Object { [string]$_.name }) +
        @([string]$fidelityfxLock.license.dest_name, 'VERSION.json')
    $fidelityfxGaps = @()
    foreach ($candidate in $fidelityfxCandidates) {
        if (Test-Path -LiteralPath $candidate -PathType Container) {
            $gaps = @($fidelityfxNames | Where-Object {
                    -not (Test-Path -LiteralPath (Join-Path $candidate $_) -PathType Leaf) })
            if ($gaps.Count -eq 0) {
                $fidelityfxSource = $candidate
                break
            }
            $fidelityfxGaps += ($candidate + ' lacks ' + ($gaps -join ', '))
        }
    }
    if ($null -eq $fidelityfxSource) {
        $incomplete.Add('fidelityfx\ (' + ($fidelityfxNames -join ', ') + '; looked in: ' +
            ($fidelityfxCandidates -join '; ') + $(if ($fidelityfxGaps.Count -gt 0) { '; ' + ($fidelityfxGaps -join '; ') } else { '' }) +
            ') - run scripts\fetch-fidelityfx.ps1 first; nothing is downloaded here')
    }

    if ($missing.Count -gt 0) {
        Stop-WithError ("required inputs are missing:" + [Environment]::NewLine + '  - ' +
            ($missing -join ([Environment]::NewLine + '  - ')))
    }
    if ($incomplete.Count -gt 0) {
        if (-not $AllowIncomplete) {
            Stop-WithError ("release inputs are missing. Nothing is downloaded or invented; fix the paths below and rerun." +
                [Environment]::NewLine + '  - ' + ($incomplete -join ([Environment]::NewLine + '  - ')) +
                [Environment]::NewLine + "(-AllowIncomplete stages what exists and records the gap in the manifest; use it only to smoke-test.)")
        }
        foreach ($item in $incomplete) {
            Write-Host "   WARNING missing: $item" -ForegroundColor Yellow
        }
    }
    else {
        Write-Info 'all optional release inputs found'
    }
    if ($null -ne $d3d12Source) { Write-Info "D3D12      = $d3d12Source" }
    if ($null -ne $fidelityfxSource) { Write-Info "fidelityfx = $fidelityfxSource" }

    # --- stage --------------------------------------------------------------
    Write-Step "Stage into $stage"
    if (Test-Path -LiteralPath $stage) {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
    New-Item -ItemType Directory -Path $stage -Force | Out-Null

    Copy-Item -LiteralPath $redhexExe -Destination (Join-Path $stage 'redhex.exe') -Force
    Write-Info 'redhex.exe'

    $launcherName = [System.IO.Path]::GetFileName($launcher)
    Copy-Item -LiteralPath $launcher -Destination (Join-Path $stage $launcherName) -Force
    Write-Info $launcherName

    foreach ($file in $releaseScripts) {
        Copy-TextPayload -Source $file.FullName -Destination (Join-Path $stage $file.Name)
        Write-Info ('release\' + $file.Name)
    }
    foreach ($file in $dataFiles) {
        Copy-TextPayload -Source $file -Destination (Join-Path $stage ([System.IO.Path]::GetFileName($file)))
        Write-Info ([System.IO.Path]::GetFileName($file))
    }
    foreach ($name in @('LICENSE', 'CREDITS.md', 'README.md')) {
        Copy-Item -LiteralPath (Join-Path $root $name) -Destination (Join-Path $stage $name) -Force
        Write-Info $name
    }
    $stageScripts = Join-Path $stage 'scripts'
    New-Item -ItemType Directory -Path $stageScripts -Force | Out-Null
    foreach ($name in $Script:ShippedScripts) {
        Copy-TextPayload -Source (Join-Path $root ('scripts\' + $name)) -Destination (Join-Path $stageScripts $name)
        Write-Info ('scripts\' + $name)
    }

    if ($presetFiles.Count -gt 0) {
        $stagePresets = Join-Path $stage 'presets'
        New-Item -ItemType Directory -Path $stagePresets -Force | Out-Null
        foreach ($file in $presetFiles) {
            Copy-TextPayload -Source $file.FullName -Destination (Join-Path $stagePresets $file.Name)
        }
        Write-Info ("presets\ ({0} file(s))" -f $presetFiles.Count)
    }

    if ($null -ne $d3d12Source) {
        $stageD3d12 = Join-Path $stage 'D3D12'
        New-Item -ItemType Directory -Path $stageD3d12 -Force | Out-Null
        foreach ($name in @('D3D12Core.dll', 'd3d12SDKLayers.dll')) {
            $source = Join-Path $d3d12Source $name
            if (Test-Path -LiteralPath $source -PathType Leaf) {
                Copy-Item -LiteralPath $source -Destination (Join-Path $stageD3d12 $name) -Force
                Write-Info ('D3D12\' + $name)
            }
        }
    }

    if ($null -ne $fidelityfxSource) {
        $stageFfx = Join-Path $stage 'fidelityfx'
        New-Item -ItemType Directory -Path $stageFfx -Force | Out-Null
        foreach ($name in $fidelityfxNames) {
            Copy-Item -LiteralPath (Join-Path $fidelityfxSource $name) -Destination (Join-Path $stageFfx $name) -Force
            Write-Info ('fidelityfx\' + $name)
        }
    }

    # --- asset-policy gate (payload) ---------------------------------------
    Write-Step 'Asset-policy gate'
    $problems = @(Get-AssetPolicyViolations -Folder $stage)
    if ($problems.Count -gt 0) {
        foreach ($problem in $problems) {
            Write-Host "   POLICY: $problem" -ForegroundColor Red
        }
        Stop-WithError "$($problems.Count) asset-policy violation(s). Nothing from the game ships; see docs/asset-policy.md."
    }
    Write-Info 'payload passes the asset policy'

    # --- manifest + sums ----------------------------------------------------
    Write-Step 'Write release-manifest.json and SHA256SUMS.txt'
    $builtUtc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
    $files = @(Get-ChildItem -LiteralPath $stage -Recurse -File -Force |
        Sort-Object -Property FullName)
    $entries = @()
    foreach ($file in $files) {
        $relative = Get-RelativePath -Base $stage -Path $file.FullName
        $entries += [pscustomobject]@{
            path   = $relative.Replace('\', '/')
            size   = $file.Length
            sha256 = (Get-Sha256Hex -Path $file.FullName)
        }
    }

    $manifest = [ordered]@{
        product     = 'RedHex'
        version     = $Version
        gitCommit   = $commit
        gitBranch   = $branch
        buildUtc    = $builtUtc
        generator   = 'scripts/package-release.ps1'
        fileCount   = $entries.Count
        manifestNote = 'release-manifest.json and SHA256SUMS.txt are generated last and are not listed here; SHA256SUMS.txt covers release-manifest.json too.'
        incomplete  = @($incomplete)
        files       = $entries
    }
    $manifestPath = Join-Path $stage 'release-manifest.json'
    Write-TextFile -Path $manifestPath -Text ($manifest | ConvertTo-Json -Depth 6)
    Write-Info ('release-manifest.json ({0} file(s), commit {1})' -f $entries.Count, $commit)

    $sums = New-Object System.Collections.Generic.List[string]
    foreach ($entry in $entries) {
        $sums.Add(($entry.sha256 + '  ' + $entry.path))
    }
    $sums.Add(((Get-Sha256Hex -Path $manifestPath) + '  release-manifest.json'))
    $sumsPath = Join-Path $stage 'SHA256SUMS.txt'
    Write-TextFile -Path $sumsPath -Text (($sums | Sort-Object) -join "`n")
    Write-Info ("SHA256SUMS.txt ({0} line(s))" -f $sums.Count)

    # The generated files are text too: gate them before they ship.
    $problems = @(Get-AssetPolicyViolations -Folder $stage)
    if ($problems.Count -gt 0) {
        foreach ($problem in $problems) {
            Write-Host "   POLICY: $problem" -ForegroundColor Red
        }
        Stop-WithError "$($problems.Count) asset-policy violation(s) after generating the manifest; see docs/asset-policy.md."
    }

    # --- zip ---------------------------------------------------------------
    Write-Step "Zip $zipPath"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    if (Test-Path -LiteralPath $zipPath) {
        Remove-Item -LiteralPath $zipPath -Force
    }
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $stage,
        $zipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $true)
    $zipItem = Get-Item -LiteralPath $zipPath
    Write-Info ('{0} ({1} MB)' -f $zipItem.Name, [math]::Round($zipItem.Length / 1MB, 1).ToString('N1', [System.Globalization.CultureInfo]::InvariantCulture))

    # --- summary -----------------------------------------------------------
    # Invariant culture: the log is pasted into reports, not read by a locale.
    $inv = [System.Globalization.CultureInfo]::InvariantCulture
    Write-Step 'Summary'
    $zipSha = Get-Sha256Hex -Path $zipPath
    $summary = @()
    foreach ($entry in $entries) {
        $summary += [pscustomobject]@{
            File      = $entry.path
            'Size (KB)' = [math]::Round($entry.size / 1KB, 1).ToString('N1', $inv)
            SHA256    = $entry.sha256.Substring(0, 12)
        }
    }
    $summary += [pscustomobject]@{
        File      = 'release-manifest.json'
        'Size (KB)' = [math]::Round((Get-Item -LiteralPath $manifestPath).Length / 1KB, 1).ToString('N1', $inv)
        SHA256    = (Get-Sha256Hex -Path $manifestPath).Substring(0, 12)
    }
    $summary += [pscustomobject]@{
        File      = 'SHA256SUMS.txt'
        'Size (KB)' = [math]::Round((Get-Item -LiteralPath $sumsPath).Length / 1KB, 1).ToString('N1', $inv)
        SHA256    = (Get-Sha256Hex -Path $sumsPath).Substring(0, 12)
    }
    $summary | Format-Table -AutoSize | Out-String -Width 200 | Write-Host

    $payloadBytes = (Get-ChildItem -LiteralPath $stage -Recurse -File | Measure-Object -Property Length -Sum).Sum
    Write-Host ("Version   : {0}" -f $Version)
    Write-Host ("Commit    : {0} ({1})" -f $commit, $branch)
    Write-Host ("Built UTC : {0}" -f $builtUtc)
    Write-Host ("Payload   : {0} file(s), {1} MB uncompressed" -f $entries.Count, [math]::Round($payloadBytes / 1MB, 1).ToString('N1', $inv))
    Write-Host ("Zip       : {0} ({1} MB)" -f $zipPath, [math]::Round($zipItem.Length / 1MB, 1).ToString('N1', $inv))
    Write-Host ("Zip SHA256: {0}" -f $zipSha)
    if ($incomplete.Count -gt 0) {
        Write-Host ''
        Write-Host 'NOT RELEASE-READY: -AllowIncomplete was used and these inputs are absent:' -ForegroundColor Yellow
        foreach ($item in $incomplete) {
            Write-Host "  - $item" -ForegroundColor Yellow
        }
    }
    Write-Host ''
    Write-Host 'OK' -ForegroundColor Green
    exit 0
}
catch {
    Write-Host ''
    Write-Host "packaging failed: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
