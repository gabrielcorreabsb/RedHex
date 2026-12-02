<#
.SYNOPSIS
    Fetch and verify the AMD FidelityFX DX12 DLLs that RedHex loads.

.DESCRIPTION
    Downloads the pinned AMD FidelityFX SDK source archive from the official
    GPUOpen-LibrariesAndSDKs GitHub organisation, checks the archive's SHA-256,
    and takes three signed DLLs plus the SDK licence out of it:

        amd_fidelityfx_loader_dx12.dll
        amd_fidelityfx_upscaler_dx12.dll
        amd_fidelityfx_framegeneration_dx12.dll

    Each DLL must match the SHA-256 pinned in release/fidelityfx.lock.json and
    carry a valid Authenticode signature from Advanced Micro Devices. The
    archive is checked before anything is extracted, extraction happens in a
    fresh temporary folder, and the destination is written only after every
    check has passed, so a failed run leaves no partial output behind.

    Nothing is downloaded when the destination already matches the pin: the
    second run prints "up to date" and exits 0 without touching the network.
    -Verify never touches the network at all.

    The DLLs are AMD's binaries and never enter the repository (see
    docs/asset-policy.md). The pin lives in exactly one place,
    release/fidelityfx.lock.json, which this script reads: the launcher, the
    xtask test and this script therefore cannot drift apart.

.PARAMETER Dest
    Folder that receives the DLLs, the licence and VERSION.json. Default:
    .\fidelityfx beside this script's repository root (git-ignored: the folder
    the launcher and the runtime look in).

.PARAMETER Force
    Download and verify again even when the destination already matches.

.PARAMETER Verify
    Check an existing destination against the pin. No network access.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\fetch-fidelityfx.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\fetch-fidelityfx.ps1 -Dest D:\tools\fidelityfx

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\fetch-fidelityfx.ps1 -Verify

.NOTES
    Windows PowerShell 5.1 compatible.
    Exit codes: 0 success, 1 verification or download failure, 2 bad arguments.
#>
[CmdletBinding()]
param(
    [string]$Dest = '',
    [switch]$Force,
    [switch]$Verify
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$script:ExitOk = 0
$script:ExitFailed = 1
$script:ExitBadArgs = 2

# The pin. One file, read by this script, the launcher and `cargo xtask`.
$script:RepoRoot = Split-Path -Parent $PSScriptRoot
$script:LockPath = Join-Path $script:RepoRoot 'release\fidelityfx.lock.json'

# A generic agent string: no user, machine or project information in it.
$script:UserAgent = 'WindowsPowerShell/5.1'
$script:DownloadAttempts = 3

Add-Type -AssemblyName System.IO.Compression.FileSystem

function Write-Step([string]$Text) {
    Write-Host "fetch-fidelityfx: $Text"
}

function Write-Fail([string]$Text) {
    Write-Host "fetch-fidelityfx: ERROR: $Text" -ForegroundColor Red
}

function Get-Sha256Hex([string]$Path) {
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        $sha = [System.Security.Cryptography.SHA256]::Create()
        try {
            $bytes = $sha.ComputeHash($stream)
        } finally {
            $sha.Dispose()
        }
    } finally {
        $stream.Dispose()
    }
    $builder = New-Object System.Text.StringBuilder
    foreach ($byte in $bytes) {
        [void]$builder.Append($byte.ToString('x2'))
    }
    return $builder.ToString()
}

# Text as UTF-8 without a byte-order mark.
function Write-Utf8NoBom([string]$Path, [string]$Text) {
    $encoding = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($Path, $Text, $encoding)
}

function Read-Lock {
    if (-not (Test-Path -LiteralPath $script:LockPath -PathType Leaf)) {
        throw "the pin file is missing: $($script:LockPath)"
    }
    try {
        $lock = Get-Content -LiteralPath $script:LockPath -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch {
        throw "the pin file is not valid JSON ($($script:LockPath)): $($_.Exception.Message)"
    }
    foreach ($field in @('sdk_tag', 'source_url', 'source_sha256', 'license', 'files')) {
        if ($null -eq $lock.PSObject.Properties[$field]) {
            throw "the pin file has no '$field' ($($script:LockPath))"
        }
    }
    if (@($lock.files).Count -ne 3) {
        throw "the pin file must list three DLLs, it lists $(@($lock.files).Count)"
    }
    return $lock
}

function Assert-FileHash([string]$Path, [string]$Expected, $ExpectedSize, [string]$What) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "$What is missing: $Path"
    }
    if ($null -ne $ExpectedSize -and $ExpectedSize -ne '') {
        $size = (Get-Item -LiteralPath $Path).Length
        if ($size -ne [int64]$ExpectedSize) {
            throw "$What is $size bytes, expected $ExpectedSize"
        }
    }
    $actual = Get-Sha256Hex $Path
    if ($actual -ne ([string]$Expected).ToLowerInvariant()) {
        throw "$What has SHA-256 $actual, expected $(([string]$Expected).ToLowerInvariant())"
    }
}

# The Authenticode signer every AMD DLL in the SDK carries.
function Assert-Signature([string]$Path, [string]$ExpectedSigner) {
    $name = [System.IO.Path]::GetFileName($Path)
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($null -eq $signature) {
        throw "$name has no Authenticode signature"
    }
    if ($signature.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
        throw "$name is not validly signed ($($signature.Status))"
    }
    if ($null -eq $signature.SignerCertificate) {
        throw "$name names no signer certificate"
    }
    $subject = [string]$signature.SignerCertificate.Subject
    if ($subject.IndexOf($ExpectedSigner, [System.StringComparison]::OrdinalIgnoreCase) -lt 0) {
        throw "$name is signed by '$subject', not by $ExpectedSigner"
    }
}

# Every problem with the destination's DLLs and licence; empty when it matches.
function Get-StateProblems($Lock, [string]$Dir) {
    $problems = @()
    $manifest = Join-Path $Dir 'VERSION.json'
    if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) {
        return @("no VERSION.json in $Dir")
    }
    try {
        $state = Get-Content -LiteralPath $manifest -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch {
        return @("VERSION.json in $Dir is not valid JSON")
    }
    # Read through PSObject so a field that is absent reads as empty under
    # StrictMode instead of throwing outside the try above.
    $stateTag = $state.PSObject.Properties['sdk_tag']
    $stateTag = if ($stateTag) { [string]$stateTag.Value } else { '' }
    $stateUrl = $state.PSObject.Properties['source_url']
    $stateUrl = if ($stateUrl) { [string]$stateUrl.Value } else { '' }
    if ($stateTag -ne [string]$Lock.sdk_tag) {
        $problems += "the folder holds SDK '$stateTag', the pin is '$($Lock.sdk_tag)'"
        return $problems
    }
    if ($stateUrl -ne [string]$Lock.source_url) {
        $problems += "the folder came from '$stateUrl', the pin is '$($Lock.source_url)'"
        return $problems
    }
    foreach ($file in $Lock.files) {
        try {
            Assert-FileHash (Join-Path $Dir $file.name) ([string]$file.sha256) $file.size ([string]$file.name)
        } catch {
            $problems += $_.Exception.Message
        }
    }
    try {
        Assert-FileHash (Join-Path $Dir ([string]$Lock.license.dest_name)) ([string]$Lock.license.sha256) $Lock.license.size ([string]$Lock.license.dest_name)
    } catch {
        $problems += $_.Exception.Message
    }
    return $problems
}

# Takes exactly one archive entry, found by its path's tail, into a file.
function Expand-Entry($Archive, [string]$EntryPath, [string]$OutFile, [string]$What) {
    $tail = '/' + $EntryPath.Replace('\', '/').TrimStart('/')
    $matches = @($Archive.Entries | Where-Object {
        ('/' + $_.FullName.Replace('\', '/')).EndsWith($tail, [System.StringComparison]::Ordinal)
    })
    if ($matches.Count -ne 1) {
        throw "the archive holds $($matches.Count) entries for $What ($EntryPath), expected exactly one"
    }
    $source = $matches[0].Open()
    try {
        $target = [System.IO.File]::Create($OutFile)
        try {
            $source.CopyTo($target)
        } finally {
            $target.Dispose()
        }
    } finally {
        $source.Dispose()
    }
}

function Invoke-Download($Lock, [string]$Archive) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $url = [string]$Lock.source_url
    $megabytes = [int]([math]::Round(([double]$Lock.source_size) / 1MB))
    $attempt = 0
    while ($true) {
        $attempt++
        try {
            Write-Step "downloading $url ($megabytes MiB, attempt $attempt of $($script:DownloadAttempts))"
            Invoke-WebRequest -Uri $url -OutFile $Archive -UseBasicParsing -UserAgent $script:UserAgent -TimeoutSec 900
            return
        } catch {
            if ($attempt -ge $script:DownloadAttempts) {
                throw "the download failed after $attempt attempts: $($_.Exception.Message)"
            }
            Write-Step "download attempt $attempt failed ($($_.Exception.Message)); retrying"
            Start-Sleep -Seconds (2 * $attempt)
        }
    }
}

# Extracts and checks every file into $Stage. Throws on the first problem.
function Export-Stage($Lock, [string]$ArchivePath, [string]$Stage) {
    Write-Step "verifying the archive's SHA-256"
    Assert-FileHash $ArchivePath ([string]$Lock.source_sha256) $Lock.source_size 'the SDK archive'

    $licenseOut = Join-Path $Stage ([string]$Lock.license.dest_name)
    $archive = [System.IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        Expand-Entry $archive ([string]$Lock.license.archive_path) $licenseOut 'the SDK licence'
        Assert-FileHash $licenseOut ([string]$Lock.license.sha256) $Lock.license.size ([string]$Lock.license.dest_name)
        Write-Step "$($Lock.license.dest_name): SHA-256 ok"

        foreach ($file in $Lock.files) {
            $out = Join-Path $Stage ([string]$file.name)
            Expand-Entry $archive ([string]$file.archive_path) $out ([string]$file.name)
            Assert-FileHash $out ([string]$file.sha256) $file.size ([string]$file.name)
            Assert-Signature $out ([string]$Lock.expected_signer)
            Write-Step "$($file.name): SHA-256 and signature ok"
        }
    } finally {
        $archive.Dispose()
    }
}

# Writes VERSION.json beside the staged files.
function Write-Manifest($Lock, [string]$Stage, [string]$FetchedUtc) {
    $files = @()
    foreach ($file in $Lock.files) {
        $files += [pscustomobject][ordered]@{
            name   = [string]$file.name
            sha256 = ([string]$file.sha256).ToLowerInvariant()
            size   = [int64]$file.size
        }
    }
    $manifest = [pscustomobject][ordered]@{
        sdk_tag     = [string]$Lock.sdk_tag
        source_url  = [string]$Lock.source_url
        fetched_utc = $FetchedUtc
        files       = $files
    }
    $json = $manifest | ConvertTo-Json -Depth 4
    Write-Utf8NoBom (Join-Path $Stage 'VERSION.json') ($json + "`r`n")
}

# A new, empty temporary folder of this run's own.
function New-TempFolder {
    $base = [System.IO.Path]::GetTempPath()
    for ($i = 0; $i -lt 32; $i++) {
        $name = 'redhex-fidelityfx-' + [guid]::NewGuid().ToString('N')
        $path = Join-Path $base $name
        if (-not (Test-Path -LiteralPath $path)) {
            [void](New-Item -ItemType Directory -Path $path)
            return $path
        }
    }
    throw "no free temporary folder name under $base"
}

# Copies the staged files into the destination, removing what it wrote on failure.
function Install-Stage($Lock, [string]$Stage, [string]$Dir) {
    # VERSION.json last: an interrupted copy never leaves a folder that
    # claims the pin before its DLLs are all there.
    $names = @([string]$Lock.license.dest_name)
    foreach ($file in $Lock.files) {
        $names += [string]$file.name
    }
    $names += 'VERSION.json'
    $written = @()
    try {
        if (-not (Test-Path -LiteralPath $Dir)) {
            [void](New-Item -ItemType Directory -Path $Dir -Force)
        } elseif (-not (Test-Path -LiteralPath $Dir -PathType Container)) {
            throw "$Dir exists and is not a folder"
        }
        foreach ($name in $names) {
            $target = Join-Path $Dir $name
            Copy-Item -LiteralPath (Join-Path $Stage $name) -Destination $target -Force
            $written += $target
        }
    } catch {
        foreach ($path in $written) {
            Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
        }
        throw
    }
    return $names
}

function Resolve-Dest([string]$Given) {
    if ($Given -eq '') {
        return (Join-Path $script:RepoRoot 'fidelityfx')
    }
    if ($Given.Trim() -eq '') {
        throw 'BADARGS'
    }
    return $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Given)
}

function Invoke-Main {
    if ($Verify -and $Force) {
        Write-Fail '-Verify checks an existing folder offline; it cannot be combined with -Force'
        return $script:ExitBadArgs
    }

    try {
        $dest = Resolve-Dest $Dest
    } catch {
        Write-Fail "-Dest must name a folder (got '$Dest')"
        return $script:ExitBadArgs
    }
    if ((Test-Path -LiteralPath $dest) -and -not (Test-Path -LiteralPath $dest -PathType Container)) {
        Write-Fail "-Dest '$dest' exists and is not a folder"
        return $script:ExitBadArgs
    }

    $lock = Read-Lock

    if ($Verify) {
        Write-Step "verifying $dest against $($lock.sdk_tag) (offline)"
        $problems = @(Get-StateProblems $lock $dest)
        if ($problems.Count -eq 0) {
            Write-Step "ok: the three DLLs and the licence match $($lock.sdk_tag)"
            return $script:ExitOk
        }
        foreach ($problem in $problems) {
            Write-Fail $problem
        }
        Write-Fail "the folder does not match the pin; delete it and run without -Verify to fetch again"
        return $script:ExitFailed
    }

    if (-not $Force) {
        $problems = @(Get-StateProblems $lock $dest)
        if ($problems.Count -eq 0) {
            Write-Step "up to date: $dest holds $($lock.sdk_tag) (no network access needed)"
            return $script:ExitOk
        }
    }

    $temp = New-TempFolder
    $stage = Join-Path $temp 'stage'
    [void](New-Item -ItemType Directory -Path $stage)
    $archive = Join-Path $temp 'fidelityfx-sdk.zip'
    try {
        Invoke-Download $lock $archive
        Export-Stage $lock $archive $stage
        Write-Manifest $lock $stage ((Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ'))
        Write-Step "installing $($lock.sdk_tag) into $dest"
        $names = Install-Stage $lock $stage $dest

        # Read the result back: what was written must be what was checked.
        foreach ($file in $lock.files) {
            Assert-FileHash (Join-Path $dest ([string]$file.name)) ([string]$file.sha256) $file.size ([string]$file.name)
        }
        Assert-FileHash (Join-Path $dest ([string]$lock.license.dest_name)) ([string]$lock.license.sha256) $lock.license.size ([string]$lock.license.dest_name)

        Write-Step "done: $($names -join ', ') in $dest"
        return $script:ExitOk
    } catch {
        Write-Fail $_.Exception.Message
        Write-Fail 'nothing was installed; run again once the cause is fixed'
        return $script:ExitFailed
    } finally {
        if (Test-Path -LiteralPath $temp) {
            Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

$code = Invoke-Main
exit $code
