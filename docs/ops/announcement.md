# Announcement kit

Ready-to-paste text for sharing RedHex on forums, Reddit, Discord or social media. Copy what fits the place. Keep the warnings: people who skip them are the ones who end up with a quarantined `redhex.exe` or a banned account elsewhere.

Rules for any post (from [README-RULES.md](README-RULES.md)): no performance number without a run that follows the [benchmark protocol](../../README.md#benchmarks), native FPS reported apart from frame-generation FPS, and no game files, screenshots of game content or download links to game files.

## Short post (English)

> **RedHex**: an open-source (GPL-3.0), AMD Radeon-focused Xbox Series compatibility layer for Windows. Goal: steady frame pacing, predictable VRAM/RAM use and less CPU time on submission. Built and tested on an RX 9070 XT 16 GB; RDNA2 (RX 6000) or newer required.
>
> Source and build guide: https://codeberg.org/snaked/redhex
>
> You need your own copy of the title. No prebuilt binaries yet: build it in a few commands and start it with `RedHex Launcher.cmd` (or `RedHex.ps1`). The executable is unsigned, so antivirus or anti-cheat tools may flag it; read the source and build it yourself if in doubt.

## Short post (Brazilian Portuguese)

> **RedHex**: uma camada de compatibilidade Xbox Series para Windows (GPL-3.0), focada em placas AMD Radeon. Objetivo: frame pacing estável, uso previsível de VRAM/RAM e menos tempo de CPU na submissão. Desenvolvido e testado numa RX 9070 XT 16 GB; precisa de RDNA2 (RX 6000) ou mais nova.
>
> Código e guia de compilação: https://codeberg.org/snaked/redhex
>
> Você precisa da sua própria cópia do título. Ainda não há binários prontos: compile com poucos comandos e inicie pelo `RedHex Launcher.cmd` (ou `RedHex.ps1`). O executável não é assinado, então antivírus ou anti-cheat podem acusá-lo; leia o código e compile você mesmo se tiver dúvida.

## Long post (English)

**What it is.** RedHex is based on [eikkapine/jaxe](https://github.com/eikkapine/jaxe). It selectively ports and adapts work from peer open-source forks, each one credited by commit and author in [CREDITS.md](../../CREDITS.md).

**Who it is for.** Windows 10/11 x64 with an AMD Radeon RX 6000 or newer, 16 GB RAM minimum (32 GB recommended), pagefile on an SSD. NVIDIA and Intel GPUs are not supported.

**What is different.** See [What changes against upstream](../../README.md#what-changes-against-upstream). Every change is opt-in until an A/B run on a warm shader cache shows it helps without regressions.

**How to try it.**

1. Install Git, rustup and the Visual Studio 2022 Build Tools (C++ workload).
2. Follow [Build](../../README.md#build): clone, `cargo xtask agility`, fetch the FidelityFX DLLs, `cargo build --release`, then `scripts\package-release.ps1`.
3. In the playable folder, run `RedHex Launcher.cmd` (or `RedHex.ps1`), set the game folder, click **Warm Shaders**, then **Play**.

**Tuning.** The launcher picks settings from your GPU, VRAM and RAM. Extra switches go in the **Advanced switches** box; the useful ones are listed in [Advanced switches](../../README.md#advanced-switches).

**Safety.** The files are not code-signed. SmartScreen, antivirus tools and anti-cheat software may flag them, because the runtime loads and patches a game executable in memory. All code is public under GPL-3.0: read it, build it yourself and compare `SHA256SUMS.txt`. Do not run it alongside online games protected by kernel anti-cheat.

**Feedback.** Bug reports with the run log, `settings-<time>.txt`, GPU, driver, CPU and RAM are welcome; see [CONTRIBUTING.md](../../CONTRIBUTING.md). Benchmarks are welcome when they follow the protocol: native FPS (frame generation off) and displayed FPS (frame generation on) reported separately, with p95/p99 frame times and peak VRAM.

## Suggested tags

`AMD` `Radeon` `RDNA4` `RX9070XT` `emulation` `open-source` `Rust` `D3D12`

Use the banner at [brand/banner.svg](../brand/banner.svg); the [visual identity](../brand/README.md) has the logo and colors.
