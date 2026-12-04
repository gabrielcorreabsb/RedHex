//! Track 4C: a constant ring in the card's memory that the CPU maps
//! (`REDHEX_CONST_RING_UPLOAD=1`; off unless `1`).
//!
//! The constant buffers a draw's tables name are copied at each submission
//! out of title memory into list scratch (`HostList::scratch_cbv`, ~23,000
//! a frame of the city): upload memory, the PC's, which the card then reads
//! across the bus at every draw that names them. With the switch, on a card
//! that offers `D3D12_HEAP_TYPE_GPU_UPLOAD` (a resizable BAR:
//! `Host::mapped_card_memory`), they go into one 8 MiB buffer of that heap
//! instead: the CPU writes them straight into the card's memory (it never
//! reads them back), and the card reads them from its own.
//!
//! A list takes blocks of the ring ([`BLOCK`] at a time, or one of the
//! constant's size if bigger) and cuts its constants from them, 256-byte
//! aligned (`D3D12_CONSTANT_BUFFER_DATA_PLACEMENT_ALIGNMENT`). A block is
//! given back when its list is reset, which is only after the fence of the
//! list's last submission was passed (`HostList::reset`): the ring's
//! versions are those fences. Blocks come back in any order; the ring's tail
//! moves over those at its front that came back, so a list held long only
//! delays the reuse behind it. A ring with no room for a block, a card
//! without the heap, or a ring that could not be made: the list's scratch,
//! exactly as without the switch.

use std::collections::VecDeque;
use std::sync::Mutex;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};

use windows::Win32::Graphics::Direct3D12::ID3D12Resource;

/// The ring's bytes.
pub(crate) const RING: u64 = 8 << 20;
/// What a list takes of the ring at a time.
pub(crate) const BLOCK: u64 = 64 << 10;
/// The alignment of a constant buffer view's start.
pub(crate) const ALIGN: u64 = 256;

/// Whether `REDHEX_CONST_RING_UPLOAD=1` was asked for, read once.
pub(crate) fn on() -> bool {
    static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ON.get_or_init(|| crate::switch::asks_on(std::env::var_os("REDHEX_CONST_RING_UPLOAD").as_deref()))
}

/// A taken stretch of the ring, from its taker's point of view.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) struct Taken {
    /// What gives it back ([`Ring::give`]).
    pub(crate) ticket: u64,
    /// Its offset in the ring's buffer, a multiple of [`ALIGN`].
    pub(crate) offset: u64,
    /// Its bytes, a multiple of [`ALIGN`].
    pub(crate) len: u64,
}

/// One stretch the ring has handed out, in ring order: where it starts and
/// ends in the ring's running count of bytes (the bytes skipped to wrap
/// around belong to the stretch after them), and whether it came back.
#[derive(Debug)]
struct Out {
    ticket: u64,
    end: u64,
    back: bool,
}

/// The ring's bookkeeping, without memory (pure, for the tests). `head` and
/// `tail` count bytes since the start (never wrapped: 2^64 bytes is ages),
/// the offset in the buffer is the count modulo the size.
#[derive(Debug)]
pub(crate) struct Ring {
    size: u64,
    head: u64,
    tail: u64,
    out: VecDeque<Out>,
    tickets: u64,
}

impl Ring {
    pub(crate) fn new(size: u64) -> Self {
        assert!(size >= ALIGN && size.is_multiple_of(ALIGN));
        Self { size, head: 0, tail: 0, out: VecDeque::new(), tickets: 0 }
    }

    /// `len` bytes (rounded up to [`ALIGN`]) in one piece, not across the
    /// ring's end; `None` while the ring has no such room.
    pub(crate) fn take(&mut self, len: u64) -> Option<Taken> {
        let len = len.max(1).next_multiple_of(ALIGN);
        if len > self.size {
            return None;
        }
        let at = self.head % self.size;
        // Past the end: the rest of this lap is skipped, held by this stretch.
        let skip = if at + len > self.size { self.size - at } else { 0 };
        let end = self.head + skip + len;
        if end - self.tail > self.size {
            return None;
        }
        self.tickets += 1;
        let ticket = self.tickets;
        self.out.push_back(Out { ticket, end, back: false });
        let offset = (self.head + skip) % self.size;
        self.head = end;
        Some(Taken { ticket, offset, len })
    }

    /// The stretch of `ticket` comes back; the tail moves over every stretch
    /// at the front that is back.
    pub(crate) fn give(&mut self, ticket: u64) {
        if let Some(o) = self.out.iter_mut().find(|o| o.ticket == ticket) {
            o.back = true;
        }
        while let Some(front) = self.out.front()
            && front.back
        {
            self.tail = front.end;
            self.out.pop_front();
        }
    }

    /// The bytes not free now (handed out, or behind one that is).
    pub(crate) fn held(&self) -> u64 {
        self.head - self.tail
    }
}

/// The ring and its memory: the buffer, its GPU address and its mapping.
struct Made {
    ring: Ring,
    buffer: ID3D12Resource,
    gpu: u64,
    cpu: usize,
}

// SAFETY: a free-threaded resource and its persistent mapping; the bytes of
// a stretch are written only by the list that took it.
unsafe impl Send for Made {}

/// `None` inside: asked for and could not be made (never asked again).
static MADE: Mutex<Option<Option<Made>>> = Mutex::new(None);

/// Since the last frame-rate line: blocks taken from the ring, constants
/// cut from them and their bytes, constants that went to scratch because
/// the ring was full.
pub(crate) static STATS: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];

/// A block of the ring for a list: the buffer, the block (its offset, bytes
/// and the ticket that gives it back), and the buffer's GPU address and CPU
/// mapping (of its start). `None`: the switch is off, the card has no such
/// heap, or the ring is full.
pub(crate) fn take_block(host: &crate::host::Host, len: u64) -> Option<(ID3D12Resource, Taken, u64, usize)> {
    if !on() {
        return None;
    }
    let mut made = MADE.lock().unwrap_or_else(|e| e.into_inner());
    if made.is_none() {
        let buffer = host.mapped_card_buffer(RING, false);
        if buffer.is_none() {
            tracing::warn!("no constant ring in the card's memory: constants go to list scratch as before");
        }
        *made = Some(buffer.map(|(buffer, cpu)| {
            // SAFETY: a live buffer.
            let gpu = unsafe { buffer.GetGPUVirtualAddress() };
            crate::host::name(&buffer, || "constant ring (GPU_UPLOAD)".into());
            tracing::info!(mib = RING >> 20, "constants go to a ring in the card's memory (REDHEX_CONST_RING_UPLOAD)");
            Made { ring: Ring::new(RING), buffer, gpu, cpu: cpu as usize }
        }));
    }
    let made = made.as_mut()?.as_mut()?;
    let Some(taken) = made.ring.take(len.max(BLOCK)) else {
        STATS[3].fetch_add(1, Relaxed);
        return None;
    };
    STATS[0].fetch_add(1, Relaxed);
    Some((made.buffer.clone(), taken, made.gpu, made.cpu))
}

/// Blocks a list took come back (its submissions ran).
pub(crate) fn give(tickets: impl IntoIterator<Item = u64>) {
    let mut made = MADE.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(Some(made)) = made.as_mut() {
        for ticket in tickets {
            made.ring.give(ticket);
        }
    }
}

/// For the frame-rate line.
pub(crate) fn log(frames: f64) {
    if !on() {
        return;
    }
    let [blocks, cut, bytes, full] = [0, 1, 2, 3].map(|i| STATS[i].swap(0, Relaxed) as f64 / frames);
    let held = MADE.lock().unwrap_or_else(|e| e.into_inner()).as_ref().and_then(Option::as_ref).map_or(0, |m| m.ring.held());
    tracing::info!(
        "constant ring per frame (REDHEX_CONST_RING_UPLOAD): {cut:.0} constants, {:.1} KB, from {blocks:.1} blocks; \
         {full:.1} to scratch with the ring full; {} KB held now",
        bytes / 1024.0,
        held >> 10,
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn stretches_are_aligned_to_256_bytes() {
        let mut ring = Ring::new(64 << 10);
        for len in [1, 16, 255, 256, 257, 1000, 4096] {
            let t = ring.take(len).unwrap();
            assert_eq!(t.offset % ALIGN, 0, "{len}");
            assert_eq!(t.len % ALIGN, 0, "{len}");
            assert!(t.len >= len);
        }
    }

    #[test]
    fn a_full_ring_refuses_until_its_front_comes_back() {
        let mut ring = Ring::new(4 * ALIGN);
        let a = ring.take(ALIGN).unwrap();
        let b = ring.take(2 * ALIGN).unwrap();
        let c = ring.take(ALIGN).unwrap();
        assert_eq!((a.offset, b.offset, c.offset), (0, ALIGN, 3 * ALIGN));
        assert!(ring.take(ALIGN).is_none());
        // Back out of order: the tail waits for the front.
        ring.give(b.ticket);
        assert!(ring.take(ALIGN).is_none());
        assert_eq!(ring.held(), 4 * ALIGN);
        ring.give(a.ticket);
        assert_eq!(ring.held(), ALIGN);
        // Three free stretches, but only after the end: one wraps to 0.
        let d = ring.take(2 * ALIGN).unwrap();
        assert_eq!(d.offset, 0);
        ring.give(c.ticket);
        ring.give(d.ticket);
        assert_eq!(ring.held(), 0);
    }

    #[test]
    fn a_stretch_never_crosses_the_end() {
        let mut ring = Ring::new(4 * ALIGN);
        let a = ring.take(3 * ALIGN).unwrap();
        ring.give(a.ticket);
        // One stretch is left before the end: two do not fit there, so they
        // start at 0 and hold the skipped one too.
        let b = ring.take(2 * ALIGN).unwrap();
        assert_eq!(b.offset, 0);
        assert_eq!(ring.held(), 3 * ALIGN);
        // What is left: the one stretch between them.
        assert!(ring.take(2 * ALIGN).is_none());
        let c = ring.take(ALIGN).unwrap();
        assert_eq!(c.offset, 2 * ALIGN);
        assert!(ring.take(ALIGN).is_none());
        ring.give(b.ticket);
        ring.give(c.ticket);
        assert_eq!(ring.held(), 0);
    }

    /// Many laps with random sizes and lifetimes: no two live stretches
    /// share a byte, none crosses the end, and all of it comes back.
    #[test]
    fn many_laps_never_overlap() {
        let size = 64 * ALIGN;
        let mut ring = Ring::new(size);
        let mut live: VecDeque<Taken> = VecDeque::new();
        let mut seed = 0x2545_f491_u64;
        let mut next = || {
            seed ^= seed << 13;
            seed ^= seed >> 7;
            seed ^= seed << 17;
            seed
        };
        let mut laps = 0;
        let mut last = 0;
        for _ in 0..20_000 {
            let len = (next() % (8 * ALIGN)) + 1;
            match ring.take(len) {
                Some(t) => {
                    assert!(t.offset + t.len <= size);
                    for o in &live {
                        assert!(t.offset + t.len <= o.offset || o.offset + o.len <= t.offset, "{t:?} over {o:?}");
                    }
                    if t.offset < last {
                        laps += 1;
                    }
                    last = t.offset;
                    live.push_back(t);
                }
                None => {
                    // Give back one, not always the oldest.
                    let i = (next() as usize) % live.len().min(3).max(1);
                    if let Some(t) = live.remove(i.min(live.len().saturating_sub(1))) {
                        ring.give(t.ticket);
                    }
                }
            }
        }
        assert!(laps > 100, "{laps} laps");
        for t in live.drain(..) {
            ring.give(t.ticket);
        }
        assert_eq!(ring.held(), 0);
    }

    #[test]
    fn too_big_is_refused_and_unknown_tickets_are_ignored() {
        let mut ring = Ring::new(4 * ALIGN);
        assert!(ring.take(4 * ALIGN + 1).is_none());
        let a = ring.take(4 * ALIGN).unwrap();
        ring.give(a.ticket + 100);
        assert_eq!(ring.held(), 4 * ALIGN);
        ring.give(a.ticket);
        assert_eq!(ring.held(), 0);
    }

    /// On the software adapter, if it offers the heap: constants written by
    /// the CPU through the mapping at the ring's offsets, lap after lap, are
    /// what the card reads there (a copy of the whole ring read back).
    #[test]
    fn warp_what_the_cpu_writes_at_ring_offsets_the_card_reads() {
        use windows::Win32::Graphics::Direct3D12::*;
        use windows::Win32::Graphics::Dxgi::Common::DXGI_SAMPLE_DESC;
        use windows::Win32::System::Threading::{CreateEventW, INFINITE, WaitForSingleObject};
        let _turn = crate::indirect::tests::warp_turn();
        let Some(device) = crate::inplace::tests::warp() else { return };
        const SIZE: u64 = 64 << 10;
        // SAFETY: queries, creation and a list on a device of our own, waited for.
        unsafe {
            let mut options = D3D12_FEATURE_DATA_D3D12_OPTIONS16::default();
            if device
                .CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS16, (&raw mut options).cast(), size_of_val(&options) as u32)
                .is_err()
                || !options.GPUUploadHeapSupported.as_bool()
            {
                return;
            }
            let desc = |width| D3D12_RESOURCE_DESC {
                Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
                Width: width,
                Height: 1,
                DepthOrArraySize: 1,
                MipLevels: 1,
                SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
                Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
                ..Default::default()
            };
            let made = |kind, state| {
                let mut out: Option<ID3D12Resource> = None;
                device
                    .CreateCommittedResource(
                        &D3D12_HEAP_PROPERTIES { Type: kind, ..Default::default() },
                        D3D12_HEAP_FLAG_NONE,
                        &desc(SIZE),
                        state,
                        None,
                        &mut out,
                    )
                    .unwrap();
                out.unwrap()
            };
            let ring_buffer = made(D3D12_HEAP_TYPE_GPU_UPLOAD, D3D12_RESOURCE_STATE_COMMON);
            let back = made(D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST);
            let mut cpu = std::ptr::null_mut();
            ring_buffer.Map(0, None, Some(&mut cpu)).unwrap();
            let cpu = cpu.cast::<u8>();
            // Laps of constants of odd sizes, the oldest given back first;
            // the last write of every byte is what the card must read.
            let mut ring = Ring::new(SIZE);
            let mut expected = vec![0u8; SIZE as usize];
            let mut live = VecDeque::new();
            for i in 0..1000u32 {
                let len = u64::from(16 + (i * 37) % 3000);
                let t = loop {
                    if let Some(t) = ring.take(len) {
                        break t;
                    }
                    let old: Taken = live.pop_front().unwrap();
                    ring.give(old.ticket);
                };
                assert_eq!(t.offset % ALIGN, 0);
                for k in 0..len as usize {
                    let byte = (i as usize * 7 + k) as u8;
                    cpu.add(t.offset as usize + k).write(byte);
                    expected[t.offset as usize + k] = byte;
                }
                live.push_back(t);
            }
            let queue: ID3D12CommandQueue = device
                .CreateCommandQueue(&D3D12_COMMAND_QUEUE_DESC { Type: D3D12_COMMAND_LIST_TYPE_DIRECT, ..Default::default() })
                .unwrap();
            let allocator: ID3D12CommandAllocator = device.CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT).unwrap();
            let list: ID3D12GraphicsCommandList =
                device.CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, &allocator, None).unwrap();
            list.CopyBufferRegion(&back, 0, &ring_buffer, 0, SIZE);
            list.Close().unwrap();
            queue.ExecuteCommandLists(&[Some(windows::core::Interface::cast(&list).unwrap())]);
            let fence: ID3D12Fence = device.CreateFence(0, D3D12_FENCE_FLAG_NONE).unwrap();
            queue.Signal(&fence, 1).unwrap();
            let event = CreateEventW(None, false, false, None).unwrap();
            fence.SetEventOnCompletion(1, event).unwrap();
            WaitForSingleObject(event, INFINITE);
            let mut read = std::ptr::null_mut();
            back.Map(0, None, Some(&mut read)).unwrap();
            let read = std::slice::from_raw_parts(read.cast::<u8>(), SIZE as usize);
            assert!(read == expected.as_slice(), "the card read other bytes than the CPU wrote");
        }
    }

    #[test]
    fn switch_is_off_unless_one() {
        assert!(!crate::switch::asks_on(None));
        assert!(!crate::switch::asks_on(Some(std::ffi::OsStr::new("0"))));
        assert!(crate::switch::asks_on(Some(std::ffi::OsStr::new("1"))));
    }
}
