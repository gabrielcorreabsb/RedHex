# RedHex documentation

## Architecture & specifications

Core design notes and invariants.

| Document | What it covers | Language |
|---|---|---|
| [Project README](../README.md) | What the project is, how to build, package, and run it | English |
| [Architecture](architecture.md) | Crates, import resolution, and shaders | English |
| [Asset policy](asset-policy.md) | What may never be committed or shipped | English |
| [Decisions](decisions.md) | Why the project is built this way, and what each choice costs | English |
| [GUI launcher specification](GUI-LAUNCHER-SPEC.md) | Design of the .NET 8 WPF launcher in [tools/launcher](../tools/launcher/README.md) | English |
| [BCPack](bcpack.md) | BCPack format decoding, strip scheduler, and provenance | English |
| [BCPack third-party notices](bcpack-third-party.md) | Third-party attributions for BCPack | English |
| [Measuring a run](measurement.md) | Fixed scenario, frame times, log lines, and CPU sampling for A/B runs | English |
| [Capture and replay](replay.md) | Recording a frame and running it again | English |
| [redhex-rhi](../crates/redhex-rhi/README.md) | Isolated renderer descriptor hooks | English |

## Guides

| Document | What it covers | Language |
|---|---|---|
| [FAQ](guides/faq.md) | Short answers for new users: build, hardware, launcher, antivirus warnings | English |
| [RDNA4 optimization guide](guides/rdna4-optimization-guide.md) | Hardware target, local SDK references, and optimization priorities | Portuguese |
| [Profile-guided optimization](guides/pgo.md) | Instrument, collect, and replay a profile, then A/B it against release | English |
| [Launcher screenshots](guides/launcher-screenshots.md) | How to capture the launcher's Pre-flight and Smoke tabs | English |
| [QA and A/B testing](guides/qa-testing.md) | Automated gate, a release package for testing, Pre-flight, shader warm-up, the Smoke A/B tab, PresentMon, diagnostics A/B, reproducible camera motion | English |

## Operations & coordination

| Document | What it covers | Language |
|---|---|---|
| [Roadmap](../ROADMAP.md) | Pending work and benchmark protocol | Portuguese |
| [Credits](../CREDITS.md) | Where the code comes from and third-party licenses | English |
| [Contributing](../CONTRIBUTING.md) | Rules for changes and bug reports | English |
| [Agent manual](../AGENTS.md) | Branches, worktrees, and parallel work | English |
| [Orchestrator playbook](ops/orchestrator-playbook.md) | Repeatable workflow, review protocol, and handoff state | English |
| [Reference repositories](ops/reference-repositories.md) | External repositories studied for clean-room ports | Portuguese |
| [Documentation rules](ops/README-RULES.md) | How these documents are kept | English |
| [Announcement kit](ops/announcement.md) | Ready-to-paste posts for sharing the project | English and Portuguese |

## Brand & reports

| Document | What it covers | Language |
|---|---|---|
| [Visual identity](brand/README.md) | Name, SVG mark, banner, and colors | English |
| [Sample A/B report](reports/sample-ab-report.md) | Summary-only report generated from hand-written fixtures | English |
| [QA 2026-12-02: dynamic-chunk and xmem-spare](reports/2026-12-02-qa-dynamic-chunk-xmem-spare.md) | Summary tables of the dynamic-chunk A/B and the xmem-spare checks on RX 9070 XT (n=1) | English |

## Fetching the FidelityFX DLLs

The PC upscaler and frame generation the runtime can load
(`amd_fidelityfx_loader_dx12.dll`, `amd_fidelityfx_upscaler_dx12.dll`,
`amd_fidelityfx_framegeneration_dx12.dll`) are AMD's signed binaries. They are
never committed: `scripts\fetch-fidelityfx.ps1` downloads them into
`fidelityfx\` from the official GPUOpen-LibrariesAndSDKs release archive.

```powershell
powershell -ExecutionPolicy Bypass -File scripts\fetch-fidelityfx.ps1
powershell -ExecutionPolicy Bypass -File scripts\fetch-fidelityfx.ps1 -Verify
```

The script reads its pin (SDK tag, archive URL, archive and per-DLL SHA-256)
from [release/fidelityfx.lock.json](../release/fidelityfx.lock.json), which
`cargo test -p xtask` also checks against the names the runtime loads. It
verifies the archive before extracting anything, then each DLL's SHA-256 and
AMD Authenticode signature, and writes `VERSION.json` with what it installed.
`-Verify` checks an existing folder without touching the network; a second run
with the same pin prints "up to date" and downloads nothing.

Point the runtime at the folder with `REDHEX_FIDELITYFX_DIR`, or with
`paths.fidelityfx_dir` in `redhex.toml`; `REDHEX_FSR_VERSION=3` asks for FSR
3.1 where FSR 4 is also offered. The launcher runs the script only when the
user clicks to fetch, never on its own.
