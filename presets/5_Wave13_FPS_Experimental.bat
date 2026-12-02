@echo off
setlocal
REM ============================================================================
REM  PRESET 5: Wave 13 FPS experimental (opt-in, not the default)
REM  Balanced 16 GB block from RedHex.ps1, plus three switches that exist
REM  in this tree and default the other way:
REM    REDHEX_HEAP_RECHECK=0
REM    REDHEX_PIPELINE_WAIT_MS=16
REM    REDHEX_LANE_CORE=1
REM  Does not set a title-affinity variable (there is none in this tree).
REM  Does not enable renderer port 1, in-place buffers, or a GPU detile.
REM  Does not lower REDHEX_COMPUTE_WAIT_MS (stays 5000, character faces).
REM  Run warm_shaders.bat once before the first session. It already calls
REM  redhex.exe warm --used --jobs 6. A 16 ms pipeline budget drops a
REM  draw whose pipeline is not ready yet.
REM  Select the same three switches from the launcher as profile wave13_fps,
REM  or run this file directly. The default profile stays balanced.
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
if not exist "%ROOT%\logs" mkdir "%ROOT%\logs"
for /f "delims==" %%V in ('set REDHEX_ 2^>nul') do set "%%V="

set "REDHEX_GAME_DIR=%GAME_DIR%"
set "REDHEX_CACHE_DIR=%ROOT%\cache"
set "REDHEX_DATA_DIR=%ROOT%\data"
set "REDHEX_FIDELITYFX_DIR=%ROOT%\fidelityfx"
set "REDHEX_LOG=info"
set "REDHEX_LOG_FILE=%ROOT%\logs\last_run.log"
set "REDHEX_FSR_PC=1"
set "REDHEX_AMBIENT=0.75"
set "REDHEX_AMBIENT_AIR=1.5"
set "REDHEX_AMBIENT_REFLECT=1.0"
set "REDHEX_SCALAR_SPLITS=0"
set "REDHEX_FIDELITYFX_FRAMEGEN=1"
set "REDHEX_FRAMEGEN_AHEAD=1"
set "REDHEX_FRAMEGEN_HUDLESS=1"
set "REDHEX_ALLOW_TEARING=1"
set "REDHEX_VSYNC=0"
set "REDHEX_FRAME_INTERVAL_MS=16.667"
set "REDHEX_COMPUTE_WAIT_MS=5000"
set "REDHEX_COMPUTE_LATE_WAIT_MS=400"
set "REDHEX_HELPER_PRIORITY=1"
set "REDHEX_SUBMIT_FRAMES=2"
set "REDHEX_CARD_STEPS=2"
set "REDHEX_PLACED_ORDER=1"
set "REDHEX_FETCH_CHECK=1"
set "REDHEX_TEXTURE_NO_WAIT=1"
set "REDHEX_TEXTURE_LOOK_MS=350"
set "REDHEX_RELAY=2"
set "REDHEX_WIDE_BACK=1"
set "REDHEX_WIDE_SPIN=100"
set "REDHEX_CARD_REHASH_RUNS=1"
set "REDHEX_JOIN_COPIES=1"
set "REDHEX_JOIN_BARRIERS=1"
set "REDHEX_UP_QUEUE=1"
set "REDHEX_INDIRECT_WINDOW=0"
set "REDHEX_RELAY_COPY=1"
set "REDHEX_INDIRECT_BATCH=1"
set "REDHEX_MAP_THREADS=1"
set "REDHEX_CARD_AWAKE=1"
set "REDHEX_SHOW_AFTER=1"
set "REDHEX_KEEP_SHOWN=2"
set "REDHEX_TEXTURE_AWAY_MS=10000"
set "REDHEX_THIN=1"
set "REDHEX_THIN_THREADS=4"
set "REDHEX_LAND_THREADS=3"
set "REDHEX_LAND_SKIP=1"
set "REDHEX_JOIN_PARTS=16"
set "REDHEX_UPLOAD_AHEAD=1"
set "REDHEX_HOLES_ONCE=30"
set "REDHEX_FILE_CACHE=1"
set "REDHEX_WC_NO_BACK=1"
set "REDHEX_CLOSED_PLAN=1"
set "REDHEX_PORT_JOURNAL=1"
set "REDHEX_PORT_GUARD=1"
set "REDHEX_PORT_DESCRIPTORS=1"
set "REDHEX_SWEEP_ASYNC=1"
set "REDHEX_LIBRARY=1"
set "REDHEX_LIBRARY_STORE_LATER=1"
set "REDHEX_LIBRARY_SAVE_S=60"
set "REDHEX_PIPELINE_BOOK=1"
set "REDHEX_PIPELINE_WORKERS=4"
set "REDHEX_RESIDENCY=1"
set "REDHEX_SEGMENT_TIGHT=92"
set "REDHEX_STAGING_IDLE_MS=1500"
set "REDHEX_WINDOW_IDLE_MS=2500"
set "REDHEX_SCRATCH_SPARE_MB=16"
set "REDHEX_READ_KEEP_MB=16"
set "REDHEX_WAIT_RESIDENT=textures"
set "REDHEX_KEEP_FREED=0"
set "REDHEX_LIST_IDLE_MOST=1024"
set "REDHEX_LIST_IDLE_TRIM_S=60"
set "REDHEX_LATE_WAIT_LISTS=160"
set "REDHEX_BURY_LAG=4"
set "REDHEX_SNAPSHOT_POOL=32"
set "REDHEX_MEMORY_MAP=0"
set "REDHEX_FILE_PHYSICAL=auto"
set "REDHEX_STAGING_BAR=0"
set "REDHEX_SEND_BAR=0"

REM === Wave 13 experimental (opt-in deltas) ===
set "REDHEX_HEAP_RECHECK=0"
set "REDHEX_PIPELINE_WAIT_MS=16"
set "REDHEX_LANE_CORE=1"
set "REDHEX_THIN_THREADS=6"
set "REDHEX_WC_KEEP_STORES=1"

REM === RDNA4 crash-shader shield + overlay ===
set "REDHEX_SKIP_PIPELINES=240cb516c1af0bc3"
set "REDHEX_KBM_PC=1"
set "REDHEX_PANEL=1"
set "REDHEX_PANEL_POS=top-right"

echo ============================================================================
echo  RedHex — Preset: Wave 13 FPS experimental
echo  Heap recheck off ^| Pipeline wait 16 ms ^| Lane core on
echo  Run warm_shaders.bat first if this is a new shader cache.
echo ============================================================================
pushd "%ROOT%"
start "" /WAIT /B /ABOVENORMAL "%ROOT%\redhex.exe" run --console series-s "%GAME_EXE%" --execute
popd
pause
