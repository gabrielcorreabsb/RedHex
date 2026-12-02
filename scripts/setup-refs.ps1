<#
.SYNOPSIS
    Prepara o ambiente local de referencias (.refs/) e ferramentas CLI para otimizacao do redhex-runtime (RDNA 4 / D3D12).
.DESCRIPTION
    1. Garante que .refs/ esteja no .gitignore (na raiz do repositorio, com LF).
    2. Clona (shallow/sparse) specs, SDKs e referencias em .refs/:
       - Microsoft DirectX-Specs
       - Microsoft GDK
       - AMD FidelityFX-SDK
       - microsoft/windows-rs (sparse: apenas bindings Direct3D12 e Dxgi)
       - POMXARK/bcpack-gpu-hlsl
       - POMXARK/bcpack-gpu-sdk
       - Ahmet-Dedeler/bcpack-rs
    3. Baixa e extrai pacotes NuGet mais recentes:
       - Microsoft.Direct3D.D3D12 (Agility SDK headers)
       - Microsoft.Direct3D.DirectStorage (DirectStorage headers)
       - WinPixEventRuntime (PIX headers)
    4. Baixa ferramentas CLI do GitHub Releases (opcional, via -DownloadTools):
       - DirectXShaderCompiler (dxc.exe / dxil.dll)
       - PresentMon CLI
    5. Verifica ferramentas instaladas no PATH (rga, rgd, dxc, pixtool, cargo-nextest, samply).
.EXAMPLE
    .\scripts\setup-refs.ps1
.EXAMPLE
    .\scripts\setup-refs.ps1 -IncludePrerelease -DownloadTools
#>

[CmdletBinding()]
param(
    [switch]$IncludePrerelease,
    [switch]$DownloadTools,
    [string]$RefsDir = ".refs"
)

$ErrorActionPreference = "Stop"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$RepoRoot = Split-Path -Parent $PSScriptRoot
$ResolvedRefsDir = if ([System.IO.Path]::IsPathRooted($RefsDir)) {
    $RefsDir
} else {
    Join-Path $RepoRoot $RefsDir
}
$IgnoreEntry = if ($RefsDir -eq ".refs") { ".refs/" } else { ($RefsDir.TrimEnd('\', '/') + "/") }

function Write-Step {
    param([string]$Message)
    Write-Host "`n==> $Message" -ForegroundColor Cyan
}

function Write-Ok {
    param([string]$Message)
    Write-Host "  [OK] $Message" -ForegroundColor Green
}

function Write-Warn {
    param([string]$Message)
    Write-Host "  [AVISO] $Message" -ForegroundColor Yellow
}

function Ensure-GitIgnore {
    param(
        [string]$Root,
        [string]$Entry
    )
    $gitignore = Join-Path $Root ".gitignore"
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    if (-not (Test-Path $gitignore)) {
        [System.IO.File]::WriteAllText($gitignore, "$Entry`n", $utf8NoBom)
        Write-Ok "Criado .gitignore com $Entry"
        return
    }
    $content = [System.IO.File]::ReadAllText($gitignore)
    $pattern = "(?m)^\s*" + [regex]::Escape($Entry) + "\s*$"
    if ($content -notmatch $pattern) {
        $normalized = $content.Replace("`r`n", "`n").TrimEnd("`n")
        $updated = "$normalized`n`n# SDKs e specs locais para o agente LLM`n$Entry`n"
        [System.IO.File]::WriteAllText($gitignore, $updated, $utf8NoBom)
        Write-Ok "Adicionado $Entry ao .gitignore"
    } else {
        Write-Ok "$Entry ja esta protegido no .gitignore"
    }
}

function Sync-GitRepo {
    param(
        [string]$Name,
        [string]$Url,
        [string]$TargetDir,
        [string[]]$SparsePaths = @()
    )

    try {
        if (Test-Path (Join-Path $TargetDir ".git")) {
            Write-Host "  Atualizando $Name..." -ForegroundColor Gray
            git -C $TargetDir pull --ff-only --quiet
            if ($LASTEXITCODE -ne 0) {
                throw "git pull falhou com codigo $LASTEXITCODE"
            }
            Write-Ok "$Name atualizado em $TargetDir"
            return
        }

        Write-Host "  Clonando $Name..." -ForegroundColor Gray
        if ($SparsePaths.Count -gt 0) {
            git clone --depth 1 --filter=blob:none --sparse --quiet $Url $TargetDir
            if ($LASTEXITCODE -ne 0) {
                throw "git clone falhou com codigo $LASTEXITCODE"
            }
            git -C $TargetDir sparse-checkout set @SparsePaths
            if ($LASTEXITCODE -ne 0) {
                throw "git sparse-checkout falhou com codigo $LASTEXITCODE"
            }
        } else {
            git clone --depth 1 --quiet $Url $TargetDir
            if ($LASTEXITCODE -ne 0) {
                throw "git clone falhou com codigo $LASTEXITCODE"
            }
        }
        Write-Ok "$Name clonado em $TargetDir"
    } catch {
        Write-Warn "Falha ao sincronizar ${Name}: $($_.Exception.Message)"
    }
}

function Download-NuGetPackage {
    param(
        [string]$PackageId,
        [string]$DestDir,
        [switch]$AllowPrerelease
    )

    $lowerId = $PackageId.ToLowerInvariant()
    $indexUrl = "https://api.nuget.org/v3-flatcontainer/$lowerId/index.json"
    Write-Host "  Consultando NuGet para $PackageId..." -ForegroundColor Gray

    $index = Invoke-RestMethod -Uri $indexUrl -Method Get
    $versions = $index.versions
    if (-not $AllowPrerelease) {
        $stable = $versions | Where-Object { $_ -notmatch "-" }
        if ($stable.Count -gt 0) {
            $versions = $stable
        }
    }
    $latest = $versions[-1]

    $versionFile = Join-Path $DestDir ".version"
    if ((Test-Path $versionFile) -and ((Get-Content $versionFile -Raw).Trim() -eq $latest)) {
        Write-Ok "$PackageId ($latest) ja esta atualizado em $DestDir"
        return
    }

    $nupkgUrl = "https://api.nuget.org/v3-flatcontainer/$lowerId/$latest/$lowerId.$latest.nupkg"
    $tempZip = Join-Path $env:TEMP "$lowerId.$latest.zip"

    Write-Host "  Baixando $PackageId $latest..." -ForegroundColor Gray
    Invoke-WebRequest -Uri $nupkgUrl -OutFile $tempZip -UseBasicParsing

    if (Test-Path $DestDir) {
        Remove-Item -Path $DestDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $DestDir -Force | Out-Null

    Expand-Archive -Path $tempZip -DestinationPath $DestDir -Force
    Remove-Item -Path $tempZip -Force
    Set-Content -Path $versionFile -Value $latest -Encoding ASCII

    Write-Ok "$PackageId ($latest) extraido em $DestDir"
}

function Download-GitHubReleaseAsset {
    param(
        [string]$Repo,
        [string]$AssetRegex,
        [string]$DestDir,
        [string]$ToolName
    )

    Write-Host "  Consultando GitHub Releases para $ToolName ($Repo)..." -ForegroundColor Gray
    $headers = @{ "User-Agent" = "redhex-runtime-setup-refs" }
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases/latest" -Headers $headers -Method Get
    $tag = $release.tag_name

    $versionFile = Join-Path $DestDir ".version"
    if ((Test-Path $versionFile) -and ((Get-Content $versionFile -Raw).Trim() -eq $tag)) {
        Write-Ok "$ToolName ($tag) ja esta atualizado em $DestDir"
        return
    }

    $asset = $release.assets | Where-Object { $_.name -match $AssetRegex } | Select-Object -First 1
    if (-not $asset) {
        Write-Warn "Nenhum asset correspondente a '$AssetRegex' encontrado em $Repo ($tag)."
        return
    }

    $tempFile = Join-Path $env:TEMP $asset.name
    Write-Host "  Baixando $($asset.name) ($tag)..." -ForegroundColor Gray
    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $tempFile -Headers $headers -UseBasicParsing

    if (Test-Path $DestDir) {
        Remove-Item -Path $DestDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $DestDir -Force | Out-Null

    if ($asset.name -match "\.zip$") {
        Expand-Archive -Path $tempFile -DestinationPath $DestDir -Force
        Remove-Item -Path $tempFile -Force
    } else {
        Move-Item -Path $tempFile -Destination (Join-Path $DestDir $asset.name) -Force
    }

    Set-Content -Path $versionFile -Value $tag -Encoding ASCII
    Write-Ok "$ToolName ($tag) salvo em $DestDir"
}

# ==============================================================================
# Inicio da execucao
# ==============================================================================

if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
    throw "Git nao encontrado no PATH. Instale o Git antes de rodar este script."
}

Write-Step "1/5 Preparando diretorio $ResolvedRefsDir e .gitignore"
New-Item -ItemType Directory -Path $ResolvedRefsDir -Force | Out-Null
Ensure-GitIgnore -Root $RepoRoot -Entry $IgnoreEntry

Write-Step "2/5 Clonando/atualizando repositorios de specs e SDKs"
Sync-GitRepo -Name "DirectX-Specs" `
             -Url "https://github.com/microsoft/DirectX-Specs.git" `
             -TargetDir (Join-Path $ResolvedRefsDir "DirectX-Specs")

Sync-GitRepo -Name "Microsoft GDK" `
             -Url "https://github.com/microsoft/GDK.git" `
             -TargetDir (Join-Path $ResolvedRefsDir "GDK")

Sync-GitRepo -Name "AMD FidelityFX-SDK" `
             -Url "https://github.com/GPUOpen-Effects/FidelityFX-SDK.git" `
             -TargetDir (Join-Path $ResolvedRefsDir "FidelityFX-SDK")

Sync-GitRepo -Name "microsoft/windows-rs (D3D12/DXGI)" `
             -Url "https://github.com/microsoft/windows-rs.git" `
             -TargetDir (Join-Path $ResolvedRefsDir "windows-rs") `
             -SparsePaths @(
                 "crates/libs/windows/src/Windows/Win32/Graphics/Direct3D12",
                 "crates/libs/windows/src/Windows/Win32/Graphics/Dxgi"
             )

Sync-GitRepo -Name "POMXARK/bcpack-gpu-hlsl" `
             -Url "https://github.com/POMXARK/bcpack-gpu-hlsl.git" `
             -TargetDir (Join-Path $ResolvedRefsDir "bcpack-gpu-hlsl")

Sync-GitRepo -Name "POMXARK/bcpack-gpu-sdk" `
             -Url "https://github.com/POMXARK/bcpack-gpu-sdk.git" `
             -TargetDir (Join-Path $ResolvedRefsDir "bcpack-gpu-sdk")

Sync-GitRepo -Name "Ahmet-Dedeler/bcpack-rs" `
             -Url "https://github.com/Ahmet-Dedeler/bcpack-rs.git" `
             -TargetDir (Join-Path $ResolvedRefsDir "bcpack-rs")

Write-Step "3/5 Baixando headers NuGet (Agility SDK, DirectStorage, WinPixEventRuntime)"
Download-NuGetPackage -PackageId "Microsoft.Direct3D.D3D12" `
                      -DestDir (Join-Path $ResolvedRefsDir "agility-sdk") `
                      -AllowPrerelease:$IncludePrerelease

Download-NuGetPackage -PackageId "Microsoft.Direct3D.DirectStorage" `
                      -DestDir (Join-Path $ResolvedRefsDir "directstorage-sdk") `
                      -AllowPrerelease:$IncludePrerelease

Download-NuGetPackage -PackageId "WinPixEventRuntime" `
                      -DestDir (Join-Path $ResolvedRefsDir "winpix") `
                      -AllowPrerelease:$IncludePrerelease

if ($DownloadTools) {
    Write-Step "4/5 Baixando ferramentas CLI (DXC e PresentMon)"
    $toolsDir = Join-Path $ResolvedRefsDir "tools"
    New-Item -ItemType Directory -Path $toolsDir -Force | Out-Null

    try {
        Download-GitHubReleaseAsset -Repo "microsoft/DirectXShaderCompiler" `
                                    -AssetRegex "^dxc_.*\.zip$" `
                                    -DestDir (Join-Path $toolsDir "dxc") `
                                    -ToolName "DirectX Shader Compiler (DXC)"
    } catch {
        Write-Warn "Falha ao baixar DXC: $($_.Exception.Message)"
    }

    try {
        Download-GitHubReleaseAsset -Repo "GameTechDev/PresentMon" `
                                    -AssetRegex "PresentMon-.*-x64\.exe$" `
                                    -DestDir (Join-Path $toolsDir "presentmon") `
                                    -ToolName "PresentMon CLI"
    } catch {
        Write-Warn "Falha ao baixar PresentMon: $($_.Exception.Message)"
    }
} else {
    Write-Step "4/5 Download de ferramentas CLI pulado (use -DownloadTools para baixar DXC e PresentMon)"
}

Write-Step "5/5 Verificando ferramentas de CLI no PATH"
$checks = @(
    @{ Name = "rga";           Desc = "Radeon GPU Analyzer (AMD RDTS)";  Url = "https://gpuopen.com/rga/" },
    @{ Name = "rgd";           Desc = "Radeon GPU Detective (AMD RDTS)"; Url = "https://gpuopen.com/rgd/" },
    @{ Name = "dxc";           Desc = "DirectX Shader Compiler";         Url = "https://github.com/microsoft/DirectXShaderCompiler/releases" },
    @{ Name = "pixtool";       Desc = "PIX on Windows CLI";              Url = "https://devblogs.microsoft.com/pix/download/" },
    @{ Name = "PresentMon";    Desc = "PresentMon CLI";                  Url = "https://github.com/GameTechDev/PresentMon/releases" },
    @{ Name = "cargo-nextest"; Desc = "Rust test runner rapido";         Url = "cargo install cargo-nextest --locked" },
    @{ Name = "samply";        Desc = "CPU profiler para Windows/Rust";  Url = "cargo install samply --locked" }
)

foreach ($item in $checks) {
    $cmd = Get-Command $item.Name -ErrorAction SilentlyContinue
    if ($cmd) {
        Write-Ok "$($item.Name) encontrado ($($cmd.Source))"
    } else {
        Write-Warn "$($item.Name) nao encontrado no PATH ($($item.Desc)) -> $($item.Url)"
    }
}

Write-Host "`nReferencias prontas em: $((Resolve-Path $ResolvedRefsDir).Path)" -ForegroundColor Green
Write-Host "Dica: Baixe manualmente o AMD RDNA Performance Guide e o GFX12 ISA PDF em https://gpuopen.com/manuals/ e salve em $ResolvedRefsDir\amd-docs\" -ForegroundColor Gray
