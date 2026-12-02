# QA and A/B testing

A step-by-step guide for any contributor who wants to check a build and compare two configurations on their own machine: the automated gate, a release package made for testing, the launcher's Pre-flight, shader warm-up, the Smoke A/B tab, PresentMon, diagnostics builds, and a reproducible camera motion.

The rules for the numbers themselves (fixed scenario, 3 runs, what counts as noise) live in [Measuring a run](../measurement.md); this guide links to them instead of repeating them. Raw captures stay on your machine: only summary tables go into `docs/reports/` ([asset policy](../asset-policy.md)). A finished example is the [2026-12-02 QA report](../reports/2026-12-02-qa-dynamic-chunk-xmem-spare.md).

```mermaid
flowchart LR
    gate["Step 1: automated gate<br/>xtask, policy, tests"]
    pkg["Step 2: release package<br/>package-release.ps1"]
    pre["Pre-flight<br/>Verify / Repair"]
    warm["Step 3: Warm Shaders"]
    ab["Step 4: Smoke A/B<br/>A B A B A B"]
    read["run folders<br/>run.json, logs, CSV"]
    rep["Summary table<br/>docs/reports/"]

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

**Caution after changing builds.** The game checks the cache's translator mark at start-up and deletes `shaders\` and `pipelines\` when the mark is missing or names another translator; the warm-up does not check that mark yet (roadmap item F6). So, after switching to a new build, the first play can throw away the cache you just warmed. Until that is fixed:

1. After switching builds, play once (to the open world, then quit), then warm again.
2. Confirm the cache survived: at exit the run log's `host pipeline library saved` line should show `loaded` much larger than `made`. A run with `loaded` near zero ran on a cold cache and is not comparable.
3. Keep one cache folder per build under test (`CacheDir` in `storage.ini` beside the launcher; the default `%LOCALAPPDATA%\redhex\cache` is shared by every extracted release), or set `REDHEX_KEEP_OLD_SHADERS=1` when alternating builds.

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

**Summarise by hand when the automatic summary fails.** When the launcher has to stop the runtime at the end of a run, the summary can fail with `run.log` "in use by another process" (roadmap item F9). The run's data is complete; run the parser yourself once the runtime has exited:

```powershell
$run = "runs\smoke-<stamp>\A-01"
powershell -ExecutionPolicy Bypass -File scripts\measure-parse.ps1 -Label "A run" `
    -PresentMon "$run\presentmon.csv" -FrameTimes "$run\frame-times.csv" -Log "$run\run.log" `
    -SkipSeconds 60 -Out "$run\summary-A"
```

`scripts\measure-parse.ps1` ships in the release. It writes `summary-A.md` and `summary-A-log.csv`; leave out any input that does not exist.

## 5. PresentMon

- The launcher looks for `PresentMon-*.exe` only in `<launcher folder>\.refs\tools\presentmon\`, the repository layout that `scripts\setup-refs.ps1 -DownloadTools` fills. An extracted release has no such folder, so the Smoke tab reports PresentMon as not installed (roadmap item F8). Until that is fixed, create the folder inside the extracted release and copy the same `PresentMon-<version>-x64.exe` you use in the repository (compare its SHA-256).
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
