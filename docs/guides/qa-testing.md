# QA and A/B testing

A step-by-step guide for any contributor who wants to check a build and compare two configurations on their own machine: the automated gate, a release package made for testing, the launcher's Pre-flight, shader warm-up, the Smoke A/B tab, PresentMon, diagnostics builds, and a reproducible camera motion.

The rules for the numbers themselves (fixed scenario, 3 runs, what counts as noise) live in [Measuring a run](../measurement.md); this guide links to them instead of repeating them. Raw captures stay on your machine: only summary tables go into `docs/reports/` ([asset policy](../asset-policy.md)). A finished example is the [2026-12-02 QA report](../reports/2026-12-02-qa-dynamic-chunk-xmem-spare.md).

```mermaid
flowchart LR
    gate["Step 1: automated gate<br/>xtask, policy, tests"]
    synth["Step 1.5 (optional): synthetic benchmarks<br/>run-synth-bench.ps1"]
    pkg["Step 2: release package<br/>package-release.ps1"]
    pre["Pre-flight<br/>Verify / Repair"]
    warm["Step 3: Warm Shaders"]
    ab["Step 4: Smoke A/B<br/>A B A B A B"]
    read["run folders<br/>run.json, logs, CSV"]
    rep["Summary table<br/>docs/reports/"]

    gate -. "optional" .-> synth --> pkg
    gate --> pkg --> pre --> warm --> ab --> read --> rep
    pkg -. "diagnostics twin folder, step 6" .-> ab
```

## 1. The automated gate

Run these from the repository root before packaging anything. Each must pass; the first two also run before every commit.

```powershell
# Policy and switch documentation
cargo test --offline --locked -p xtask
cargo xtask policy

# Pinned AMD FidelityFX DLLs (offline check of the existing folder)
powershell -ExecutionPolicy Bypass -File scripts\fetch-fidelityfx.ps1 -Verify

# Library tests (redhex-gpu suites share global state: one thread)
cargo test --offline --locked -p redhex-formats --lib texture::
cargo test --offline --locked -p redhex-gpu --lib -- --test-threads=1 residency:: pool:: host::refresh_tests:: watch::tests::
cargo test --offline --locked -p redhex-loader --lib

# Shader translation with full dxil.dll validation
$env:REDHEX_DXIL = "<repo-root>\.refs\tools\dxc\bin\x64\dxil.dll"
cargo test --offline --locked -p redhex-shader --lib -- --test-threads=1

# Frame record/replay on your own adapter, then again under the D3D12 debug layer
cargo test --offline --locked -p redhex-gpu --features diagnostics --test replay -- --test-threads=1
$env:REDHEX_TEST_D3D_DEBUG = "1"
cargo test --offline --locked -p redhex-gpu --features diagnostics --test replay -- --test-threads=1
Remove-Item Env:REDHEX_TEST_D3D_DEBUG

# Launcher
dotnet build tools\launcher\RedHexLauncher.csproj -c Release
dotnet test tools\launcher.Tests -c Release --no-restore

# Release and diagnostics builds
cargo build --release --locked -p redhex
cargo build --profile diag --locked -p redhex --features diagnostics
```

Notes:

- `.refs\` is filled by `scripts\setup-refs.ps1` (add `-DownloadTools` for `dxc` and PresentMon).
- Under the debug layer the replay test tolerates one known barrier mismatch (error 527) in its combined-submission mode only; any other validation error fails it.
- Never run `cargo` while `redhex.exe` is running, and only one process may use the GPU at a time (`heavy.lock` in [AGENTS.md](../../AGENTS.md)).

## 1.5. Synthetic benchmarks (fast pre-A/B check)

`scripts\run-synth-bench.ps1` runs small benchmarks whose inputs are all made in code (no title files, dumps or captures), one process at a time, in a few minutes. They serve two purposes:

1. **Correctness and hardware activation.** Each benchmark checks what it measures: hashes of what the card wrote against a CPU reference, that the feature is really on (GPU upload heaps, enhanced barriers, tight alignment, the SM 6.8 wave range), and, with `-DebugLayer`, that the D3D12 debug layer reported no error. A failed check prints `ok=false` and fails the run.
2. **An isolated perf and VRAM pre-filter.** Each compares a baseline with a candidate (2 warm-up passes, then 9 alternating samples for the GPU benchmarks; medians and spread) for one mechanism at a time: constant ring and GPU upload heaps, card-copy barriers, tight alignment and pool placement, root-signature layout, shader wave range and cache key, indirect clamps, texture detiling, shader structurisation and the memory-window search.

```powershell
# Everything, GPU benchmarks under the debug layer
powershell -ExecutionPolicy Bypass -File scripts\run-synth-bench.ps1 -Suite all -DebugLayer

# One suite: rdna4-core, shader-v8, indirect, formats or xmem
powershell -ExecutionPolicy Bypass -File scripts\run-synth-bench.ps1 -Suite rdna4-core

# Compare with an earlier run (a candidate more than 5 % worse is a WARN)
powershell -ExecutionPolicy Bypass -File scripts\run-synth-bench.ps1 -Suite all -Compare runs\synth-<earlier>\results.json
```

The runner refuses to start while `redhex.exe`, `cargo` or `rustc` runs, sets `REDHEX_DXIL` when `.refs\tools\dxc\bin\x64\dxil.dll` exists, and writes `results.json` (with commit, GPU, driver, CPU and OS) and `summary.md` into `runs\synth-<timestamp>\` (ignored by git). Verdicts: PASS, WARN (spread above 25 % or a regression against `-Compare`), SKIP (the adapter lacks the feature) and FAIL; any FAIL exits 1. With `-DebugLayer` it sets `REDHEX_TEST_D3D_DEBUG=1` for the GPU benchmarks only.

Synthetic gains never replace the final Smoke A/B ([Measuring a run](../measurement.md)): only that decides, with Native FPS (FG OFF), p95/p99 frame times, peak VRAM and Windows commit on identical warm-cache runs. Use the synthetic run to drop a candidate early or to confirm a feature is active, not to claim a win.
## 2. A release package for testing

Testers should run what users run: the packaged release, not `target\release\redhex.exe`. `scripts\package-release.ps1` builds it from a clean tree and refuses a dirty one, so commit first (and keep local files such as `config.bat` and `launcher_prefs.bat` out of the tree).

```powershell
# One-time inputs, nothing is downloaded by the packager:
#   D3D12 Agility runtime:  cargo xtask agility   (or a copy in <repo>\D3D12\)
#   FidelityFX DLLs:        scripts\fetch-fidelityfx.ps1
powershell -ExecutionPolicy Bypass -File scripts\package-release.ps1 -Version 0.0.0-test -Out dist
```

- Use `<YYYY.MM.N>` for a release you will hand to others and something like `0.0.0-test` for a local test build. The version goes into the zip name and into `release-manifest.json`, together with the full git commit.
- `-SkipBuild` packages the binaries that already exist (the gates still run). `-AllowIncomplete` skips missing inputs and is only for smoke-testing the packager, never for a measured run.
- The output is `dist\RedHex-<version>\` and `dist\RedHex-<version>.zip`, with `SHA256SUMS.txt`. Extract the zip to its own folder outside the repository and work from there; write the SHA-256 of `redhex.exe` into your report.

When you open the extracted launcher:

- **Pre-flight checklist** (shown before launching) checks CPU and AVX2, AMD GPU and Adrenalin driver, Resizable BAR, pagefile and free commit, shader cache for this runtime build, no runtime or build tool running, Game Mode and HAGS, and runtime files and SHA-256. A measured run needs every row green.
- **Tools → Verify / Repair Release Files → Verify / Repair** compares every shipped file with `release-manifest.json`. A missing or changed file means a partial extract or an antivirus quarantine: extract the zip again.
- **Run anyway (invalid for measurements)** lets you launch past a red row. The tick is written into the run card and any report built from that run says so. Use it only when the red row is expected, which is the case for the diagnostics twin folder in section 6 (its `redhex.exe` no longer matches the manifest). Its numbers are for shares inside that build, not for comparison with release.

## 3. Warm Shaders

**Tools → Shaders**:

- **Run Warm Shaders** runs `warm --used --jobs 6`: it builds the pipelines this title already used on your machine. Fast; enough before a normal session.
- **Warm all pipelines** compiles every known pipeline (tens of thousands). Takes several minutes; do it once per build before a measurement battery, so no run pays for compilation.
- **Fix / Reset Shaders** clears the cache.

**After changing builds.** The game and the warm-up both check the cache's translator mark and delete `shaders\` and `pipelines\` when the mark is missing or names another translator (since 2026.12.8 the warm-up's translate step does it first, so neither its own pipeline step nor the first play throws away what it made; roadmap item F6). The title's pipeline book (`known-shaders.bin`, `known-pipelines.bin`, `early-pipelines.txt` in `pipelines\`) survives a change of translator, so the first warm after an update still knows what to build. A warm that knows 0 pipelines ends with a warning, not `[OK]`. Still:

1. Confirm the cache survived: at exit the run log's `host pipeline library saved` line should show `loaded` much larger than `made`. A run with `loaded` near zero ran on a cold cache and is not comparable. Exception: the first session after a change of translator rebuilds `host-pipelines.bin` (deleted with the old translations; warm does not write it), so it shows `made` larger than `loaded` even after a full warm. Check instead that no frame waited on pipelines (`0 being made` in the frame lines, no compute waiting) and measure from the second session on.
2. Keep one cache folder per build under test (`CacheDir` in `storage.ini` beside the launcher; the default `%LOCALAPPDATA%\redhex\cache` is shared by every extracted release), or set `REDHEX_KEEP_OLD_SHADERS=1` when alternating builds: two builds with different translators over one cache clear it for each other.

## 4. The Smoke A/B tab

The launcher's left menu has **Home**, **Settings & Customizer**, **Tools**, **About & Wave** and **Smoke**. The **Smoke** page runs an alternating A/B battery:

| Card | Field | What it does |
|---|---|---|
| Configurations | **Configuration A** / **Configuration B**: profile list | Launcher profile of each configuration (for example `Balanced`) |
| | **Frame generation** checkbox | On only for displayed-FPS runs; a notice appears when A and B differ |
| | **Test variables (KEY=value;...)** | Switches for this configuration only. It **replaces** the main **Extra switches** field of **Settings & Customizer → Advanced Switches & Effective Variables** for that configuration, so repeat there anything you also need from the main field |
| | **Runs per configuration** | Default 3; the order alternates (A, B, A, B, A, B) |
| | **Warm-up dropped (s)** | Default 60; the parser drops this lead-in |
| | **Run length (s)** | Default 180 measured seconds after the warm-up |
| | **PresentMon (elevated)** | Captures frame times and CPU/GPU busy with PresentMon (section 5) |
| | **Route phases (s): idle, on foot, driving** | The countdown that tells you what to do during the run |
| Run control | **Start A/B**, **Stop** | Each run waits until the previous runtime has fully exited |
| Summary | **Export report** | Writes the summary table for `docs/reports/` |

A typical switch A/B: the same profile on both sides, frame generation off on both, A's test variables `REDHEX_...=0`, B's `REDHEX_...=<value>`, 3 runs, 60 s dropped, 180 s.

```mermaid
flowchart TD
    start["Start A/B"] --> wait["wait: no runtime or build tool running"]
    wait --> card["write run.json<br/>profile, env diff, hardware, Pre-flight"]
    card --> pm["PresentMon starts (elevated)"]
    pm --> run["redhex.exe runs<br/>warm-up + run length"]
    run --> stop["runtime exits or is stopped"]
    stop --> peaks["peaks.txt"]
    peaks --> parse["measure-parse.ps1<br/>summary-A / summary-B"]
    parse --> more{"more runs?"}
    more -- "yes, other configuration" --> wait
    more -- "no" --> sum["summary and verdict"]
```

Each session writes `runs\smoke-<yyyyMMdd-HHmmss>\` beside the launcher, with one folder per run named `<A|B>-NN` (the number is the run's place in the alternation):

| File | Contents |
|---|---|
| `run.json` | The run card: runtime SHA-256 and version, profile, console, frame generation, the effective environment difference (`env_diff`), hardware, Pre-flight result and override |
| `run.log` | The runtime log |
| `frame-times.csv` | The runtime's own frame times |
| `presentmon.csv` | PresentMon capture, when enabled |
| `peaks.txt` | Peak VRAM and peak commit during the run |

**Check that the switch went in.** Open each run's `run.json` and look for your switch under `env_diff`: B's runs should show `REDHEX_...` with B's value, A's runs A's value. A typo in the test variables (a name that does not start with `REDHEX_`, `MIMALLOC_` or `RUST_LOG`) is dropped, and the two configurations end up identical.

**Summarise by hand when the automatic summary fails.** Before 2026.12.6 the summary failed with `run.log` "in use by another process" when the launcher had to stop the runtime (roadmap item F9, fixed). If a summary is missing for any reason, the run's data is complete; run the parser yourself:

```powershell
$run = "runs\smoke-<stamp>\A-01"
powershell -ExecutionPolicy Bypass -File scripts\measure-parse.ps1 -Label "A run" `
    -PresentMon "$run\presentmon.csv" -FrameTimes "$run\frame-times.csv" -Log "$run\run.log" `
    -SkipSeconds 60 -Out "$run\summary-A"
```

`scripts\measure-parse.ps1` ships in the release. It writes `summary-A.md` and `summary-A-log.csv`; leave out any input that does not exist.

## 5. PresentMon

- The launcher searches for `PresentMon-*.exe` or `PresentMon.exe` (excluding `PresentMon-x86`) in order across: `<launcher folder>\.refs\tools\presentmon\` (filled by `scripts\setup-refs.ps1 -DownloadTools`), `<launcher folder>\tools\presentmon\` (easy drop-in folder for extracted releases), and `PATH`. If none is present, the Smoke tab shows a hint below the phase inputs and still captures `frame-times.csv` without PresentMon.
- PresentMon needs administrator rights to read present events. The launcher starts it elevated for each run, so expect a UAC prompt at the start of every run; answer it before the warm-up ends.
- Without PresentMon the runtime's `frame-times.csv` still gives FPS, p95/p99 and frame counts, but not CPU busy / GPU busy.

## 6. A/B with the diagnostics build

The diagnostics build writes per-frame breakdowns that the release build does not (see [Measuring a run, layer 2](../measurement.md#layer-2-where-the-milliseconds-go-diagnostics-build)). The launcher always uses the `redhex.exe` in its own folder before any `RUNTIME_EXE` override in `config.bat`, so a diagnostics A/B needs its own folder:

1. Build it: `cargo build --profile diag --locked -p redhex --features diagnostics` (output `target\diag\redhex.exe`).
2. Copy the extracted release to a sibling folder, for example `RedHex-<version>-diag`, and replace its `redhex.exe` with the diagnostics one. Write down both SHA-256 values.
3. In that folder, Verify / Repair reports `redhex.exe` as changed and the Pre-flight row *Runtime files and SHA-256* is red: expected. Do not repair; tick **Run anyway (invalid for measurements)**.
4. Run the Smoke A/B as in section 4 (the cache caution of section 3 applies to this folder too).

Lines to read in each run's `run.log`:

| Line | What it tells you |
|---|---|
| `recording per frame (...): ... dynamic slots: N tables asked, N refused, N ms searching ...` | Recording cost across all recording threads, pipeline waits and descriptor-slot contention (diagnostics build only) |
| `gpu memory heartbeat` | `vram_mb` against `vram_budget_mb` (the DXGI budget), `pool_tex_mb`, `shared_mb`, `shadow_live_mb`: how close the card is to its budget |
| `TEX_HEALTH (totals): ...` | Texture lifecycle counters; rising `refused_no_room` and `null_no_room` mean textures are refused or bound as null for lack of room |
| `host pipeline library saved` | At exit: `loaded` (from cache) against `made` (compiled this run), the cache health check of section 3 |

Read the diagnostics build for shares and counters, not for absolute FPS; native FPS comparisons come from release runs.

Also in every build: `textures blurry instead of black ...` (first uploads made without their largest levels, levels given back) and the line after it, `tries refused for want of room and left black, by why not made blurry ...`. Count black textures by `null_no_room` and blurry ones by that line: `refused_no_room` counts tries (a texture is tried again pass after pass), so it measures pressure, not how many textures were affected.

## 6a. The overlay: debug page and marks

`REDHEX_PANEL=1` (in the Extra field) shows the overlay; `REDHEX_PANEL_POS` picks its corner.

| Key | What it does |
|---|---|
| `F3` | Steps through hidden, the stats HUD, and the HUD with the debug page under it (over it in a bottom corner) |
| `F4` | Writes `MARK n (F4)` to `run.log` with the debug page's numbers, overlay shown or not; the overlay shows `MARK n` for 3 s. `Alt+F4` is left alone |

Press `F4` the moment you see a defect (a stain, a black wall, a plastic face) and note the number; afterwards search `run.log` for `MARK n` instead of matching times by hand.

The debug page, row by row:

| Row | Reads |
|---|---|
| Stamp | Console, VRAM tier, keep and room lines in effect, shader translator: a screenshot says what it was taken with |
| `VRAM` bar | The card's use as the textures' line counts it (with the room kept for buffer copies and render targets) against the live DXGI budget; red past the room line. Grey mark: keep line; orange mark: room line; thin white bar: the real use |
| `USED`, `COUNTED`, `BUDGET DOWN`, `ROOM` | The bar's numbers; how far the budget fell since the start (other programs using the card); whether new textures get room |
| `TEX`, `BUF`, `RT`, `OTHER`, `SHARED` | What holds the card, and the process's memory in system RAM |
| `PER S` / `TOTAL` | Black, blurry, given back, refused tries, textures changed unnoticed: per second and since the start |
| `NOT BLURRY` | Why refused textures were left black instead of blurry, as shares of tries |
| Last row | Pipelines compiling, draws dropped a frame, free commit, pressure level |

Over the frame-time line a tick marks each frame in which textures went black (pink), were refused (orange) or pipelines were compiling (cyan): a spike under a pink tick waited on the card's memory, under a cyan one on a pipeline.

To test 8 GB or 12 GB VRAM behavior on a larger card without hardware swaps, set `REDHEX_TEST_VRAM_BUDGET_MB` (for example `7600` or `11264`): the runtime clamps its reported DXGI local budget (and adapter tier detection) to `min(reported, cap)`.

## 7. Scenario and noise

Use the fixed scenario and the reporting rules of [Measuring a run](../measurement.md#the-fixed-scenario): same save and spot, warm cache, 3 alternated runs per configuration, the first 60 s dropped, 3 minutes each, nothing else running, the driver version written down, native FPS (frame generation off) apart from displayed FPS (frame generation on). A difference no larger than the spread between runs of the same configuration is noise. A report with fewer runs must say so.

## 8. A reproducible camera motion

Walking a route by hand varies between runs. Turning the camera at a constant speed in one spot loads the same streaming and recording work every run. `scripts\spin-camera.ps1` (run from a repository checkout) does that:

- It sends relative mouse moves with `SendInput`, which the runtime's mouse look reads like a real mouse (mouse and keyboard on in the launcher).
- It sends nothing unless `redhex.exe` is the foreground window, so it can stay running for a whole battery: it pauses while the launcher, a UAC prompt or the desktop is in front.
- The distance moved is computed from the time elapsed, not per timer tick, so timer jitter does not change the turn speed.

```powershell
powershell -ExecutionPolicy Bypass -File scripts\spin-camera.ps1 -PixelsPerSecond 400
```

Pick a speed where one full turn takes about 5 to 10 seconds and keep it, and the mouse sensitivity, the same for every run of the battery. Turn off Windows' "Enhance pointer precision", which would make the speed depend on the size of each step. Stop the script with Ctrl+C.
