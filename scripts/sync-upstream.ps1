<#
.SYNOPSIS
    Checks local branches (`main` and `dev`) against `upstream` (`eikkapine/jaxe`),
    and optionally fetches read-only reference remotes (`darner`, `foxhound`, `sandbar`).

.EXAMPLE
    .\scripts\sync-upstream.ps1
    Fetches `upstream` (`--no-tags`) and lists commits not yet in `dev` when a common base exists.

.EXAMPLE
    .\scripts\sync-upstream.ps1 -FetchRefs
    Fetches `darner`, `foxhound`, and `sandbar` (`--no-tags`) and shows their latest 10 commits.
#>
[CmdletBinding()]
param(
    [switch]$Apply,
    [switch]$Rebase,
    [switch]$FetchRefs
)

$ErrorActionPreference = 'Stop'

function Invoke-Git {
    param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Args)
    & git @Args
    if ($LASTEXITCODE -ne 0) {
        throw "git $($Args -join ' ') failed with exit code $LASTEXITCODE"
    }
}

$repoRoot = (& git rev-parse --show-toplevel 2>$null)
if ($LASTEXITCODE -ne 0 -or -not $repoRoot) {
    throw "Run this script from inside the Git repository."
}
Set-Location $repoRoot

if ($FetchRefs) {
    foreach ($refRemote in @('darner', 'foxhound', 'sandbar')) {
        $exists = (& git remote) -contains $refRemote
        if (-not $exists) {
            Write-Warning "Remote '$refRemote' is not configured; skipping."
            continue
        }
        Write-Host "==> Fetching $refRemote (--no-tags)..." -ForegroundColor Cyan
        Invoke-Git fetch $refRemote --no-tags
        $refBranch = (& git symbolic-ref --short "refs/remotes/$refRemote/HEAD" 2>$null)
        if (-not $refBranch) {
            $refBranch = "$refRemote/main"
        }
        Write-Host "Latest 10 commits on ${refBranch}:" -ForegroundColor Yellow
        Invoke-Git log -n 10 --oneline $refBranch
    }
    if (-not $Apply) { exit 0 }
}

$upstreamExists = (& git remote) -contains 'upstream'
if (-not $upstreamExists) {
    throw "Remote 'upstream' is not configured."
}

Write-Host "==> Fetching upstream (--no-tags)..." -ForegroundColor Cyan
Invoke-Git fetch upstream --no-tags

$branch = (& git rev-parse --abbrev-ref HEAD).Trim()
$dirty = (& git status --porcelain)

$hasCommonBase = $false
& git merge-base dev upstream/main *> $null
if ($LASTEXITCODE -eq 0) {
    $hasCommonBase = $true
}

Write-Host "`nCurrent branch: $branch" -ForegroundColor Green
if ($hasCommonBase) {
    $incoming = (& git log --oneline "dev..upstream/main")
    $ahead = (& git log --oneline "upstream/main..dev")
    Write-Host "Commits in upstream/main not yet in dev: $(@($incoming).Count)" -ForegroundColor Yellow
    if ($incoming) { $incoming | ForEach-Object { Write-Host "  $_" } }
    Write-Host "Commits in dev ahead of upstream/main: $(@($ahead).Count)" -ForegroundColor Yellow
    if ($ahead) { $ahead | ForEach-Object { Write-Host "  $_" } }
} else {
    Write-Warning "upstream/main has no common Git merge-base with dev (republished root history). Inspect with 'git show' and port manually."
    Invoke-Git log -n 10 --oneline upstream/main
}

if (-not $Apply) {
    if ($dirty) {
        Write-Warning "Working tree has uncommitted changes."
    }
    exit 0
}

if (-not $hasCommonBase) {
    throw "Refusing -Apply: upstream/main does not share a Git merge-base with dev. Port commits manually with 'git show' / 'cherry-pick'."
}
if ($dirty) {
    throw "Working tree is dirty. Commit or stash your changes before running -Apply."
}
if ($branch -ne 'dev') {
    throw "Switch to 'dev' before running -Apply (current branch: '$branch')."
}

Write-Host "`n==> Fast-forwarding local 'main' to upstream/main..." -ForegroundColor Cyan
Invoke-Git fetch upstream main:main

if ($Rebase) {
    Write-Host "==> Rebasing 'dev' onto upstream/main..." -ForegroundColor Cyan
    Invoke-Git rebase upstream/main
} else {
    Write-Host "==> Merging upstream/main into 'dev' (--no-ff)..." -ForegroundColor Cyan
    Invoke-Git merge --no-ff upstream/main -m "chore(sync): merge upstream/main into dev"
}

Write-Host "`nSync complete. Run 'cargo test --offline --locked -p xtask' and 'cargo xtask policy' to verify." -ForegroundColor Green
