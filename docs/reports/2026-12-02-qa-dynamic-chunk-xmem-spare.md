# QA: dynamic-chunk and xmem-spare on RX 9070 XT

- **Date:** 2026-12-02
- **Source:** `dev` @ `eba152b6` (release package 2026.12.2), which carries dynamic-chunk (`f02ce8f4`) and xmem-spare (`6cfc86cf`)
- **Runtime binaries (SHA-256):**
  - release `redhex.exe`: `eebdcb6847177b864fd59dfe1422d696ee33acf2634d455ee78f2ad1632500d3`
  - diagnostics `redhex.exe` (`--profile diag --features diagnostics`): `848b4c4c9ffc7a83198ced47c666bf3a9ea6b91fc2be5669a8da2d1e69d6ae1a`
- **Bench:** AMD Radeon RX 9070 XT 16 GB (ReBAR), Ryzen 7 9800X3D, 32 GB RAM, Windows 11 x64
- **Driver:** Adrenalin 26.11.2 (32.0.32029.2010)
- **Configuration:** Series S, 2560×1440 output, frame generation off, uncapped frame rate, balanced profile, warm shader cache, camera turning at a constant speed (scripted relative mouse input), first 60 s of each run dropped.

> **Protocol warning:** every configuration below has **one run (n=1)**. The [measurement protocol](../measurement.md) asks for 3 alternated runs per configuration and reports a difference only when it is larger than the run-to-run spread. With n=1 there is no spread, so no FPS difference in this report counts as a gain or a loss.

## D1: dynamic-chunk (`REDHEX_DYNAMIC_CHUNK`)

### Release A/B (native FPS, frame generation off)

| Metric | `0` (off, A) | `256` (B) |
|---|---|---|
| Native FPS | 46.2 | 45.3 |
| p95 ms | 33.2 | 34.7 |
| p99 ms | 41.8 | 45.5 |
| 1% low FPS | 24.0 | 22.0 |
| frames >50 ms | 49 | 53 |
| GPU busy | ~82–85% | ~82–85% |
| VRAM peak GB | 12.1 | 12.2 |
| commit peak GB | 41.1 | 41.5 |
| ERROR lines | 0 | 0 |

Displayed FPS (frame generation on): not measured.

Verdict: **noise** (B −2%, n=1, no spread).

### Diagnostics A/B (where the recording threads wait)

Read from the diagnostics build's `recording per frame … dynamic slots` line, about 4 minutes per run. The diagnostics build is slower than release: read it for shares, not for absolute FPS.

| Metric | `0` (off) | `256` | `2048` (safety check, ~1.6 min) |
|---|---|---|---|
| Tables asked per frame | 637 | 620 | 400–990 |
| Tables refused | 0 | 0 | 0 |
| ms per frame searching for dynamic slots | 0.16 (max 0.30) | 0.12 (max 0.20) | 0.0–0.1 |
| Recording, all threads, ms per frame | 112 | 109 | 136 |
| ERROR lines | 0 | 0 | 0 |

The reference measurement of the port (RTX 3080) saw 21 ms per frame of waiting with the switch off. On this machine the wait is already ~0.16 ms, so there is nothing for the switch to win.

**Result:** safe (no refused tables at 256 or 2048), no gain on RX 9070 XT. The switch stays off by default.

## xmem-spare (`REDHEX_TITLE_SPARE_MB`)

| Test | Setting | Result | Verdict |
|---|---|---|---|
| X1 | default | 8 GiB spare reserved above 4 GiB, 0 ERROR lines, reached the open world | PASS |
| X2 | `REDHEX_TEST_REFUSE_MB=6236` | switch present in the process environment, spare reserved, but the refusal never fired: the title never asked for a 6,236 MiB reservation on this build and GPU; 0 ERROR lines, reached the open world | INCONCLUSIVE |

Next step for X2: log the size of the title's large reservations, then repeat with a size that actually occurs.

Raw captures (PresentMon CSV, run logs, frame-time CSV, run cards) stay on the machine that made them and are not part of this report.
