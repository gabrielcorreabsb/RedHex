# Contributing to RedHex

Pull requests are welcome. Branch from `dev` and open the pull request against `dev`; `main` only mirrors upstream.

## Ground rules (no exceptions)

- **No game content.** Never commit, attach or link game files, dumps, extracted
  assets, shader dumps or screenshots of copyrighted content. See
  [docs/asset-policy.md](docs/asset-policy.md). Issues or pull requests that do are closed.
- **No piracy talk.** Do not ask or explain where to get a title.
- Be civil.

## Reporting bugs

If the bug also happens with an [upstream release](https://github.com/eikkapine/jaxe/releases),
report it upstream. For a bug that only happens here, use the bug report form when
issues are enabled on this repository. Include:

- the commit you built and the build profile (`release` or `diag`);
- how you started the game, and any switches you set;
- the log of the run that failed, with personal paths removed;
- GPU and VRAM, driver, CPU, RAM and Windows version.

## Pull requests

- One logical change per pull request. New behavior that touches synchronization,
  memory or GPU submission goes behind an environment switch.
- For performance changes, say what you measured, before and after, with the same
  route, settings and warm shader cache: native FPS (frame generation off) apart
  from displayed FPS (frame generation on), p95 and p99 frame times, peak VRAM and
  peak Windows commit.
- `cargo build --release --locked -p redhex` must build without warnings.
- `cargo test --offline --locked -p xtask` and `cargo xtask policy` must pass.
- Do not run the full `cargo test -p redhex-gpu` suite on a PC you care about:
  its replay tests drive the real GPU and have crashed AMD drivers. Run targeted
  tests (`cargo test -p redhex-gpu --lib -- --test-threads=1 <name>`).
- For a change ported from another project, name the project, commit and author, and add it to [CREDITS.md](CREDITS.md).
- Update the [documentation](docs/README.md) in the same change.

By contributing you agree your code is licensed under GPL-3.0-or-later.
