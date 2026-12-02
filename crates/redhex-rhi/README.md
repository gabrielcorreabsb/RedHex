# redhex-rhi

**Origin:** this crate (layer 1) and `crates/redhex-gpu/src/descriptor/notify.rs` are ported from
commits `b48a0065` and `f4ed8026` by John Antani (GPL-3.0-or-later, derived from
[foxhound](https://github.com/readmet3xt-lab/foxhound)), and adapted to this base.
See [CREDITS.md](../../CREDITS.md).

The title-specific half of the renderer-backend replacement: the sites (RVAs and the
bytes expected there), the trampolines, and the descriptor layer. Nothing generic lives here; the machinery the layer
itself needs stays in `redhex-gpu`.

- `install_hooks(base, size) -> bool` (lib.rs) is called by `apps/redhex/src/run.rs` after the image is mapped and
  before any title code runs. It returns whether the hooks are in place.
- One switch: `REDHEX_LAYER_DESCRIPTORS` (`1` on, `check` on with the write watch compared, absent or `0` off). When
  it is off nothing is written to the image. `requested()` reports it before the install, for the port's own switch.
- Modules: `tramp` (displaced-instruction trampolines), `descriptor_flush` (the title's descriptor flush),
  `layer_descriptors` (layer 1: the free lists, the creation wrappers and the wrapped writers).

What `redhex-gpu` exposes to this crate:

- `descriptor::notify` (`active`, `checking`, `set_mode`, `written`, `written_at`, `device_wrote`, `line`): layer 1's
  notification map, and `descriptor::split_main_heap`: the heap split.

The dependency runs one way: `redhex-rhi` -> `redhex-gpu`.
