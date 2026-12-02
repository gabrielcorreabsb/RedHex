# XOR reference vectors

Generates independent address vectors for the GFX10.3 XOR swizzle modes
from the real AMD addrlib (Mesa, MIT), for both consoles.

## Prereqs

- VS C++ tools installed (`cl.exe`, found via `vswhere` + `VsDevCmd`).
- Mesa sources next to the main checkout at `RedHex/.refs/mesa`
  (sparse clone, addrlib only). Pass `-MesaDir` to override.

## Usage

```powershell
powershell -ExecutionPolicy Bypass -File scripts\xor-vectors\gen.ps1
```

Compiles all 16 addrlib translation units plus a small driver emitted to
`TEMP` (never committed), then prints one `RESULT` line per case:

```text
RESULT <case> <S|X> size=<n> align=<n> block=<w>x<h>x<d> tail=<n>
    digest=<hex> spots=<a>,<b>,<c>,<d>
```

- `S` = 8 pipes / 4 packers, `X` = 32 pipes / 8 packers.
- `digest` = FNV-1a over the tiled image (buffer prefilled with
  `0xBC`); each element stores a mixed function of `(mip, x, y, z)`,
  the same one the formats tests use.
- `spots` = byte offsets of `(0,0,0)`, `(1,0,0)`, `(0,1,0)` and the far
  corner of mip 0.
- `size` / `align` / `block` / `tail` cross-check the layout geometry
  (total bytes, base alignment, block dims, first mip in the tail).

The first case (`ocean`, 256x256 R32 `SW_64KB_R_X`) reproduces the two
digests already pinned in the formats tests; the driver aborts when it
does not, so a bad recipe can never silently produce vectors. The
remaining 16 cases cover 64 KiB `Z_X`/`S_X`/`D_X`/`R_X` and 4 KiB
`S_X`/`D_X` modes, 1/2/4/8/16-byte elements, non-power-of-two 2D with
tails, arrays, thick 3D with depths past one block, and thin 3D.

`SW_4KB_R_X` has no address pattern in addrlib and stays not
addressable; it is covered by a negative test instead of a vector.
Thick `D_T` (3D) is rejected by addrlib the same way the crate rejects
it, so the thick display family is covered through `D_X` 3D.
`D_X` 3D with 8/16-byte elements has no addrlib equation (`InitEquationTable`
marks it "ill": pattern item count > 3), so `AddrFromCoord` refuses it;
the `D_X` 3D vector therefore uses 4-byte elements and 8/16-byte thick
display stays out of the verified set until another reference exists.
