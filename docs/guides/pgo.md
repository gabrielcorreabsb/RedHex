# Profile-guided optimization

An optional build of the binary that lets the compiler lay out code using a profile
of a real run instead of guesses. The instrumented build records which branches and
functions are actually hot, the records are merged into one profile, and the release
build is then recompiled against that profile.

It is not a default build: it helps after the hot code has stabilised, and its numbers
only mean something when the A/B below is run on the fixed scenario of
[Measuring a run](../measurement.md).

## When it pays, and what it costs

Worth doing when the game is already close to its budget and the remaining cost is in
branches and code layout rather than in logic: the compiler can then pack the hot
paths together, inline what the profile says is hot, and stop inlining what it says is
cold. Skip it while large subsystems are still being rewritten, because the profile
goes stale every time the hot code changes shape.

Cost, per attempt: one instrumented build (about as long as a release build), 5–10
minutes of real gameplay in the fixed scenario, a merge that takes seconds, and one
more build with the profile applied (a normal release rebuild). Re-collecting later
means paying all of that again, plus a new A/B.

## The three steps

All paths are relative to the repository root. Each stage compiles into its own target
directory, so the normal `target\release` build is not disturbed.

```powershell
# 1. Instrumented build: writes raw profiles into runs\pgo\raw, builds into target\pgo-instr
powershell -ExecutionPolicy Bypass -File scripts\build-pgo.ps1 -Stage instrument

# 2. Merge: llvm-profdata merge -> runs\pgo\merged.profdata
powershell -ExecutionPolicy Bypass -File scripts\build-pgo.ps1 -Stage merge

# 3. Optimized build: profile-use build into target\pgo-opt, copied to runs\pgo\redhex-pgo.exe
powershell -ExecutionPolicy Bypass -File scripts\build-pgo.ps1 -Stage optimize
```

What each stage does, in case you need to do it by hand:

- **instrument** compiles with the inherited rustc flags plus
  `-Cprofile-generate=runs\pgo\raw` (passed through `CARGO_ENCODED_RUSTFLAGS`, so a
  repository path with spaces works) and uses `target\pgo-instr` as the target
  directory. It warns when `runs\pgo\raw` still holds `.profraw` files of an
  earlier collection; `-Clean` deletes them first.
- **merge** runs `llvm-profdata merge` over `runs\pgo\raw\*.profraw` and writes
  `runs\pgo\merged.profdata`. `llvm-profdata` must come from the same LLVM version as
  the installed `rustc`, otherwise the merge or the next build rejects the profile.
- **optimize** compiles with the inherited rustc flags plus
  `-Cprofile-use=runs\pgo\merged.profdata` and `-Cllvm-args=-pgo-warn-mismatch`, uses
  `target\pgo-opt`, and copies the resulting `redhex.exe` to
  `runs\pgo\redhex-pgo.exe`. The `-pgo-warn-mismatch` warnings are the ones to read in
  the next section.

`-DryRun` prints the resolved commands of a stage without building or playing:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build-pgo.ps1 -Stage instrument -DryRun
```

## Collecting the profile

Collect on the same fixed scenario that the A/B uses, or the profile will optimise
for the wrong thing: the same save and the same short route, warm caches
(`redhex warm --used` first), same power plan and driver, nothing else on the GPU.
The 5–10 minutes should cover the mixes that matter — driving through the city, on
foot, a few interiors, and night lighting — rather than one long idle stretch.

Run the instrumented build (`target\pgo-instr`) and then **quit the game normally**.
The process writes its `.profraw` files when it exits cleanly; a crash, a Task Manager
kill or a power cut loses that entire run. Afterwards, confirm that
`runs\pgo\raw` now holds the expected number of files before merging.

## A/B against the release build

Compare `target\release\redhex.exe` (A) with `runs\pgo\redhex-pgo.exe` (B) on the
fixed scenario, following the protocol in [Measuring a run](../measurement.md):

- 3 runs per configuration, alternated (A, B, A, B, A, B), 3 minutes each, so that heat
  and background noise spread over both.
- Frame generation off for native FPS; one separate run with it on for displayed FPS.
- Only one process uses the GPU at a time (see `heavy.lock` in [AGENTS.md](../../AGENTS.md)).
- Parse each run with the same parser, only the label changes:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\measure-parse.ps1 -Label B1 `
    -PresentMon runs\B1-pm.csv -FrameTimes runs\B1-ft.csv -Log runs\B1.log -Out runs\summary\B1
```

Compare the means and the spread of the two configurations on: native FPS, p95/p99
frame time, frames over 50 ms, CPU busy / GPU busy (from PresentMon 2.x), peak VRAM and
peak Windows commit, with the build (commit hash) recorded. A gain smaller than the
spread between runs of the same configuration is noise; keep the PGO build only when it
clears that bar, and say which machine it ran on.

## Re-collecting, and where the binary goes

A profile ages. Once the hot code changes enough, the layout the compiler picked no
longer matches what runs, and the mismatch shows up as a rising number of
`-pgo-warn-mismatch` warnings during the optimize stage. Many of them, or a PGO build
that starts losing to the release build, means: collect a new profile and redo the
A/B — instrument (with `-Clean`), merge, optimize, measure again.

To ship a PGO build, back up the packaged `redhex.exe` and copy
`runs\pgo\redhex-pgo.exe` over it. Use the same DLLs, shaders and data as the release
package that binary was built with; do not mix it with files from another target
directory.

## What is not committed

`runs\` is a scratch directory and is already ignored (`.gitignore` has `/runs/`).
Raw and merged profiles (`*.profraw`, `*.profdata`) are build artifacts and are never
committed, like every other capture ([asset policy](../asset-policy.md)). Only the summary
tables the parser writes for a published comparison go into `docs/reports/`.
