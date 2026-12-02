@echo off
setlocal
REM ============================================================================
REM  PRESET 4: Safe Mode / 8-12 GB VRAM (Maximum Stability)
REM  Strictest VRAM & Commit budgets, NVMe physical pages, full descriptor
REM  page scans, VSync ON — use if you have 8-12 GB VRAM or flicker issues.
REM ============================================================================
for %%I in ("%~dp0..") do set "ROOT=%%~fI"
if not exist "%ROOT%\config.bat" (
    echo [ERROR] config.bat not found in "%ROOT%"!
    pause
    exit /b 1
)
call "%ROOT%\config.bat"
if not exist "%GAME_EXE%" (
    echo [ERROR] Edit config.bat first! Executable not found: "%GAME_EXE%"
    pause
    exit /b 1
)
if not exist "%ROOT%\cache" mkdir "%ROOT%\cache"
if not exist "%ROOT%\data" mkdir "%ROOT%\data"
for /f "delims==" %%V in ('set REDHEX_ 2^>nul') do set "%%V="

set "REDHEX_GAME_DIR=%GAME_DIR%"
set "REDHEX_CACHE_DIR=%ROOT%\cache"
set "REDHEX_DATA_DIR=%ROOT%\data"
set "REDHEX_FIDELITYFX_DIR=%ROOT%\fidelityfx"
set "REDHEX_LOG=info"
set "REDHEX_FSR_PC=1"
set "REDHEX_AMBIENT=0.75"
set "REDHEX_AMBIENT_AIR=1.5"
set "REDHEX_AMBIENT_REFLECT=1.0"
set "REDHEX_SCALAR_SPLITS=0"
set "REDHEX_FIDELITYFX_FRAMEGEN=1"
set "REDHEX_FRAMEGEN_AHEAD=1"
set "REDHEX_FRAMEGEN_HUDLESS=1"
set "REDHEX_ALLOW_TEARING=0"
set "REDHEX_VSYNC=1"
set "REDHEX_FRAME_INTERVAL_MS=16.667"
set "REDHEX_COMPUTE_WAIT_MS=5000"
set "REDHEX_HELPER_PRIORITY=1"
set "REDHEX_SUBMIT_FRAMES=1"
set "REDHEX_CARD_STEPS=2"
set "REDHEX_PLACED_ORDER=1"
set "REDHEX_FETCH_CHECK=1"
set "REDHEX_TEXTURE_NO_WAIT=1"
set "REDHEX_RELAY=2"
set "REDHEX_WIDE_BACK=1"
set "REDHEX_WIDE_SPIN=100"
set "REDHEX_CARD_REHASH_RUNS=1"
set "REDHEX_JOIN_COPIES=1"
set "REDHEX_JOIN_BARRIERS=1"
set "REDHEX_UP_QUEUE=1"
set "REDHEX_INDIRECT_WINDOW=1"
set "REDHEX_RELAY_COPY=1"
set "REDHEX_INDIRECT_BATCH=2"
set "REDHEX_MAP_THREADS=1"
set "REDHEX_CARD_AWAKE=1"
set "REDHEX_SHOW_AFTER=1"
set "REDHEX_KEEP_SHOWN=2"
set "REDHEX_TEXTURE_AWAY_MS=10000"
set "REDHEX_THIN=1"
set "REDHEX_THIN_THREADS=4"
set "REDHEX_LAND_THREADS=3"
set "REDHEX_LAND_SKIP=1"
set "REDHEX_JOIN_PARTS=12"
set "REDHEX_UPLOAD_AHEAD=1"
set "REDHEX_HOLES_ONCE=30"
set "REDHEX_FILE_CACHE=1"
set "REDHEX_WC_NO_BACK=1"
set "REDHEX_CLOSED_PLAN=1"
set "REDHEX_PORT_JOURNAL=1"
set "REDHEX_PORT_GUARD=1"
REM Full page scans (zero descriptor flicker risk):
set "REDHEX_PORT_DESCRIPTORS=0"
set "REDHEX_LIBRARY=1"
set "REDHEX_LIBRARY_STORE_LATER=1"
set "REDHEX_LIBRARY_SAVE_S=60"
set "REDHEX_PIPELINE_BOOK=1"
set "REDHEX_PIPELINE_WORKERS=2"
set "REDHEX_RESIDENCY=1"
set "REDHEX_SEGMENT_TIGHT=85"
set "REDHEX_SWEEP_ASYNC=1"
set "REDHEX_TEXTURE_KEEP_PERCENT=40"
set "REDHEX_TEXTURE_ROOM_PERCENT=65"
set "REDHEX_TEXTURE_STAGE_MB=64"
set "REDHEX_STAGING_MAX_MB=96"
set "REDHEX_STAGING_IDLE_MS=1000"
set "REDHEX_WINDOW_BUDGET_MB=96"
set "REDHEX_WINDOW_IDLE_MS=2000"
set "REDHEX_SEND_SPARE_MB=24"
set "REDHEX_SCRATCH_SPARE_MB=16"
set "REDHEX_READ_KEEP_MB=16"
set "REDHEX_WAIT_RESIDENT=textures"
set "REDHEX_CARD_BUFFERS_MIN_KB=128"
set "REDHEX_CARD_BUFFERS_MB=768"
set "REDHEX_CARD_ROOM_FOR_TARGETS_MB=2048"
set "REDHEX_KEEP_FREED=0"
set "REDHEX_LIST_IDLE_MOST=128"
set "REDHEX_LIST_IDLE_TRIM_S=30"
set "REDHEX_LATE_WAIT_LISTS=128"
set "REDHEX_BURY_LAG=4"
set "REDHEX_SNAPSHOT_POOL=24"
set "REDHEX_MEMORY_MAP=0"
set "REDHEX_FILE_PHYSICAL=1"
set "REDHEX_STAGING_BAR=0"
set "REDHEX_SEND_BAR=0"
set "REDHEX_SKIP_PIPELINES=240cb516c1af0bc3"
set "REDHEX_KBM_PC=1"
set "REDHEX_PANEL=1"
set "REDHEX_PANEL_POS=top-right"

echo ============================================================================
echo  RedHex — Preset: Safe Mode (8-12 GB VRAM / Max Compatibility)
echo  Strict VRAM/Commit Caps ^| NVMe Physical Pages ^| Full Descriptor Scans
echo ============================================================================
pushd "%ROOT%"
start "" /WAIT /B /ABOVENORMAL "%ROOT%\redhex.exe" run --console series-s "%GAME_EXE%" --execute
popd
pause
