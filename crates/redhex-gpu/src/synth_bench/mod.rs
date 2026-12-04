//! Synthetic benchmarks of the RDNA 4 lot (ignored by default): every input
//! is made here in code, nothing comes from a title. Each benchmark checks
//! what it measures (hashes of what the card wrote, the feature actually on,
//! no debug-layer error with `REDHEX_TEST_D3D_DEBUG=1`) and prints, besides
//! its own lines, one or more machine-readable lines for
//! `scripts/run-synth-bench.ps1`:
//!
//! `BENCH suite=<suite> name=<id> kind=<cpu|gpu|mem> baseline=<n> candidate=<n> unit=<u>
//! delta_pct=<n> spread_pct=<n> ok=<true|false> note=<text>`
//!
//! Run one at a time, each in its own process (the debug layer, once on, is
//! on for every device the process makes after it):
//! `cargo test --release -p redhex-gpu --lib synth_bench::constring -- --ignored --nocapture --test-threads=1`.

mod constring;
mod enhanced;
mod root_sig;
mod shader_v8;
mod tight_alignment;

use windows::Win32::Graphics::Direct3D::Fxc::D3DCompile;
use windows::Win32::Graphics::Direct3D::{D3D_FEATURE_LEVEL_12_0, ID3DBlob};
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::DXGI_SAMPLE_DESC;
use windows::Win32::Graphics::Dxgi::{
    CreateDXGIFactory2, DXGI_ADAPTER_FLAG_SOFTWARE, DXGI_CREATE_FACTORY_FLAGS, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE,
    IDXGIAdapter1, IDXGIAdapter3, IDXGIFactory4, IDXGIFactory6,
};
use windows::Win32::System::Threading::{CreateEventW, INFINITE, WaitForSingleObject};
use windows::core::{Interface, PCSTR};

/// Warm-up passes thrown away before the measured ones.
pub(crate) const WARM: usize = 2;
/// Measured samples a side (baseline and candidate alternate).
pub(crate) const RUNS: usize = 9;

/// Whether the run asked for the D3D12 debug layer (`REDHEX_TEST_D3D_DEBUG`
/// set to anything but `0`).
pub(crate) fn debug_requested() -> bool {
    std::env::var_os("REDHEX_TEST_D3D_DEBUG").is_some_and(|v| v != "0")
}

/// Turns the debug layer on once, before the process makes its first
/// device, when the run asked for it; whether it is on.
pub(crate) fn debug_layer() -> bool {
    static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ON.get_or_init(|| {
        if !debug_requested() {
            return false;
        }
        let mut layer: Option<ID3D12Debug> = None;
        // SAFETY: asks for the debug interface into our own out pointer.
        let got = unsafe { D3D12GetDebugInterface(&mut layer) };
        match (got, layer) {
            (Ok(()), Some(layer)) => {
                // SAFETY: before any device of this process is made.
                unsafe { layer.EnableDebugLayer() };
                true
            }
            _ => {
                println!("REDHEX_TEST_D3D_DEBUG: no debug layer here (Graphics Tools not installed?)");
                false
            }
        }
    })
}

/// The debug layer's error and corruption messages for `device` since the
/// last call (the queue is emptied); none without the layer.
pub(crate) fn debug_errors(device: &ID3D12Device) -> Vec<String> {
    let Ok(queue) = device.cast::<ID3D12InfoQueue>() else {
        return Vec::new();
    };
    let mut errors = Vec::new();
    // SAFETY: each message is read into a buffer of the size the queue
    // reports, then the queue is emptied.
    unsafe {
        for i in 0..queue.GetNumStoredMessages() {
            let mut size = 0;
            if queue.GetMessage(i, None, &mut size).is_err() || size == 0 {
                continue;
            }
            let mut buffer = vec![0u64; size.div_ceil(8)];
            let message = buffer.as_mut_ptr().cast::<D3D12_MESSAGE>();
            if queue.GetMessage(i, Some(message), &mut size).is_ok() {
                let m = &*message;
                if m.Severity.0 <= D3D12_MESSAGE_SEVERITY_ERROR.0 {
                    let text = std::slice::from_raw_parts(m.pDescription, m.DescriptionByteLength);
                    errors.push(String::from_utf8_lossy(text).trim_end_matches('\0').to_owned());
                }
            }
        }
        queue.ClearStoredMessages();
    }
    errors
}

/// Median, smallest, largest and spread (`(max - min) / median`, in %).
#[derive(Clone, Copy, Debug, Default)]
pub(crate) struct Stats {
    pub(crate) median: f64,
    pub(crate) min: f64,
    pub(crate) max: f64,
    pub(crate) spread_pct: f64,
}

pub(crate) fn stats(samples: &[f64]) -> Stats {
    if samples.is_empty() {
        return Stats::default();
    }
    let mut s = samples.to_vec();
    s.sort_by(f64::total_cmp);
    let n = s.len();
    let median = if n % 2 == 1 { s[n / 2] } else { (s[n / 2 - 1] + s[n / 2]) / 2.0 };
    let (min, max) = (s[0], s[n - 1]);
    let spread_pct = if median > 0.0 { (max - min) / median * 100.0 } else { 0.0 };
    Stats { median, min, max, spread_pct }
}

/// `(candidate - baseline) / baseline`, in %; 0 when the baseline is 0.
pub(crate) fn delta_pct(baseline: f64, candidate: f64) -> f64 {
    if baseline == 0.0 { 0.0 } else { (candidate - baseline) / baseline * 100.0 }
}

/// A note as one token: spaces become underscores.
fn token(note: &str) -> String {
    let t: String = note.trim().chars().map(|c| if c.is_whitespace() || c == '=' { '_' } else { c }).collect();
    if t.is_empty() { "none".to_owned() } else { t }
}

/// The `BENCH` line of one comparison.
#[allow(clippy::too_many_arguments)]
pub(crate) fn line(
    suite: &str,
    name: &str,
    kind: &str,
    baseline: f64,
    candidate: f64,
    unit: &str,
    spread_pct: f64,
    ok: bool,
    note: &str,
) -> String {
    format!(
        "BENCH suite={suite} name={name} kind={kind} baseline={baseline:.4} candidate={candidate:.4} unit={unit} \
         delta_pct={:+.2} spread_pct={spread_pct:.2} ok={ok} note={}",
        delta_pct(baseline, candidate),
        token(note)
    )
}

/// Prints the `BENCH` line of two sets of samples (their medians; the
/// spread is the larger of the two) and returns `ok`.
#[allow(clippy::too_many_arguments)]
pub(crate) fn report(
    suite: &str,
    name: &str,
    kind: &str,
    unit: &str,
    baseline: &[f64],
    candidate: &[f64],
    ok: bool,
    note: &str,
) -> bool {
    let (b, c) = (stats(baseline), stats(candidate));
    println!(
        "  {name}: baseline {:.4} {unit} [{:.4}..{:.4}], candidate {:.4} {unit} [{:.4}..{:.4}], {:+.2} %",
        b.median,
        b.min,
        b.max,
        c.median,
        c.min,
        c.max,
        delta_pct(b.median, c.median)
    );
    println!("{}", line(suite, name, kind, b.median, c.median, unit, b.spread_pct.max(c.spread_pct), ok, note));
    ok
}

/// Prints the `BENCH` line of two single values (sizes, counts).
#[allow(clippy::too_many_arguments)]
pub(crate) fn report_value(
    suite: &str,
    name: &str,
    kind: &str,
    unit: &str,
    baseline: f64,
    candidate: f64,
    spread_pct: f64,
    ok: bool,
    note: &str,
) -> bool {
    println!("{}", line(suite, name, kind, baseline, candidate, unit, spread_pct, ok, note));
    ok
}

/// What a benchmark prints when the adapter lacks the feature it measures:
/// no numbers are claimed (`ok=false`, `note=skipped_unsupported`), and the
/// runner counts it as skipped, not failed.
pub(crate) fn skipped(suite: &str, name: &str, kind: &str, unit: &str, why: &str) {
    println!("  {name}: unsupported on this adapter ({why}); skipped");
    println!("{}", line(suite, name, kind, 0.0, 0.0, unit, 0.0, false, "skipped_unsupported"));
}

/// Runs `warm` passes of each side, then `runs` of each, alternating
/// (baseline, candidate, baseline, ...) so drift falls on both alike.
pub(crate) fn alternate<T>(warm: usize, runs: usize, mut f: impl FnMut(bool) -> T) -> (Vec<T>, Vec<T>) {
    for _ in 0..warm {
        f(false);
        f(true);
    }
    let (mut base, mut cand) = (Vec::with_capacity(runs), Vec::with_capacity(runs));
    for i in 0..runs {
        // Swap which side goes first every other run.
        if i % 2 == 0 {
            base.push(f(false));
            cand.push(f(true));
        } else {
            cand.push(f(true));
            base.push(f(false));
        }
    }
    (base, cand)
}

/// FNV-1a over bytes.
pub(crate) fn fnv(bytes: &[u8]) -> u64 {
    bytes.iter().fold(0xcbf2_9ce4_8422_2325u64, |h, &b| (h ^ u64::from(b)).wrapping_mul(0x0100_0000_01b3))
}

/// Shader model 5.1 bytecode of `entry` in `source` (FXC).
pub(crate) fn fxc(source: &str, entry: &str, target: &str) -> Vec<u8> {
    let entry = std::ffi::CString::new(entry).unwrap();
    let target = std::ffi::CString::new(target).unwrap();
    let mut code: Option<ID3DBlob> = None;
    let mut errors: Option<ID3DBlob> = None;
    // SAFETY: the source and names outlive the call; out pointers ours.
    unsafe {
        let made = D3DCompile(
            source.as_ptr().cast(),
            source.len(),
            PCSTR(c"synth".as_ptr().cast()),
            None,
            None,
            PCSTR(entry.as_ptr().cast()),
            PCSTR(target.as_ptr().cast()),
            0,
            0,
            &mut code,
            Some(&mut errors),
        );
        if made.is_err() {
            let text = errors
                .map(|e| String::from_utf8_lossy(std::slice::from_raw_parts(e.GetBufferPointer().cast::<u8>(), e.GetBufferSize())).into_owned())
                .unwrap_or_default();
            panic!("FXC refused {entry:?}: {text}");
        }
        let code = code.unwrap();
        std::slice::from_raw_parts(code.GetBufferPointer().cast::<u8>(), code.GetBufferSize()).to_vec()
    }
}

/// A plain buffer description.
pub(crate) fn buffer_desc(size: u64, flags: D3D12_RESOURCE_FLAGS) -> D3D12_RESOURCE_DESC {
    D3D12_RESOURCE_DESC {
        Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
        Width: size.max(1),
        Height: 1,
        DepthOrArraySize: 1,
        MipLevels: 1,
        SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
        Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
        Flags: flags,
        ..Default::default()
    }
}

/// A committed resource on `device`.
pub(crate) fn committed(
    device: &ID3D12Device,
    heap: D3D12_HEAP_TYPE,
    desc: &D3D12_RESOURCE_DESC,
    state: D3D12_RESOURCE_STATES,
) -> windows::core::Result<ID3D12Resource> {
    let mut made: Option<ID3D12Resource> = None;
    // SAFETY: plain creation with a valid description into our out pointer.
    unsafe {
        device.CreateCommittedResource(
            &D3D12_HEAP_PROPERTIES { Type: heap, ..Default::default() },
            D3D12_HEAP_FLAG_NONE,
            desc,
            state,
            None,
            &mut made,
        )?;
    }
    made.ok_or_else(windows::core::Error::empty)
}

/// A buffer in system memory the CPU maps write-back and shaders read and
/// write (as `Host::shared_buffer`), zeroed, in the common state.
pub(crate) fn shared_buffer(device: &ID3D12Device, size: u64) -> (ID3D12Resource, *mut u8) {
    let mut made: Option<ID3D12Resource> = None;
    // SAFETY: plain creation with a valid description into our out pointer.
    unsafe {
        device
            .CreateCommittedResource(
                &D3D12_HEAP_PROPERTIES {
                    Type: D3D12_HEAP_TYPE_CUSTOM,
                    CPUPageProperty: D3D12_CPU_PAGE_PROPERTY_WRITE_BACK,
                    MemoryPoolPreference: D3D12_MEMORY_POOL_L0,
                    ..Default::default()
                },
                D3D12_HEAP_FLAG_NONE,
                &buffer_desc(size, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS),
                D3D12_RESOURCE_STATE_COMMON,
                None,
                &mut made,
            )
            .expect("a shared buffer");
    }
    let made = made.unwrap();
    let at = mapped(&made);
    // SAFETY: the whole mapping.
    unsafe { std::ptr::write_bytes(at, 0, size as usize) };
    (made, at)
}

/// A device-local buffer shaders may write, in the common state.
pub(crate) fn uav_buffer(device: &ID3D12Device, size: u64) -> ID3D12Resource {
    committed(device, D3D12_HEAP_TYPE_DEFAULT, &buffer_desc(size, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS), D3D12_RESOURCE_STATE_COMMON)
        .expect("an unordered-access buffer")
}

/// A mapped buffer's first byte (upload, readback or GPU upload heaps).
pub(crate) fn mapped(resource: &ID3D12Resource) -> *mut u8 {
    let mut at = std::ptr::null_mut();
    // SAFETY: subresource 0 of a CPU-visible buffer, mapped for its lifetime.
    unsafe { resource.Map(0, None, Some(&mut at)).expect("map") };
    at.cast()
}

/// The hardware adapter the benchmarks run on, and its device, queue and a
/// list with timestamps around what it records.
pub(crate) struct Gpu {
    pub(crate) device: ID3D12Device,
    pub(crate) adapter: IDXGIAdapter3,
    pub(crate) name: String,
    pub(crate) queue: ID3D12CommandQueue,
    pub(crate) allocator: ID3D12CommandAllocator,
    pub(crate) list: ID3D12GraphicsCommandList,
    fence: ID3D12Fence,
    event: windows::Win32::Foundation::HANDLE,
    submitted: u64,
    stamps: ID3D12QueryHeap,
    stamps_back: ID3D12Resource,
    frequency: f64,
    pub(crate) debug: bool,
    /// What the adapter is and supports ([`Gpu::banner`]).
    pub(crate) caps: Caps,
    /// Whether `SetStablePowerState(TRUE)` held (development machines only).
    pub(crate) stable: bool,
    /// The card kept busy between submissions (`crate::host::awake`) from
    /// the device's making until [`assert_clean`], after the measured runs.
    awake: std::sync::Mutex<Option<crate::host::awake::Awake>>,
}

/// The adapter's identity and the features the benchmarks measure.
#[derive(Clone, Debug, Default)]
pub(crate) struct Caps {
    pub(crate) vendor: u32,
    pub(crate) device: u32,
    pub(crate) dedicated_mib: u64,
    /// `0x6m`: the highest shader model the runtime and driver report.
    pub(crate) shader_model: u32,
    pub(crate) gpu_upload: bool,
    pub(crate) enhanced_barriers: bool,
    pub(crate) tight_tier: i32,
}

impl Caps {
    fn query(device: &ID3D12Device, vendor: u32, device_id: u32, dedicated: usize) -> Caps {
        // `D3D12_FEATURE_DATA_SHADER_MODEL`, `D3D12_FEATURE_DATA_TIGHT_ALIGNMENT`:
        // one 32-bit field each (agility-sdk d3d12.h).
        #[repr(C)]
        struct One(i32);
        let ask = |feature: i32, value: i32| {
            let mut one = One(value);
            // SAFETY: a plain query into our own structure of the size the
            // feature's structure has.
            let asked = unsafe { device.CheckFeatureSupport(D3D12_FEATURE(feature), (&raw mut one).cast(), size_of::<One>() as u32) };
            asked.ok().map(|()| one.0)
        };
        // D3D12_FEATURE_SHADER_MODEL (7): the runtime refuses a model newer
        // than it knows, so ask from the newest down.
        let shader_model = (0x60..=0x6A).rev().find_map(|m| ask(7, m)).unwrap_or(0) as u32;
        let mut o12 = D3D12_FEATURE_DATA_D3D12_OPTIONS12::default();
        let mut o16 = D3D12_FEATURE_DATA_D3D12_OPTIONS16::default();
        // SAFETY: plain queries into structures of their own sizes.
        let (enhanced_barriers, gpu_upload) = unsafe {
            (
                device.CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS12, (&raw mut o12).cast(), size_of_val(&o12) as u32).is_ok()
                    && o12.EnhancedBarriersSupported.as_bool(),
                device.CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS16, (&raw mut o16).cast(), size_of_val(&o16) as u32).is_ok()
                    && o16.GPUUploadHeapSupported.as_bool(),
            )
        };
        Caps {
            vendor,
            device: device_id,
            dedicated_mib: dedicated as u64 >> 20,
            shader_model,
            gpu_upload,
            enhanced_barriers,
            // D3D12_FEATURE_D3D12_TIGHT_ALIGNMENT (54).
            tight_tier: ask(54, 0).unwrap_or(0),
        }
    }
}

impl Gpu {
    /// The high-performance hardware adapter (never WARP: by DXGI's GPU
    /// preference, so a discrete card before the processor's own graphics),
    /// its clocks held stable where the system allows it; `Err` with the
    /// reason when there is none. Prints the capability banner.
    pub(crate) fn new() -> Result<Gpu, String> {
        // A device the stable power state was refused on may be removed:
        // then a fresh one, without asking again.
        let gpu = match Self::make(true) {
            // SAFETY: a plain query.
            Ok(g) if unsafe { g.device.GetDeviceRemovedReason() }.is_ok() => g,
            _ => Self::make(false)?,
        };
        gpu.banner();
        Ok(gpu)
    }

    fn make(stable: bool) -> Result<Gpu, String> {
        let debug = debug_layer();
        let err = |e: windows::core::Error| e.to_string();
        // SAFETY: plain DXGI/D3D12 creation with valid descriptions; the
        // objects outlive every list recorded on them.
        unsafe {
            let factory: IDXGIFactory6 =
                CreateDXGIFactory2::<IDXGIFactory4>(DXGI_CREATE_FACTORY_FLAGS(0)).and_then(|f| f.cast()).map_err(err)?;
            let mut chosen: Option<(IDXGIAdapter1, String, (u32, u32, usize))> = None;
            for i in 0.. {
                let Ok(adapter) =
                    factory.EnumAdapterByGpuPreference::<IDXGIAdapter1>(i, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE)
                else {
                    break;
                };
                let desc = adapter.GetDesc1().map_err(err)?;
                if desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE.0 as u32 != 0 {
                    continue;
                }
                let name = String::from_utf16_lossy(&desc.Description).trim_end_matches('\0').to_owned();
                chosen = Some((adapter, name, (desc.VendorId, desc.DeviceId, desc.DedicatedVideoMemory)));
                break;
            }
            let (adapter, name, (vendor, device_id, dedicated)) = chosen.ok_or("no hardware adapter")?;
            let mut device: Option<ID3D12Device> = None;
            D3D12CreateDevice(&adapter, D3D_FEATURE_LEVEL_12_0, &mut device).map_err(err)?;
            let device = device.ok_or("no device")?;
            // Clocks held at the card's stable rate, so timestamps compare
            // (CountersAndQueries.md: development machines only; E_FAIL
            // without the SDK layers). Best effort.
            let stable = stable && device.SetStablePowerState(true).is_ok() && device.GetDeviceRemovedReason().is_ok();
            let caps = Caps::query(&device, vendor, device_id, dedicated);
            let queue: ID3D12CommandQueue = device
                .CreateCommandQueue(&D3D12_COMMAND_QUEUE_DESC { Type: D3D12_COMMAND_LIST_TYPE_DIRECT, ..Default::default() })
                .map_err(err)?;
            let allocator: ID3D12CommandAllocator =
                device.CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT).map_err(err)?;
            let list: ID3D12GraphicsCommandList =
                device.CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, &allocator, None).map_err(err)?;
            list.Close().map_err(err)?;
            let fence: ID3D12Fence = device.CreateFence(0, D3D12_FENCE_FLAG_NONE).map_err(err)?;
            let event = CreateEventW(None, false, false, None).map_err(err)?;
            let frequency = queue.GetTimestampFrequency().map_err(err)? as f64;
            let mut stamps: Option<ID3D12QueryHeap> = None;
            device
                .CreateQueryHeap(
                    &D3D12_QUERY_HEAP_DESC { Type: D3D12_QUERY_HEAP_TYPE_TIMESTAMP, Count: 2, NodeMask: 0 },
                    &mut stamps,
                )
                .map_err(err)?;
            let stamps = stamps.ok_or("no query heap")?;
            let stamps_back = committed(&device, D3D12_HEAP_TYPE_READBACK, &buffer_desc(16, D3D12_RESOURCE_FLAG_NONE), D3D12_RESOURCE_STATE_COPY_DEST)
                .map_err(err)?;
            let adapter: IDXGIAdapter3 = adapter.cast().map_err(err)?;
            let awake = crate::host::awake::start(&device, || true);
            Ok(Gpu {
                device,
                adapter,
                name,
                queue,
                allocator,
                list,
                fence,
                event,
                submitted: 0,
                stamps,
                stamps_back,
                frequency,
                debug,
                caps,
                stable,
                awake: std::sync::Mutex::new(awake),
            })
        }
    }

    /// What the benchmarks run on and the features they measure.
    pub(crate) fn banner(&self) {
        let c = &self.caps;
        println!(
            "GPU {} VendorId {:#06x} DeviceId {:#06x} DedicatedVideoMemory {} MiB SM {}.{} GPU_UPLOAD={} EnhancedBarriers={} TightAlignment tier {} StablePowerState={} debug layer {}",
            self.name,
            c.vendor,
            c.device,
            c.dedicated_mib,
            c.shader_model >> 4,
            c.shader_model & 0xf,
            c.gpu_upload,
            c.enhanced_barriers,
            c.tight_tier,
            self.stable,
            if self.debug { "on" } else { "off" }
        );
    }

    /// Stops keeping the card busy (after the measured runs).
    pub(crate) fn rest(&self) {
        let awake = self.awake.lock().unwrap_or_else(std::sync::PoisonError::into_inner).take();
        drop(awake);
    }

    /// The list, reset and open.
    pub(crate) fn begin(&self) -> &ID3D12GraphicsCommandList {
        // SAFETY: the previous submission was waited for ([`Gpu::run`]).
        unsafe {
            self.allocator.Reset().unwrap();
            self.list.Reset(&self.allocator, None).unwrap();
        }
        &self.list
    }

    /// Timestamp `i` (0 before the measured work, 1 after).
    pub(crate) fn stamp(&self, i: u32) {
        // SAFETY: an open list; a query of our heap.
        unsafe { self.list.EndQuery(&self.stamps, D3D12_QUERY_TYPE_TIMESTAMP, i) };
    }

    /// Closes the list, runs it and waits; the GPU milliseconds between
    /// the two timestamps (0 when the list took none).
    pub(crate) fn run(&mut self) -> f64 {
        // SAFETY: an open list of ours; the fence and event are ours.
        unsafe {
            self.list.ResolveQueryData(&self.stamps, D3D12_QUERY_TYPE_TIMESTAMP, 0, 2, &self.stamps_back, 0);
            self.list.Close().unwrap();
            self.queue.ExecuteCommandLists(&[Some(self.list.cast::<ID3D12CommandList>().unwrap())]);
            self.wait();
            let t = mapped(&self.stamps_back).cast::<u64>();
            let (a, b) = (t.read_volatile(), t.add(1).read_volatile());
            self.stamps_back.Unmap(0, None);
            b.saturating_sub(a) as f64 / self.frequency * 1e3
        }
    }

    /// Waits for everything sent to the queue.
    pub(crate) fn wait(&mut self) {
        self.submitted += 1;
        // SAFETY: our fence and event.
        unsafe {
            self.queue.Signal(&self.fence, self.submitted).unwrap();
            self.fence.SetEventOnCompletion(self.submitted, self.event).unwrap();
            WaitForSingleObject(self.event, INFINITE);
            if let Err(e) = self.device.GetDeviceRemovedReason() {
                panic!("device removed: {e}");
            }
        }
    }

    /// The debug layer's errors so far (none without the layer).
    pub(crate) fn errors(&self) -> Vec<String> {
        debug_errors(&self.device)
    }

    /// Local and non-local video memory the process uses now, in bytes.
    pub(crate) fn video_memory(&self) -> (u64, u64) {
        use windows::Win32::Graphics::Dxgi::{DXGI_MEMORY_SEGMENT_GROUP_LOCAL, DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL, DXGI_QUERY_VIDEO_MEMORY_INFO};
        let mut local = DXGI_QUERY_VIDEO_MEMORY_INFO::default();
        let mut non_local = DXGI_QUERY_VIDEO_MEMORY_INFO::default();
        // SAFETY: plain queries into our own structures.
        unsafe {
            let _ = self.adapter.QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &mut local);
            let _ = self.adapter.QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL, &mut non_local);
        }
        (local.CurrentUsage, non_local.CurrentUsage)
    }
}

/// The header every benchmark prints: adapter and whether the debug layer
/// is on.
pub(crate) fn header(what: &str, gpu: Option<&Gpu>) {
    match gpu {
        Some(g) => println!("{what} on {} (debug layer {})", g.name, if g.debug { "on" } else { "off" }),
        None => println!("{what} (CPU)"),
    }
}

/// Asserts the debug layer said nothing wrong, after printing what it said.
pub(crate) fn assert_clean(gpu: &Gpu) -> bool {
    gpu.rest();
    let errors = gpu.errors();
    for e in &errors {
        println!("  D3D12 debug layer: {e}");
    }
    if gpu.debug {
        println!("  debug layer: {} error(s)", errors.len());
    }
    errors.is_empty()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn stats_take_the_median_and_spread() {
        let s = stats(&[3.0, 1.0, 2.0, 5.0, 4.0]);
        assert_eq!((s.median, s.min, s.max), (3.0, 1.0, 5.0));
        assert!((s.spread_pct - 400.0 / 3.0).abs() < 1e-9);
        assert_eq!(stats(&[2.0, 4.0]).median, 3.0);
        assert_eq!(stats(&[]).median, 0.0);
    }

    #[test]
    fn lines_follow_the_schema() {
        let l = line("gpu", "x", "gpu", 2.0, 1.0, "ms", 3.5, true, "a note");
        assert_eq!(
            l,
            "BENCH suite=gpu name=x kind=gpu baseline=2.0000 candidate=1.0000 unit=ms delta_pct=-50.00 \
             spread_pct=3.50 ok=true note=a_note"
        );
        assert!(line("s", "n", "cpu", 0.0, 0.0, "ms", 0.0, false, "").ends_with("delta_pct=+0.00 spread_pct=0.00 ok=false note=none"));
    }

    #[test]
    fn alternation_runs_both_sides_equally() {
        let mut order = Vec::new();
        let (b, c) = alternate(1, 4, |side| {
            order.push(side);
            u8::from(side)
        });
        assert_eq!((b.len(), c.len()), (4, 4));
        assert!(b.iter().all(|&x| x == 0) && c.iter().all(|&x| x == 1));
        assert_eq!(order, [false, true, false, true, true, false, false, true, true, false]);
    }
}
