# RedHex Launcher Redesign — Settings, Home, RDNA 4/QA & Smoke A/B

**Date:** 2026-12-04  
**Scope:** WPF Launcher (`tools/launcher`, `tools/launcher.Tests`, `release/switches.json`)

## Intent & Why

The previous **Settings & Tweaks** screen hid the active profile behind a small badge, required an awkward master override checkbox, used plain two-state checkboxes that obscured whether a value came from `balanced`, hardware tiering, or a user override, and omitted the RDNA 4 / RHI, Shader v8, Anti-Lag 2, and QA switches added to the runtime. Meanwhile, **Home** carried 11 combos and 7 checkboxes that competed with Settings, and **Smoke** required hand-typing `REDHEX_...` strings to A/B test the new features.

## Goals & Non-Goals

**Goals:**
- Make profile inheritance and per-setting overrides unmistakable at a glance (`Profile (<effective>)` vs explicit override + per-row reset).
- Organize Settings into 4 focused internal tabs (`General & Display`, `CPU & Memory`, `RDNA 4 & Shaders`, `Lab / QA`) with a fixed Profile/Preset context bar and a click-to-pin Inspector.
- Surface all 10 new runtime switches in UI + `switches.json`, with inline conflict/hardware alerts (e.g., `REDHEX_ANTILAG2` and `REDHEX_WAITABLE_SWAPCHAIN` inactive when Frame Generation is ON).
- Streamline **Home** to daily launch controls + an actionable override/QA warning chip in the Hero card.
- Upgrade **Smoke** with 1-click A/B quick scenarios, shader-cache key mismatch warnings (`REDHEX_WAVE_RANGE` / `REDHEX_HELPER_WAVES`), and a Recent Runs history list read from `runs/`.
- Update the Darner link in `HardwareDetector` to `https://github.com/tyr0nsur/Darner`.

**Non-Goals:**
- No Rust runtime changes (`crates/`) or `Cargo.toml` / `Cargo.lock` edits.
- No network downloads or background telemetry.

## Approaches Considered

1. **Option A — 4 Internal Tabs inside Settings (Selected):** Splits settings into `General & Display`, `CPU & Memory`, `RDNA 4 & Shaders`, and `Lab / QA`, each showing active override counts. Eliminates giant scroll lists, keeps casual users away from experimental/QA flags, and lets testers jump straight to RDNA 4 or Lab/QA.
2. **Option B — Single Long List with Simple vs. Advanced Toggle:** Keeps everything searchable on one scroll view, but remains cluttered when Advanced mode is active.

## Architecture & UX Design

### 1. Home Cleanup & Hero Override Pill
- **Hero Summary Pills:** Adds a clickable chip (`BtnSummaryOverrides`) shown only when overrides, enabled test variables, or `REDHEX_TEST_VRAM_BUDGET_MB` are active. Clicking navigates directly to Settings (selecting `Lab / QA` when the VRAM test cap is active, or the first tab with overrides).
- **Compact Quick Setup:** Keeps Profile, Resolution, Frame Rate, Frame Generation, Skip Intro, Show Console, and effective tier summary on Home, with a **"More display options"** button linking to `Settings -> General & Display`.
- **Moved to Settings -> General & Display:** Quality, Console, Ultrawide, Upscaler, Upscaler Quality, FG Mode, Ray Tracing, Window Mode, Mouse & Keyboard, Performance Mode, Precompile Shaders, and `F3` Overlay at Start (removing the duplicate `ChkCustOverlay` control).

### 2. Settings Context Bar, Inheritance & 4 Tabs
- **Fixed Context Bar:** Synced Profile selector (`CmbSettingsProfile`), named User Presets (`presets/*.json` via `ConfigStore`), hardware cascade line, profile-diff chip, and **Reset all to profile** button.
- **3-State Inheritance (No Master Checkbox):** `_custom.Customized` is derived from `setFields.Count > 0`. Every override control offers `Profile (<effective>)` alongside explicit choices, displays a `Modified` badge when overridden, and provides a per-row reset button.
- **Baseline & CBV Fixes:**
  - `EnvCatalog.ResolveProfileBaseline` computes the clean profile + hardware-tier baseline without `ExtraSwitches` or `TestVariables`.
  - `CustomOverrides.ExperimentalCbv` checks `REDHEX_PORT_CBV_PLACE=1` and `REDHEX_PORT_CBV_SHADOW=2`, and clearing it removes only those two keys without stripping `balanced`'s base `REDHEX_PORT_CBV=1`.
- **Click-to-Pin Inspector:** Clicking or focusing a row pins the right-hand Inspector; hover previews only when unpinned.
- **New Switches Integrated:**
  - *General & Display:* `REDHEX_ANTILAG2`, `REDHEX_WAITABLE_SWAPCHAIN` (`1`, `2`, `3`) — both show inline amber warnings when Frame Generation is ON.
  - *CPU & Memory:* `REDHEX_TEXTURE_KEEP_FREE_MB`.
  - *RDNA 4 & Shaders:* `REDHEX_TIGHT_ALIGNMENT`, `REDHEX_ENHANCED_BARRIERS`, `REDHEX_CONST_RING_UPLOAD`, `REDHEX_ROOT_CONSTANTS_FIRST`, `REDHEX_WAVE_RANGE`, `REDHEX_HELPER_WAVES`.
  - *Lab / QA:* `REDHEX_TEST_VRAM_BUDGET_MB`, unified toggleable test/extra variable list (with `;`-delimited paste support), and a launch command preview defaulting to **Diff vs. Profile** with a toggle for **Full Environment** and a **Copy** button.

### 3. Smoke A/B Quick Scenarios & Recent Runs History
- **`SmokePresets`:** Built-in 1-click A/B pairs (`rdna4_pack`, `enhanced_barriers`, `const_ring`, `tight_alignment`, `waitable_swapchain`, `wave_range`, `helper_waves`, `antilag2`, plus **Use current Settings as B**) and `ShaderCacheKeysDiffer` detection for `REDHEX_WAVE_RANGE` and `REDHEX_HELPER_WAVES`.
- **`RunHistory`:** Reads recent `run.json` cards from `runs/` (both normal runs and `runs/smoke-*/*` runs), displaying timestamp, profile, FG state, override count/preview, and quick buttons to open the run folder or `run.log`.

## Verification Gates
- `dotnet build tools\launcher\RedHexLauncher.csproj -c Release` (0 errors, 0 warnings)
- `dotnet test tools\launcher.Tests -c Release --no-restore` (all tests pass, including `LocalizationAuditTests`, `ResourceTests`, `ReleaseDataTests`, `WindowLoadTests`, `LauncherParityTests`, and `RunHistoryTests`)
- `cargo test --offline --locked -p xtask` and `cargo xtask policy`
