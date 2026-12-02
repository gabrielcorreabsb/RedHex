# Measuring a run

How to measure where a frame's time goes, so that every optimization is kept or reverted on numbers. It follows the benchmark protocol in the [roadmap](../ROADMAP.md): native FPS (frame generation off) apart from displayed FPS (frame generation on), p95/p99, peak VRAM and peak Windows commit.

Raw captures (PresentMon CSV, logs, `.etl` traces) stay on the machine that made them. Only the summary tables go into `docs/reports/` ([asset policy](asset-policy.md)).

## The fixed scenario

Every A/B uses the same scenario, or the numbers are not comparable.

- Same save, same spot, camera still or the same short route.
- Warm caches: run `redhex warm --used` first, and drop the first 60 s of each run (the parser does this).
- 3 minutes per run, 3 runs per configuration, alternated (A, B, A, B, A, B) so heat and background noise spread over both.
- Nothing else running (browser, chat clients, overlays), same power plan, same driver. Write the driver version down.
- Frame generation off for native FPS; one separate run with it on for displayed FPS.
- Only one process uses the GPU at a time (see `heavy.lock` in [AGENTS.md](../AGENTS.md)).

## Layer 1: frame times (the score)

PresentMon is fetched by `scripts\setup-refs.ps1 -DownloadTools` into `.refs\tools\presentmon\`. Start it before the run, from an elevated prompt:

```powershell
.refs\tools\presentmon\PresentMon-2.6.0-x64.exe --process_name redhex.exe `
    --output_file runs\A1-pm.csv --timed 240 --terminate_after_timed
```

The runtime can also write its own frame times: set `REDHEX_FRAME_TIMES_FILE=runs\A1-ft.csv`.

Gives: average FPS, p50/p95/p99 frame time, 1% low, frames over 50 and 100 ms, and with PresentMon 2.x CPU busy against GPU busy. An optimization is kept only if it improves these.

## Layer 2: where the milliseconds go (diagnostics build)

```powershell
cargo build --profile diag --locked -p redhex --features diagnostics
$env:REDHEX_LOG_FILE = "runs\A1.log"
```

The diagnostics build writes per-frame lines every few seconds: the frame line (preparing, GPU, copying back), the submitting thread's split, settles and their reasons, the relay, and the sending thread when it is on. It is a little slower than the release build, so read it for shares, not for absolute FPS.

The same build also writes a `memory owners:` line, on the same 5 s cadence as `memory:` (both come from the `meter` thread, `crates/redhex-gpu/src/host.rs`, with the numbers gathered in `crates/redhex-gpu/src/copystat.rs`). It gives each owner of memory the runtime can name, in MB, and `unexplained`: the process's private bytes minus only the title's committed virtual memory and the runtime's own heap (which already holds the title's default heap, descriptor views and shaders), so it is what no counter has claimed. The title's physical sections and the D3D12 owners (host copies, pools, host textures, lists) are listed as a breakdown and never subtracted: sections are shared, not private, and D3D12 allocations live largely in card memory. A large `unexplained` is not a leak by itself — it says the accounting is incomplete — and the way to see what fills it is the address-space walk: set `REDHEX_MEMORY_MAP` to a small number of memory lines (default 60, about every 5 minutes; `0` turns the walk off) and keep the run's `REDHEX_LOG_FILE`, then read the `memory map` lines, which give committed and in-memory MB by kind, then the biggest groups of other private allocations by size, whose sizes name their owners. Do not add the owners up as a total: the title's memory, the host copies and the D3D12 heaps overlap (a host copy may sit inside a heap allocation and mirror title memory), so the line is for finding the largest owner, not for a sum; the code keeps that detail.

## Layer 3: which functions (CPU sampling)

Windows Performance Recorder ships with Windows. Use the release build (it keeps line tables):

```powershell
wpr -start CPU -filemode
# play 60 s in the fixed scenario
wpr -stop runs\A1.etl
```

Open the trace in Windows Performance Analyzer: *CPU Usage (Sampled)* grouped by thread, then by function, for the top functions of the submitting, relay, translation and title threads; *CPU Usage (Precise)* for how long each thread waits and on whom (lock contention).

## Summarising a run

```powershell
powershell -ExecutionPolicy Bypass -File scripts\measure-parse.ps1 -Label A1 `
    -PresentMon runs\A1-pm.csv -FrameTimes runs\A1-ft.csv -Log runs\A1.log -Out runs\summary\A1
```

Every input is optional. It writes `A1.md` (frame-time table, CPU/GPU busy, the key per-frame log lines as mean and p95) and `A1-log.csv` (every log line family with the mean and p95 of each number in it). `-SkipSeconds` changes the warm-up dropped (60 s).

## Reporting

For each configuration, the mean of its 3 runs and their spread, on the same machine, with: native FPS, displayed FPS, p95/p99, frames over 50 ms, CPU busy / GPU busy, peak VRAM and peak commit (Task Manager or PresentMon), and the build (commit hash). A gain smaller than the spread between runs of the same configuration is noise.
