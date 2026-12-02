#Requires -Version 5.1
<#
Generates independent XOR address vectors from AMD addrlib (Mesa, MIT).

Writes a small C++ driver to a TEMP dir, compiles it against the Mesa
addrlib sources with the installed VS C++ toolchain, runs it for both
consoles (Series S: 8 pipes / 4 packers, Series X: 32 pipes / 8 packers)
and prints one RESULT line per case plus geometry. The .cpp file only
ever exists under TEMP so the repo never carries a compiled language
other than the allowed script types.

The first case is the ocean digest already pinned in the formats tests;
the driver aborts when it does not reproduce it, which validates the
whole addrlib recipe (create params, coord mapping, tail handling).
#>
param(
    [string]$MesaDir = "",
    [string]$TempDir = (Join-Path ([IO.Path]::GetTempPath()) "xor-vectors")
)

$ErrorActionPreference = "Stop"

$worktree = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
if ([string]::IsNullOrWhiteSpace($MesaDir)) {
    # This checkout's .refs first; else the main checkout's, found through
    # git (a worktree shares its common directory), whatever its folder name.
    $MesaDir = Join-Path $worktree ".refs\mesa"
    if (-not (Test-Path $MesaDir)) {
        $common = (& git -C $worktree rev-parse --path-format=absolute --git-common-dir 2>$null)
        if ($common) {
            $MesaDir = Join-Path (Split-Path $common -Parent) ".refs\mesa"
        }
    }
}
$addrlib = Join-Path $MesaDir "src\amd\addrlib"
if (-not (Test-Path (Join-Path $addrlib "inc\addrinterface.h"))) {
    throw "addrlib not found under $addrlib. Clone Mesa (sparse, addrlib only) next to the main checkout."
}

# --- C++ toolchain (VsDevCmd supplies INCLUDE/LIB for cl.exe) ---
$cl = Get-Command "cl.exe" -ErrorAction SilentlyContinue
if ($null -eq $cl) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
    if (-not (Test-Path $vswhere)) { throw "vswhere not found; install VS C++ tools first." }
    $vs = & $vswhere -latest -products * -property installationPath 2>$null | Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($vs)) { throw "No VS with C++ tools found." }
    $devcmd = Join-Path $vs "Common7\Tools\VsDevCmd.bat"
    foreach ($line in (cmd /c "`"$devcmd`" -arch=x64 >nul && set")) {
        $i = $line.IndexOf("=")
        if ($i -gt 0) { Set-Item -Path ("env:" + $line.Substring(0, $i)) -Value $line.Substring($i + 1) }
    }
    $cl = Get-Command "cl.exe" -ErrorAction SilentlyContinue
    if ($null -eq $cl) { throw "cl.exe still not on PATH after VsDevCmd." }
}

New-Item -ItemType Directory -Force -Path $TempDir | Out-Null
$genCpp = Join-Path $TempDir "gen.cpp"
$genExe = Join-Path $TempDir "gen.exe"

$cpp = @'
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <vector>
#include "addrinterface.h"

static void* ADDR_API XorAlloc(const ADDR_ALLOCSYSMEM_INPUT* p) {
    return malloc(p->sizeInBytes);
}
static ADDR_E_RETURNCODE ADDR_API XorFree(const ADDR_FREESYSMEM_INPUT* p) {
    free(p->pVirtAddr);
    return ADDR_OK;
}

static void elem_value(uint32_t mip, uint32_t x, uint32_t y, uint32_t z, uint8_t v[16]) {
    uint64_t i = ((uint64_t)mip << 48) | ((uint64_t)z << 32) | ((uint64_t)y << 16) | (uint64_t)x;
    uint64_t lo = i * (uint64_t)0x9e3779b97f4a7c15ull;
    uint64_t hi = (~i) * (uint64_t)0xc2b2ae3d27d4eb4full;
    memcpy(v, &lo, 8);
    memcpy(v + 8, &hi, 8);
}

struct Case {
    const char* name;
    int dim; // 2 or 3
    uint32_t w, h, d; // d = array slices (2D) or depth (3D)
    uint32_t mips, eb, sw;
    int plain; // 1 = element holds its plain linear index (ocean legacy)
};

static const Case kCases[] = {
    {"ocean",     2, 256, 256,  1,  1,  4, 27, 1},
    {"z1npot8m",  2, 129,  65,  1,  8,  1, 24, 0},
    {"r16sqr4m",  2,  96,  96,  1,  4, 16, 27, 0},
    {"s8arr3",    2,  40, 120,  3,  5,  8, 25, 0},
    {"d2npot",    2, 150, 100,  1,  4,  2, 26, 0},
    {"s4small",   2,  33,  17,  1,  4,  4, 21, 0},
    {"d1arr2",    2,  70,  50,  2,  5,  1, 22, 0},
    {"s8arr5",    2,  64,  64,  5,  3,  8, 21, 0},
    {"st16",      2,  70,  50,  1,  3, 16, 17, 0},
    {"dt8",       2,  96,  96,  1,  4,  8, 18, 0},
    {"st4thick",  3,  32,  32, 40,  6,  4, 17, 0},
    {"sx8thick",  3,  48,  24, 24,  5,  8, 25, 0},
    {"dx4thick",  3,  32,  32, 24,  4,  4, 26, 0},
    {"s4k2thick", 3,  24,  20, 20,  4,  2, 21, 0},
    {"s4k1thick", 3,  16,  16, 12,  3,  1, 21, 0},
    {"z4thin",    3, 100,  80,  6,  5,  4, 24, 0},
    {"r1thin",    3, 100,  60,  4,  4,  1, 27, 0},
};

struct Console {
    const char* tag;
    uint32_t gbAddrConfig;
    uint64_t oceanDigest;
};

static const Console kConsoles[] = {
    {"S", 0x0203u, 0xc0e94c4e1b16af25ull},
    {"X", 0x0305u, 0x49527ce701b6e325ull},
};

static int run_case(ADDR_HANDLE lib, const Console& c, const Case& k) {
    ADDR2_COMPUTE_SURFACE_INFO_INPUT in = {};
    in.size = sizeof(in);
    in.flags.texture = 1;
    in.swizzleMode = (AddrSwizzleMode)k.sw;
    in.resourceType = (k.dim == 3) ? ADDR_RSRC_TEX_3D : ADDR_RSRC_TEX_2D;
    in.format = ADDR_FMT_INVALID;
    in.bpp = k.eb * 8;
    in.width = k.w;
    in.height = k.h;
    in.numSlices = k.d;
    in.numMipLevels = k.mips;
    in.numSamples = 1;
    in.numFrags = 0;

    ADDR2_MIP_INFO mipInfo[16] = {};
    ADDR2_COMPUTE_SURFACE_INFO_OUTPUT out = {};
    out.size = sizeof(out);
    out.pMipInfo = mipInfo;
    if (Addr2ComputeSurfaceInfo(lib, &in, &out) != ADDR_OK) {
        fprintf(stderr, "SurfaceInfo failed %s %s\n", c.tag, k.name);
        return 1;
    }

    std::vector<uint8_t> buf((size_t)out.surfSize, 0xbc);
    uint64_t spots[4] = {0, 0, 0, 0};
    int spot = 0;

    for (uint32_t mip = 0; mip < k.mips; ++mip) {
        uint32_t wm = k.w >> mip; if (wm == 0) wm = 1;
        uint32_t hm = k.h >> mip; if (hm == 0) hm = 1;
        uint32_t slices = (k.dim == 3) ? 1 : k.d;
        uint32_t dm = (k.dim == 3) ? k.d >> mip : 1; if (dm == 0) dm = 1;
        for (uint32_t s = 0; s < slices; ++s) {
            for (uint32_t z = 0; z < dm; ++z) {
                for (uint32_t y = 0; y < hm; ++y) {
                    for (uint32_t x = 0; x < wm; ++x) {
                        ADDR2_COMPUTE_SURFACE_ADDRFROMCOORD_INPUT ai = {};
                        ai.size = sizeof(ai);
                        ai.x = x;
                        ai.y = y;
                        ai.slice = (k.dim == 3) ? z : s;
                        ai.sample = 0;
                        ai.mipId = mip;
                        ai.swizzleMode = (AddrSwizzleMode)k.sw;
                        ai.flags.texture = 1;
                        ai.resourceType = (k.dim == 3) ? ADDR_RSRC_TEX_3D : ADDR_RSRC_TEX_2D;
                        ai.bpp = k.eb * 8;
                        ai.unalignedWidth = k.w;
                        ai.unalignedHeight = k.h;
                        ai.numSlices = k.d;
                        ai.numMipLevels = k.mips;
                        ai.numSamples = 1;
                        ai.pipeBankXor = 0;
                        ADDR2_COMPUTE_SURFACE_ADDRFROMCOORD_OUTPUT ao = {};
                        ao.size = sizeof(ao);
                        if (Addr2ComputeSurfaceAddrFromCoord(lib, &ai, &ao) != ADDR_OK) {
                            fprintf(stderr, "AddrFromCoord failed %s %s mip %u\n", c.tag, k.name, mip);
                            return 1;
                        }
                        if (ao.bitPosition != 0 || ao.addr + k.eb > out.surfSize) {
                            fprintf(stderr, "bad addr %s %s mip %u (%u,%u,%u) addr %llu\n",
                                c.tag, k.name, mip, x, y, z, (unsigned long long)ao.addr);
                            return 1;
                        }
                        uint8_t v[16];
                        if (k.plain) {
                            uint32_t idx = y * wm + x;
                            memcpy(v, &idx, 4);
                            memset(v + 4, 0, 12);
                        } else {
                            elem_value(mip, x, y, s + z, v);
                        }
                        memcpy(&buf[(size_t)ao.addr], v, k.eb);
                        if (mip == 0) {
                            uint32_t lz = (k.dim == 3) ? k.d - 1 : k.d - 1;
                            if ((x == 0 && y == 0 && (s + z) == 0) ||
                                (x == 1 && y == 0 && (s + z) == 0) ||
                                (x == 0 && y == 1 && (s + z) == 0) ||
                                (x == wm - 1 && y == hm - 1 && (s + z) == lz)) {
                                if (spot < 4) spots[spot++] = ao.addr;
                            }
                        }
                    }
                }
            }
        }
    }

    uint64_t h = (uint64_t)0xcbf29ce484222325ull;
    for (size_t i = 0; i < buf.size(); ++i) {
        h ^= buf[i];
        h *= (uint64_t)0x100000001b3ull;
    }
    printf("RESULT %s %s size=%llu align=%u block=%ux%ux%u tail=%u digest=%016llx spots=%llx,%llx,%llx,%llx\n",
        k.name, c.tag, (unsigned long long)out.surfSize, out.baseAlign,
        out.blockWidth, out.blockHeight, out.blockSlices, out.firstMipIdInTail,
        (unsigned long long)h,
        (unsigned long long)spots[0], (unsigned long long)spots[1],
        (unsigned long long)spots[2], (unsigned long long)spots[3]);

    if (strcmp(k.name, "ocean") == 0 && h != c.oceanDigest) {
        fprintf(stderr, "OCEAN MISMATCH %s: got %016llx want %016llx\n",
            c.tag, (unsigned long long)h, (unsigned long long)c.oceanDigest);
        return 2;
    }
    return 0;
}

int main() {
    for (size_t ci = 0; ci < sizeof(kConsoles) / sizeof(kConsoles[0]); ++ci) {
        const Console& c = kConsoles[ci];
        ADDR_CREATE_INPUT create = {};
        create.size = sizeof(create);
        create.chipEngine = 0x0Du;   // ArcticIsland (gfx10 path)
        create.chipFamily = 0x8Fu;   // Navi
        create.chipRevision = 0x28u; // Navi21 floor, RB+, htile fix on
        create.callbacks.allocSysMem = XorAlloc;
        create.callbacks.freeSysMem = XorFree;
        create.createFlags.fillSizeFields = 1;
        create.regValue.gbAddrConfig = c.gbAddrConfig;
        ADDR_CREATE_OUTPUT created = {};
        created.size = sizeof(created);
        if (AddrCreate(&create, &created) != ADDR_OK) {
            fprintf(stderr, "AddrCreate failed %s\n", c.tag);
            return 1;
        }
        for (size_t ki = 0; ki < sizeof(kCases) / sizeof(kCases[0]); ++ki) {
            int rc = run_case(created.hLib, c, kCases[ki]);
            if (rc != 0) {
                AddrDestroy(created.hLib);
                return rc;
            }
        }
        AddrDestroy(created.hLib);
    }
    return 0;
}
'@
Set-Content -Path $genCpp -Value $cpp -Encoding Ascii

$src = Join-Path $addrlib "src"
$inc = Join-Path $addrlib "inc"
$tus = @(
    "addrinterface.cpp",
    "core\addrelemlib.cpp", "core\addrlib.cpp", "core\addrlib1.cpp",
    "core\addrlib2.cpp", "core\addrlib3.cpp", "core\addrobject.cpp",
    "core\addrswizzler.cpp", "core\coord.cpp",
    "gfx10\gfx10addrlib.cpp", "gfx11\gfx11addrlib.cpp", "gfx12\gfx12addrlib.cpp",
    "gfx9\gfx9addrlib.cpp",
    "r800\ciaddrlib.cpp", "r800\egbaddrlib.cpp", "r800\siaddrlib.cpp"
) | ForEach-Object { Join-Path $src $_ }

$includes = @($inc, $src,
    (Join-Path $src "core"), (Join-Path $src "gfx10"), (Join-Path $src "gfx11"),
    (Join-Path $src "gfx12"), (Join-Path $src "gfx9"), (Join-Path $src "r800"),
    (Join-Path $src "chip\gfx10"), (Join-Path $src "chip\gfx11"),
    (Join-Path $src "chip\gfx12"), (Join-Path $src "chip\gfx9"),
    (Join-Path $src "chip\r800")
) | ForEach-Object { '/I"' + $_ + '"' }

& cl.exe /nologo /EHsc /std:c++17 /O2 /DDEBUG=0 /DLITTLEENDIAN_CPU $includes $genCpp $tus "/link" "/out:$genExe" | ForEach-Object { Write-Host $_ }
if ($LASTEXITCODE -ne 0) { throw "compile failed." }
if (-not (Test-Path $genExe)) { throw "link produced no binary." }

& $genExe
if ($LASTEXITCODE -ne 0) { throw "vector run failed (ocean self-check mismatch or addrlib error)." }
