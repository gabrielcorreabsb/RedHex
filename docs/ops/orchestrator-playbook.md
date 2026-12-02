# Orchestrator Playbook — RedHex

Standard operating workflow and handoff guide so any new primary-session **Orchestrator / Final Reviewer** agent can immediately replicate the repository's coordination, audit, review, and integration process.

See [AGENTS.md](../../AGENTS.md) for branch/remote topology and [ROADMAP.md](../../ROADMAP.md) for the live phase queue.

---

## 1. Role Split & Communication Rules

- **Orchestrator / Final Reviewer (primary session):**
  - Audits the codebase, reference remotes (`git show`), and local SDK specs (`.refs/`).
  - Creates isolated git worktrees (`..\<repo>-wt-<slug>`) branched from `dev` and writes grounded, self-contained prompts for **External Coding Agents**.
  - Performs **line-by-line final diff and test-output review** of every external commit, applies small targeted bugfixes directly when needed, integrates approved branches into `dev` via fast-forward merge, updates `ROADMAP.md`, and cleans up merged worktrees/branches.
  - **Does NOT launch internal coding subagents** for heavy multi-file implementation unless explicitly requested by the user.
- **External Coding Agents (dedicated user terminals):**
  - Execute heavy multi-file ports/features inside the assigned worktree using the shared `<repo-root>\target`, run all required checks, create atomic commit(s) on `feat/<slug>` (without merging into `dev` or pushing), and return the commit hash, `git diff --stat`, and exact verification output.
- **User interaction:**
  - Respond concisely in **Portuguese** with clickable `file:///` markdown links.
  - **Ask first** before editing `Cargo.toml` / `Cargo.lock`, running `git push`, force-pushing, or rewriting large subsystems across multiple hot files.
  - Never `git merge` across unrelated histories (`upstream` / `jaxe`, `darner`, `foxhound`, `sandbar`); inspect read-only with `git show` and port clean-room.

---

## 2. Five-Stage Repeatable Orchestrator Loop

### Stage 1 — Cold-Start Orientation (Read-Only)

Run these read-only checks before planning or creating any worktree:

```powershell
git status --short
git log --oneline -n 10
git worktree list
```

Read [AGENTS.md](../../AGENTS.md), [ROADMAP.md](../../ROADMAP.md), and this playbook so you know active worktrees, current `dev` HEAD, and hot-file ownership.

### Stage 2 — Ground-Truth Audit Before Prompting

Never write an external-agent prompt from memory or commit titles alone. Always audit `dev` and the candidate reference commits first:

1. **Inspect reference commits with `git show`:**
   - Check both the downstream port (e.g., `foxhound`) and the original upstream commit (e.g., `Darner`) when applicable. Cross-checking upstream catches omissions in downstream ports (for example, `foxhound` `03cd7475` implemented `shadow::card_piece_runs` but forgot to wire it into the sync rehash loop, whereas original `Darner` `330d1c27` wired it).
2. **Verify exact `dev` types, locks, helpers, counters, and switches:**
   - Check synchronization primitives (`RwLock` vs `Mutex`), sharded paths (`port_guard`, `port_journal`), resource sizes (`RESULTS = 2 << 20`), helper names (`card_sides()` vs `buffer_gpu()`), telemetry (`crate::phase2_prof`), and diagnostic resource naming (`#[cfg(feature = "diagnostics")]`).
   - Verify whether an item already exists in `dev` before scheduling it (e.g., `OnceLock` in `wide_threads()`, `REDHEX_RDNA_FLOAT`, `D3D12_HEAP_TYPE_GPU_UPLOAD`).
3. **Consult `.refs/` and [docs/guides/rdna4-optimization-guide.md](../guides/rdna4-optimization-guide.md):**
   - Check `<repo-root>\.refs\DirectX-Specs\d3d\`, `<repo-root>\.refs\agility-sdk\`, `<repo-root>\.refs\windows-rs\`, `<repo-root>\.refs\GDK\`, `<repo-root>\.refs\directstorage-sdk\`, and `<repo-root>\.refs\winpix\` instead of guessing D3D12/DXIL signatures, flags, or metadata.

### Stage 3 — Worktree Setup & Grounded Prompt Handoff

1. Check `git worktree list` to verify no other active worktree owns the same hot files (`host.rs`, `residency.rs`, `pool.rs`, `shadow.rs`, `watch.rs`, `texture.rs`, `descriptor/host.rs`, or `crates/redhex-shader/`).
2. Create an isolated worktree branched from `dev`:
   ```powershell
   git worktree add ..\<worktree-dir> -b feat/<slug> dev
   git worktree list
   ```
   Do **not** edit files in the new worktree or run `cargo` there — leave implementation to the External Coding Agent.
3. Deliver a copy-paste prompt containing:
   - Exact worktree path and branch, shared `$env:CARGO_TARGET_DIR = "<repo-root>\target"`, and strict rule never to edit `<repo-root>`.
   - Forbidden operations (`git push`, unrelated `git merge`, touching `Cargo.toml`/`Cargo.lock`, touching `crates/redhex-shader` unless on a shader lane, touching unrelated hot files).
   - File-by-file **verified adaptations** (exact function/field/switch differences between reference commits and `dev`).
   - Mandatory **credits rule**: credit source repository, commit hash, and author in **both** the commit message and [CREDITS.md](../../CREDITS.md) in the same commit.
   - Exact verification commands and required output report (commit hash, `git diff --stat`, test/check/build outputs).

### Stage 4 — Full-Diff Final Review

When the user returns the external agent's commit hash and outputs, **always inspect the actual diff**:

```powershell
git diff --stat dev..<commit>
git show <commit>
```

Check every item before accepting:

1. **Correctness & edge cases:** Verify the code matches every adaptation requested and did not reintroduce bugs from the reference port (e.g., missing `install()`, overly broad lock acquisition on `< 2` items, missing `phase2_prof` counters, or missing rehash wiring).
2. **Warnings & tests:** Confirm `0` compiler warnings in `--release` and `--features diagnostics`, `xtask` (`12/12`) + `cargo xtask policy` pass, and serialized GPU/shader tests (`-- --test-threads=1`) pass without ignored/relaxed regressions.
3. **Policy & invariants:**
   - [CREDITS.md](../../CREDITS.md) and commit message name all sources, commits, and authors.
   - `Cargo.toml` / `Cargo.lock` untouched (unless pre-approved).
   - `TRANSLATOR_VERSION` preserved on non-shader PRs, and no nonexistent `REDHEX_*` switch names written in any `.md` file (`use REDHEX_...` as placeholder).
4. **Small bugfix handling:** Fix minor review findings cleanly on the worktree/branch (or right during integration) rather than bouncing trivial 2-line fixes back unless a full re-architecture is needed.

### Stage 5 — Integration, Roadmap Sync & Cleanup

Once approved:

1. Fast-forward merge into `dev` in `<repo-root>`:
   ```powershell
   git merge --ff-only feat/<slug>
   ```
2. Update [ROADMAP.md](../../ROADMAP.md) to mark completed checkboxes `[x]` and keep switch names strictly accurate (use `REDHEX_...` for future unimplemented switches).
3. Run fast policy verification in `<repo-root>`:
   ```powershell
   cargo test --offline --locked -p xtask
   cargo xtask policy
   ```
   *(Skip a redundant `--release` rebuild if the external agent already built `<repo-root>\target\release\redhex.exe` from the exact merged commit into shared `CARGO_TARGET_DIR` and `ROADMAP.md` was the only subsequent change.)*
4. Commit the [ROADMAP.md](../../ROADMAP.md) update on `dev`, then remove the merged worktree and branch:
   ```powershell
   git add ROADMAP.md
   git commit -m "docs(roadmap): mark <slug> integrated in dev"
   git worktree remove ..\<worktree-dir>
   git branch -d feat/<slug>
   ```
5. Verify clean state (`git status --short`, `git log --oneline -n 4`, `git worktree list`).

---

## 3. External-Agent Prompt Skeleton

```markdown
You are implementing **<Track / PR Name>** inside the isolated worktree `<worktree-path>` on branch `feat/<slug>` (branched from `dev` at `<dev-hash>`).

### Critical Isolation & Rules
- **ALL** file reads/edits MUST target paths under `<worktree-path>\` (NEVER edit `<repo-root>\`).
- **ALL** `git` and `cargo` commands MUST run after `Set-Location <worktree-path>` with `$env:CARGO_TARGET_DIR = "<repo-root>\target"`.
- **NEVER** run `cargo` while `redhex.exe` or another `cargo` build is running against `<repo-root>\target`.
- **NEVER** run `git push`, `git merge` across unrelated histories, or modify `Cargo.toml` / `Cargo.lock` / `ROADMAP.md` (and keep `crates/redhex-shader` untouched unless explicitly scoped).
- **One logical/atomic commit per change** on `feat/<slug>` (do NOT merge into `dev`).
- **Credits (`AGENTS.md`):** Name source repository, commit hash, and author in BOTH the commit message AND `CREDITS.md` in the same commit.

### Ground-Truth Audit Findings (Verified Against `dev` @ `<dev-hash>`)
1. `<file>`: exact changes, API adaptations, invariants to preserve, and unit tests to add.

### Required Verification
1. `cargo test --offline --locked -p xtask`
2. `cargo xtask policy`
3. `<targeted crate tests with -- --test-threads=1>`
4. `cargo check --offline --locked -p redhex-gpu --features diagnostics`
5. `cargo build --release --locked -p redhex`

Report commit hash(es), `git diff --stat`, and exact verification outputs for Orchestrator final review.
```

---

## 4. Operational Rules, Pitfalls & Hardware Invariants

- **Build serialization:** Never invoke `cargo` / `rustc` concurrently across two worktrees sharing `<repo-root>\target`, and never build while `redhex.exe` is running.
- **Test serialization:** Run `redhex-gpu` and `redhex-shader` tests with `-- --test-threads=1` to avoid global lock/watch/thread-local contamination.
- **DXIL validator tests:** Set `$env:REDHEX_DXIL = "<repo-root>\.refs\tools\dxc\bin\x64\dxil.dll"` before running `redhex-shader` tests so full `dxil.dll` validation executes.
- **Shader cache discipline:**
  - Non-shader PRs must preserve `TRANSLATOR_VERSION`.
  - Dedicated shader lanes should test with an isolated `REDHEX_CACHE_DIR` (and/or `REDHEX_SHADER_KEY=source`) and bump `TRANSLATOR_VERSION` in one consolidated commit.
- **RDNA 4 (RX 9070 XT, 16 GB VRAM, 32 GB RAM, RT off primary) invariants:**
  - Hardware natively runs both Wave64 and Wave32; `REDHEX_RDNA_FLOAT` (`MAX_MIN | LEGACY | MED3 | FRACT`) is already active. Do **not** port NVIDIA-only wave32-folding workarounds or force `WaveSize(32)` globally on compute shaders.
  - Preserve solved AMD/RDNA4 defaults (`REDHEX_COMPUTE_WAIT_MS`, `REDHEX_PIPELINE_WAIT_MS`, `REDHEX_FSR_PC`, `REDHEX_FRAMEGEN_HUDLESS`, `REDHEX_ALLOW_TEARING`, `REDHEX_VSYNC`, `REDHEX_SEGMENT_TIGHT`, `REDHEX_RESIDENCY`, `REDHEX_PRESSURE_LEVELS`, `REDHEX_KBM_PC`, `REDHEX_SKIP_INTRO`) and avoid `REDHEX_SCALAR_SPLITS=1`.
- **Benchmark discipline:** Always report **Native FPS (FG OFF)** separately from **Displayed FPS (FG ON)** on identical warm-cache routes with median, `p95` / `p99`, peak VRAM, and Windows commit.
- **Documentation policy (`xtask`):** Every `REDHEX_*` token in any `.md` file must exist in Rust (`documented_switches_are_read`); no personal paths, binary artifacts, or proprietary assets ([asset-policy.md](../asset-policy.md)).

---

## 5. Current Handoff Snapshot (Updated `dev` @ `4d7c0146`)

- **Integrated on `dev`:**
  - `upstream/main` mirror synced to `2dc89da` (`v2026.11.30.5`); `.refs/` tooling + `docs/guides/rdna4-optimization-guide.md` + `docs/ops/reference-repositories.md` + `CREDITS.md` in place.
  - **PR 1 (Quick Wins):** `REDHEX_GUARD_BATCH` (`0d1d7d9c`), `REDHEX_HEAP_WINDOWS_USED` (`0cf6a405`), `REDHEX_UNORDERED_NOW_KB` (`75821719`).
  - **PR 2 (GPU Batching):** `REDHEX_CARD_BATCH` (`69ba2beb`) + `shadow::card_piece_runs` bitset join.
- **Pending review on `feat/razda4a-tier1` (peer RDNA fork Tier 1 ports, credited in `CREDITS.md`):** XMA VLC LUT + atomic voice bitset (`d60038e7`), multi-range `CopyDescriptors` / `null_main` skip / `clear_twin` guard (`e54acb6e`), cached scratch GPU VA + chunked `AddressHash` (`697c50d7`), `State::reset` reuse + generational SRV caches (`4e291a6c`), opt-in `REDHEX_FRAMEGEN_EMA=1` pacing (`dfecd646`).
- **Active external worktrees (`git worktree list`):**
  - `..\RedHex-wt-shader-rdna4` on `feat/shader-rdna4` (branched from `c2637cd2`): prepared for the RDNA 4 Shader Lane Wave 1 (6 commits: constant-trip loops, RT-off occluded shadow rays via `REDHEX_BVH_BUILDER`, packed 4-channel integer store + 4-byte dword alignment, EXEC/VALU + `s_xor` SGPR tracking, DXIL CFG opt, bump `TRANSLATOR_VERSION` `6 -> 7` + `.refs/` Wave 2 audit). Zero hot-file conflict with PR 2; remember to avoid running `cargo` concurrently across worktrees and test with an isolated `REDHEX_CACHE_DIR`.
  - `..\RedHex-wt-slim-agents` on `feat/slim-agents` (`4fb46e86`).
- **Next queued milestones (see [ROADMAP.md](../../ROADMAP.md)):**
  1. Review and integrate `feat/shader-rdna4` when the External Coding Agent returns its commits/verification results.
  2. Prepare **PR 3** (`foxhound` `662ed959` + `1af17abf` / `56a32415` — async submit `submit_split` / `ask_first` / `off_line` behind opt-in `REDHEX_...`, mandatory `crates/redhex-gpu/tests/replay.rs` + `REDHEX_D3D12_DEBUG=1` checks).
  3. **Safety Net & Tuning:** test `REDHEX_PORT_CONSTANTS=0` A/B baseline and `Darner` `3fed39f8` (512 MiB DXGI headroom).
  4. **Pre-Push Checklist (only when user explicitly requests `git push`):** fix the 5 pre-existing Clippy `-D warnings` lints (`crates/redhex-gpu/src/draw.rs:3343,3367`, `crates/redhex-hle/src/rehydrate_prep.rs:218`, `crates/redhex-hle/src/modules/gameinput.rs:2240`, `crates/redhex-shader/src/emit/waterfall_tests.rs:114` — ask before modifying `crates/redhex-shader`), and confirm any repository rename / default branch switch / optional `redhex-rhi` signature-check trimming with the user.
