<p align="center">
  <img src="docs/brand/banner.svg" alt="RedHex: even frames, measured. An experimental runtime for AMD Radeon." width="100%">
</p>

<p align="center">
  <a href="#what-it-is">What it is</a> ·
  <a href="#architecture">Architecture</a> ·
  <a href="#requirements">Requirements</a> ·
  <a href="#build">Build</a> ·
  <a href="#run">Run</a> ·
  <a href="docs/guides/faq.md">FAQ</a> ·
  <a href="ROADMAP.md">Roadmap</a> ·
  <a href="docs/README.md">Documentation</a>
</p>

# RedHex

An experimental, AMD Radeon-focused Xbox Series D3D12 compatibility layer for Windows. The goal is steady frame pacing, predictable VRAM/RAM budgets, and lower CPU submission overhead, paired with a localized `.NET 8` WPF launcher.

Based on [eikkapine/jaxe](https://github.com/eikkapine/jaxe), with selective clean-room ports credited in [CREDITS.md](CREDITS.md).

> **Antivirus and anti-cheat notice.** `redhex.exe` and the launcher binaries are **not code-signed**. Windows SmartScreen, antivirus tools, or kernel anti-cheat software may flag them because the runtime loads and maps an executable in memory. Everything here is GPL-3.0-or-later source: inspect it, build it yourself, and verify hashes against `SHA256SUMS.txt`. Do not run alongside online games with kernel anti-cheat.

This repository contains **no game content**. You must supply your own title files. See [docs/asset-policy.md](docs/asset-policy.md).

## What it is

| Principle | In practice |
|---|---|
| **Measure before claiming** | Native FPS (frame generation off) and displayed FPS (frame generation on) are reported separately with p95 and p99 |
| **Opt-in experimentation** | Risky changes start behind environment switches ([decisions](docs/decisions.md#4-risky-changes-start-behind-a-switch)) |
| **Isolated RHI hooks** | Title-specific renderer hooks live separately in `redhex-rhi` |
| **Explicit provenance** | Ports from peer projects are adapted selectively and credited in [CREDITS.md](CREDITS.md) |

### Key technical additions

- **Isolated RHI hooks (`redhex-rhi`):** opt-in descriptor layer (`REDHEX_LAYER_DESCRIPTORS=1`, `=check` verifies against write-watch).
- **Submission & CPU cost:** multi-range `CopyDescriptors` batching, `Draw` state/SRV cache reuse, cached scratch GPU virtual addresses, SSE2 small guarded copies (`REDHEX_SMALL_COPY`), and `REDHEX_PIPELINE_WAIT_MS=16`.
- **Memory & streaming:** DXGI-scaled automatic `REDHEX_TEXTURE_MAX` and larger buffer/spare-pool budgets for 16 GB VRAM / 32 GB RAM.
- **Audio & pacing:** O(1) VLC lookup table and active-voice bitset in XMA decoding; optional EMA frame-time pacing (`REDHEX_FRAMEGEN_EMA=1`).
- **Tooling:** localized `.NET 8` WPF launcher (`en` / `pt-BR`), hardware pre-flight checks, A/B smoke runner, sanitized diagnostics packaging, and offline release staging (`scripts/package-release.ps1`).

## Architecture

```mermaid
flowchart LR
    launcher["RedHex Launcher<br/>profiles, Pre-flight,<br/>Warm Shaders, Smoke A/B"]
    loader["redhex-loader<br/>prepare, map, bind"]
    title["Title code<br/>native x86-64"]
    hle["redhex-hle<br/>console APIs"]
    gpu["* redhex-gpu<br/>D3D12.X on D3D12<br/>descriptors, copies, memory"]
    shader["* redhex-shader<br/>shader translation"]
    cache[("shader and pipeline cache")]
    rhi["* redhex-rhi<br/>descriptor hooks, opt-in"]
    host["Host D3D12<br/>AMD driver"]

    launcher -- "starts redhex.exe<br/>with its switches" --> loader
    loader -- "starts" --> title
    title -- "imports" --> hle
    hle -- "D3D12.X calls" --> gpu
    gpu -- "commands" --> host
    gpu <-->|"shaders at pipeline creation"| shader
    shader <--> cache
    rhi -. "patches renderer functions" .-> title
    rhi -- "notifies descriptor writes" --> gpu

    classDef changed stroke:#E8233F,stroke-width:3px
    class gpu,shader,rhi changed
```

The [QA and A/B testing guide](docs/guides/qa-testing.md) shows the test workflow and the Smoke A/B session as diagrams.

More in [docs/architecture.md](docs/architecture.md).

## Requirements

| | Minimum | Reference target |
|---|---|---|
| GPU | AMD RDNA2 (RX 6000) with mesh shaders | AMD Radeon RX 9070 XT 16 GB (ReBAR on) |
| VRAM | 8 GB | 16 GB |
| RAM | 16 GB, SSD pagefile | 32 GB |
| OS | Windows 10 x64 | Windows 11 x64 |
| Driver | Current AMD Adrenalin | Current AMD Adrenalin |

Development targets AMD Radeon with ray tracing off as the primary profile. NVIDIA and Intel GPUs are not supported.

## Build

### 1. Prerequisites

- [Git](https://git-scm.com)
- [rustup](https://rustup.rs) (`rust-toolchain.toml` pins the Rust version)
- [Visual Studio 2022 Build Tools](https://visualstudio.microsoft.com/downloads/) (**Desktop development with C++**)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (required only for the WPF launcher; `RedHex.ps1` works without it)

### 2. Clone & fetch runtime redistributables

```powershell
git clone --branch dev https://codeberg.org/snaked/redhex.git
cd redhex

# D3D12 Agility SDK runtime (pinned and hash-checked)
cargo xtask agility
# AMD FidelityFX DLLs for FSR and frame generation (signature and hash checked)
powershell -ExecutionPolicy Bypass -File scripts\fetch-fidelityfx.ps1
```

### 3. Build & stage a playable package

```powershell
cargo build --release --locked -p redhex
powershell -ExecutionPolicy Bypass -File scripts\package-release.ps1 -Version 0.0.0-local -Out dist
```

- Output executable: `target\release\redhex.exe`
- Playable folder & zip: `dist\RedHex-0.0.0-local\` (add `-AllowIncomplete` to skip the WPF launcher if the .NET 8 SDK is absent; copy the output outside the repository).
- Diagnostics build: `cargo build --profile diag --locked -p redhex --features diagnostics`

## Run

### With the launcher

In the staged folder, double-click `RedHex Launcher.cmd` (launches `RedHex Launcher.exe`, or falls back to `RedHex.ps1`), or run:

```powershell
powershell -ExecutionPolicy Bypass -File .\RedHex.ps1
```

1. Point **Game folder** at your own copy of the title.
2. Leave **Quality**, **Resolution**, and **Console** on `Auto` for initial hardware detection.
3. Click **Warm Shaders** once, then **Play**.

CLI fallback options for `RedHex.ps1`: `-NoGui` (run with saved `redhex.ini`) and `-Warm` (pre-warm shaders and exit).

### Key switches

Set overrides in the launcher's **Advanced switches** box (`KEY=value;KEY=value`), or consult `release\switches.json`. Never set `REDHEX_SCALAR_SPLITS=1`.

| Switch | Values | Effect |
|---|---|---|
| `REDHEX_SKIP_INTRO` | `0` / `1` | Skip startup intro videos |
| `REDHEX_PANEL` | `0` / `1` | Built-in stats overlay. `F3` steps through hidden, stats, and stats plus a debug page (VRAM budget and texture lines, black/blurry textures, pipelines, commit); `F4` writes a `MARK` line with those numbers to the log, overlay shown or not |
| `REDHEX_PANEL_POS` | `top-right`, `top-left`, `bottom-right`, `bottom-left` | Overlay corner |
| `REDHEX_VSYNC` | `0` / `1` | Sync present to display refresh |
| `REDHEX_ALLOW_TEARING` | `0` / `1` | Allow tearing when VSync is off (VRR/FreeSync) |
| `REDHEX_FIDELITYFX_FRAMEGEN` | `0` / `1` | AMD FidelityFX frame generation |
| `REDHEX_FRAMEGEN_HUDLESS` | `0` / `1` | HUD-less color input for frame generation |
| `REDHEX_FRAMEGEN_EMA` | `1` | Experimental EMA frame-time pacing for frame generation |
| `REDHEX_ANTILAG2` | `0` / `1` (off by default) | Enable AMD Radeon Anti-Lag 2 (`amdxc64.dll`) at frame origin when frame generation is off |
| `REDHEX_TEXTURE_MAX` | e.g. `512`, `1024`, `2048` | Cap max texture dimension |
| `REDHEX_TEXTURE_KEEP_FREE_MB` | `0`–`8192` (default `512`) | Minimum DXGI VRAM budget headroom (MiB, `max(headroom, 2%)`) reserved before admitting textures (`0` disables) |
| `REDHEX_TEXTURE_FEEDBACK` | `0` / `1` | Park texture slots not read by shaders (`1` enables feedback buffer) |
| `REDHEX_TEXTURE_FEEDBACK_PERCENT` | `30`–`95` (default `60`) | VRAM budget threshold (%) where feedback slot parking begins |
| `REDHEX_TEXTURE_FEEDBACK_IDLE_S` | `5`–`3600` (default `30`) | Seconds without shader reads before parking an idle texture slot |
| `REDHEX_TEST_VRAM_BUDGET_MB` | positive MiB (e.g. `7600`, off by default) | QA cap on reported DXGI local VRAM budget to simulate lower-VRAM cards |
| `REDHEX_PIPELINE_WORKERS` | e.g. `4` | Background pipeline compiler threads |
| `REDHEX_SUBMIT_FRAMES` | `1`, `2` | In-flight submit frame depth |
| `REDHEX_XMEM_OWN_SEARCH` | `0` / `1` (default on on Windows, off under Wine) | Walk `[lowest, highest]` free regions directly instead of invoking kernel address-space search |
| `REDHEX_LOD_SCALE` | `(0, 2]` (e.g. `0.75`, off by default) | Override base world LOD scale on the verified retail build (`1.0` = stock) |
| `REDHEX_NATIVE_1440P` | `0` / `1` | Patch verified retail build for native 2560x1440 output with 4K UI layout scaling |
| `REDHEX_RENDER_1080P` | `0` / `1` | With native 1440p output, render scene at 1920x1080 scaled to 1440p |
| `REDHEX_TIGHT_ALIGNMENT` | `0` / `1` (off by default) | D3D12 tight alignment for pooled textures and the host's committed textures and buffers (4 KiB instead of 64 KiB) where the card reports tier 1 |
| `REDHEX_ENHANCED_BARRIERS` | `0` / `1` (off by default) | Enhanced barriers (`ID3D12GraphicsCommandList7::Barrier`) for buffer barriers, including the card copies' list; legacy barriers where unsupported |
| `REDHEX_CONST_RING_UPLOAD` | `0` / `1` (off by default) | Per-draw constants cut from an 8 MiB `GPU_UPLOAD` ring in VRAM (ReBAR) instead of list scratch in system RAM |
| `REDHEX_WAITABLE_SWAPCHAIN` | `1`, `2`, `3` (off when unset) | Swap chain with a frame-latency waitable object and that many frames of maximum latency (not the frame generation swap chain); waits shown on the F3 debug page's RHI row |
| `REDHEX_WAVE_RANGE` | `0` / `1` (on by default) | On SM 6.8 hosts, compute shaders that need no particular wave size declare `WaveSize(32, 64, 32)`; `0` keeps SM 6.6 |
| `REDHEX_HELPER_WAVES` | `0` / `1` (off by default) | On SM 6.7 hosts, pixel shaders with wave ops declare `WaveOpsIncludeHelperLanes` |
| `REDHEX_ROOT_CONSTANTS_FIRST` | `0` / `1` (on by default) | Host root signatures put every stage's user data first and deny unused stages; `0` keeps the previous order |

### Developer CLI

```powershell
copy redhex.example.toml redhex.toml   # set paths outside the repo
.\target\release\redhex.exe config
powershell -ExecutionPolicy Bypass -File scripts\play.ps1 -Exe "D:\path\to\title.exe" -Build release
```

`redhex.exe warm` pre-builds host pipelines recorded with `REDHEX_PIPELINE_BOOK=1`. Run `redhex.exe --help` for all subcommands.

## Repository layout

| Path | Contents |
|---|---|
| `apps/redhex` | CLI front end (`redhex.exe`) |
| `crates/redhex-loader`, `redhex-pe` | Title image preparation, mapping, and loading |
| `crates/redhex-hle` | Console API implementations |
| `crates/redhex-gpu` | D3D12.X translation over host D3D12 |
| `crates/redhex-rhi` | Isolated title-specific renderer hooks (`redhex-rhi` → `redhex-gpu`) |
| `crates/redhex-shader` | Shader translation and DXIL lowering |
| `crates/redhex-formats` | Texture layouts, BCPack, and XMA codecs |
| `crates/redhex-core`, `redhex-pipeline`, `redhex-game` | Config, asset-policy guard, conversion cache, container formats |
| `tools/launcher`, `tools/launcher.Tests` | Portable `.NET 8` WPF launcher and xUnit test suite |
| `release`, `presets`, `scripts` | Launcher profiles, JSON catalogs, and build/packaging tooling |
| `docs/{guides,ops,brand,reports}` | Specs, guides, operational docs, SVG brand assets, and sample reports |
| `xtask` | Asset-policy and switch-documentation verification |

## Contributing & benchmarks

Read [CONTRIBUTING.md](CONTRIBUTING.md) and [AGENTS.md](AGENTS.md). Every commit must pass:

```powershell
cargo test --offline --locked -p xtask
cargo xtask policy
```

Run targeted GPU tests with `-- --test-threads=1` (see [AGENTS.md](AGENTS.md)). For benchmarks, follow [docs/measurement.md](docs/measurement.md): compare identical routes on a warm shader cache and report **Native FPS (FG OFF)** separately from **Displayed FPS (FG ON)** alongside p95/p99 frame times, peak VRAM, and peak Windows commit.

To test a build yourself, follow [docs/guides/qa-testing.md](docs/guides/qa-testing.md): it walks through the automated gate, packaging a release for testing, the launcher's Pre-flight and Warm Shaders, an alternating A/B in the **Smoke** tab (including a diagnostics-build A/B), and a reproducible camera motion. Send results as a summary table like [the 2026-12-02 QA report](docs/reports/2026-12-02-qa-dynamic-chunk-xmem-spare.md); raw captures stay on your machine.

## Credits & license

- Full attribution record: [CREDITS.md](CREDITS.md) (based on [eikkapine/jaxe](https://github.com/eikkapine/jaxe), with ports from [Darner](https://codeberg.org/TrustNo1-Coder/Darner), [foxhound](https://github.com/readmet3xt-lab/foxhound), [XCL](https://github.com/xcl-dev/xcl), AMD addrlib/Mesa, and contributors).
- License: **GPL-3.0-or-later** ([LICENSE](LICENSE)). Third-party notices live in [third_party](third_party).

This project is not affiliated with or endorsed by Microsoft, AMD, or any game publisher.
