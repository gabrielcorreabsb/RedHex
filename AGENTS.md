# AGENTS.md — RedHex

Engineering and coordination manual for AI coding agents and contributors working in parallel on RedHex, a fork of `eikkapine/jaxe`. Documents are indexed in [docs/README.md](docs/README.md) and follow [docs/ops/README-RULES.md](docs/ops/README-RULES.md).

**Target hardware baseline:** Windows 10/11 x64 · **AMD Radeon RX 9070 XT 16 GB** (RDNA4, ReBAR) · **32 GB RAM** · **RT off primary** (Series X & Series S profiles).

## Branch & Remote Topology

| Name | Role | Notes |
|---|---|---|
| `main` | Clean detached public release mirror (`origin/main` + `codeberg/main`) | Never develop features directly on `main`; cherry-pick/mirror curated commits from `dev` |
| `dev` | Active integration branch | Branch all feature worktrees from `dev` |
| `codeberg` | `https://codeberg.org/snaked/redhex.git` | Primary backup & full-history remote (`dev` + `main`) |
| `origin` | `https://github.com/gabrielcorreabsb/RedHex.git` | Standalone public GitHub repo (`main` mirror only; never a GitHub fork) |
| `upstream` | `https://github.com/eikkapine/jaxe.git` | Push disabled (`DISABLED`); inspect/port via `scripts/sync-upstream.ps1` |
| `darner` | `https://github.com/tyr0nsur/Darner.git` (moved from Codeberg in 2026-12) | Read-only reference remote (`--no-tags`, push `DISABLED`) |
| `foxhound` | `https://github.com/readmet3xt-lab/foxhound.git` | Read-only reference remote (`--no-tags`, push `DISABLED`) |
| `sandbar` | Read-only local reference remote (when configured) | Read-only reference remote (`--no-tags`, push `DISABLED`) |

> **Important:** `upstream` (`eikkapine/jaxe`), `darner`, `foxhound`, and `sandbar` do not share a common Git merge-base with `dev`. Inspect commits with `git show` and port clean-room by hand or targeted `cherry-pick`; never run `git merge` across unrelated histories.

## Orchestrator & External Agent Workflow

To optimize context tokens and maintain strict quality control across parallel tracks:
- **Orchestrator / Final Reviewer (primary session agent):** Audits the codebase and reference remotes, prepares isolated worktrees and grounded technical prompts/specs, performs final diff and test-output review, handles small targeted bugfixes directly, and integrates approved feature branches into `dev`. Does **not** launch internal coding subagents for heavy feature implementation unless explicitly asked.
- **External Coding Agents (run by the user in dedicated terminals/worktrees):** Execute heavy multi-file implementation work inside isolated `..\RedHex-wt-<slug>` worktrees branched from `dev`, run the required `xtask`/unit/release checks, and return commit hashes and verification outputs for Orchestrator review.

See [docs/ops/orchestrator-playbook.md](docs/ops/orchestrator-playbook.md) for the step-by-step Orchestrator loop, external-agent prompt template, and current handoff state.

## Multi-Agent Isolation Protocol

1. **Always inspect active worktrees first, then isolate in a fresh worktree from `dev`:**
   ```powershell
   git worktree list
   git worktree add ..\RedHex-wt-<slug> -b feat/<slug> dev
   cd ..\RedHex-wt-<slug>
   ```
2. **Share `CARGO_TARGET_DIR` (`<repo-root>\target`, where `<repo-root>` is the main checkout):**
   ```powershell
   $env:CARGO_TARGET_DIR = "<repo-root>\target"
   ```
   Sharing one `target` directory avoids duplicating gigabytes of build artifacts and exhausting 32 GB RAM during parallel builds. Never run `cargo` or `rustc` while `redhex.exe` is running.
3. **Respect hot-file ownership:**
   Only ONE active agent/worktree may modify a hot file (`host.rs`, `residency.rs`, `pool.rs`, `shadow.rs`, `watch.rs`, `texture.rs`, `descriptor/host.rs`) at a time. Check active worktrees/diffs before starting edits.
4. **Serialize GPU & runtime tests (`heavy.lock`):**
   Only ONE agent may run `redhex.exe`, `redhex warm`, or live hardware GPU benchmarks at a time so Adrenalin driver/VRAM measurements are not corrupted and TDRs are not triggered.
5. **Verify before committing:**
   - `cargo test --offline --locked -p xtask` and `cargo xtask policy` MUST pass 100%.
   - Run `redhex-gpu` tests that touch global `watch`/guard state with `-- --test-threads=1`.
   - Always report **Native FPS (FG OFF)** separately from **Displayed FPS (FG ON)** on identical warm-cache runs, along with p95/p99 frame times, peak VRAM, and Windows commit.

## Commands

```powershell
# 1. Policy & switch-documentation checks (MUST pass before every commit)
cargo test --offline --locked -p xtask
cargo xtask policy

# 2. Release build & diagnostics build
cargo build --release --locked -p redhex
cargo build --profile diag --locked -p redhex --features diagnostics

# 3. Targeted fast unit tests (use --test-threads=1 for redhex-gpu global-state suites)
cargo test --offline --locked -p redhex-formats --lib texture::
cargo test --offline --locked -p redhex-gpu --lib -- --test-threads=1 residency:: pool:: host::refresh_tests:: watch::tests::
cargo test --offline --locked -p redhex-loader --lib

# 4. Sync check against upstream (eikkapine/jaxe)
powershell -ExecutionPolicy Bypass -File scripts\sync-upstream.ps1

# 5. WPF launcher build, Hex Core icon generation & unit tests
dotnet build tools\launcher\RedHexLauncher.csproj -c Release
dotnet test tools\launcher.Tests -c Release --no-restore

# 6. Package release zip (requires clean git tree; never commit local config.bat / launcher_prefs.bat)
powershell -ExecutionPolicy Bypass -File scripts\package-release.ps1 -Version <YYYY.MM.N> -Out dist
```

## Boundaries

### Always
- Keep `dev` changes clean-room, atomic (`one commit = one logical change`), and warning-free.
- After completing an implementation or when a release is requested, commit clean changes and run `powershell -ExecutionPolicy Bypass -File scripts\package-release.ps1 -Version <YYYY.MM.N> -Out dist` (keep local `config.bat` and `launcher_prefs.bat` untracked/removed, never committed).
- Preserve `LICENSE` (`GPL-3.0-or-later`) and full source availability.
- For every port, name the source project, commit and author in the commit message and in [CREDITS.md](CREDITS.md), in the same commit.
- Keep `REDHEX_*` tokens in any `.md` file strictly limited to switches actually read in Rust (`xtask` enforces `documented_switches_are_read`); use `REDHEX_...` for generic placeholders.
- Consult `.refs/` (local Agility SDK, `DirectX-Specs`, `GDK`, `directstorage-sdk`, `winpix`, `windows-rs`) and `docs/guides/rdna4-optimization-guide.md` before writing D3D12, Agility SDK, or GDK code instead of guessing signatures, enums, or flags.

### Ask First
- Modifying `Cargo.toml` or `Cargo.lock` (affects `--offline --locked` builds).
- Pushing to shared branches or force-pushing any branch.
- Rewriting large subsystems (e.g. lazy copy-back / async submit architecture) across multiple hot files.

### Never
- Use or reference leaked proprietary SDKs, headers, or game binaries/dumps (clean-room only).
- Commit proprietary game dumps, executables, shaders, textures, captures, screenshots, binary-derived test vectors, or local user paths (`docs/asset-policy.md`).
- Keep any future title-specific RHI hooks isolated in a separate crate (depending on `redhex-gpu`, never the reverse) so `upstream` syncs remain clean.
- Write nonexistent `REDHEX_...` switch names inside any `.md` file.
- Develop directly on `main` or push to `upstream`, `darner`, `foxhound`, or `sandbar`.
- Break solved AMD/RDNA4 invariants (`REDHEX_COMPUTE_WAIT_MS`, `REDHEX_FSR_PC`, `REDHEX_FRAMEGEN_HUDLESS`, `REDHEX_ALLOW_TEARING`, `REDHEX_VSYNC`, `REDHEX_SEGMENT_TIGHT`, `REDHEX_RESIDENCY`, `REDHEX_PRESSURE_LEVELS`, `REDHEX_KBM_PC`, `REDHEX_SKIP_INTRO`), and avoid known bad flags like `REDHEX_SCALAR_SPLITS=1`.

## Hot Files & Architecture Map

| Area | Path | Notes |
|---|---|---|
| Submit loop, swapchain, trim & OOM guards | `crates/redhex-gpu/src/host.rs` | Primary hot file — coordinate before editing |
| VRAM/RAM pressure bands & commit guard | `crates/redhex-gpu/src/residency.rs` | Smart allocation & eviction policy |
| GPU block pools & budget reclamation | `crates/redhex-gpu/src/pool.rs` | Block reuse and memory budgets |
| CPU↔GPU shadow diffing & card copies | `crates/redhex-gpu/src/shadow.rs`, `land.rs`, `safecopy.rs` | AVX2 diffing, landing, small copies |
| Texture streaming & mip pressure | `crates/redhex-gpu/src/texture.rs`, `texlate.rs` | `REDHEX_TEXTURE_MAX`, `REDHEX_PRESSURE_LEVELS` |
| Write-watch & page guards | `crates/redhex-gpu/src/watch.rs` | Run tests with `--test-threads=1` |
| Descriptor heaps & tables | `crates/redhex-gpu/src/descriptor.rs`, `descriptor/host.rs` | Dynamic slots and mirrored views |
| Shader compiler & DXIL lowering | `crates/redhex-shader/src/emit/` | Clean-room RDNA2→DXIL lowering |
| Launcher profiles & presets | `release/RedHex.ps1`, `release/profiles.json`, `tools/launcher/Services/EnvCatalog.cs` | GPU/RAM/CPU detection (`REDHEX_INPLACE_MB`, `REDHEX_WINDOW_BUDGET_MB`, `REDHEX_CARD_BUFFERS_MIN_MB`, `REDHEX_THIN_THREADS`, `REDHEX_UNDER_THREADS`, `REDHEX_LAND_THREADS`) |
| Brand assets & launcher icon | `docs/brand/mark.svg`, `docs/brand/banner.svg`, `tools/launcher/Themes/DarkGraphite.xaml`, `tools/launcher/RedHexLauncher.csproj` | Hex Core pure-vector SVG, WPF `RedHexMarkImage` & Roslyn `.ico` rasterizer |
| Upstream & reference sync | `scripts/sync-upstream.ps1` | Safe sync with `upstream` (`eikkapine/jaxe`) |
| Local SDK specs & CLI refs | `scripts/setup-refs.ps1`, `docs/guides/rdna4-optimization-guide.md`, `docs/ops/reference-repositories.md`, `.refs/` | Git-ignored local Agility SDK / DirectX-Specs / GDK / CLI tools (`dxc`, `PresentMon`) & clean-room reference links |
