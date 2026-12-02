# Starts the title with the settings this fork is played with (README.md, "How to run it").
#   scripts\play.ps1 -Exe <path of your own copy's executable>
# -Safe         without the newer, faster ways (the first thing to try when something is wrong)
# -RayTracing   the title's own ray-traced indirect light: lit interiors, about a third slower
# -Build        target\diag (the default, the build all measurements are of) or target\release
# -More         other settings: -More @{REDHEX_PANEL='1'}
# Run it from a normal window, not as administrator: the driver then keeps its shader cache elsewhere.
param(
    [Parameter(Mandatory)][string]$Exe,
    [switch]$Safe,
    [switch]$RayTracing,
    [ValidateSet('diag', 'release')][string]$Build = 'diag',
    [hashtable]$More = @{}
)
$settings = @{
    REDHEX_TEXTURE_NO_WAIT = '1'; REDHEX_RELAY = '2'; REDHEX_WIDE_BACK = '1'; REDHEX_CARD_REHASH_RUNS = '1'
    REDHEX_JOIN_COPIES = '1'; REDHEX_INDIRECT_WINDOW = '1'; REDHEX_RELAY_COPY = '1'; REDHEX_CARD_STEPS = '2'
    REDHEX_INDIRECT_BATCH = '2'; REDHEX_MAP_THREADS = '1'; REDHEX_TITLE_PRIORITIES = '0'; REDHEX_CARD_AWAKE = '1'
    REDHEX_SHOW_AFTER = '1'; REDHEX_AMBIENT = '0.8'; REDHEX_D3D12_DRED = 'light'
}
if ($Safe) {
    $settings.REDHEX_UNDER_WIDE = '0'; $settings.REDHEX_LAND_ECHO = '0'
} else {
    $settings.REDHEX_THIN = '1'; $settings.REDHEX_JOIN_PARTS = '8'; $settings.REDHEX_UPLOAD_AHEAD = '1'
}
if ($RayTracing) { $settings.REDHEX_BVH_BUILDER = '1' }
foreach ($k in $More.Keys) { $settings[$k] = $More[$k] }

$redhex = Join-Path $PSScriptRoot "..\target\$Build\redhex.exe"
if (-not (Test-Path $redhex)) { Write-Host "No $redhex. Build it first (README.md)."; exit 1 }
if (-not (Test-Path $Exe)) { Write-Host "No $Exe."; exit 1 }
# (Other settings left over in this window go; where your files are stays.)
$paths = 'REDHEX_CONFIG', 'REDHEX_GAME_DIR', 'REDHEX_CACHE_DIR', 'REDHEX_DATA_DIR', 'REDHEX_FIDELITYFX_DIR'
$inherited = @(Get-ChildItem Env:REDHEX_* | Where-Object { $_.Name -notin $paths })
foreach ($entry in $inherited) { Remove-Item "Env:$($entry.Name)" }
foreach ($k in $settings.Keys) { Set-Item "Env:$k" $settings[$k] }
$discarded = $inherited | Where-Object {
    $_.Name -notin $More.Keys -and -not $_.Value.Equals([Environment]::GetEnvironmentVariable($_.Name))
} | Sort-Object Name
if ($discarded) {
    Write-Host "Discarded inherited values for $($discarded.Name -join ', '). Use -More to pass them explicitly."
}
$Exe = (Resolve-Path $Exe).Path
Push-Location (Join-Path $PSScriptRoot '..')   # redhex.toml is looked for here
try { & $redhex run $Exe --execute } finally { Pop-Location }
