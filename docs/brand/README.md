# RedHex brand assets

These vector files exist to make the repository and launcher recognizable at a glance.

- **Name:** `RedHex` (`REDHEX` in uppercase headings and caps marks).
- **Mark ([mark.svg](mark.svg)):** **Hex Core** — an isometric 3D faceted hexagon (GPU die / compute block) with a top white facet, crimson left/right shaded facets, and a glowing crimson inner hex core. Mirrors the launcher icon (`RedHex.ico`) and WPF `RedHexMarkImage` resource.
- **Banner ([banner.svg](banner.svg)):** The **Hex Core** mark paired with the `REDHEX` wordmark and timeline ticks.
- **Colors:**

| Token | Hex | Role |
|---|---|---|
| Night Graphite | `#120F12` | Banner surface & dark badge |
| Probe White | `#F7F3F4` | Top isometric facet & wordmark contrast |
| Core Glow | `#FF6B84` → `#E8233F` | Inner hex core & primary accent |
| Crimson Facets | `#FF3B5C` / `#9E132B` | Isometric left & right shaded facets |
| Obsidian Socket | `#141016` | Inner recessed core socket |
| Warm Slate | `#A9A1A7` | Secondary text |

Keep all brand files as pure vector SVG (`mark.svg` using `<rect>` and `<polygon>` geometry for crisp `.ico` rasterization), with no embedded raster `<image>`, `<script>`, or `data:` URIs.
