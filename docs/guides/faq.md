# FAQ

Short answers for people who find RedHex for the first time. The [README](../../README.md) has the details.

## Is there a download?

Not yet. RedHex publishes source only. [Build](../../README.md#build) takes a few commands; or use the [upstream releases](https://github.com/eikkapine/jaxe/releases).

## Does it include the game?

No. You need your own copy. The repository contains no game content and never will ([asset policy](../asset-policy.md)).

## Which hardware works?

AMD Radeon RX 6000 (RDNA2) or newer on Windows 10/11 x64, 16 GB RAM minimum. Development uses an RX 9070 XT 16 GB with 32 GB RAM and ray tracing off. NVIDIA and Intel are not supported.

## How do I start it?

From the playable folder: `RedHex Launcher.cmd`, or `powershell -ExecutionPolicy Bypass -File .\RedHex.ps1`. Set the game folder, click **Warm Shaders** once, then **Play**. See [Run](../../README.md#run).

## My antivirus or anti-cheat flags it. Is it a virus?

The files are not code-signed, and the runtime loads and patches a game executable in memory, which is what heuristics look for. That is why it gets flagged. You do not have to trust a binary: all the code is public under GPL-3.0. Read it, build it yourself, and compare the hashes in `SHA256SUMS.txt` that the packaging script writes. Do not run it next to online games protected by kernel anti-cheat.

## Why does PowerShell need `-ExecutionPolicy Bypass`?

The launcher is a plain `.ps1` script and is unsigned, so the default Windows policy blocks it. `Bypass` applies only to that one run. The script is short enough to read: `release/RedHex.ps1`.

## The first minutes stutter.

Shaders are compiled on first use. Click **Warm Shaders** once; later runs reuse the cache. If the cache breaks, **Fix Shaders** moves it aside.

## Where are the advanced options?

In the launcher's **Advanced switches** box as `KEY=value;KEY=value`. The useful ones are listed in [Advanced switches](../../README.md#advanced-switches).

## Is it faster than upstream?

No claim is made. A change counts as a gain only after an A/B run on a warm cache that follows the [benchmark protocol](../../README.md#benchmarks).

## How do I report a bug?

Attach `logs\run-<time>.log` and `settings-<time>.txt`, with your GPU, driver, CPU and RAM. See [CONTRIBUTING.md](../../CONTRIBUTING.md). If it also happens with an upstream release, report it upstream too.
