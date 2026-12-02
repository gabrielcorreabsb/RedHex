# RedHex launcher: detects the PC, picks settings for a steady 30 fps, runs the game.
# Settings live in redhex.ini beside this file; every run writes logs\run-<time>.log and settings-<time>.txt, plus logs\launcher.log for the launcher itself.
param([switch]$NoGui, [switch]$Warm)
$ErrorActionPreference = 'Stop'
# The .cmd starts PowerShell with a hidden window (no Win32 calls to hide it: those look like malware to
# antivirus heuristics). A startup error is shown in a message box (see the window section).
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$Root = $PSScriptRoot
$Exe = Join-Path $Root 'redhex.exe'
$Ini = Join-Path $Root 'redhex.ini'
$Repo = 'snaked/redhex'
# The title's executable and title ID come from the game folder's own MicrosoftGame.Config, so any title
# folder the player picks works; nothing title-specific is written here.
function Read-TitleInfo($dir) {
    $cfg = if ($dir) { Join-Path $dir 'MicrosoftGame.Config' } else { $null }
    if (-not $cfg -or -not (Test-Path -LiteralPath $cfg)) { return $null }
    $text = Get-Content -LiteralPath $cfg -Raw
    $exe = [regex]::Match($text, '<Executable\s+Name="([^"]+)"').Groups[1].Value
    $id = [regex]::Match($text, '<TitleId>\s*([0-9A-Fa-f]+)\s*</TitleId>').Groups[1].Value
    if (-not $exe) { return $null }
    [pscustomobject]@{ Exe = $exe; TitleId = $id.ToUpper() }
}
$GameExeName = ''
$TitleId = ''
function Set-Title($dir) {
    $t = Read-TitleInfo $dir
    if ($t) { $script:GameExeName = $t.Exe; $script:TitleId = $t.TitleId }
    [bool]$t
}
$Version = if (Test-Path "$Root\version.txt") { (Get-Content "$Root\version.txt" -Raw).Trim() } else { '' }
# Shader cache and saves: storage.ini (written by RedHex Launcher's Tools page) names them; an empty or
# missing entry is the runtime's default %LOCALAPPDATA%\redhex\<name>, which a new release folder still finds.
# A relative entry is relative to this folder.
function Get-StorageDir($key, $name) {
    $ini = Join-Path $Root 'storage.ini'
    if (Test-Path -LiteralPath $ini) {
        foreach ($line in Get-Content -LiteralPath $ini -Encoding UTF8) {
            if ($line -match "^\s*$key\s*=\s*`"?([^`"]*?)`"?\s*$" -and $Matches[1]) {
                return [IO.Path]::GetFullPath([IO.Path]::Combine($Root, $Matches[1]))
            }
        }
    }
    Join-Path $env:LOCALAPPDATA "redhex\$name"
}
$CacheDir = Get-StorageDir 'CacheDir' 'cache'
$DataDir = Get-StorageDir 'DataDir' 'data'
# GUI form handle; $null until the window section builds it (NoGui/Warm paths never create it).
$f = $null

function Show-Msg($text, $buttons = 'OK', $icon = 'Information') { [Windows.Forms.MessageBox]::Show($text, 'RedHex', $buttons, $icon) }

# ---------- hardware ----------
function Get-Hardware {
    $gpus = @()
    try { $gpus = @(Get-CimInstance Win32_VideoController -ErrorAction Stop | Where-Object { $_.Name -match 'AMD|Radeon' -and $_.Name -notmatch 'Graphics$' }) } catch { $gpus = @() }
    if (-not $gpus.Count) { try { $gpus = @(Get-CimInstance Win32_VideoController -ErrorAction Stop) } catch { $gpus = @() } }
    $gpu = $gpus | Select-Object -First 1
    $name = if ($gpu) { $gpu.Name } else { '' }
    # Real VRAM size: Win32_VideoController caps at 4 GB, the driver key has the 64-bit value.
    # Only the driver key of the chosen GPU counts (another card may be bigger).
    $vram = 0
    if ($name) {
    try {
    Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}' -ErrorAction Stop | ForEach-Object {
        $p = Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue
        $v = $p.'HardwareInformation.qwMemorySize'
        if ($p.DriverDesc -eq $name -and $v -and [uint64]$v -gt $vram) { $vram = [uint64]$v }
    }
    } catch { }
    }
    $warn = @()
    if (-not $vram -and $gpu.AdapterRAM) { $vram = [uint64]$gpu.AdapterRAM; $warn += 'VRAM read from WMI, may show max 4 GB' }
    if (-not $vram) { $warn += 'VRAM unknown, Auto uses Low' }
    $gen = switch -Regex ($name) {
        'RX\s*9\d{3}' { 'RDNA4' } 'RX\s*7\d{3}' { 'RDNA3' } 'RX\s*6\d{3}' { 'RDNA2' } default { 'Unknown' }
    }
    if ($gen -eq 'Unknown') { $warn += 'GPU not recognized (needs AMD RX 6000 or newer)' }
    $ramBytes = 0; $cpuName = ''
    try { $ramBytes = (Get-CimInstance Win32_ComputerSystem -ErrorAction Stop).TotalPhysicalMemory } catch { $warn += 'RAM size unreadable' }
    try { $cpuName = (Get-CimInstance Win32_Processor -ErrorAction Stop | Select-Object -First 1).Name.Trim() } catch { $cpuName = 'Unknown CPU'; $warn += 'CPU name unreadable' }
    if (-not $name) { $name = 'Unknown GPU' }
    [pscustomobject]@{
        Gpu = $name; Gen = $gen
        Driver = if ($gpu) { $gpu.DriverVersion } else { '' }
        VramGB = [math]::Round($vram / 1GB)
        RamGB = [math]::Round($ramBytes / 1GB)
        Threads = [Environment]::ProcessorCount
        Cpu = $cpuName
        Warning = $warn -join '; '
    }
}

# ---------- settings ----------
$Defaults = [ordered]@{
    GameDir = ''; Quality = 'Auto'; Resolution = 'Auto'; Console = 'Auto'; FrameRate = 'Locked 30'; RayTracing = 'Off'
    Window = 'Borderless'; Overlay = 'Off'; Mouse = 'On'; Performance = 'Off'; Upscaler = 'Auto'; UpscaleQuality = 'Performance'; FrameGen = 'Off'; Precompile = 'On'; Ultrawide = 'Auto'; Extra = ''
}
function Load-Settings {
    $s = [ordered]@{}; foreach ($k in $Defaults.Keys) { $s[$k] = $Defaults[$k] }
    if (Test-Path $Ini) { Get-Content $Ini | Where-Object { $_ -match '^(\w+)=(.*)$' } | ForEach-Object { $s[$Matches[1]] = $Matches[2] } }
    if (-not $s.GameDir) {
        foreach ($d in @((Split-Path $Root), $Root)) { if (Read-TitleInfo $d) { $s.GameDir = $d; break } }
    }
    [void](Set-Title $s.GameDir)
    # Migrate old ini values: 'Locked 30 + Frame Gen' was a FrameRate option before frame
    # generation got its own row; keep its intent instead of silently dropping it.
    if ($s.FrameRate -eq 'Locked 30 + Frame Gen') { $s.FrameRate = 'Locked 30'; if ($s.FrameGen -eq 'Off') { $s.FrameGen = 'Auto (newest for this card)' } }
    $s
}
function Save-Settings($s) { $s.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" } | Set-Content $Ini -Encoding UTF8 }

# Proven base (RedHex balanced profile): every tier starts here.
$Base = [ordered]@{
    REDHEX_FSR_PC = 1; REDHEX_AMBIENT = 0.75; REDHEX_AMBIENT_AIR = 1.5; REDHEX_AMBIENT_REFLECT = 1.0; REDHEX_SCALAR_SPLITS = 0
    REDHEX_FRAMEGEN_AHEAD = 1; REDHEX_FRAMEGEN_HUDLESS = 1; REDHEX_COMPUTE_WAIT_MS = 5000; REDHEX_COMPUTE_LATE_WAIT_MS = 400
    REDHEX_PIPELINE_WAIT_MS = 16
    REDHEX_HELPER_PRIORITY = 1; REDHEX_SUBMIT_FRAMES = 2; REDHEX_CARD_STEPS = 2; REDHEX_PLACED_ORDER = 1; REDHEX_FETCH_CHECK = 1
    REDHEX_TEXTURE_NO_WAIT = 1; REDHEX_TEXTURE_LOOK_MS = 350; REDHEX_RELAY = 2; REDHEX_WIDE_BACK = 1; REDHEX_WIDE_SPIN = 100
    REDHEX_CARD_REHASH_RUNS = 1; REDHEX_JOIN_COPIES = 1; REDHEX_JOIN_BARRIERS = 1; REDHEX_UP_QUEUE = 1; REDHEX_INDIRECT_WINDOW = 0
    REDHEX_RELAY_COPY = 1; REDHEX_INDIRECT_BATCH = 1; REDHEX_MAP_THREADS = 1; REDHEX_CARD_AWAKE = 1; REDHEX_SHOW_AFTER = 1
    REDHEX_KEEP_SHOWN = 2; REDHEX_TEXTURE_AWAY_MS = 10000; REDHEX_THIN = 1; REDHEX_THIN_THREADS = 4; REDHEX_LAND_THREADS = 3
    REDHEX_LAND_SKIP = 1; REDHEX_JOIN_PARTS = 16; REDHEX_UPLOAD_AHEAD = 1; REDHEX_HOLES_ONCE = 30; REDHEX_FILE_CACHE = 1
    # GPU writes stay on the card (fast); the CPU's own stores go up dword by dword so they never
    # overwrite what shaders wrote beside them (corrupted meshes otherwise). A larger minimum size
    # also avoids that, but its copy-backs are much slower.
    REDHEX_WC_NO_BACK = 1; REDHEX_WC_KEEP_STORES = 1
    REDHEX_CLOSED_PLAN = 1; REDHEX_PORT_JOURNAL = 1; REDHEX_PORT_GUARD = 1; REDHEX_PORT_DESCRIPTORS = 1
    REDHEX_SWEEP_ASYNC = 1; REDHEX_LIBRARY = 1; REDHEX_LIBRARY_STORE_LATER = 1; REDHEX_LIBRARY_SAVE_S = 60; REDHEX_PIPELINE_BOOK = 1
    REDHEX_PIPELINE_WORKERS = 4; REDHEX_RESIDENCY = 1; REDHEX_SEGMENT_TIGHT = 92; REDHEX_STAGING_IDLE_MS = 1500
    REDHEX_WINDOW_IDLE_MS = 2500; REDHEX_SCRATCH_SPARE_MB = 128; REDHEX_READ_KEEP_MB = 16; REDHEX_WAIT_RESIDENT = 'textures'
    REDHEX_KEEP_FREED = 0; REDHEX_LIST_IDLE_MOST = 1024; REDHEX_LIST_IDLE_TRIM_S = 60; REDHEX_LATE_WAIT_LISTS = 160
    REDHEX_BURY_LAG = 4; REDHEX_SNAPSHOT_POOL = 32; REDHEX_MEMORY_MAP = 0; REDHEX_FILE_PHYSICAL = 'auto'
    REDHEX_STAGING_BAR = 0; REDHEX_SEND_BAR = 0
    REDHEX_VIEW_HEAP_BITS = 22          # hazza: larger descriptor heap so dense scenes never refuse draws
    REDHEX_SKIP_PIPELINES = '240cb516c1af0bc3'   # RDNA4 driver crash in one hair-shadow shader
    REDHEX_KBM_PC = 1; REDHEX_PANEL = 1
    # Game buffers used in place on the card instead of copied back every frame (far less copy
    # time per frame), FSR 4 Performance, title-thread fill.
    REDHEX_PORT_CONSTANTS = 1; REDHEX_PORT_ALL = 1; REDHEX_CARD_BUFFERS_MIN_MB = 1; REDHEX_WINDOW_KB = 512
    # Constant views read in place, not copied into each list's scratch (less shared memory).
    REDHEX_PORT_CBV = 1
    REDHEX_FSR_4K = 'performance'; REDHEX_FILL_TITLE = 2
    # mimalloc gives freed memory back at once instead of holding it: steadier frames, lower peak RAM.
    MIMALLOC_PURGE_DELAY = 0; MIMALLOC_ARENA_EAGER_COMMIT = 0
    # Windows in CPU-mapped card memory: the default policy lets them grow until the GPU slows down; capped.
    REDHEX_WINDOWS_BAR_MB = 1024; REDHEX_CARD_WINDOWS_MB = 2560
}

# Tier: what this PC gets. Returns env overrides and a one-line summary.
function Get-Tier($hw, $s, [bool]$NoMod = $false) {
    $e = [ordered]@{}
    $q = $s.Quality
    if ($q -eq 'Auto') { $q = if ($hw.VramGB -ge 16) { 'High' } elseif ($hw.VramGB -ge 12) { 'Medium' } else { 'Low' } }
    switch ($q) {
        # Leave headroom under the VRAM budget: Windows can shrink the budget during play, and what
        # does not fit spills into system RAM, where the GPU reads it slowly over PCIe (textures load
        # late or stay black). Texture room/keep and window caps below the base's policy corrupted textures.
        'High'   { $e.REDHEX_TEXTURE_MAX = 'auto'; $e.REDHEX_CARD_BUFFERS_MB = 'auto' }
        'Medium' { $e.REDHEX_TEXTURE_MAX = 1024; $e.REDHEX_TEXTURE_ROOM_PERCENT = 75; $e.REDHEX_TEXTURE_KEEP_PERCENT = 60
                   $e.REDHEX_CARD_BUFFERS_MB = 1024; $e.REDHEX_CARD_WINDOWS_MB = 768; $e.REDHEX_CARD_WINDOWS_PERCENT = 70
                   $e.REDHEX_CARD_ROOM_FOR_TARGETS_MB = 2560 }
        'Low'    { # fits 8 GB cards (RX 7600 / RX 6600)
                   $e.REDHEX_TEXTURE_MAX = 512; $e.REDHEX_TEXTURE_KEEP_PERCENT = 40; $e.REDHEX_TEXTURE_ROOM_PERCENT = 65
                   $e.REDHEX_TEXTURE_STAGE_MB = 64; $e.REDHEX_CARD_BUFFERS_MIN_KB = 128; $e.REDHEX_CARD_BUFFERS_MB = 768
                   $e.REDHEX_CARD_ROOM_FOR_TARGETS_MB = 2048; $e.REDHEX_SEGMENT_TIGHT = 85; $e.REDHEX_WINDOW_BUDGET_MB = 96
                   $e.REDHEX_CARD_WINDOWS_MB = 384; $e.REDHEX_CARD_WINDOWS_PERCENT = 65 }
    }
    # RAM: hosts with 32 GB+ RAM keep wider spare pools and track physical RAM pressure instead of
    # pagefile-commit latching; smaller hosts keep lean pools (and SSD backing under 24 GB).
    # Upload spares stay 128 MB on both tiers: at 8/24 MB every frame made its upload memory anew (~330 buffers a
    # second, GBs zeroed), which cost p10 fps and slow frames and raised peak RAM, not lowered it.
    # Copies of title memory in the card's memory nothing read for 30 s go (they were kept ten minutes).
    if ($hw.RamGB -ge 30) {
        $e.REDHEX_FILE_PHYSICAL = 0
        $e.REDHEX_PRESSURE_PHYSICAL = 1
        $e.REDHEX_LIST_IDLE_MOST = 512; $e.REDHEX_LIST_IDLE_TRIM_S = 45
        $e.REDHEX_LATE_WAIT_LISTS = 160; $e.REDHEX_SNAPSHOT_POOL = 32; $e.REDHEX_STAGING_MAX_MB = 256
        $e.REDHEX_STAGING_IDLE_MS = 2000; $e.REDHEX_WINDOW_IDLE_MS = 3500
        $e.REDHEX_CARD_WINDOW_IDLE_MS = 30000
        $e.REDHEX_READ_KEEP_MB = 32
        $e.REDHEX_SEND_SPARE_MB = 128; $e.REDHEX_SCRATCH_SPARE_MB = 128
    } else {
        if ($hw.RamGB -lt 24) { $e.REDHEX_FILE_PHYSICAL = 1 } else { $e.REDHEX_FILE_PHYSICAL = 0 }
        $e.REDHEX_LIST_IDLE_MOST = 128; $e.REDHEX_LIST_IDLE_TRIM_S = 30
        $e.REDHEX_LATE_WAIT_LISTS = 128; $e.REDHEX_SNAPSHOT_POOL = 24; $e.REDHEX_STAGING_MAX_MB = 96
        $e.REDHEX_STAGING_IDLE_MS = 1000; $e.REDHEX_WINDOW_IDLE_MS = 2000
        $e.REDHEX_CARD_WINDOW_IDLE_MS = 30000
        $e.REDHEX_READ_KEEP_MB = 8
        $e.REDHEX_SEND_SPARE_MB = 128; $e.REDHEX_SCRATCH_SPARE_MB = 128
    }
    # CPU: worker threads by core count (6-core parts keep 2 pipeline workers, the game needs the rest).
    $t = $hw.Threads
    $e.REDHEX_PIPELINE_WORKERS = [math]::Max(2, [math]::Min(6, [int]($t / 4)))
    # List translation: more threads on big CPUs (4 cannot keep up there), fewer on smaller ones.
    if ($t -ge 16) { $e.REDHEX_THIN_THREADS = 8; $e.REDHEX_LAND_THREADS = 4 }
    elseif ($t -ge 12) { $e.REDHEX_THIN_THREADS = 6 }
    if ($t -lt 12) { $e.REDHEX_THIN_THREADS = 4; $e.REDHEX_LAND_THREADS = 2; $e.REDHEX_JOIN_PARTS = 12 }
    if ($t -le 12) { $e.REDHEX_HELPER_PRIORITY = 0; $e.REDHEX_SUBMIT_FRAMES = 1 }

    # Console profile: Series X (less flicker, fuller LODs) needs 32 GB RAM and a 16 GB card;
    # Series S makes the title itself use less memory (16 GB RAM PCs).
    $cp = $s.Console -replace ' \(.*$', ''
    # Auto is Series S: Series X halves fps while driving (same build: 16.5 vs 30.0 median); pick it by hand.
    if ($cp -eq 'Auto') { $cp = 'Series S' }
    $console = if ($cp -eq 'Series X') { 'series-x' } else { 'series-s' }
    # FSR 4K swaps in a Series X frontend: with Series S the title exits at start.
    if ($console -eq 'series-s') { $e.REDHEX_FSR_4K = '0' }
    # Output size. Each profile has its own: Series S 1080p (PC FSR from 720p), Series X 4K (PC FSR to 4K); the
    # title ignores the size DXGI reports. Another size, or an ultrawide monitor, is made by the VI-Ultrawide mod
    # (Get-ResolutionMod): the game renders at it and lays out its HUD for it, with its own upscaler (its FSR only
    # has tables for the profile's own size, so the PC FSR and frame generation are not used then).
    $natural = if ($console -eq 'series-x') { '4K' } else { '1080p' }
    $pick = $s.Resolution
    $size = $null
    if (-not $NoMod) {
        if ($s.Ultrawide -ne 'Off' -and (Test-WideScreen)) {
            $pb = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
            $size = "$($pb.Width)x$($pb.Height)"
        } elseif ($pick -in '1080p', '1440p', '4K' -and $pick -ne $natural) {
            $size = switch ($pick) { '4K' { '3840x2160' } '1440p' { '2560x1440' } default { '1920x1080' } }
        }
    }
    $custom = [bool]$size
    if ($custom) {
        $e.REDHEX_DISPLAY_MODE = $size
        $e.REDHEX_ULTRAWIDE_DLL = $UwDll
        $e.REDHEX_FSR_4K = '0'
        $res = "$size $cp"
    } else {
        # (What DXGI reports, for the window: 1440p on 16 GB+ cards with Auto, as before.)
        $dm = if ($pick -eq 'Auto') { if ($hw.VramGB -ge 16) { '1440p' } else { '1080p' } } else { $pick }
        $e.REDHEX_DISPLAY_MODE = switch ($dm) { '4K' { '3840x2160' } '1440p' { '2560x1440' } default { '1920x1080' } }
        $res = "$natural $cp"
    }

    # Upscaler: FSR 4 (RDNA4 / RX 9000) or FSR 3.1 (any card) at the chosen quality; Off = the game's own.
    $up = ($s.Upscaler -replace ' \(.*$', '')
    if ($up -eq 'Auto') { $up = if ($hw.Gen -in 'RDNA4', 'RDNA3', 'RDNA2') { 'FSR 4' } else { 'FSR 3' } }
    # FSR 4: RX 9000 always; RX 7000 / RX 6000 with a 2026 driver (AMD's INT8 FSR 4.1). The runtime asks the
    # driver and falls back to FSR 3.1 by itself when the card is not offered FSR 4 (said in the log).
    if ($up -eq 'FSR 4' -and $hw.Gen -notin 'RDNA4', 'RDNA3', 'RDNA2') { $up = 'FSR 3' }
    if ($up -eq 'Off') { $e.REDHEX_FSR_4K = '0'; $e.REDHEX_FSR_PC = 0 }
    else {
        if ($up -eq 'FSR 3') { $e.REDHEX_FSR_VERSION = 3 }
        if ($e.REDHEX_FSR_4K -ne '0') { $e.REDHEX_FSR_4K = $s.UpscaleQuality.ToLower() }
    }
    # Frame generation needs the PC upscaler. FG 4 (ML) on RDNA2-4: the game falls back to FG 3 itself when the driver lacks it.
    $fg = ($s.FrameGen -replace ' \(.*$', '')
    if ($fg -eq 'Auto') { $fg = if ($hw.Gen -in 'RDNA4', 'RDNA3', 'RDNA2') { 'FSR 4 FG' } else { 'FSR 3 FG' } }   # newest the card may have (falls back to FG 3)
    if ($s.FrameRate -eq 'Locked 30 + Frame Gen' -and $fg -eq 'Off') { $fg = 'FSR 3 FG' }   # legacy ini value (Load-Settings migrates it, kept as a safety net)
    if ($fg -eq 'FSR 4 FG' -and $hw.Gen -notin 'RDNA4', 'RDNA3', 'RDNA2') { $fg = 'FSR 3 FG' }
    if ($up -eq 'Off') { $fg = 'Off' }
    if ($custom) {
        # The game's own upscaler at this size (see the output size above): no PC FSR, no frame generation.
        $fg = 'Off'; $e.REDHEX_FIDELITYFX_FRAMEGEN = 0
        $up = "game's own upscaler (PC FSR only at $natural)"
    }
    $res = "$res, $up"
    if ($fg -ne 'Off') { $res = "$res + $fg" }
    # Frame rate only sets the present interval; frame generation comes solely from the
    # FrameGen row above (the old switch also wrote FRAMEGEN here, so 'Locked 30' could
    # never actually turn FG off when the row said on).
    switch ($s.FrameRate) {
        'Uncapped (unstable)'    { $e.REDHEX_FRAME_INTERVAL_MS = 16.667 }
        default                  { $e.REDHEX_FRAME_INTERVAL_MS = 33.333 }
    }
    $e.REDHEX_VSYNC = 0; $e.REDHEX_ALLOW_TEARING = 1
    $e.REDHEX_FIDELITYFX_FRAMEGEN = switch ($fg) { 'FSR 3 FG' { 1 } 'FSR 4 FG' { 4 } default { 0 } }
    switch ($s.RayTracing) { 'Software' { $e.REDHEX_BVH_BUILDER = 1 } }
    $e.REDHEX_WINDOW_MODE = if ($s.Window -eq 'Borderless') { 'borderless' } else { 'windowed' }
    if ($s.Mouse -eq 'Off') { $e.REDHEX_KBM_PC = 0 }
    if ($s.Overlay -eq 'Off') { $e.REDHEX_PANEL = 0 }
    # Performance mode: less memory (RAM, VRAM, shared GPU memory) and steadier frames for some picture:
    # smaller textures, native output instead of FSR to 4K, tight pools.
    if ($s.Performance -eq 'On') {
        $e.REDHEX_TEXTURE_MAX = 512; $e.REDHEX_FSR_4K = '0'
        $e.REDHEX_STAGING_MAX_MB = 96
        $e.REDHEX_READ_KEEP_MB = 8; $e.REDHEX_LIST_IDLE_MOST = 128
        # On Series X the PC upscaler only runs as FSR to 4K, so with it off there is no FSR and no frame gen.
        if ($console -eq 'series-x' -and $up -ne 'Off') {
            $e.REDHEX_FIDELITYFX_FRAMEGEN = 0
            $res = "$cp, native (performance mode turns FSR and frame gen off on Series X)"
        }
        $res = "$res, performance mode"
    }   # F3 still shows it
    # Advanced switches: KEY=value pairs separated by ';' (values may contain spaces).
    foreach ($kv in ($s.Extra -split ';')) { if ($kv.Trim() -match '^((?:REDHEX|MIMALLOC)_\w+)=(.*)$') { $e[$Matches[1]] = $Matches[2].Trim() } }
    [pscustomobject]@{ Env = $e; Console = $console; Summary = "$q quality, $res, $($s.FrameRate)" }
}

function Set-GameEnv($s, $tier) {
    Get-ChildItem env: | Where-Object Name -match '^(REDHEX|MIMALLOC)_' | ForEach-Object { Remove-Item "env:$($_.Name)" }
    $env:REDHEX_GAME_DIR = $s.GameDir
    $env:REDHEX_CACHE_DIR = $CacheDir; $env:REDHEX_DATA_DIR = $DataDir; $env:REDHEX_FIDELITYFX_DIR = "$Root\fidelityfx"
    $env:REDHEX_LOG = 'info'
    foreach ($m in @($Base, $tier.Env)) { foreach ($k in $m.Keys) { Set-Item "env:$k" ([string]$m[$k]) } }
}

# Checks shared by Play and Warm Shaders; says why when something is missing.
function Test-Ready($s) {
    if (-not (Test-Path -LiteralPath $Exe)) { Show-Msg "redhex.exe is missing from $Root.`nExtract the release zip again (some antivirus tools quarantine it)." 'OK' 'Error' | Out-Null; return $false }
    if (-not $s.GameDir -or -not (Set-Title $s.GameDir) -or -not (Test-Path -LiteralPath (Join-Path $s.GameDir $GameExeName))) { Show-Msg "Pick the game folder first (the one with MicrosoftGame.Config and the title's .exe)." 'OK' 'Warning' | Out-Null; return $false }
    $running = @(Get-Process redhex -ErrorAction SilentlyContinue)
    if ($running) {
        # A first launch can sit without a window for minutes while shaders compile, or hang; offer a way out.
        if ((Show-Msg "The game is already running (it may still be starting, or be stuck with no window).`n`nEnd it and start again?" 'YesNo' 'Question') -ne 'Yes') { return $false }
        try { $running | Stop-Process -Force -ErrorAction SilentlyContinue } catch { }
        try { $running | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue } catch { }
        if (@(Get-Process redhex -ErrorAction SilentlyContinue)) {
            Show-Msg 'The previous game process did not exit. Close it (Task Manager) and try again.' 'OK' 'Warning' | Out-Null
            return $false
        }
    }
    $true
}

# The data folder has no saves yet: offer the newest saves an older release kept in its own data folder
# (this folder or a sibling, from before storage.ini). Copies, never moves.
function Copy-OldSaves {
    if (-not $TitleId) { return }
    $rel = "data\$TitleId\saves"
    if (Test-Path -LiteralPath (Join-Path $DataDir "$TitleId\saves")) { return }
    $old = @(Get-Item -LiteralPath $Root) + @(Get-ChildItem -LiteralPath (Split-Path $Root) -Directory -ErrorAction SilentlyContinue) |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName $rel) } |
        Sort-Object { (Get-Item -LiteralPath (Join-Path $_.FullName $rel)).LastWriteTime } -Descending | Select-Object -First 1
    if (-not $old) { return }
    if ((Show-Msg "No saves in $DataDir yet. Copy your saves from`n$($old.FullName)\data?" 'YesNo' 'Question') -ne 'Yes') { return }
    New-Item -ItemType Directory -Force (Join-Path $DataDir $TitleId) | Out-Null
    Copy-Item -LiteralPath (Join-Path $old.FullName $rel) (Join-Path $DataDir $TitleId) -Recurse
}

# Ultrawide: on a monitor wider than 16:9 the community mod VI-Ultrawide (resolution, FOV, HUD) is fetched once
# from its own GitHub release, pinned and hash-checked, into ultrawide\. Not shipped with us. redhex.exe loads it
# itself once the game is mapped (REDHEX_ULTRAWIDE_DLL): as a dxgi.dll beside the exe it starts too early, takes the
# AMD driver for the game and patches nothing.
$UwUrl = 'https://github.com/outcome/VI-Ultrawide/releases/download/v0.1.5/dxgi.dll'
$UwSha = 'A2FAC3F1BA58221868A5B5AAF85B8A532046F12987FD6A045A8B79D28103D2DC'
$UwDir = Join-Path $Root 'ultrawide'
$UwDll = Join-Path $UwDir 'vi-ultrawide.dll'
function Test-WideScreen {
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $b.Width / [double]$b.Height -gt 1.85
}
# The mod for `$size` ("WxH"): fetched once (pinned, hash-checked) and its options file told the size. $false:
# not there (offline, refused); the game then runs at the profile's own size.
function Get-ResolutionMod($size) {
    # An old copy beside the exe (earlier test builds) would load too early: move it into the folder.
    $old = Join-Path $Root 'dxgi.dll'
    if (Test-Path -LiteralPath $old) {
        if ((Get-FileHash -LiteralPath $old -Algorithm SHA256).Hash -eq $UwSha) {
            New-Item -ItemType Directory -Force $UwDir | Out-Null
            Move-Item -LiteralPath $old -Destination $UwDll -Force
        } else {
            # Not our pinned build: leaving it would load too early and patch nothing, so move it
            # aside (never delete a file the user may have placed) and note it in the launcher log.
            New-Item -ItemType Directory -Force "$Root\logs" | Out-Null
            $aside = "$old.unpinned-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
            Move-Item -LiteralPath $old -Destination $aside -Force
            "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] dxgi.dll beside redhex.exe is not the pinned VI-Ultrawide build; moved aside to $(Split-Path $aside -Leaf)." | Add-Content "$Root\logs\launcher.log"
        }
    }
    if (-not (Test-Path -LiteralPath $UwDll)) {
        New-Item -ItemType Directory -Force $UwDir | Out-Null
        $tmp = "$UwDll.download"
        try {
            Invoke-WebRequest -Uri $UwUrl -OutFile $tmp -UseBasicParsing -TimeoutSec 30
            if ((Get-FileHash -LiteralPath $tmp -Algorithm SHA256).Hash -ne $UwSha) { throw 'hash mismatch' }
            Move-Item -LiteralPath $tmp -Destination $UwDll -Force
        } catch {
            Remove-Item -LiteralPath $tmp -ErrorAction SilentlyContinue
            New-Item -ItemType Directory -Force "$Root\logs" | Out-Null
            "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] Resolution mod not set up ($($_.Exception.Message)); the game runs at its own size." | Add-Content "$Root\logs\launcher.log"
            Write-Warning "Resolution mod not set up ($($_.Exception.Message)); the game runs at its own size (see logs\launcher.log)."
            return $false
        }
    }
    # Its options: the size, never its own guess; everything else (FOV, HUD size) stays as the player set it.
    $w, $h = $size -split 'x'
    $ini = Join-Path $UwDir 'uw-options.ini'
    $text = if (Test-Path -LiteralPath $ini) { [IO.File]::ReadAllText($ini) } else { '' }
    foreach ($kv in @(@('auto_res', 'false'), @('res_x', $w), @('res_y', $h))) {
        $pattern = "(?m)^[ \t]*$($kv[0])[ \t]*=.*$"
        if ($text -match $pattern) { $text = [regex]::Replace($text, $pattern, "$($kv[0]) = $($kv[1])") }
        else { $text += "`r`n$($kv[0]) = $($kv[1])`r`n" }
    }
    [IO.File]::WriteAllText($ini, $text)
    $true
}

function Start-Game($s, $hw) {
    if (-not (Test-Ready $s)) { return }
    if (-not $NoGui) { Copy-OldSaves }
    New-Item -ItemType Directory -Force "$Root\logs" | Out-Null
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $tier = Get-Tier $hw $s
    if ($tier.Env.Contains('REDHEX_ULTRAWIDE_DLL') -and -not (Get-ResolutionMod $tier.Env.REDHEX_DISPLAY_MODE)) {
        $tier = Get-Tier $hw $s $true
        "[$stamp] Resolution mod unavailable; fell back to the profile's own size." | Add-Content "$Root\logs\launcher.log"
    }
    Set-GameEnv $s $tier
    # Translate every shader and compile every pipeline earlier runs met before the game starts, so play
    # does not stutter on them. Both skip what is done (~1 s when nothing changed); after an update or a
    # driver change it takes minutes. Closing its window skips the rest; the game starts either way.
    # (A brand-new install has no pipelines recorded: the first session records them, later launches compile.)
    if ($s.Precompile -ne 'Off') {
        if ($f) { $f.Hide() }
        $prep = Start-Process -FilePath (New-PrepCmd $hw $false $true) -WorkingDirectory $Root -Wait -PassThru
        if ($f) { $f.Show() }
        if ($prep.ExitCode -ne 0) {
            "[$stamp] Shader precompile exited with code $($prep.ExitCode); starting the game anyway." | Add-Content "$Root\logs\launcher.log"
            if ($NoGui) { Write-Warning "Shader precompile exited with code $($prep.ExitCode); starting the game anyway." }
            else { Show-Msg "Shader precompile exited with code $($prep.ExitCode). The game will still start (see logs\launcher.log)." 'OK' 'Warning' | Out-Null }
        }
    }
    $env:REDHEX_LOG_FILE = "$Root\logs\run-$stamp.log"
    $env:REDHEX_FRAME_TIMES_FILE = "$Root\logs\frames-$stamp.csv"
    @("$($hw.Cpu) | $($hw.Threads) threads | $($hw.RamGB) GB RAM | $($hw.Gpu) $($hw.Gen) $($hw.VramGB) GB | driver $($hw.Driver)", $tier.Summary, "console=$($tier.Console)") +
        (Get-ChildItem env: | Where-Object Name -match '^(REDHEX|MIMALLOC)_' | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }) |
        Set-Content "$Root\logs\settings-$stamp.txt"
    Start-Process -FilePath $Exe -WorkingDirectory $Root -ArgumentList @('run', '--console', $tier.Console, "`"$(Join-Path $s.GameDir $GameExeName)`"", '--execute')
}

# Temp batch file: translate all shaders (shaders.rpf + the game exe), then compile recorded pipelines
# (or only used ones when `$usedOnly` is set, for fast PLAY precompile).
# Run from $Root; the game folder comes from REDHEX_GAME_DIR (set by Set-GameEnv) and is expanded inside
# quotes, so spaces, &, ^ and % in folder names are safe. Deletes itself when done.
function New-PrepCmd($hw, $pause, [bool]$usedOnly = $false) {
    $jobs = [math]::Max(2, [int]($hw.Threads * 2 / 3))
    $cmd = Join-Path $env:TEMP "redhex-prep-$(Get-Random).cmd"
    $end = if ($pause) { @('echo.', 'echo Done. You can close this window.', 'pause') } else { @() }
    $warmCmd = if ($usedOnly) { ".\redhex.exe warm --used --jobs $jobs" } else { ".\redhex.exe warm --jobs $jobs" }
    @('@echo off', 'title Preparing shaders (first time after an update: several minutes)',
      'echo Step 1/2: translating shaders (skips what is done)...',
      ".\redhex.exe shaders `"%REDHEX_GAME_DIR%\shaders.rpf`" `"%REDHEX_GAME_DIR%\$GameExeName`"",
      'echo Step 2/2: compiling pipelines (skips what is done)...',
      $warmCmd, 'set REDHEX_PREP_RC=%errorlevel%') + $end +
      # The self-delete line would otherwise end cmd with 0 whatever warm returned.
      @('(goto) 2>nul & del "%~f0" & exit %REDHEX_PREP_RC%') | Set-Content -LiteralPath $cmd -Encoding ASCII
    $cmd
}

function Start-Warm($s, $hw) {
    if (-not (Test-Ready $s)) { return }
    Set-GameEnv $s (Get-Tier $hw $s)
    Start-Process -FilePath (New-PrepCmd $hw $true) -WorkingDirectory $Root
}

function Reset-Shaders {
    if (Get-Process redhex -ErrorAction SilentlyContinue) { Show-Msg 'Close the game first, then use Fix Shaders.' 'OK' 'Warning' | Out-Null; return }
    if (-not (Test-Path -LiteralPath $CacheDir)) { Show-Msg 'There is no shader cache to reset. Run Warm Shaders to build one.' | Out-Null; return }
    $leaf = Split-Path $CacheDir -Leaf
    $old = "$CacheDir-old-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
    Move-Item -LiteralPath $CacheDir $old
    # Keep only the newest moved-aside cache (names sort by time).
    Get-ChildItem -LiteralPath (Split-Path $CacheDir) -Directory -Filter "$leaf-old-*" | Sort-Object Name -Descending | Select-Object -Skip 1 | Remove-Item -Recurse -Force
    Show-Msg "Shader cache moved to $(Split-Path $old -Leaf). Run Warm Shaders next." | Out-Null
}

function Import-Save {
    if (-not $TitleId -and $s.GameDir) { [void](Set-Title $s.GameDir) }
    if (-not $TitleId) { Show-Msg 'Pick the game folder first (MicrosoftGame.Config is needed to locate the title''s save slot).' 'OK' 'Warning' | Out-Null; return }
    $d = New-Object Windows.Forms.OpenFileDialog -Property @{ Filter = 'Save (zip)|*.zip'; Title = 'Pick a save zip (SARCxxxx~...zip)' }
    if ($d.ShowDialog() -ne 'OK') { return }
    $slot = Join-Path $DataDir "$TitleId\saves\0009000000000001\00000000-0000-0000-0000-0000$($TitleId.ToLower())"
    $tmp = Join-Path $env:TEMP "redhex-save-$(Get-Random)"
    try {
        Expand-Archive -LiteralPath $d.FileName -DestinationPath $tmp
        $dirs = @(Get-ChildItem -LiteralPath $tmp -Directory -Recurse | Where-Object Name -match '^(SARC\d+|Player)~')
        if (-not $dirs.Count) { Show-Msg 'No save slots found in that zip (expected SARC...~ or Player~ folders). Nothing was imported.' 'OK' 'Error' | Out-Null; return }
        # Replace the whole save, never merge: leftover SARC folders (or .bak copies) beside the imported
        # ones make the game reject the slot. The previous save goes to data\save-backup-<time>, outside
        # the folders the game reads; so does its storage folder when the zip brings one.
        $backup = Join-Path $DataDir "save-backup-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
        if (Test-Path -LiteralPath $slot) { New-Item -ItemType Directory -Force $backup | Out-Null; Move-Item -LiteralPath $slot (Join-Path $backup 'slot') }
        New-Item -ItemType Directory -Force $slot | Out-Null
        foreach ($x in $dirs) { Copy-Item -LiteralPath $x.FullName (Join-Path $slot $x.Name) -Recurse }
        $storage = @(Get-ChildItem -LiteralPath $tmp -Directory -Recurse | Where-Object Name -eq 'storage') | Select-Object -First 1
        if ($storage) {
            $to = Join-Path $DataDir "$TitleId\storage"
            if (Test-Path -LiteralPath $to) { New-Item -ItemType Directory -Force $backup | Out-Null; Move-Item -LiteralPath $to (Join-Path $backup 'storage') }
            Copy-Item -LiteralPath $storage.FullName $to -Recurse
        }
        $kept = if (Test-Path -LiteralPath $backup) { "`nThe previous save was moved to $backup." } else { '' }
        Show-Msg "Imported $($dirs.Count) save folder(s)$(if ($storage) { ' and storage' }).$kept" | Out-Null
    } catch { Show-Msg "Import failed: $($_.Exception.Message)" 'OK' 'Error' | Out-Null }
    finally { if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue } }
}

# Tags like v2026.11.28 or v1.2.3(-beta) -> [version]; anything else -> $null.
function ConvertTo-Version($tag) { if ("$tag" -match '^v?(\d+(\.\d+){1,3})') { [version]$Matches[1] } }

function Check-Update {
    # Network on a background job while the UI pumps messages, so the window never freezes
    # (before: up to 10 s of dead UI on a slow network).
    if ($f) { $f.Cursor = 'WaitCursor' }
    $job = $null
    try {
        $job = Start-Job -ScriptBlock {
            param($Repo)
            try {
                Invoke-RestMethod "https://codeberg.org/api/v1/repos/$Repo/releases/latest" -Headers @{ 'User-Agent' = 'redhex-launcher' } -TimeoutSec 8
            } catch {
                $code = 0
                try { $code = [int]$_.Exception.Response.StatusCode } catch { }
                [pscustomobject]@{ __error = $_.Exception.Message; __code = $code }
            }
        } -ArgumentList $Repo
        $deadline = (Get-Date).AddSeconds(15)
        while ($job.State -eq 'Running' -and (Get-Date) -lt $deadline) {
            [Windows.Forms.Application]::DoEvents()
            Start-Sleep -Milliseconds 100
        }
        if ($job.State -eq 'Running') {
            try { Stop-Job $job } catch { }
            Show-Msg 'Update check timed out. Try again later.' 'OK' 'Warning' | Out-Null
            return
        }
        $r = Receive-Job $job -ErrorAction SilentlyContinue -WarningAction SilentlyContinue
        if ($r.__error) {
            if ($r.__code -eq 404) { Show-Msg 'No releases published yet.' | Out-Null } else { Show-Msg "Could not check for updates: $($r.__error)" 'OK' 'Warning' | Out-Null }
            return
        }
    $tag = $r.tag_name
    if (-not $tag) { Show-Msg 'No releases published yet.' | Out-Null; return }
    $latest = ConvertTo-Version $tag; $mine = ConvertTo-Version $Version
    if (-not $Version) {
        if ((Show-Msg "Latest release is $tag. Your version is unknown (no version.txt). Open the download page?" 'YesNo' 'Question') -eq 'Yes') { Start-Process $r.html_url }
    } elseif ($latest -and $mine) {
        if ($latest -gt $mine) {
            if ((Show-Msg "New version $tag (you have $Version). Open the download page?" 'YesNo' 'Question') -eq 'Yes') { Start-Process $r.html_url }
        } else { Show-Msg "You have the latest version ($Version)." | Out-Null }
    } elseif ($tag -eq $Version) { Show-Msg "You have the latest version ($Version)." | Out-Null }
    else { Show-Msg "Latest release is $tag, you have $Version (these versions cannot be compared)." | Out-Null }
    } finally {
        try {
            if ($job) { Remove-Job $job -Force -ErrorAction SilentlyContinue }
            if ($f) { $f.Cursor = 'Default' }
        } catch { }
    }
}

# ---------- window ----------
# The .cmd starts PowerShell hidden, so any startup error is shown in a message box.
try {
$hw = Get-Hardware
$s = Load-Settings
if ($NoGui) { Start-Game $s $hw; exit }
if ($Warm) {
    if (-not (Test-Ready $s)) { exit 1 }
    Set-GameEnv $s (Get-Tier $hw $s); $p = Start-Process -FilePath (New-PrepCmd $hw $false) -WorkingDirectory $Root -NoNewWindow -Wait -PassThru; exit $p.ExitCode
}

$Red = [Drawing.Color]::FromArgb(237, 28, 36); $Dark = [Drawing.Color]::FromArgb(20, 20, 22)
$Panel = [Drawing.Color]::FromArgb(38, 38, 42); $Text = [Drawing.Color]::FromArgb(230, 230, 232); $Muted = [Drawing.Color]::FromArgb(150, 150, 156)
$f = New-Object Windows.Forms.Form -Property @{ Text = "RedHex $Version".Trim(); Size = '520,620'; StartPosition = 'CenterScreen'; FormBorderStyle = 'FixedSingle'; MaximizeBox = $false; BackColor = $Dark; ForeColor = $Text; Font = New-Object Drawing.Font('Segoe UI', 10) }
$title = New-Object Windows.Forms.Label -Property @{ Text = 'RedHex'; Font = New-Object Drawing.Font('Segoe UI Semibold', 22); ForeColor = $Red; Location = '20,12'; AutoSize = $true }
$vramText = if ($hw.VramGB) { "$($hw.VramGB) GB" } else { 'VRAM ?' }
$hwText = "$($hw.Gpu) ($($hw.Gen), $vramText)`n$($hw.Cpu), $($hw.RamGB) GB RAM"
if ($hw.Warning) { $hwText += "`nWarning: $($hw.Warning)" }
$hwl = New-Object Windows.Forms.Label -Property @{ Text = $hwText; ForeColor = $Muted; Location = '22,58'; Size = $(if ($hw.Warning) { '470,52' } else { '470,40' }) }
$f.Controls.AddRange(@($title, $hwl))

$y = 110
$boxes = @{}
# Hover help (also shown when hovering the row's name).
$tips = New-Object Windows.Forms.ToolTip -Property @{ AutoPopDelay = 30000; InitialDelay = 300; ReshowDelay = 100 }
$help = @{
    Console     = "Series S (Auto picks it): recommended. Steadier fps, less memory, vehicle damage and physics look right.`nSeries X: fuller detail, but heavier (often ~20 fps), uses more video memory, and damaged cars can show stretched panels.`nSwitch back to Series S if anything looks wrong."
    Resolution  = "Auto: the profile's own size: Series S 1080p (PC FSR from 720p), Series X 4K (PC FSR to 4K).`nAnother size: the game renders and lays out its HUD for it (the free VI-Ultrawide mod, downloaded once). The game's own upscaler is used then: PC FSR and frame generation only run at the profile's own size."
    Upscaler    = "FSR 4 / FSR 3: the PC upscaler (sharper, needed for frame generation).`nFSR 4 runs on RX 9000, and on RX 7000 / RX 6000 with a 2026 AMD driver (slower there than FSR 3; falls back to FSR 3 if the driver does not offer it). Auto picks FSR 4 on RX 6000 and newer (FSR 3 where the driver has no FSR 4).`nOff: the game's own built-in upscaler runs instead. It can ghost (trails behind moving things)."
    UpscaleQuality = "Series X only (its PC FSR to 4K). On Series S the game itself renders 720p for 1080p, which the overlay shows as FSR4 QUALITY whatever is picked here."
    FrameGen    = "Needs the Upscaler on. Doubles the frames you see, not the game speed.`nBelow about 25 real fps it smears moving objects."
    Performance = "Uses less video memory and RAM: textures at most 512 px, smaller spare buffers.`n`nOn Series X it also turns OFF FSR and frame generation (the PC FSR there only runs as FSR to 4K, which needs the memory). Upscaler, Upscale quality and Frame generation then do nothing.`n`nLeave it off on 16 GB cards and PCs with 32 GB of RAM."
    Ultrawide   = "Auto: on a monitor wider than 16:9 (21:9, 32:9) the game runs at the monitor's size with the right FOV and HUD (the free VI-Ultrawide mod, downloaded once). The game's own upscaler is used then (no PC FSR / frame generation).`nOff: the profile's own size, shown with bars."
    Precompile  = "Before every start, compiles the shaders earlier sessions met, so play does not stutter.`nAbout a second when nothing changed; several minutes after an update or a driver update."
}
function Add-Row($label, $key, $items) {
    $l = New-Object Windows.Forms.Label -Property @{ Text = $label; Location = "22,$($script:y + 3)"; Size = '150,24' }
    $c = New-Object Windows.Forms.ComboBox -Property @{ DropDownStyle = 'DropDownList'; Location = "180,$script:y"; Size = '300,26'; BackColor = $Panel; ForeColor = $Text; FlatStyle = 'Flat' }
    $c.Items.AddRange($items); $c.SelectedItem = $s[$key]
    if ($c.SelectedIndex -lt 0) {
        $base = "$($s[$key])" -replace ' \(.*$', ''
        $same = @($items | Where-Object { ($_ -replace ' \(.*$', '') -eq $base })
        if ($same) { $c.SelectedItem = $same[0] } else { $c.SelectedIndex = 0 }
    }
    if ($help[$key]) { $tips.SetToolTip($l, $help[$key]); $tips.SetToolTip($c, $help[$key]); $l.Text += ' (?)' }
    $f.Controls.AddRange(@($l, $c)); $script:boxes[$key] = $c; $script:y += 36
}
Add-Row 'Quality' 'Quality' @('Auto', 'High', 'Medium', 'Low')
Add-Row 'Resolution' 'Resolution' @('Auto', '1080p', '1440p', '4K')
Add-Row 'Console profile' 'Console' @('Auto', 'Series S', 'Series X (heavier)')
if ($s.Console -like 'Series X*') { $boxes.Console.SelectedItem = 'Series X (heavier)' }
Add-Row 'Frame rate' 'FrameRate' @('Locked 30', 'Uncapped (unstable)')
if ($s.Upscaler -like 'FSR 4*') { $s.Upscaler = 'FSR 4' }
Add-Row 'Upscaler' 'Upscaler' @('Auto', 'FSR 4', 'FSR 3', 'Off')
Add-Row 'Upscale quality' 'UpscaleQuality' @('Performance', 'Balanced', 'Quality')
Add-Row 'Frame generation' 'FrameGen' @('Off', 'Auto (newest for this card)', 'FSR 3 FG', 'FSR 4 FG')
Add-Row 'Ray tracing' 'RayTracing' @('Off', 'Software')
Add-Row 'Window' 'Window' @('Borderless', 'Windowed')
Add-Row 'Ultrawide' 'Ultrawide' @('Auto', 'Off')
Add-Row 'F3 overlay at start' 'Overlay' @('Off', 'On')
Add-Row 'Mouse and keyboard' 'Mouse' @('On', 'Off')
Add-Row 'Performance mode' 'Performance' @('Off', 'On')
Add-Row 'Compile shaders first' 'Precompile' @('On', 'Off')

$gl = New-Object Windows.Forms.Label -Property @{ Text = 'Game folder'; Location = "22,$($y + 3)"; Size = '150,24' }
$gt = New-Object Windows.Forms.TextBox -Property @{ Text = $s.GameDir; Location = "180,$y"; Size = '230,26'; BackColor = $Panel; ForeColor = $Text; BorderStyle = 'FixedSingle' }
$gb = New-Object Windows.Forms.Button -Property @{ Text = '...'; Location = "415,$($y - 1)"; Size = '65,28'; FlatStyle = 'Flat'; BackColor = $Panel }
$gb.Add_Click({ $d = New-Object Windows.Forms.FolderBrowserDialog; if ($d.ShowDialog() -eq 'OK') { $gt.Text = $d.SelectedPath } })
$f.Controls.AddRange(@($gl, $gt, $gb)); $y += 36
$xl = New-Object Windows.Forms.Label -Property @{ Text = 'Advanced switches'; Location = "22,$($y + 3)"; Size = '150,24' }
$xt = New-Object Windows.Forms.TextBox -Property @{ Text = $s.Extra; Location = "180,$y"; Size = '300,26'; BackColor = $Panel; ForeColor = $Text; BorderStyle = 'FixedSingle' }
$f.Controls.AddRange(@($xl, $xt)); $y += 44

$tierl = New-Object Windows.Forms.Label -Property @{ Location = "22,$y"; Size = '460,22'; ForeColor = $Muted }
$f.Controls.Add($tierl); $y += 30
# Read-Form only updates $s; redhex.ini is written on Play, Warm Shaders and close.
function Read-Form { foreach ($k in $boxes.Keys) { $s[$k] = [string]$boxes[$k].SelectedItem }; $s.GameDir = $gt.Text.Trim(); $s.Extra = $xt.Text.Trim() }
function Show-Tier { Read-Form; $tierl.Text = 'This PC: ' + (Get-Tier $hw $s).Summary }
foreach ($c in $boxes.Values) { $c.Add_SelectedIndexChanged({ Show-Tier }) }

$play = New-Object Windows.Forms.Button -Property @{ Text = 'PLAY'; Location = "22,$y"; Size = '458,48'; FlatStyle = 'Flat'; BackColor = $Red; ForeColor = 'White'; Font = New-Object Drawing.Font('Segoe UI Semibold', 14) }
$play.FlatAppearance.BorderSize = 0
$play.Add_Click({ Read-Form; Save-Settings $s; Start-Game $s $hw })
$f.Controls.Add($play); $y += 58
$btns = @(
    @('Warm Shaders', { Read-Form; Save-Settings $s; Start-Warm $s $hw }), @('Fix Shaders', { Reset-Shaders }), @('Import Save', { Read-Form; Import-Save }),
    @('Logs', { New-Item -ItemType Directory -Force "$Root\logs" | Out-Null; Start-Process "$Root\logs" }), @('Updates', { Check-Update })
)
$x = 22
foreach ($b in $btns) {
    $bt = New-Object Windows.Forms.Button -Property @{ Text = $b[0]; Location = "$x,$y"; Size = '88,32'; FlatStyle = 'Flat'; BackColor = $Panel; ForeColor = $Text; Font = New-Object Drawing.Font('Segoe UI', 8.5) }
    $bt.FlatAppearance.BorderColor = [Drawing.Color]::FromArgb(70, 22, 26)
    $bt.Add_Click($b[1]); $f.Controls.Add($bt); $x += 92
}
$f.Add_FormClosing({ try { Read-Form; Save-Settings $s } catch { } })
Show-Tier
# Tall enough for every row and the buttons (the list of options grew past the old fixed height).
$f.ClientSize = New-Object Drawing.Size($f.ClientSize.Width, ($y + 32 + 16))
# Small or scaled screens: never taller than the screen (it scrolls instead), and on screen.
$work = [Windows.Forms.Screen]::PrimaryScreen.WorkingArea
if ($f.Height -gt $work.Height) { $f.AutoScroll = $true; $f.Height = $work.Height; $f.Width += 20 }
$f.StartPosition = 'Manual'
$f.Location = New-Object Drawing.Point(($work.X + [math]::Max(0, ($work.Width - $f.Width) / 2)), ($work.Y + [math]::Max(0, ($work.Height - $f.Height) / 2)))
[void]$f.ShowDialog()
[Environment]::Exit(0)   # also ends the -NoExit console the .cmd opened
} catch {
    [void][Windows.Forms.MessageBox]::Show("The launcher hit an error:`n`n$($_.Exception.Message)`n`n$($_.InvocationInfo.PositionMessage)", 'RedHex', 'OK', 'Error')
    [Environment]::Exit(1)
}
