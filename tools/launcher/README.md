# RedHex Launcher (.NET 8 WPF)

Portable Windows 10/11 GUI launcher implementing `docs/GUI-LAUNCHER-SPEC.md`:
validates the runtime folder and the title folder, detects hardware, exposes only
verified runtime switches, launches the runtime, and keeps the `.bat`/`.ps1`
paths working.

> **Branding status.** The WPF launcher, project (`RedHexLauncher.csproj`),
> namespaces (`RedHexLauncher`), assembly (`RedHex Launcher`), bug-report
> schema identifiers, and UI strings all use **RedHex**.
> `release/RedHex Launcher.cmd` prefers `RedHex Launcher.exe` first.

## What it does

- **First-Run Setup Wizard**: validates the runtime folder (`redhex.exe`,
  `D3D12\D3D12Core.dll`, `fidelityfx`), validates the unpacked title folder
  (`MicrosoftGame.config`, refuses selecting the runtime as the title), detects
  GPU/VRAM/RAM/pagefile/Smart App Control, and writes `config.bat` +
  `launcher_prefs.bat` in **UTF-8 without BOM**.
- **Localization (`en` / `pt-BR`)**: complete UI localization via
  `Resources/Strings*.resx` with `{local:Loc ...}` XAML markup, a Settings
  language selector (`XEN_LANG=auto|pt-BR|en`), and an anti-literal XAML test
  (`LocalizationAuditTests`).
- **Home & Wave Badge**: above-the-fold Play hero card with Profile, Frame
  Generation, and Pre-flight summary pills, inline actionable pre-flight rows
  with contextual fix buttons, Wave/SHA badge, and opt-in skip-intro.
- **Settings & Customizer**: controls grouped by `EnvCatalog` categories
  (`Display`, `Overlay`, `Memory`, `CPU`, `Experimental`) with colored impact
  badges, live per-switch profile-diff badges, sticky details inspector, JSON
  preset save/load, `.bat` export, and locked safety invariants
  (`REDHEX_COMPUTE_WAIT_MS`, `REDHEX_SCALAR_SPLITS=0`, `REDHEX_SKIP_PIPELINES`).
- **Tools**: organized into **Shaders** (Warm Shaders runner with live `%`,
  pipeline counter/ETA, and collapsible log), **Storage & saves** (`storage.ini`
  paths + save backup/restore), **System** (16 GB pagefile helper + runtime
  logs), and **Updates & integrity** (Wave check on GitHub + Verify/Repair).
- **Verify / Repair**: reads `release-manifest.json` beside the launcher at
  startup (version, commit, build time, file count) and, on click, hashes every
  listed file and names the missing or changed ones. Nothing is downloaded; the
  fix it prints is "extract the release zip again". A folder without a manifest
  (hand-copied, or a launcher run from `bin\`) says so instead of guessing.
- **Offline Sanitized Bug Report**: collects Wave/SHA/hardware/logs, strips
  personal paths/username/PC name/IP/MAC/emails/tokens, previews, then saves a
  local `.zip`. No background telemetry.
- **Brand Mark & Icon**: `RedHexLauncher.csproj` builds a 7-size Windows
  `.ico` directly from `docs/brand/mark.svg` into `obj/` during compilation, and
  `DarkGraphite.xaml` provides the matching vector `DrawingImage`.

## Build from source

Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows:

```powershell
dotnet build tools/launcher -c Release
dotnet publish tools/launcher -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist\launcher
```

`--self-contained true` is what a release zip needs: the machine that unzips it
has no .NET 8 runtime. The publish folder then holds exactly one
`RedHex Launcher.exe`, which
`scripts/package-release.ps1` stages beside `redhex.exe`.

Running from `tools\launcher\bin\...` during development works: the launcher
walks up to the folder holding `redhex.exe`.

## Packaging

`scripts/package-release.ps1` is the only supported way to build a release zip.
From a clean working tree, with nothing else building and no game running:

```powershell
$env:CARGO_TARGET_DIR = "<repo-root>\target"
powershell -ExecutionPolicy Bypass -File scripts\package-release.ps1 -Version 2026.12.1 -Out dist
```

It refuses a dirty tree or a running `redhex.exe`/`cargo`/`rustc`, runs
`cargo test --offline --locked -p xtask` and `cargo xtask policy`, builds
`redhex.exe`, publishes this launcher, stages the payload, runs the
asset-policy gate over the staging folder, writes `release-manifest.json` and
`SHA256SUMS.txt`, and zips `dist\RedHex-<version>.zip`.

Useful switches:

| Switch | Use |
|---|---|
| `-SkipBuild` | Reuse `redhex.exe` and an already published launcher (`-LauncherExe <path>`). The gates still run. |
| `-LauncherExe <path>` | Stage a specific launcher build. |
| `-D3D12Dir <path>` / `-FidelityFXDir <path>` | Point at the redistributable folders. |
| `-AllowIncomplete` | Smoke-test only: stage what exists and list the gap in the manifest. |
| `-GateOnly -StagingDir <path>` | Re-run the asset-policy gate over an existing folder. |

Every release needs these inputs in the checkout; the script never downloads
them:

- `D3D12\D3D12Core.dll` (and optionally `d3d12SDKLayers.dll`). Provision it once
  with `cargo xtask agility` (pinned Microsoft NuGet package, hash checked,
  written to `<target>\release\D3D12\`), or drop a copy in `<repo>\D3D12\`.
- `fidelityfx\amd_fidelityfx_*.dll`, the AMD FidelityFX redistributables.
- `profiles.json`, `switches.json`, `log-rules.json` if the launcher build reads
  them (looked for in `<repo>`, `<repo>\release`, `<repo>\tools\launcher`).

A missing input stops the script with the exact paths it looked at.

## Verifying a release

- `release-manifest.json`: `product`, `version`, `gitCommit` (full), `gitBranch`,
  `buildUtc`, `fileCount`, `incomplete` (empty for a real release), and a `files`
  array of `path` / `size` / `sha256`. The manifest and `SHA256SUMS.txt` are
  generated last and are not listed in `files`; `SHA256SUMS.txt` covers the
  manifest itself.
- `SHA256SUMS.txt`: one `sha256  relative/path` line per file, CRLF.
- Generated text is UTF-8 without a BOM.
- The asset-policy gate refuses the release if staging holds a forbidden file
  type (captures, screenshots, title assets, nested archives), binary data
  inside a text file, or a local user path.
