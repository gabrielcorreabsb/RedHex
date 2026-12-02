# Decisions

Why RedHex is built the way it is. Each entry gives the choice, the reason and what it costs. Change an entry in the same commit that changes the behavior.

## 1. Own identity, same lineage

- **Decision:** the project has its own name, look and priorities. It stays a fork and keeps syncing with [eikkapine/jaxe](https://github.com/eikkapine/jaxe).
- **Reason:** most of the code comes from upstream, and upstream is actively developed. A clear name says what is different without cutting off its fixes.
- **Cost:** every sync can conflict in the files both sides change.
- **Revisit when:** this line publishes its own releases, holds measured gains that upstream will not take, or syncing keeps conflicting.

## 2. AMD only, one reference machine

- **Decision:** tune for AMD Radeon, with Windows x64, an RX 9070 XT 16 GB (Resizable BAR), a Ryzen 7 9800X3D and 32 GB of RAM as the reference.
- **Reason:** it is the hardware available for measurement. Other forks already focus on NVIDIA or on smaller machines.
- **Cost:** a gain here can be neutral or a loss on 8 GB cards, 16 GB of RAM or 6-core CPUs. NVIDIA and Intel are not supported.

## 3. Ray tracing off is the primary case

- **Decision:** optimize the Series X and Series S profiles with ray tracing off.
- **Reason:** software ray tracing costs performance, and mixing both cases would blur every measurement.
- **Cost:** the ray-traced path gets less attention.

## 4. Risky changes start behind a switch

- **Decision:** new behavior that touches synchronization, memory or GPU submission ships as an opt-in environment switch until it is verified.
- **Reason:** the same build can then run an A/B comparison, and a user can turn a problem off without rebuilding.
- **Cost:** more code paths to keep working.
- **Exceptions today:** the small-copy path (`REDHEX_SMALL_COPY`) is on by default, and the launcher sets `REDHEX_PIPELINE_WAIT_MS=16`.

## 5. Title-specific hooks live in their own crate

- **Decision:** renderer hooks are in `crates/redhex-rhi`, which depends on `redhex-gpu`, never the reverse.
- **Reason:** the platform layer stays close to upstream, which keeps syncs clean.
- **Cost:** `redhex-gpu` has to expose a small interface for the crate.

## 6. Other forks are ported by hand

- **Decision:** other forks are read-only references. Their changes are re-implemented or selectively cherry-picked and credited. They are never merged.
- **Reason:** the reference forks share no Git merge base with upstream. Reading each change also shows what conflicts with this line.
- **Cost:** porting is slower, and fixes arrive later.

## 7. Shader changes go in one batch

- **Decision:** keep `TRANSLATOR_VERSION = 6` and group changes that would invalidate the cache into a single planned version bump.
- **Reason:** each bump makes users rebuild the shader cache.
- **Cost:** some shader improvements wait.

## 8. Native and generated frames are reported apart

- **Decision:** native FPS (frame generation off) and displayed FPS (frame generation on) are always separate, with p95 and p99 frame times, peak VRAM and peak Windows commit.
- **Reason:** frame generation raises displayed frames without raising native ones, and an average hides stutter.
- **Cost:** each claim needs controlled runs on a warm cache.

## 9. Some changes are deliberately left out

| Not ported | Reason |
|---|---|
| A global wait for all pipelines | Conflicts with the 16 ms pipeline wait |
| A 512 MB low-memory reserve | Upstream already handles it another way |
| The `redhex-rhi` texture state tracker (layer 2) | Tied to an unresolved white-flash visual regression |
| NVIDIA-specific paths | Outside the hardware target |

The full list, with commit references, is in the [roadmap](../ROADMAP.md).

## 10. No game content

- **Decision:** the repository holds only text files written for the project, with the one documented exception in the [asset policy](asset-policy.md).
- **Reason:** legal safety, and a history anyone can audit.
- **Cost:** tests that need real files run only on the owner's machine and skip elsewhere.
