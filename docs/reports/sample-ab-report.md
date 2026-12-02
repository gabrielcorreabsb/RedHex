# A/B measurement: launcher smoke

- **Date:** 2026-12-01
- **Runtime:** SHA-256 `0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef`, version `redhex (example build)`
- **Launcher:** 1.0.0
- **Bench:** AMD Radeon RX 9070 XT (16 GB VRAM, driver 32.0.21001.7005), Sample CPU 8C/16T (16T), 32 GB RAM, pagefile 32768 MB, 24.5 GB left to commit
- **Protocol:** alternating A B A B... 3 runs per configuration, first 60 s of each run dropped.
- **Pre-flight:** warm shader cache, no heavy process running, runtime files match the manifest

Native FPS (frame generation off) is reported apart from displayed FPS (frame generation on). A difference no bigger than the run-to-run spread is noise.

## Verdict

B higher by 1.3% (outside the run-to-run spread)

## Native FPS (frame generation off)

| Metric | Balanced (A) | Safe Mode (B) |
|---|---|---|
| Native FPS | 31.2 ± 0.3 | 31.6 ± 0.3 |
| p95 ms | 40.1 ± 0.3 | 39.2 ± 0.4 |
| p99 ms | 52.6 ± 0.5 | 50.8 ± 0.4 |
| 1% low FPS | 19.2 | 19.2 |
| frames >50 ms | 28 | 28 |
| VRAM peak MB | 11380.0 | 11380.0 |
| commit peak MB | 21400.0 | 21400.0 |

Verdict (native FPS): B higher by 1.3% (outside the run-to-run spread)

## Runs

| Configuration | Frame generation | Runs | Profile |
|---|---|---|---|
| Balanced (A) | off | 3 | balanced |
| Safe Mode (B) | off | 3 | safe |

Raw captures (PresentMon CSV, run log, frame-time CSV) and run cards stay in the run folder on this machine and are not part of this report.

