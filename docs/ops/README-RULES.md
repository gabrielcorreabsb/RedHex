# Documentation rules

How RedHex keeps its documents.

## Where things go

| Content | Place |
|---|---|
| What the project is, build, run | [README.md](../../README.md) |
| A choice, its reason and its cost | [decisions.md](../decisions.md) |
| Pending work | [ROADMAP.md](../../ROADMAP.md) |
| Where ported code came from | [CREDITS.md](../../CREDITS.md) |
| Index of every document | [docs/README.md](../README.md) |

Add each new document to the index. Prefer a link over a second copy of the same text.

## Language

- Public documents are in English.
- The roadmap and the working notes for the hardware target are in Portuguese. The index states the language of each current document.

## Keeping them true

- Change the document in the same commit that changes the behavior it describes.
- State a performance gain only with a run that follows the benchmark protocol, and say which machine it ran on.
- Report native FPS (frame generation off) apart from displayed FPS (frame generation on).
- Compare with other projects only on what they say about themselves, with the date it was checked.
- The inherited archive is left unchanged.

## Policy checks

- A name with the `REDHEX_` prefix must be a switch that the Rust code reads. Use `REDHEX_...` as the placeholder.
- No game content, game or publisher trademarks, personal paths or SDK headers in new text. See the [asset policy](../asset-policy.md).
- SVG files go only in `docs/brand/`.
- Run `cargo test --offline --locked -p xtask` and `cargo xtask policy` before committing.
