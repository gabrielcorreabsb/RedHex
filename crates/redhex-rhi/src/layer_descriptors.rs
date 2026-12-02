//! Ported from cyberclanker/redhex-rhi (GPL) and adapted to this base; see CREDITS.md.
//!
//! Layer 1: the descriptor layer (`REDHEX_LAYER_DESCRIPTORS=0|1|check`; `docs/rhi-replacement-plan.md`,
//! "Layer 1: descriptors").
//!
//! Every function of the title that writes a descriptor record goes through our code, which tells the layer's heap
//! sync which records it wrote ([`redhex_gpu::descriptor::notify`]). The sites are installed together or not at all:
//! every site's bytes are checked first (and the movable start of each wrapped one planned), and when any fails nothing
//! is patched; a failure while patching puts the original bytes back.
//!
//! Replaced whole (the title's code does not run): the three free lists (pop and push, any thread, the title's own
//! encoding: head = index | tag << 32, the next index in the free slot's first dword, `0xFFFFFFFF` ends, a pop keeps
//! the tag, a push advances it), the descriptor flush, and the four creation wrappers that are a device call and a
//! flush (SRV, placed SRV, UAV, sampler). Wrapped (the title's function runs through its trampoline, then ours tells
//! what it wrote): the RTV and DSV creation, the placed buffer SRVs, the raw CBV records, the scratch SRV copy, the
//! four table copies and the two ring-table fills.
//!
//! A wrapped site is installed the same way the replaced ones are: a stub near the image holds its first instructions
//! (relocated, [`tramp`]) and the function's start jumps to our wrapper. There is no shadow comparison: the write watch
//! of `redhex-gpu` covers what the title writes, and the notifications replace it when the layer is on.

use super::tramp::{self, Jump, ShadowSite};
use super::{Mode, Site, check_bytes, descriptor_flush};
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering::*};
use redhex_gpu::descriptor::notify;

const DEVICE: usize = 0x875_9D00;
const INCREMENT: usize = 0x75E_7000;
const SAMPLER_DELTA: usize = 0x75E_7010;
/// (heap object, base pointer, head) of the main, RTV and DSV free lists.
const MAIN_LIST: [usize; 3] = [0x75E_74E0, 0x75E_74E8, 0x75E_74F0];
const RTV_LIST: [usize; 3] = [0x75E_7510, 0x75E_7518, 0x75E_7520];
const DSV_LIST: [usize; 3] = [0x75E_7528, 0x75E_7530, 0x75E_7538];

static BASE: AtomicUsize = AtomicUsize::new(0);
static INSTALLED: AtomicBool = AtomicBool::new(false);
/// Pops, empty pops, pushes, calls of wrapped functions.
static STATS: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];

pub(super) fn installed() -> bool {
    INSTALLED.load(Relaxed)
}

fn gp(off: usize) -> usize {
    BASE.load(Relaxed) + off
}
fn r8(a: usize) -> u8 {
    // SAFETY: a field of an object the title's own function reads or writes at this address.
    unsafe { (a as *const u8).read_unaligned() }
}
fn r16(a: usize) -> u16 {
    // SAFETY: as `r8`.
    unsafe { (a as *const u16).read_unaligned() }
}
fn r32(a: usize) -> u32 {
    // SAFETY: as `r8`.
    unsafe { (a as *const u32).read_unaligned() }
}
fn r64(a: usize) -> usize {
    // SAFETY: as `r8`.
    unsafe { (a as *const usize).read_unaligned() }
}

// ---- the free lists ----

const HI: u64 = 0xFFFF_FFFF_0000_0000;

/// A free list of the title: the addresses of its three globals (the heap object, whose stride is at `+0x30`; the
/// base pointer; the head qword).
#[derive(Clone, Copy)]
pub struct List {
    pub object: usize,
    pub base: usize,
    pub head: usize,
}

impl List {
    /// The slot a pop takes (its address), or 0 when none is free.
    ///
    /// # Safety
    /// The three globals are the title's list's (or a test's), the slots are mapped.
    pub unsafe fn pop(self) -> usize {
        // SAFETY: per the contract; the head is an 8-byte aligned global.
        unsafe {
            let object = (self.object as *const usize).read_volatile();
            let stride = ((object + 0x30) as *const u64).read() as usize;
            let base = (self.base as *const usize).read_volatile();
            let head = &*(self.head as *const AtomicU64);
            let mut cur = head.load(SeqCst);
            loop {
                let index = cur as u32;
                if index == u32::MAX {
                    return 0;
                }
                let at = base.wrapping_add((index as usize).wrapping_mul(stride));
                let next = (at as *const u32).read_volatile();
                // The tag is kept.
                let new = (cur & HI) | u64::from(next);
                match head.compare_exchange(cur, new, SeqCst, SeqCst) {
                    Ok(_) => return at,
                    Err(seen) => cur = seen,
                }
            }
        }
    }

    /// Gives the slot at `ptr` back.
    ///
    /// # Safety
    /// As [`List::pop`]; `ptr` is a slot of the list's heap.
    pub unsafe fn push(self, ptr: usize) {
        // SAFETY: per the contract.
        unsafe {
            let object = (self.object as *const usize).read_volatile();
            let stride = ((object + 0x30) as *const u64).read() as usize;
            let base = (self.base as *const usize).read_volatile();
            let index = (ptr.wrapping_sub(base) / stride) as u32;
            let head = &*(self.head as *const AtomicU64);
            let mut cur = head.load(SeqCst);
            loop {
                (ptr as *mut u32).write_volatile(cur as u32);
                // Only a push advances the tag.
                let new = ((cur & HI) | u64::from(index)).wrapping_add(1 << 32);
                match head.compare_exchange(cur, new, SeqCst, SeqCst) {
                    Ok(_) => return,
                    Err(seen) => cur = seen,
                }
            }
        }
    }
}

fn list(g: [usize; 3]) -> List {
    List {
        object: gp(g[0]),
        base: gp(g[1]),
        head: gp(g[2]),
    }
}

extern "win64" fn pop_main(out: *mut usize) {
    // SAFETY: the title's globals; `out` is the caller's.
    let p = unsafe { list(MAIN_LIST).pop() };
    STATS[if p == 0 { 1 } else { 0 }].fetch_add(1, Relaxed);
    // SAFETY: as above.
    unsafe { out.write(p) };
}
extern "win64" fn pop_rtv(out: *mut usize) {
    // SAFETY: as `pop_main`.
    unsafe { out.write(list(RTV_LIST).pop()) };
}
extern "win64" fn pop_dsv(out: *mut usize) {
    // SAFETY: as `pop_main`.
    unsafe { out.write(list(DSV_LIST).pop()) };
}
extern "win64" fn push_main(ptr: usize) {
    STATS[2].fetch_add(1, Relaxed);
    // SAFETY: as `pop_main`.
    unsafe { list(MAIN_LIST).push(ptr) };
    // The slot's first dword is no longer a view's: the sync makes the host slot null.
    notify::written_at(1, ptr, 4);
}
extern "win64" fn push_rtv(ptr: usize) {
    // SAFETY: as `pop_main`.
    unsafe { list(RTV_LIST).push(ptr) };
}
extern "win64" fn push_dsv(ptr: usize) {
    // SAFETY: as `pop_main`.
    unsafe { list(DSV_LIST).push(ptr) };
}

// ---- the flush and the creation wrappers ----

extern "win64" fn flush(ptr: usize, ty: u32) {
    descriptor_flush::descriptor_flush(ptr, ty);
    if ty == 0 {
        notify::written_at(2, ptr, 32);
    } else {
        notify::written_at(2, ptr.wrapping_add(r64(gp(SAMPLER_DELTA))), 16);
    }
}

/// The title's device, and its method at byte offset `slot`.
fn device_fn(slot: usize) -> (usize, usize) {
    let device = r64(gp(DEVICE));
    (device, r64(r64(device) + slot))
}

extern "win64" fn create_srv(resource: usize, desc: usize, handle: usize) {
    let (device, f) = device_fn(0x90);
    // SAFETY: the device's `CreateShaderResourceView`, called as the title's function called it.
    unsafe {
        std::mem::transmute::<usize, extern "win64" fn(usize, usize, usize, usize)>(f)(
            device, resource, desc, handle,
        )
    };
    flush(handle, 0);
}
extern "win64" fn create_placed_srv(resource: usize, view: usize, handle: usize) {
    let (device, f) = device_fn(0x230);
    // SAFETY: as `create_srv` (slot 0x230).
    unsafe {
        std::mem::transmute::<usize, extern "win64" fn(usize, usize, usize, usize)>(f)(
            device, resource, view, handle,
        )
    };
    flush(handle, 0);
}
extern "win64" fn create_uav(resource: usize, desc: usize, handle: usize) {
    let (device, f) = device_fn(0x98);
    // SAFETY: as `create_srv` (slot 0x98, no counter resource).
    unsafe {
        std::mem::transmute::<usize, extern "win64" fn(usize, usize, usize, usize, usize)>(f)(
            device, resource, 0, desc, handle,
        )
    };
    flush(handle, 0);
}
extern "win64" fn create_sampler(desc: usize, handle: usize) {
    let (device, f) = device_fn(0x1E8);
    // SAFETY: as `create_srv` (slot 0x1E8).
    unsafe {
        std::mem::transmute::<usize, extern "win64" fn(usize, usize, usize)>(f)(
            device, desc, handle,
        )
    };
    flush(handle, 1);
}

// ---- the wrapped functions ----

const W_TABLE_SRV: usize = 0;
const W_TABLE_UAV: usize = 1;
const W_TABLE_RAW: usize = 2;
const W_NULL_DESC: usize = 3;
const W_SCRATCH: usize = 4;
const W_PLACED_BUF: usize = 5;
const W_PLACED_BUF_C: usize = 6;
const W_CBV: usize = 7;
const W_CBV_C: usize = 8;
const W_RTV: usize = 9;
const W_DSV: usize = 10;
const W_FILL_G: usize = 11;
const W_FILL_C: usize = 12;
const W_INIT: usize = 13;
const WRAPS: usize = 14;
/// The title's original of each wrapped function (its trampoline).
static ORIG: [AtomicUsize; WRAPS] = [const { AtomicUsize::new(0) }; WRAPS];

macro_rules! orig {
    ($i:expr, $t:ty) => {{
        STATS[3].fetch_add(1, Relaxed);
        // SAFETY: the trampoline is the title's function with this signature.
        unsafe { std::mem::transmute::<usize, $t>(ORIG[$i].load(Relaxed)) }
    }};
}

/// Where a table copy writes: `table + index * increment` (32-bit product, as the title).
fn table_dest(packed: u32, table: usize) -> usize {
    let (index, _) = table_slot(packed);
    table.wrapping_add(index.wrapping_mul(r32(gp(INCREMENT))) as usize)
}

/// The table copies' address arithmetic: `(index, source dim for a null source)`, as the title computes it from the
/// packed dword.
fn table_slot(packed: u32) -> (u32, usize) {
    let index = (packed >> 16) & 0x3FF;
    let dim = if packed & 0x8000 != 0 {
        4
    } else {
        ((packed >> 12) & 3) as usize
    };
    (index, dim)
}

extern "win64" fn w_table_srv(ctx: usize, packed_ptr: usize, view: usize) {
    let dest = table_dest(r32(packed_ptr), r64(ctx + 0x10));
    orig!(W_TABLE_SRV, extern "win64" fn(usize, usize, usize))(ctx, packed_ptr, view);
    notify::written_at(4, dest, 32);
}
extern "win64" fn w_table_uav(ctx: usize, packed_ptr: usize, view: usize) {
    let dest = table_dest(r32(packed_ptr), r64(ctx + 0x10));
    orig!(W_TABLE_UAV, extern "win64" fn(usize, usize, usize))(ctx, packed_ptr, view);
    notify::written_at(4, dest, 32);
}
extern "win64" fn w_table_raw(heap: usize, packed: u32, view: usize) {
    let dest = table_dest(packed, heap);
    orig!(W_TABLE_RAW, extern "win64" fn(usize, u32, usize))(heap, packed, view);
    notify::written_at(4, dest, 32);
}
extern "win64" fn w_null_desc(obj: usize, edx: u32, r8d: u32) {
    // With `[obj + 8]` zero it copies a null descriptor to the view's handle; otherwise it is the texture chooser.
    let dest = (r32(obj + 8) == 0).then(|| r64(r64(obj + 0x28) + 0x18));
    orig!(W_NULL_DESC, extern "win64" fn(usize, u32, u32))(obj, edx, r8d);
    if let Some(dest) = dest {
        notify::written_at(5, dest, 32);
    }
}
extern "win64" fn w_scratch(owner: usize, packed_ptr: usize, ptr: usize) {
    orig!(W_SCRATCH, extern "win64" fn(usize, usize, usize))(owner, packed_ptr, ptr);
    // The destination in the owner's table: `[owner + 0x10] + (word [packed + 2] & 0x3FF) * increment`.
    let index = u32::from(r16(packed_ptr + 2) & 0x3FF);
    notify::written_at(
        6,
        r64(owner + 0x10).wrapping_add(index.wrapping_mul(r32(gp(INCREMENT))) as usize),
        32,
    );
}
type Buf = extern "win64" fn(usize, u32, usize, u64, u64, u8);
extern "win64" fn w_placed_buf(l: usize, slot: u32, ptr: usize, size: u64, stride: u64, fmt: u8) {
    orig!(W_PLACED_BUF, Buf)(l, slot, ptr, size, stride, fmt);
    placed_buf_written(l, slot);
}
extern "win64" fn w_placed_buf_c(l: usize, slot: u32, ptr: usize, size: u64, stride: u64, fmt: u8) {
    orig!(W_PLACED_BUF_C, Buf)(l, slot, ptr, size, stride, fmt);
    placed_buf_written(l, slot);
}
/// The slot record is `L + idx * 32 + 0x1FA20` (idx = (slot as word) >> 2); its handle is at `+0x18`.
fn placed_buf_written(l: usize, slot: u32) {
    let idx = usize::from((slot as u16) >> 2);
    let rec = l.wrapping_add(idx * 32).wrapping_add(0x1FA20);
    notify::written_at(7, r64(rec + 0x18), 32);
}
type Cbv = extern "win64" fn(usize, u32, u64, u32, u64);
extern "win64" fn w_cbv(l: usize, slot: u32, base_addr: u64, offset: u32, size: u64) {
    orig!(W_CBV, Cbv)(l, slot, base_addr, offset, size);
    cbv_written(l, slot, 0xB340);
}
extern "win64" fn w_cbv_c(l: usize, slot: u32, base_addr: u64, offset: u32, size: u64) {
    orig!(W_CBV_C, Cbv)(l, slot, base_addr, offset, size);
    cbv_written(l, slot, 0xAEC0);
}
/// The record is `L + idx * 64 - rec_off`; the CBV is written at the handle `[rec + 0x38]`.
fn cbv_written(l: usize, slot: u32, rec_off: usize) {
    let idx = u32::from((slot as u16) >> 2);
    let rec = l.wrapping_add((idx << 6) as usize).wrapping_sub(rec_off);
    notify::written_at(8, r64(rec + 0x38), 16);
}
extern "win64" fn w_rtv(obj: usize, desc: usize) {
    orig!(W_RTV, extern "win64" fn(usize, usize))(obj, desc);
    notify::written_at(9, r64(obj + 0x20), 128);
}
extern "win64" fn w_dsv(obj: usize, desc: usize) {
    orig!(W_DSV, extern "win64" fn(usize, usize))(obj, desc);
    notify::written_at(10, r64(obj + 0x20), 128);
}
/// The ring-table fill `(context, table description, ring block)`: the description's three counts (bytes `+0xB`,
/// `+0xD`, `+0xF`) of packed dwords from `+0x18`, each naming a record `((packed >> 16) & 0x3FF) * 32` into the block.
/// The title's init `0x2478440` (the free list build writes every free slot's first dword, the null and scratch views are
/// made): when it returns, the whole of regions A and B of the main heap (`[0x75DF188]`, `[0x75DF190]` bytes) is told
/// written once, so that the sync compares it with what it has seen.
/// The renderer's init returns success in `al`; its caller (`0x19F4F54`) breaks into a debugger on 0, so the
/// wrapper must hand the whole of `rax` back.
extern "win64" fn w_init() -> u64 {
    let ok = orig!(W_INIT, extern "win64" fn() -> u64)();
    let (start, ab_bytes) = (r64(gp(0x75D_F188)), r64(gp(0x75D_F190)));
    if start != 0 && ab_bytes != 0 && ab_bytes < (1 << 31) {
        notify::written_at(12, start, ab_bytes);
        // Past regions A and B the ring keeps the write watch.
        redhex_gpu::descriptor::split_main_heap(start as u64, ab_bytes as u64);
    }
    ok
}
fn fill_written(desc: usize, dest: usize) {
    let n = usize::from(r8(desc + 0xB)) + usize::from(r8(desc + 0xD)) + usize::from(r8(desc + 0xF));
    for i in 0..n {
        let packed = r32(desc + 0x18 + 4 * i);
        notify::written_at(
            11,
            dest.wrapping_add((((packed >> 16) & 0x3FF) as usize) * 32),
            32,
        );
    }
}
extern "win64" fn w_fill_g(ctx: usize, desc: usize, dest: usize) {
    orig!(W_FILL_G, extern "win64" fn(usize, usize, usize))(ctx, desc, dest);
    fill_written(desc, dest);
}
extern "win64" fn w_fill_c(ctx: usize, desc: usize, dest: usize) {
    orig!(W_FILL_C, extern "win64" fn(usize, usize, usize))(ctx, desc, dest);
    fill_written(desc, dest);
}

// ---- the sites ----

// The free lists' prologues and epilogues, moved from the retail build's bytes (`layer_bytes.rs`).
include!("layer_bytes.rs");

// The creation wrappers and the flush (the first batch), as the retail build has them: the site's name, its RVA and
// the bytes at the function's start (long enough for a 12-byte jump; these are replaced whole).
const SRV: Site = Site {
    name: "SRV_CREATE",
    rva: 0x0016_4EE0,
    expected: &[
        0x56, 0x48, 0x83, 0xEC, 0x20, 0x4C, 0x89, 0xC6, 0x49, 0x89, 0xD0, 0x48, 0x89, 0xCA, 0x48,
        0x8B, 0x0D, 0x0B, 0x4E, 0x5F, 0x08, 0x49, 0x89, 0xF1, 0x48, 0x8B, 0x01, 0xFF, 0x90, 0x90,
        0x00, 0x00, 0x00,
    ],
};
const PLACED_SRV: Site = Site {
    name: "PLACED_SRV_CREATE",
    rva: 0x4EC_C800,
    expected: &[
        0x56, 0x48, 0x83, 0xEC, 0x20, 0x4C, 0x89, 0xC6, 0x49, 0x89, 0xD0, 0x48, 0x89, 0xCA, 0x48,
        0x8B, 0x0D, 0xEB, 0xD4, 0x88, 0x03, 0x49, 0x89, 0xF1, 0x48, 0x8B, 0x01, 0xFF, 0x90, 0x30,
        0x02, 0x00, 0x00,
    ],
};
const UAV: Site = Site {
    name: "UAV_CREATE",
    rva: 0x164_75F0,
    expected: &[
        0x56, 0x48, 0x83, 0xEC, 0x30, 0x49, 0x89, 0xD1, 0x48, 0x89, 0xCA, 0x48, 0x8B, 0x0D, 0xFE,
        0x26, 0x11, 0x07, 0x4C, 0x89, 0xC6, 0x48, 0x8B, 0x01, 0x4C, 0x89, 0x44, 0x24, 0x20, 0x45,
        0x31, 0xC0, 0xFF, 0x90, 0x98, 0x00, 0x00, 0x00,
    ],
};
const SAMPLER: Site = Site {
    name: "SAMPLER_CREATE",
    rva: 0x12B_9800,
    expected: &[
        0x56, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x89, 0xD6, 0x48, 0x89, 0xCA, 0x48, 0x8B, 0x0D, 0xEE,
        0x04, 0x4A, 0x07, 0x49, 0x89, 0xF0, 0x48, 0x8B, 0x01, 0xFF, 0x90, 0xE8, 0x01, 0x00, 0x00,
    ],
};

fn named(name: &'static str, rva: usize, expected: &'static [u8]) -> Site {
    Site {
        name,
        rva,
        expected,
    }
}

/// A function replaced whole: its site and ours.
struct Replace {
    site: Site,
    target: usize,
}

fn replaces() -> Vec<Replace> {
    let r = |site: Site, target: usize| Replace { site, target };
    vec![
        r(
            named("LAYER_POP_MAIN", 0x55A_C240, POP_MAIN),
            pop_main as *const () as usize,
        ),
        r(
            named("LAYER_POP_RTV", 0x247_4350, POP_RTV),
            pop_rtv as *const () as usize,
        ),
        r(
            named("LAYER_POP_DSV", 0x247_43C0, POP_DSV),
            pop_dsv as *const () as usize,
        ),
        r(
            named("LAYER_PUSH_MAIN", 0x4FB_0580, PUSH_MAIN),
            push_main as *const () as usize,
        ),
        r(
            named("LAYER_PUSH_RTV", 0x47_C960, PUSH_RTV),
            push_rtv as *const () as usize,
        ),
        r(
            named("LAYER_PUSH_DSV", 0x56C_2F20, PUSH_DSV),
            push_dsv as *const () as usize,
        ),
        r(descriptor_flush::SITE, flush as *const () as usize),
        r(SRV, create_srv as *const () as usize),
        r(PLACED_SRV, create_placed_srv as *const () as usize),
        r(UAV, create_uav as *const () as usize),
        r(SAMPLER, create_sampler as *const () as usize),
    ]
}

/// A function wrapped: its site (with the instructions the jump displaces), our wrapper, and where its original goes.
struct Wrap {
    site: ShadowSite,
    wrapper: usize,
    slot: usize,
}

fn wrap_site(
    name: &'static str,
    rva: usize,
    expected: &'static [u8],
    insns: &'static [&'static [u8]],
    jump: Jump,
) -> ShadowSite {
    ShadowSite {
        site: Site {
            name,
            rva,
            expected,
        },
        insns,
        jump,
    }
}

fn wraps() -> Vec<Wrap> {
    let w = |site: ShadowSite, wrapper: usize, slot: usize| Wrap {
        site,
        wrapper,
        slot,
    };
    // `add rcx, <list offset>` then a relative jump into the worker: the first instruction moves (7 bytes).
    let fill = |name: &'static str,
                rva: usize,
                expected: &'static [u8],
                insns: &'static [&'static [u8]],
                wrapper: usize,
                slot: usize| {
        Wrap {
            site: wrap_site(name, rva, expected, insns, Jump::Near5),
            wrapper,
            slot,
        }
    };
    let init = Wrap {
        site: wrap_site(
            "LAYER_INIT",
            0x247_8440,
            &[
                0x41, 0x57, 0x41, 0x56, 0x41, 0x55, 0x41, 0x54, 0x56, 0x57, 0x55, 0x53, 0x48, 0x81,
                0xEC, 0x28,
            ],
            &[&[0x41, 0x57], &[0x41, 0x56], &[0x41, 0x55]],
            Jump::Near5,
        ),
        wrapper: w_init as *const () as usize,
        slot: W_INIT,
    };
    vec![
        init,
        w(
            wrap_site(
                "TABLE_COPY_SRV",
                0x4FD2B50,
                &[
                    0x48, 0x83, 0xEC, 0x28, 0x4D, 0x85, 0xC0, 0x74, 0x44, 0x8B, 0x02, 0x49, 0x83,
                    0xC0, 0x18, 0xBA,
                ],
                &[&[0x48, 0x83, 0xEC, 0x28], &[0x4D, 0x85, 0xC0]],
                Jump::Near5,
            ),
            w_table_srv as *const () as usize,
            W_TABLE_SRV,
        ),
        w(
            wrap_site(
                "TABLE_COPY_UAV",
                0x4FD2C60,
                &[
                    0x48, 0x83, 0xEC, 0x28, 0x4D, 0x85, 0xC0, 0x74, 0x44, 0x8B, 0x02, 0x49, 0x83,
                    0xC0, 0x18, 0xBA,
                ],
                &[&[0x48, 0x83, 0xEC, 0x28], &[0x4D, 0x85, 0xC0]],
                Jump::Near5,
            ),
            w_table_uav as *const () as usize,
            W_TABLE_UAV,
        ),
        w(
            wrap_site(
                "TABLE_COPY_RAW",
                0x4FD2BF0,
                &[
                    0x48, 0x83, 0xEC, 0x28, 0x49, 0x8D, 0x40, 0x38, 0x4D, 0x85, 0xC0, 0x4C, 0x8D,
                    0x05, 0x96, 0x49,
                ],
                &[&[0x48, 0x83, 0xEC, 0x28], &[0x49, 0x8D, 0x40, 0x38]],
                Jump::Near5,
            ),
            w_table_raw as *const () as usize,
            W_TABLE_RAW,
        ),
        w(
            wrap_site(
                "NULL_DESC_COPY",
                0x555EB70,
                &[
                    0x56, 0x48, 0x83, 0xEC, 0x30, 0x89, 0xD0, 0x48, 0x89, 0xCA, 0x48, 0x8B, 0x49,
                    0x28, 0x83, 0x7A,
                ],
                &[&[0x56], &[0x48, 0x83, 0xEC, 0x30]],
                Jump::Near5,
            ),
            w_null_desc as *const () as usize,
            W_NULL_DESC,
        ),
        w(
            wrap_site(
                "SCRATCH_SRV_COPY",
                0x4E3_1BB0,
                &[
                    0x41, 0x56, 0x56, 0x57, 0x53, 0x48, 0x81, 0xEC, 0xA8, 0x00, 0x00, 0x00, 0x48,
                    0x89, 0xD7, 0x8B,
                ],
                &[&[0x41, 0x56], &[0x56], &[0x57], &[0x53]],
                Jump::Near5,
            ),
            w_scratch as *const () as usize,
            W_SCRATCH,
        ),
        w(
            wrap_site(
                "PLACED_BUF_SRV",
                0x4D9_DCE0,
                &[
                    0x41, 0x57, 0x41, 0x56, 0x41, 0x55, 0x41, 0x54, 0x56, 0x57, 0x53, 0x48, 0x81,
                    0xEC, 0xA0, 0x00,
                ],
                &[&[0x41, 0x57], &[0x41, 0x56], &[0x41, 0x55]],
                Jump::Near5,
            ),
            w_placed_buf as *const () as usize,
            W_PLACED_BUF,
        ),
        w(
            wrap_site(
                "PLACED_BUF_SRV_C",
                0x4E3_2500,
                &[
                    0x41, 0x57, 0x41, 0x56, 0x41, 0x55, 0x41, 0x54, 0x56, 0x57, 0x53, 0x48, 0x81,
                    0xEC, 0xA0, 0x00,
                ],
                &[&[0x41, 0x57], &[0x41, 0x56], &[0x41, 0x55]],
                Jump::Near5,
            ),
            w_placed_buf_c as *const () as usize,
            W_PLACED_BUF_C,
        ),
        w(
            wrap_site(
                "CBV_RECORD",
                0x4DA_8E70,
                &[
                    0x41, 0x56, 0x56, 0x57, 0x53, 0x48, 0x83, 0xEC, 0x38, 0x0F, 0xB7, 0xFA, 0x89,
                    0xD6, 0x48, 0x8B,
                ],
                &[&[0x41, 0x56], &[0x56], &[0x57], &[0x53]],
                Jump::Near5,
            ),
            w_cbv as *const () as usize,
            W_CBV,
        ),
        w(
            wrap_site(
                "CBV_RECORD_C",
                0x4E6_D0A0,
                &[
                    0x41, 0x56, 0x56, 0x57, 0x53, 0x48, 0x83, 0xEC, 0x38, 0x0F, 0xB7, 0xFA, 0x89,
                    0xD6, 0x48, 0x8B,
                ],
                &[&[0x41, 0x56], &[0x56], &[0x57], &[0x53]],
                Jump::Near5,
            ),
            w_cbv_c as *const () as usize,
            W_CBV_C,
        ),
        w(
            wrap_site(
                "RTV_CREATE",
                0xCC_2960,
                &[
                    0x56, 0x57, 0x53, 0x48, 0x83, 0xEC, 0x40, 0x48, 0x8D, 0x5C, 0x24, 0x20, 0x48,
                    0x89, 0xCF, 0x48, 0x89, 0xD6, 0x48, 0x89, 0xD9, 0xE8, 0xE6, 0x00, 0x00, 0x00,
                ],
                &[
                    &[0x56],
                    &[0x57],
                    &[0x53],
                    &[0x48, 0x83, 0xEC, 0x40],
                    &[0x48, 0x8D, 0x5C, 0x24, 0x20],
                ],
                Jump::Abs12,
            ),
            w_rtv as *const () as usize,
            W_RTV,
        ),
        w(
            wrap_site(
                "DSV_CREATE",
                0x14A_6940,
                &[
                    0x56, 0x57, 0x53, 0x48, 0x83, 0xEC, 0x40, 0x48, 0x8D, 0x5C, 0x24, 0x28, 0x48,
                    0x89, 0xCF, 0x48, 0x89, 0xD6, 0x48, 0x89, 0xD9, 0xE8, 0xD6, 0x00, 0x00, 0x00,
                ],
                &[
                    &[0x56],
                    &[0x57],
                    &[0x53],
                    &[0x48, 0x83, 0xEC, 0x40],
                    &[0x48, 0x8D, 0x5C, 0x24, 0x28],
                ],
                Jump::Abs12,
            ),
            w_dsv as *const () as usize,
            W_DSV,
        ),
        fill(
            "LAYER_FILL_G",
            0x4D9_EFC0,
            FILL_G,
            &[&[0x48, 0x81, 0xC1, 0x80, 0x27, 0x01, 0x00]],
            w_fill_g as *const () as usize,
            W_FILL_G,
        ),
        fill(
            "LAYER_FILL_C",
            0x4EE_C8D0,
            FILL_C,
            &[&[0x48, 0x81, 0xC1, 0x00, 0x23, 0x01, 0x00]],
            w_fill_c as *const () as usize,
            W_FILL_C,
        ),
    ]
}

/// Checks every site against the image at `base` and plans the wrapped ones, without writing anything.
fn dry_run(base: usize, size: usize, replaces: &[Replace], wraps: &[Wrap]) -> Result<(), String> {
    let image = |site: &Site| -> Result<&'static [u8], String> {
        let end = site
            .rva
            .checked_add(site.expected.len())
            .filter(|&e| e <= size);
        if end.is_none() {
            return Err(format!(
                "{}: the site at {:#x} lies outside the image",
                site.name, site.rva
            ));
        }
        // SAFETY: inside the mapped image (checked above); title code has not run yet.
        Ok(unsafe {
            std::slice::from_raw_parts((base + site.rva) as *const u8, site.expected.len())
        })
    };
    for r in replaces {
        check_bytes(image(&r.site)?, &r.site)?;
    }
    for w in wraps {
        let actual = image(&w.site.site)?;
        let at = base + w.site.site.rva;
        tramp::plan(&w.site, actual, at, at + 0x1000, at + 0x2000, w.wrapper)?;
    }
    Ok(())
}

unsafe extern "system" {
    fn VirtualProtect(addr: *mut u8, size: usize, protect: u32, old: *mut u32) -> i32;
    fn FlushInstructionCache(process: isize, addr: *const u8, size: usize) -> i32;
    fn GetCurrentProcess() -> isize;
}

fn restore(saved: &[(usize, [u8; 12])]) {
    for (at, bytes) in saved {
        let mut old = 0u32;
        // SAFETY: the same range the installer wrote, made writable for the copy and put back.
        unsafe {
            if VirtualProtect(*at as *mut u8, 12, 0x40, &mut old) != 0 {
                std::ptr::copy_nonoverlapping(bytes.as_ptr(), *at as *mut u8, 12);
                VirtualProtect(*at as *mut u8, 12, old, &mut old);
                FlushInstructionCache(GetCurrentProcess(), *at as *const u8, 12);
            }
        }
    }
}

/// Installs one wrapped site: makes the stub (and island) of its movable start, then writes the jump to the wrapper.
/// Returns the stub's address (the title's original, for the wrapper's [`orig!`] calls).
fn install_wrap(base: usize, size: usize, w: &Wrap) -> Result<usize, String> {
    let site = &w.site.site;
    let end = site
        .rva
        .checked_add(site.expected.len())
        .filter(|&e| e <= size);
    if end.is_none() {
        return Err(format!(
            "{}: the site at {:#x} lies outside the image",
            site.name, site.rva
        ));
    }
    let at = base + site.rva;
    // SAFETY: inside the mapped image (checked above); title code has not run yet.
    let actual = unsafe { std::slice::from_raw_parts(at as *const u8, site.expected.len()) };
    // The block comes first: its address is part of the plan. Stub: moved bytes + 14; island: 12.
    let stub_at =
        tramp::take(base + size, 64).ok_or_else(|| format!("{}: no room for a stub", site.name))?;
    let island_at =
        tramp::take(base + size, 16).ok_or_else(|| format!("{}: no room for a stub", site.name))?;
    let plan = tramp::plan(&w.site, actual, at, stub_at, island_at, w.wrapper)?;
    if plan.stub.len() > 64 {
        return Err(format!("{}: the stub is too long", site.name));
    }
    // SAFETY: both places are ours (an executable block of our own), large enough.
    unsafe {
        std::ptr::copy_nonoverlapping(plan.stub.as_ptr(), stub_at as *mut u8, plan.stub.len());
        if let Some(island) = &plan.island {
            std::ptr::copy_nonoverlapping(island.as_ptr(), island_at as *mut u8, island.len());
        }
        FlushInstructionCache(GetCurrentProcess(), stub_at as *const u8, 64);
        FlushInstructionCache(GetCurrentProcess(), island_at as *const u8, 16);
    }
    let mut old = 0u32;
    // SAFETY: made writable for the copy and put back; the range was checked.
    unsafe {
        if VirtualProtect(at as *mut u8, plan.patch.len(), 0x40, &mut old) == 0 {
            return Err(format!(
                "{}: the page could not be made writable",
                site.name
            ));
        }
        std::ptr::copy_nonoverlapping(plan.patch.as_ptr(), at as *mut u8, plan.patch.len());
        VirtualProtect(at as *mut u8, plan.patch.len(), old, &mut old);
        FlushInstructionCache(GetCurrentProcess(), at as *const u8, plan.patch.len());
    }
    Ok(stub_at)
}

/// The layer's switch.
pub(super) fn mode() -> Mode {
    Mode::parse(std::env::var("REDHEX_LAYER_DESCRIPTORS").ok().as_deref())
}

/// Installs the layer: every replaced site, then every wrapped one. All or nothing; returns whether it is installed.
/// The caller turns the notifications on first (the heaps made after consult [`notify::active`], and the mode is the
/// caller's to set: this function only refuses when [`mode`] is off).
pub(super) fn install(base: usize, size: usize) -> bool {
    let mode = mode();
    if mode == Mode::Off {
        return false;
    }
    BASE.store(base, Relaxed);
    descriptor_flush::set_base(base);
    let (replaces, wraps) = (replaces(), wraps());
    if let Err(why) = dry_run(base, size, &replaces, &wraps) {
        eprintln!("RedHex: layer 1 (descriptors) not installed, no site was touched: {why}");
        return false;
    }
    let saved: Vec<(usize, [u8; 12])> = replaces
        .iter()
        .map(|r| r.site.rva)
        .chain(wraps.iter().map(|w| w.site.site.rva))
        .map(|rva| {
            let mut b = [0u8; 12];
            // SAFETY: checked by the dry run.
            b.copy_from_slice(unsafe { std::slice::from_raw_parts((base + rva) as *const u8, 12) });
            (base + rva, b)
        })
        .collect();
    let mut failed = None;
    for r in &replaces {
        if let Err(why) = super::install(base, size, &r.site, r.target, super::Kind::Replace) {
            failed = Some(why);
            break;
        }
    }
    if failed.is_none() {
        for w in &wraps {
            match install_wrap(base, size, w) {
                Ok(original) => ORIG[w.slot].store(original, Relaxed),
                Err(why) => {
                    failed = Some(why);
                    break;
                }
            }
        }
    }
    if let Some(why) = failed {
        restore(&saved);
        eprintln!(
            "RedHex: layer 1 (descriptors) not installed, the sites patched were put back: {why}"
        );
        return false;
    }
    INSTALLED.store(true, Relaxed);
    eprintln!(
        "RedHex: REDHEX_LAYER_DESCRIPTORS={}: {} functions replaced and {} wrapped; {}",
        if mode == Mode::Check { "check" } else { "1" },
        replaces.len(),
        wraps.len(),
        if mode == Mode::Check {
            "the write watch stays and is compared with the notifications"
        } else {
            "the heaps are not write-watched"
        }
    );
    true
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A fake heap: `n` slots of 32 bytes, the heap object (stride at +0x30), and the three globals.
    struct Fake {
        slots: Vec<u8>,
        _object: Box<[u64; 8]>,
        object_ptr: Box<usize>,
        base_ptr: Box<usize>,
        head: Box<AtomicU64>,
    }

    impl Fake {
        fn new(n: usize) -> Fake {
            let mut slots = vec![0u8; n * 32];
            for k in 0..n {
                let next = if k + 1 == n { u32::MAX } else { k as u32 + 1 };
                slots[k * 32..k * 32 + 4].copy_from_slice(&next.to_le_bytes());
            }
            let mut object = Box::new([0u64; 8]);
            object[6] = 32; // +0x30
            let object_ptr = Box::new(object.as_ptr() as usize);
            let base_ptr = Box::new(slots.as_ptr() as usize);
            Fake {
                slots,
                _object: object,
                object_ptr,
                base_ptr,
                head: Box::new(AtomicU64::new(0)),
            }
        }
        fn list(&self) -> List {
            List {
                object: &*self.object_ptr as *const usize as usize,
                base: &*self.base_ptr as *const usize as usize,
                head: &*self.head as *const AtomicU64 as usize,
            }
        }
        fn at(&self, k: usize) -> usize {
            self.slots.as_ptr() as usize + k * 32
        }
    }

    #[test]
    fn pop_walks_the_list_and_keeps_the_tag() {
        let f = Fake::new(4);
        f.head.store(7 << 32, SeqCst); // tag 7, index 0
        let l = f.list();
        // SAFETY: the fake's slots and globals.
        unsafe {
            assert_eq!(l.pop(), f.at(0));
            assert_eq!(
                f.head.load(SeqCst),
                (7 << 32) | 1,
                "the tag is kept, the next index follows"
            );
            assert_eq!(l.pop(), f.at(1));
            assert_eq!(l.pop(), f.at(2));
            assert_eq!(l.pop(), f.at(3));
            assert_eq!(f.head.load(SeqCst) as u32, u32::MAX);
            assert_eq!(l.pop(), 0, "empty");
            assert_eq!(l.pop(), 0);
        }
    }

    #[test]
    fn push_links_the_old_head_and_advances_the_tag() {
        let f = Fake::new(4);
        let l = f.list();
        // SAFETY: as above.
        unsafe {
            let a = l.pop();
            let b = l.pop();
            assert_eq!((a, b), (f.at(0), f.at(1)));
            l.push(a);
            // head: index 0, tag 1; slot 0's first dword is the old head's index (2)
            assert_eq!(f.head.load(SeqCst), 1 << 32);
            assert_eq!(r32(f.at(0)), 2);
            l.push(b);
            assert_eq!(f.head.load(SeqCst), (2 << 32) | 1);
            assert_eq!(r32(f.at(1)), 0);
            assert_eq!(l.pop(), f.at(1));
            assert_eq!(l.pop(), f.at(0));
            assert_eq!(l.pop(), f.at(2));
        }
    }

    #[test]
    fn the_tag_defeats_a_stale_next() {
        // A thread read head (index 0, tag 0) and next = 1; meanwhile 0 and 1 were popped and 0 pushed back: the
        // head is index 0 again, with another tag, so the stale compare-and-swap fails.
        let f = Fake::new(4);
        let l = f.list();
        let stale = f.head.load(SeqCst);
        // SAFETY: as above.
        unsafe {
            let a = l.pop();
            l.pop();
            l.push(a);
        }
        let now = f.head.load(SeqCst);
        assert_eq!(now as u32, stale as u32, "the same index");
        assert_ne!(now, stale, "another tag");
        let stale_new = (stale & HI) | 1;
        assert!(
            f.head
                .compare_exchange(stale, stale_new, SeqCst, SeqCst)
                .is_err()
        );
    }

    #[test]
    fn many_threads_pop_and_push_without_loss_or_duplicates() {
        const N: usize = 512;
        let f = std::sync::Arc::new(Fake::new(N));
        let l = f.list();
        let taken = std::sync::Arc::new(std::sync::Mutex::new(Vec::new()));
        let handles: Vec<_> = (0..6)
            .map(|t| {
                let (f, taken) = (f.clone(), taken.clone());
                std::thread::spawn(move || {
                    let _keep = &f;
                    let mut mine = Vec::new();
                    for round in 0..2000 {
                        // SAFETY: the fake's slots and globals.
                        unsafe {
                            let p = l.pop();
                            if p != 0 {
                                mine.push(p);
                            }
                            if (round + t) % 3 == 0
                                && let Some(q) = mine.pop()
                            {
                                l.push(q);
                            }
                        }
                    }
                    taken.lock().unwrap().extend(mine);
                })
            })
            .collect();
        for h in handles {
            h.join().unwrap();
        }
        let mut held = taken.lock().unwrap().clone();
        // Whatever is still on the list.
        let mut rest = Vec::new();
        // SAFETY: as above.
        unsafe {
            loop {
                let p = l.pop();
                if p == 0 {
                    break;
                }
                rest.push(p);
            }
        }
        held.extend(rest);
        held.sort_unstable();
        let before = held.len();
        held.dedup();
        assert_eq!(held.len(), before, "no slot twice");
        assert_eq!(held.len(), N, "no slot lost");
        assert!(
            held.iter()
                .all(|&p| p >= f.at(0) && p < f.at(N) && (p - f.at(0)).is_multiple_of(32))
        );
    }

    #[test]
    fn every_site_has_bytes_a_plan_and_a_distinct_address() {
        let (replaces, wraps) = (replaces(), wraps());
        let mut rvas: Vec<usize> = replaces
            .iter()
            .map(|r| r.site.rva)
            .chain(wraps.iter().map(|w| w.site.site.rva))
            .collect();
        rvas.sort_unstable();
        let n = rvas.len();
        rvas.dedup();
        assert_eq!(rvas.len(), n, "no two sites at one address");
        assert_eq!((replaces.len(), wraps.len()), (11, 14));
        for r in &replaces {
            assert!(r.site.expected.len() >= 12, "{}", r.site.name);
        }
        for w in &wraps {
            tramp::plan(
                &w.site,
                w.site.site.expected,
                0x1000_0000,
                0x1000_1000,
                0x1000_2000,
                w.wrapper,
            )
            .unwrap_or_else(|e| panic!("{e}"));
            // The jump a site uses is the one its movable start allows: 12 straight bytes get the absolute jump, and
            // only a start too short for it goes through an island.
            let moved: usize = w.site.insns.iter().map(|i| i.len()).sum();
            let expected = if moved >= 12 {
                Jump::Abs12
            } else {
                Jump::Near5
            };
            assert_eq!(
                w.site.jump, expected,
                "{}: {moved} movable bytes",
                w.site.site.name
            );
        }
    }

    #[test]
    fn the_flush_helpers_compute_the_fill_destinations() {
        // desc: counts 2, 0, 1 at +0xB, +0xD, +0xF; packed dwords from +0x18: index = (packed >> 16) & 0x3FF
        let mut desc = [0u8; 0x40];
        desc[0xB] = 2;
        desc[0xF] = 1;
        for (i, idx) in [3u32, 5, 9].iter().enumerate() {
            desc[0x18 + 4 * i..0x18 + 4 * i + 4]
                .copy_from_slice(&((idx << 16) | 0x1234).to_le_bytes());
        }
        let n = usize::from(desc[0xB]) + usize::from(desc[0xD]) + usize::from(desc[0xF]);
        let got: Vec<u32> = (0..n)
            .map(|i| (r32(desc.as_ptr() as usize + 0x18 + 4 * i) >> 16) & 0x3FF)
            .collect();
        assert_eq!(got, vec![3, 5, 9]);
    }
}
