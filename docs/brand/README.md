# RedHex: visual identity

## Name

**RedHex.** "Red" names the target: AMD Radeon. "Hex" reflects low-level hexadecimal engineering and shader/runtime instrumentation.

Write it as `RedHex` (`redhex` for the CLI binary, crates, and local config folder). Do not use game titles or publisher trademarks in the name, logo, or artwork.

## Mark

Seven bars of equal size, evenly spaced, framing the measured center frame.

| Element | Meaning |
|---|---|
| Equal size and spacing | Consistent frame times |
| Six crimson bars | Six parallel frame-pacing cadence marks |
| The single white bar | The frame under measurement: a change is judged on data |

| File | Use |
|---|---|
| [banner.svg](banner.svg) | README header |
| [mark.svg](mark.svg) | Avatar, launcher sidebar/window mark, and MSBuild-generated Windows `.ico` |

## Colors

| Name | Hex | Use |
|---|---|---|
| Night | `#120F12` | Background |
| Red | `#E8233F` | Primary, and `RED` in the wordmark |
| Probe | `#F7F3F4` | The highlighted bar and `HEX` in the wordmark |
| Slate | `#A9A1A7` | Secondary text |

Both files carry their own background, so they read the same in light and dark themes. Red points to Radeon, but the identity uses its own shade, mark and lettering. It does not copy AMD, Radeon, Microsoft or game logos.

## Rules

- Keep clear space of at least one bar width around the mark.
- Do not stretch, rotate or recolor single bars.
- SVG files are hand-written shapes only: no embedded images, scripts or traced artwork. `cargo xtask policy` accepts SVG only in this folder.
