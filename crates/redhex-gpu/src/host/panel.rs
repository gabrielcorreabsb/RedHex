//! Diagnostics: the run's numbers on the picture (`REDHEX_PANEL=1`; off by
//! default; F3 shows and hides it while our window has the focus): a sleek
//! dark HUD in the upper left corner with large coloured FPS, live frame-time
//! graph, GPU/VRAM/RAM stats and per-core CPU bars, so that a screenshot
//! carries them. Made again twice a second from the counters of the frame-rate
//! line, memory and textures; a frame itself only copies the box out of a
//! buffer in the card's memory onto the swap chain's buffer.
//!
//! F3 steps through hidden, the HUD, and the HUD with a debug page beside it
//! (the card's budget and the texture lines, black and blurry textures,
//! pipelines, commit). F4 (without Alt), shown or not, writes a `MARK` line
//! with those numbers to the log, so a moment seen on screen (a stain, a
//! black wall) can be found in it again.

use std::collections::VecDeque;
use std::sync::OnceLock;
use std::sync::atomic::{AtomicBool, AtomicU8, AtomicU64, Ordering};
use std::time::{Duration, Instant};

use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;
use windows_sys::Win32::UI::Input::KeyboardAndMouse::{GetAsyncKeyState, VK_F3, VK_F4, VK_MENU};
use windows_sys::Win32::UI::WindowsAndMessaging::{GetForegroundWindow, GetWindowThreadProcessId};

use super::{Host, HostList, transition};

/// How often the overlay redraws its buffer.
const EVERY: Duration = Duration::from_millis(250);

/// Base 5x7 glyph bitmap size.
const GLYPH: (u32, u32) = (5, 7);

/// Logical canvas dimensions (1x at <=1600p, 2x at 4K).
const BASE_W: u32 = 570;
const BASE_H: u32 = 120;

/// Logical dimensions of the automatic shader-compilation banner.
const BANNER_W: u32 = 480;
const BANNER_H: u32 = 56;

/// How many recent frames the live frame-time graph keeps.
const HISTORY: usize = 172;

/// The texts are put into one of these in turn: the card reads the others,
/// at most a second old.
const UPLOADS: usize = 4;

// Palette (sRGB 0..255).
const BG: [u8; 3] = [14, 14, 16];
/// Monitoring-overlay text colours: names, values, FPS label.
const CYAN: [u8; 3] = [120, 220, 230];
const ORANGE_T: [u8; 3] = [245, 140, 50];
const PINK: [u8; 3] = [240, 90, 160];
const BAR_BG: [u8; 3] = [38, 38, 42];
const WHITE: [u8; 3] = [236, 236, 238];
const MUTED: [u8; 3] = [150, 150, 156];
/// AMD red marks the good state (was green); slower frames darker red, spikes gray.
const YELLOW: [u8; 3] = [196, 62, 66];
const ORANGE: [u8; 3] = [140, 46, 50];

fn asked() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| crate::switch::on("REDHEX_PANEL"))
}

/// What is shown now: 0 nothing, 1 the HUD, 2 the HUD and the debug page.
fn mode() -> &'static AtomicU8 {
    static MODE: OnceLock<AtomicU8> = OnceLock::new();
    MODE.get_or_init(|| AtomicU8::new(u8::from(asked())))
}

/// The mode after an F3: hidden -> HUD -> HUD and debug page -> hidden.
const fn next_mode(mode: u8) -> u8 {
    (mode + 1) % 3
}

/// Whether the HUD is shown now.
fn shown() -> bool {
    mode().load(Ordering::Relaxed) > 0
}

/// Whether the debug page is shown now.
fn debug_shown() -> bool {
    mode().load(Ordering::Relaxed) == 2
}

/// `key` went down since the last call with `down`, with one of our windows
/// in front.
fn key_pressed(key: u16, down: &AtomicBool) -> bool {
    // SAFETY: a plain query.
    let now = unsafe { GetAsyncKeyState(i32::from(key)) } < 0;
    if down.swap(now, Ordering::Relaxed) || !now {
        return false;
    }
    let mut process = 0;
    // SAFETY: plain queries; room for the answer.
    unsafe { GetWindowThreadProcessId(GetForegroundWindow(), &mut process) };
    process == std::process::id()
}

/// F3 was pressed since the last call.
fn pressed() -> bool {
    static DOWN: AtomicBool = AtomicBool::new(false);
    key_pressed(VK_F3, &DOWN)
}

/// F4 without Alt (Alt+F4 closes the window) was pressed since the last call.
fn mark_pressed() -> bool {
    static DOWN: AtomicBool = AtomicBool::new(false);
    // SAFETY: a plain query.
    key_pressed(VK_F4, &DOWN) && unsafe { GetAsyncKeyState(i32::from(VK_MENU)) } >= 0
}

/// Marks written since the start.
static MARKS: AtomicU64 = AtomicU64::new(0);

/// How long the overlay shows the number of a mark just written.
const MARK_SHOWN: Duration = Duration::from_secs(3);

/// Seven rows of five dots, the leftmost the highest bit.
#[rustfmt::skip]
const fn glyph(c: u8) -> [u8; 7] {
    match c {
        b'0' => [0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110],
        b'1' => [0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
        b'2' => [0b01110, 0b10001, 0b00001, 0b00110, 0b01000, 0b10000, 0b11111],
        b'3' => [0b11110, 0b00001, 0b00001, 0b01110, 0b00001, 0b00001, 0b11110],
        b'4' => [0b00010, 0b00110, 0b01010, 0b10010, 0b11111, 0b00010, 0b00010],
        b'5' => [0b11111, 0b10000, 0b11110, 0b00001, 0b00001, 0b10001, 0b01110],
        b'6' => [0b00110, 0b01000, 0b10000, 0b11110, 0b10001, 0b10001, 0b01110],
        b'7' => [0b11111, 0b00001, 0b00010, 0b00010, 0b00100, 0b00100, 0b00100],
        b'8' => [0b01110, 0b10001, 0b10001, 0b01110, 0b10001, 0b10001, 0b01110],
        b'9' => [0b01110, 0b10001, 0b10001, 0b01111, 0b00001, 0b00010, 0b01100],
        b'A' => [0b00100, 0b01010, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001],
        b'B' => [0b11110, 0b10001, 0b10001, 0b11110, 0b10001, 0b10001, 0b11110],
        b'C' => [0b01111, 0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b01111],
        b'D' => [0b11110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b11110],
        b'E' => [0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b11111],
        b'F' => [0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b10000],
        b'G' => [0b01111, 0b10000, 0b10000, 0b10011, 0b10001, 0b10001, 0b01111],
        b'H' => [0b10001, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001],
        b'I' => [0b01110, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
        b'J' => [0b00111, 0b00010, 0b00010, 0b00010, 0b00010, 0b10010, 0b01100],
        b'K' => [0b10001, 0b10010, 0b10100, 0b11000, 0b10100, 0b10010, 0b10001],
        b'L' => [0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b11111],
        b'M' => [0b10001, 0b11011, 0b10101, 0b10101, 0b10001, 0b10001, 0b10001],
        b'N' => [0b10001, 0b11001, 0b11001, 0b10101, 0b10011, 0b10011, 0b10001],
        b'O' => [0b01110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110],
        b'P' => [0b11110, 0b10001, 0b10001, 0b11110, 0b10000, 0b10000, 0b10000],
        b'Q' => [0b01110, 0b10001, 0b10001, 0b10001, 0b10101, 0b10010, 0b01101],
        b'R' => [0b11110, 0b10001, 0b10001, 0b11110, 0b10100, 0b10010, 0b10001],
        b'S' => [0b01111, 0b10000, 0b10000, 0b01110, 0b00001, 0b00001, 0b11110],
        b'T' => [0b11111, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100],
        b'U' => [0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110],
        b'V' => [0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01010, 0b00100],
        b'W' => [0b10001, 0b10001, 0b10001, 0b10101, 0b10101, 0b11011, 0b10001],
        b'X' => [0b10001, 0b10001, 0b01010, 0b00100, 0b01010, 0b10001, 0b10001],
        b'Y' => [0b10001, 0b10001, 0b01010, 0b00100, 0b00100, 0b00100, 0b00100],
        b'Z' => [0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b10000, 0b11111],
        b'.' => [0, 0, 0, 0, 0, 0b01100, 0b01100],
        b'/' => [0b00001, 0b00010, 0b00010, 0b00100, 0b01000, 0b01000, 0b10000],
        b'-' => [0, 0, 0, 0b11111, 0, 0, 0],
        b'>' => [0b10000, 0b01000, 0b00100, 0b00010, 0b00100, 0b01000, 0b10000],
        b'|' => [0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100],
        b'%' => [0b11001, 0b11010, 0b00010, 0b00100, 0b01000, 0b01011, 0b10011],
        b':' => [0, 0b00100, 0b00100, 0, 0b00100, 0b00100, 0],
        b' ' => [0; 7],
        _ => [0b11111, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b11111],
    }
}

/// Corner where the HUD box is copied (`REDHEX_PANEL_POS=top-right|top-left|bottom-right|bottom-left`).
/// Defaults to `top-right` so the overlay never obscures top-left quest objectives.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Corner {
    TopRight,
    TopLeft,
    BottomRight,
    BottomLeft,
}

fn corner() -> Corner {
    static CORNER: OnceLock<Corner> = OnceLock::new();
    *CORNER.get_or_init(|| {
        let v = std::env::var("REDHEX_PANEL_POS").unwrap_or_default();
        match v.trim().to_ascii_lowercase().as_str() {
            "top-right" | "tr" | "right" => Corner::TopRight,
            "bottom-right" | "br" => Corner::BottomRight,
            "bottom-left" | "bl" => Corner::BottomLeft,
            _ => Corner::TopLeft,
        }
    })
}

fn panel_origin(corner: Corner, screen: (u32, u32), box_size: (u32, u32)) -> (u32, u32) {
    let w = box_size.0.min(screen.0);
    let h = box_size.1.min(screen.1);
    match corner {
        Corner::TopLeft => (0, 0),
        Corner::TopRight => (screen.0.saturating_sub(w), 0),
        Corner::BottomLeft => (0, screen.1.saturating_sub(h)),
        Corner::BottomRight => (screen.0.saturating_sub(w), screen.1.saturating_sub(h)),
    }
}

/// The box's size in pixels.
const fn size(scale: u32) -> (u32, u32) {
    (BASE_W * scale, BASE_H * scale)
}

/// Integer scale for the swap-chain height: 1x up to 1440p, 2x at 4K.
fn scale(height: u32) -> u32 {
    if height >= 1800 { 2 } else { 1 }
}

/// Bytes per pixel for a supported swap-chain format.
fn bpp(format: DXGI_FORMAT) -> Option<usize> {
    match format {
        DXGI_FORMAT_R8G8B8A8_UNORM | DXGI_FORMAT_B8G8R8A8_UNORM | DXGI_FORMAT_R10G10B10A2_UNORM => Some(4),
        DXGI_FORMAT_R16G16B16A16_FLOAT => Some(8),
        _ => None,
    }
}

/// IEEE 754 binary16 encoding for a non-negative float in `[0, 1]`.
fn f32_to_f16(v: f32) -> u16 {
    let bits = v.to_bits();
    let exp = ((bits >> 23) & 0xff) as i32 - 127;
    let mant = bits & 0x7f_ffff;
    if exp < -14 {
        return 0;
    }
    let h_exp = ((exp + 15).clamp(0, 31) as u16) << 10;
    let h_mant = (mant >> 13) as u16;
    h_exp | h_mant
}

/// Encodes an RGB colour into `dst` (length == `bpp(format)`).
fn encode(format: DXGI_FORMAT, [r, g, b]: [u8; 3], dst: &mut [u8]) {
    match format {
        DXGI_FORMAT_R8G8B8A8_UNORM => dst[..4].copy_from_slice(&[r, g, b, 0xFF]),
        DXGI_FORMAT_B8G8R8A8_UNORM => dst[..4].copy_from_slice(&[b, g, r, 0xFF]),
        DXGI_FORMAT_R10G10B10A2_UNORM => {
            let r10 = (u32::from(r) * 1023 / 255) & 0x3FF;
            let g10 = (u32::from(g) * 1023 / 255) & 0x3FF;
            let b10 = (u32::from(b) * 1023 / 255) & 0x3FF;
            let word = r10 | (g10 << 10) | (b10 << 20) | (0x3 << 30);
            dst[..4].copy_from_slice(&word.to_le_bytes());
        }
        DXGI_FORMAT_R16G16B16A16_FLOAT => {
            let to_h = |c: u8| {
                let s = f32::from(c) / 255.0;
                // Linearize roughly for HDR/scRGB swap chains.
                f32_to_f16(s * s)
            };
            dst[0..2].copy_from_slice(&to_h(r).to_le_bytes());
            dst[2..4].copy_from_slice(&to_h(g).to_le_bytes());
            dst[4..6].copy_from_slice(&to_h(b).to_le_bytes());
            dst[6..8].copy_from_slice(&0x3C00u16.to_le_bytes());
        }
        _ => {}
    }
}

/// Simple RGB software canvas in logical coordinates (`BASE_W x BASE_H`).
struct Canvas {
    w: usize,
    h: usize,
    rgb: Vec<[u8; 3]>,
}

impl Canvas {
    fn new(w: u32, h: u32, fill: [u8; 3]) -> Canvas {
        Canvas { w: w as usize, h: h as usize, rgb: vec![fill; (w * h) as usize] }
    }

    fn rect(&mut self, x: u32, y: u32, w: u32, h: u32, color: [u8; 3]) {
        let x1 = (x + w).min(self.w as u32) as usize;
        let y1 = (y + h).min(self.h as u32) as usize;
        for yy in (y as usize).min(y1)..y1 {
            self.rgb[yy * self.w + (x as usize).min(x1)..yy * self.w + x1].fill(color);
        }
    }

    fn border(&mut self, x: u32, y: u32, w: u32, h: u32, color: [u8; 3]) {
        if w == 0 || h == 0 {
            return;
        }
        self.rect(x, y, w, 1, color);
        self.rect(x, y + h - 1, w, 1, color);
        self.rect(x, y, 1, h, color);
        self.rect(x + w - 1, y, 1, h, color);
    }

    /// Draws `text` at `(x, y)` with integer glyph pixel size `px` (`2` => 10x14).
    /// Returns the ending `x` coordinate.
    fn text(&mut self, mut x: u32, y: u32, px: u32, color: [u8; 3], text: &str) -> u32 {
        let step = (GLYPH.0 + 1) * px;
        for ch in text.bytes() {
            let bits = glyph(ch.to_ascii_uppercase());
            for (row, &mask) in bits.iter().enumerate() {
                if mask == 0 {
                    continue;
                }
                for col in 0..GLYPH.0 {
                    if (mask >> (GLYPH.0 - 1 - col)) & 1 != 0 {
                        self.rect(x + col * px, y + row as u32 * px, px, px, color);
                    }
                }
            }
            x += step;
        }
        x
    }

    /// Packs the logical canvas scaled by `scale` into swap-chain bytes.
    fn pack(&self, scale: u32, format: DXGI_FORMAT, pitch: usize) -> Vec<u8> {
        let bytes = bpp(format).unwrap_or(4);
        let s = scale as usize;
        let out_h = self.h * s;
        let mut out = vec![0u8; pitch * out_h];
        let mut enc = [0u8; 8];
        for y in 0..self.h {
            let top = (y * s) * pitch;
            for x in 0..self.w {
                encode(format, self.rgb[y * self.w + x], &mut enc[..bytes]);
                for i in 0..s {
                    let at = top + (x * s + i) * bytes;
                    out[at..at + bytes].copy_from_slice(&enc[..bytes]);
                }
            }
            for i in 1..s {
                out.copy_within(top..top + pitch, top + i * pitch);
            }
        }
        out
    }
}

/// Private committed bytes of the current process.
fn process_private_bytes() -> u64 {
    use windows_sys::Win32::System::ProcessStatus::{K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS};
    use windows_sys::Win32::System::Threading::GetCurrentProcess;
    let mut c = PROCESS_MEMORY_COUNTERS {
        cb: size_of::<PROCESS_MEMORY_COUNTERS>() as u32,
        ..Default::default()
    };
    // SAFETY: our own process and a sized structure.
    unsafe { K32GetProcessMemoryInfo(GetCurrentProcess(), &mut c, c.cb) };
    c.PagefileUsage as u64
}

/// CPU brand name from CPUID (`0x80000002..=0x80000004`), trimmed.
fn cpu_name() -> &'static str {
    static NAME: OnceLock<String> = OnceLock::new();
    NAME.get_or_init(|| {
        #[cfg(target_arch = "x86_64")]
        {
            let mut raw = [0u8; 48];
            for (i, leaf) in (0x8000_0002u32..=0x8000_0004).enumerate() {
                let r = std::arch::x86_64::__cpuid(leaf);
                raw[i * 16..i * 16 + 4].copy_from_slice(&r.eax.to_le_bytes());
                raw[i * 16 + 4..i * 16 + 8].copy_from_slice(&r.ebx.to_le_bytes());
                raw[i * 16 + 8..i * 16 + 12].copy_from_slice(&r.ecx.to_le_bytes());
                raw[i * 16 + 12..i * 16 + 16].copy_from_slice(&r.edx.to_le_bytes());
            }
            let s = String::from_utf8_lossy(&raw);
            let clean = s
                .trim_matches(|c: char| c == '\0' || c.is_whitespace())
                .replace("8-Core Processor", "")
                .replace("16-Core Processor", "")
                .replace("12-Core Processor", "")
                .replace("6-Core Processor", "")
                .replace("Processor", "");
            clean.split_whitespace().collect::<Vec<_>>().join(" ")
        }
        #[cfg(not(target_arch = "x86_64"))]
        {
            "CPU".to_owned()
        }
    })
}

/// Name and dedicated capacity of the adapter used for this sample.
fn gpu_info(host: &Host) -> (String, Option<u64>) {
    let Some(adapter) = host.adapter.as_ref() else {
        return ("GPU".to_owned(), None);
    };
    // SAFETY: plain DXGI descriptor query.
    let Ok(desc) = (unsafe { adapter.GetDesc1() }) else {
        return ("GPU".to_owned(), None);
    };
    let end = desc.Description.iter().position(|&c| c == 0).unwrap_or(desc.Description.len());
    let name = String::from_utf16_lossy(&desc.Description[..end]).trim().to_owned();
    (if name.is_empty() { "GPU".to_owned() } else { name }, Some(desc.DedicatedVideoMemory as u64))
}

/// System RAM: `(used_phys, total_phys, used_commit, total_commit)` in bytes.
fn system_memory() -> (u64, u64, u64, u64) {
    use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};
    // SAFETY: plain sized query.
    let mut m: MEMORYSTATUSEX = unsafe { std::mem::zeroed() };
    m.dwLength = size_of::<MEMORYSTATUSEX>() as u32;
    if unsafe { GlobalMemoryStatusEx(&mut m) } == 0 {
        return (0, 0, 0, 0);
    }
    (
        m.ullTotalPhys.saturating_sub(m.ullAvailPhys),
        m.ullTotalPhys,
        m.ullTotalPageFile.saturating_sub(m.ullAvailPageFile),
        m.ullTotalPageFile,
    )
}

/// The PC's memory as `32GB DDR5-6000`: installed size, the modules' type and
/// the speed they run at, as Task Manager shows it (SMBIOS memory devices: the
/// configured speed, else the rated one). What is not known is left out.
fn ram_name() -> &'static str {
    use windows_sys::Win32::System::SystemInformation::{GetPhysicallyInstalledSystemMemory, GetSystemFirmwareTable};
    static NAME: OnceLock<String> = OnceLock::new();
    NAME.get_or_init(|| {
        let mut kb = 0u64;
        // SAFETY: a plain query into our variable.
        let gb = if unsafe { GetPhysicallyInstalledSystemMemory(&mut kb) } != 0 { (kb as f64 / 1_048_576.0).round() as u64 } else { 0 };
        const RSMB: u32 = 0x5253_4D42;
        // SAFETY: a size query, then the table into a buffer of that size.
        let size = unsafe { GetSystemFirmwareTable(RSMB, 0, std::ptr::null_mut(), 0) };
        let mut raw = vec![0u8; size as usize];
        let got = if size > 8 { unsafe { GetSystemFirmwareTable(RSMB, 0, raw.as_mut_ptr(), size) } } else { 0 };
        // The table follows an 8-byte header (`RawSMBIOSData`).
        let (kind, speed) = if got > 8 { memory_from_smbios(&raw[8..got.min(size) as usize]) } else { (None, 0) };
        let size = if gb > 0 { format!("{gb}GB") } else { String::new() };
        let text = match (kind, speed) {
            (Some(k), 1..) => format!("{size} {k}-{speed}"),
            (Some(k), 0) => format!("{size} {k}"),
            (None, 1..) => format!("{size} RAM {speed}MT/S"),
            (None, 0) => format!("{size} RAM"),
        };
        text.trim().to_owned()
    })
}

/// The memory devices (SMBIOS type 17) of a raw SMBIOS table: their type's
/// name and the highest speed in MT/s (configured where given, else rated).
fn memory_from_smbios(table: &[u8]) -> (Option<&'static str>, u32) {
    let (mut kind, mut speed) = (None, 0u32);
    let mut at = 0usize;
    while at + 4 <= table.len() {
        let (ty, len) = (table[at], usize::from(table[at + 1]));
        if len < 4 || at + len > table.len() {
            break;
        }
        let f = &table[at..at + len];
        let word = |o: usize| f.get(o..o + 2).map(|b| u16::from_le_bytes([b[0], b[1]]));
        let dword = |o: usize| f.get(o..o + 4).map(|b| u32::from_le_bytes([b[0], b[1], b[2], b[3]]));
        // Speed fields: 0 unknown, 0xFFFF the extended dword instead.
        let mts = |o: usize, ext: usize| match word(o) {
            Some(0xFFFF) => dword(ext).unwrap_or(0),
            Some(v) => u32::from(v),
            None => 0,
        };
        if ty == 17 && word(0x0C).is_some_and(|size| size != 0) {
            kind = kind.or(match f.get(0x12) {
                Some(0x18) => Some("DDR3"),
                Some(0x1A) => Some("DDR4"),
                Some(0x1D) => Some("LPDDR3"),
                Some(0x1E) => Some("LPDDR4"),
                Some(0x22) => Some("DDR5"),
                Some(0x23) => Some("LPDDR5"),
                _ => None,
            });
            let configured = mts(0x20, 0x58);
            speed = speed.max(if configured > 0 { configured } else { mts(0x15, 0x54) });
        }
        if ty == 127 {
            break;
        }
        // The structure's strings follow it, ended by two zero bytes.
        let mut end = at + len;
        while end + 1 < table.len() && (table[end], table[end + 1]) != (0, 0) {
            end += 1;
        }
        at = end + 2;
    }
    (kind, speed)
}

/// Per-logical-CPU utilization tracker via `NtQuerySystemInformation(8)`.
#[derive(Default)]
struct CpuMeter {
    prev: Vec<(i64, i64)>,
    total_pct: f32,
    cores_pct: Vec<f32>,
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct SysProcPerfInfo {
    idle: i64,
    kernel: i64,
    user: i64,
    dpc: i64,
    interrupt: i64,
    interrupt_count: u32,
    _pad: u32,
}

impl CpuMeter {
    fn sample(&mut self) {
        use windows_sys::Win32::System::LibraryLoader::{GetModuleHandleA, GetProcAddress};
        type NtQuery = unsafe extern "system" fn(u32, *mut u8, u32, *mut u32) -> i32;
        static FN: OnceLock<Option<NtQuery>> = OnceLock::new();
        let query = *FN.get_or_init(|| {
            // SAFETY: querying ntdll export by name.
            unsafe {
                let ntdll = GetModuleHandleA(c"ntdll.dll".as_ptr().cast());
                if ntdll.is_null() {
                    return None;
                }
                let p = GetProcAddress(ntdll, c"NtQuerySystemInformation".as_ptr().cast())?;
                Some(std::mem::transmute::<unsafe extern "system" fn() -> isize, NtQuery>(p))
            }
        });
        let Some(query) = query else { return };
        let n = std::thread::available_parallelism().map_or(8, |n| n.get()).min(64);
        let mut buf = vec![SysProcPerfInfo::default(); n];
        let mut ret = 0u32;
        // SystemProcessorPerformanceInformation = 8.
        // SAFETY: querying SystemProcessorPerformanceInformation into sized buffer.
        let status = unsafe {
            query(8, buf.as_mut_ptr().cast(), (buf.len() * size_of::<SysProcPerfInfo>()) as u32, &mut ret)
        };
        if status < 0 {
            return;
        }
        let count = (ret as usize / size_of::<SysProcPerfInfo>()).min(buf.len());
        if count == 0 {
            return;
        }
        let now: Vec<(i64, i64)> = buf[..count].iter().map(|p| (p.idle, p.kernel + p.user)).collect();
        if self.prev.len() == count {
            self.cores_pct.clear();
            let mut sum = 0.0f32;
            for (&(pi, pt), &(ni, nt)) in self.prev.iter().zip(&now) {
                let busy = busy_pct((pi, pt), (ni, nt));
                self.cores_pct.push(busy);
                sum += busy;
            }
            self.total_pct = sum / count as f32;
        }
        self.prev = now;
    }
}

/// The counters read for it. They grow, and go back to 0 with the frame-rate
/// line (right behind a look of ours).
#[derive(Clone, Copy, Default)]
struct Counters([u64; COUNTERS]);

const COUNTERS: usize = 14;

impl Counters {
    fn now() -> Counters {
        use super::{CARD_CLOCK_US, COPY_BACK, PREPARING, SUBMISSION_US};
        let get = |a: &std::sync::atomic::AtomicU64| a.load(Ordering::Relaxed);
        #[cfg(feature = "diagnostics")]
        let record_ns = crate::copystat::peek(crate::copystat::C::RecordNs);
        #[cfg(not(feature = "diagnostics"))]
        let record_ns = 0;
        Counters([
            super::worked(),
            get(&CARD_CLOCK_US[0]),
            get(&CARD_CLOCK_US[1]),
            get(&CARD_CLOCK_US[2]),
            get(&PREPARING[3]),
            get(&COPY_BACK[0]),
            get(&COPY_BACK[1]),
            get(&crate::shadow::CARD_STATS[0]),
            crate::draw::dropped_now(),
            record_ns,
            crate::draw::drawn(),
            // 11-13: the waits for the card, for the swap chain's latency
            // object, and DirectStorage's bytes (the debug page's last row).
            get(&SUBMISSION_US[1]),
            get(&crate::rhi_stats::LATENCY_WAIT_US),
            crate::rhi_stats::dstorage_now().1,
        ])
    }

    /// What came since `before`, per frame.
    fn since(self, before: Counters, frames: f64) -> [f64; COUNTERS] {
        let mut out = [0.0; COUNTERS];
        for (i, out) in out.iter_mut().enumerate() {
            let (was, is) = (before.0[i], self.0[i]);
            *out = if is >= was { is - was } else { is } as f64 / frames;
        }
        out
    }
}

/// Snapshot of data rendered onto the HUD canvas.
// Not every field is drawn (the snapshot is the overlay's data, the paint picks).
#[allow(dead_code)]
struct Snapshot {
    fps: f64,
    fg_mode: u8,
    fg_enabled: bool,
    fg_out_fps: Option<f64>,
    /// Frame generation loaded (3, 4 ML), 0 none.
    fg_loaded: u8,
    /// The PC upscaler (FSR major version, 0 none) and its last upscale.
    fsr_version: u8,
    render_size: [u32; 2],
    output_size: [u32; 2],
    frame_ms: f64,
    gpu_ms: f64,
    gpu_pct: u32,
    submit_ms: f64,
    low1_fps: f64,
    max_ms: f64,
    draws: u64,
    dropped: u64,
    width: u32,
    height: u32,
    gpu_name: String,
    // Byte counts. A failed query is distinct from a measured zero.
    vram_local: Option<(u64, u64)>, // process usage, OS budget
    vram_dedicated: Option<u64>,    // adapter capacity
    vram_shared: Option<u64>,       // process non-local usage
    vram_rt_gb: f64,
    vram_tex_gb: f64,
    vram_buf_gb: f64,
    vram_bvh_gb: f64,
    vram_other: Option<u64>,
    cpu_name: String,
    ram_name: String,
    cpu_pct: f32,
    cores_pct: Vec<f32>,
    proc_ram_gb: f64,
    sys_ram_used_gb: f64,
    sys_ram_total_gb: f64,
    sys_commit_gb: f64,
    history_ms: Vec<f32>,
    /// Per frame of `history_ms`, what happened in it ([`EVENT_BLACK`] ...).
    events: Vec<u8>,
    /// A mark just written (F4): its number, shown for [`MARK_SHOWN`].
    mark: Option<u64>,
}

/// In a frame textures went black for want of room (`null_no_room` grew).
const EVENT_BLACK: u8 = 1;
/// In a frame textures were refused for want of room.
const EVENT_REFUSED: u8 = 2;
/// In a frame pipelines were being compiled.
const EVENT_COMPILING: u8 = 4;

/// The tick drawn over the frame-time line for a frame's events, the worst
/// first: black textures, then refusals, then compiling; `None`: nothing.
fn event_color(events: u8) -> Option<[u8; 3]> {
    if events & EVENT_BLACK != 0 {
        Some(PINK)
    } else if events & EVENT_REFUSED != 0 {
        Some(ORANGE_T)
    } else if events & EVENT_COMPILING != 0 {
        Some(CYAN)
    } else {
        None
    }
}

/// Totals since the start that the debug page and the marks read.
#[derive(Clone, Copy, Default, Debug, PartialEq)]
struct TexTotals {
    /// Slots shown black for want of room (`TEX_HEALTH` `null_no_room`).
    black: u64,
    /// Tries refused for want of room (`refused_no_room`).
    refused: u64,
    /// First uploads made without their largest levels (blurry).
    blurry: u64,
    /// Blurry copies given their levels back.
    back: u64,
    /// Textures found changed after their upload with nothing to tell.
    changed: u64,
    /// Refusals not made blurry, by `crate::draw::NotReduced`.
    not_blurry: [u64; 6],
}

impl TexTotals {
    fn now() -> TexTotals {
        let get = |a: &AtomicU64| a.load(Ordering::Relaxed);
        let health = &crate::descriptor::host::TEX_HEALTH;
        let reduced = &crate::resource::REDUCED_COUNTS;
        TexTotals {
            black: get(&health[2]),
            refused: get(&health[4]),
            blurry: get(&reduced[0]),
            back: get(&reduced[1]),
            changed: get(&crate::draw::HEAP_TEXTURES_RECHECKED[1]),
            not_blurry: crate::draw::NOT_REDUCED.each_ref().map(get),
        }
    }

    /// Per second since `before`, `seconds` ago: black, blurry, back,
    /// refused, changed.
    fn rates(self, before: TexTotals, seconds: f64) -> [f64; 5] {
        let per = |is: u64, was: u64| is.saturating_sub(was) as f64 / seconds.max(0.001);
        [
            per(self.black, before.black),
            per(self.blurry, before.blurry),
            per(self.back, before.back),
            per(self.refused, before.refused),
            per(self.changed, before.changed),
        ]
    }

    /// The shares, in percent, of the reasons refusals were not made blurry.
    fn not_blurry_shares(&self) -> [u32; 6] {
        let all: u64 = self.not_blurry.iter().sum();
        self.not_blurry.map(|n| (n * 100).checked_div(all).unwrap_or(0) as u32)
    }
}

/// What the debug page shows, made with the HUD's snapshot.
#[derive(Clone, Debug)]
struct DebugPage {
    /// `SERIES S 16GB KEEP 91 ROOM 97 TR 1A2B3C4D`.
    stamp: String,
    keep_pct: u64,
    /// The textures' line now (three points lower while the PC's memory is short).
    room_pct: u64,
    used: Option<u64>,
    budget: Option<u64>,
    /// The budget DXGI gave at the start.
    first_budget: u64,
    /// The card's use as the textures' line counts it (with the room kept
    /// for card copies of buffers and render targets).
    counted: Option<u64>,
    room: bool,
    tex: u64,
    buf: u64,
    rt: u64,
    other: Option<u64>,
    shared: Option<u64>,
    totals: TexTotals,
    /// Per second: black, blurry, back, refused, changed unnoticed.
    rates: [f64; 5],
    making: u64,
    dropped_per_frame: f64,
    commit_free: u64,
    pressure: u8,
    marks: u64,
    mark: Option<u64>,
    /// Texture read feedback: slots parked, woken, MiB behind parked slots (`None`: off).
    feedback: Option<[u64; 3]>,
    /// Dominant dropped-draw reason and cumulative count (`None`: zero dropped).
    dropped_top: Option<(&'static str, u64)>,
    /// The RHI per frame: ms waited for the card (sync stalls), ms copying
    /// back what shaders wrote, ms waited for the swap chain's latency object
    /// (`REDHEX_WAITABLE_SWAPCHAIN`); DirectStorage's requests pending now
    /// and its MB/s.
    sync_ms: f64,
    back_ms: f64,
    latency_ms: f64,
    ds_pending: u64,
    ds_mb_s: f64,
}

/// The stamp a screenshot of the debug page carries: console, VRAM tier,
/// the textures' lines and the shader translator.
fn stamp(console: &str, tier: &str, keep: u64, room: u64, translator: &str) -> String {
    let console = console.strip_prefix("Xbox ").unwrap_or(console);
    // (No `+` among the overlay's characters: `24GB+` reads `24GB`.)
    let tier = tier.trim_end_matches('+');
    format!("{console} {tier} KEEP {keep} ROOM {room} TR {}", &translator[..translator.len().min(8)]).to_ascii_uppercase()
}

/// A count in at most five characters: `950`, `18K`, `1.9M`.
fn compact(n: f64) -> String {
    match n {
        n if n >= 9_950_000.0 => format!("{:.0}M", n / 1e6),
        n if n >= 999_500.0 => format!("{:.1}M", n / 1e6),
        n if n >= 9_950.0 => format!("{:.0}K", n / 1e3),
        n => format!("{:.0}", n.max(0.0)),
    }
}

/// Where the debug page goes: right under the HUD at the top of the
/// screen, right over it at the bottom.
fn debug_origin(corner: Corner, hud: (u32, u32, u32, u32), page: (u32, u32), screen: (u32, u32)) -> (u32, u32) {
    let (x, y, _, h) = hud;
    let x = x.min(screen.0.saturating_sub(page.0));
    match corner {
        Corner::TopLeft | Corner::TopRight => (x, (y + h).min(screen.1.saturating_sub(page.1))),
        Corner::BottomLeft | Corner::BottomRight => (x, y.saturating_sub(page.1)),
    }
}

/// The smallest box holding both.
fn union(a: (u32, u32, u32, u32), b: (u32, u32, u32, u32)) -> (u32, u32, u32, u32) {
    let (x, y) = (a.0.min(b.0), a.1.min(b.1));
    let (r, bottom) = ((a.0 + a.2).max(b.0 + b.2), (a.1 + a.3).max(b.1 + b.3));
    (x, y, r - x, bottom - y)
}

fn gib(bytes: u64) -> f64 {
    bytes as f64 / (1u64 << 30) as f64
}

fn display_gib(bytes: Option<u64>) -> String {
    bytes.map_or_else(|| "N/A".to_owned(), |n| format!("{:.1}", gib(n)))
}





fn trunc(s: &str, max: usize) -> String {
    if s.len() <= max { s.to_owned() } else { s[..max].to_owned() }
}

/// A processor's or card's full model name without the decorations that only
/// take room: `(R)`, `(TM)`, `CPU @ 2.90GHz`, `8-Core Processor`, `w/ Radeon
/// Graphics`, extra spaces. `AMD Ryzen 7 9800X3D 8-Core Processor` ->
/// `AMD RYZEN 7 9800X3D`; `Intel(R) Core(TM) i5-10400F CPU @ 2.90GHz` ->
/// `INTEL CORE I5-10400F`.
fn short_name(name: &str) -> String {
    let mut n = name.replace("(R)", "").replace("(r)", "").replace("(TM)", "").replace("(tm)", "");
    for cut in [" CPU @", " @ ", " with Radeon", " w/ Radeon", " Processor"] {
        if let Some(i) = n.find(cut) {
            n.truncate(i);
        }
    }
    let words: Vec<&str> = n.split_whitespace().filter(|w| !(w.ends_with("-Core") || w.ends_with("-core"))).collect();
    words.join(" ").to_ascii_uppercase()
}

/// Frame generation for the overlay: `FG:ON 4 ML 64FPS` while it doubles
/// frames, `FG WAITING` when loaded but not running yet, `FG:OFF` otherwise.
fn fg_label(s: &Snapshot) -> (String, [u8; 3]) {
    match (s.fg_mode, s.fg_loaded, s.fg_out_fps) {
        (mode @ 1.., _, Some(out)) => (format!("FG:ON {mode}{} {:.0}FPS", if mode >= 4 { " ML" } else { "" }, out.round()), PINK),
        (_, loaded @ 1.., _) => (format!("FG{loaded} WAITING"), MUTED),
        _ => ("FG:OFF".to_owned(), MUTED),
    }
}

/// Displayed (presented) frame time from the native one: `native / ratio`,
/// where `ratio = shown_fps / real_fps` (>= 1 while frame generation doubles
/// frames). Pure for unit tests.
fn presented_ms(native_ms: f32, shown_fps: f64, real_fps: f64) -> f32 {
    if !native_ms.is_finite() || real_fps <= 0.0 || shown_fps <= 0.0 {
        return native_ms;
    }
    let ratio = (shown_fps / real_fps).max(1.0);
    (f64::from(native_ms) / ratio) as f32
}

/// Resolution and upscaler for the overlay: `1920X1080>3840X2160` and
/// `FSR4 PERF`, or the output size alone and `NATIVE`.
fn upscale_labels(s: &Snapshot) -> (String, String) {
    let (version, render, output) = (s.fsr_version, s.render_size, s.output_size);
    if version == 0 || render[0] == 0 || output[0] == 0 {
        return (format!("{}X{}", s.width, s.height), "NATIVE".to_owned());
    }
    let ratio = f64::from(output[0]) / f64::from(render[0].max(1));
    let mode = match ratio {
        r if r >= 2.9 => "ULTRA PERF",
        r if r >= 1.95 => "PERF",
        r if r >= 1.65 => "BALANCED",
        r if r >= 1.45 => "QUALITY",
        r if r >= 1.05 => "CUSTOM",
        _ => "NATIVE AA",
    };
    (format!("{}X{}>{}X{}", render[0], render[1], output[0], output[1]), format!("FSR{version} {mode}"))
}

/// Paints the HUD in the style of a compact monitoring overlay (rows of
/// value + small unit, an FPS row, a frame-time line), on a dark strip.
fn paint_hud(s: &Snapshot) -> Canvas {
    let mut c = Canvas::new(BASE_W, BASE_H, BG);
    // Big value then its small unit; returns the next x.
    let val = |c: &mut Canvas, x: u32, y: u32, color: [u8; 3], v: &str, unit: &str| -> u32 {
        let x = c.text(x, y, 2, color, v);
        c.text(x + 2, y + 7, 1, color, unit) + 4
    };
    let (col1, col2, col3, col4) = (8u32, 296u32, 376u32, 476u32);

    // Row 1: CPU name | CPU load | process RAM | frame (ms).
    c.text(col1, 4, 2, CYAN, &trunc(&short_name(&s.cpu_name), 23));
    val(&mut c, col2, 4, ORANGE_T, &format!("{:.0}", s.cpu_pct), "%");
    val(&mut c, col3, 4, ORANGE_T, &format!("{:.1}", s.proc_ram_gb), "GB");
    val(&mut c, col4, 4, ORANGE_T, &format!("{:.1}", s.frame_ms), "MS");

    // Row 2: system RAM | used / total.
    c.text(col1, 22, 2, CYAN, &trunc(&s.ram_name, 23));
    val(&mut c, col2, 22, ORANGE_T, &format!("{:.0}", (s.sys_ram_used_gb / s.sys_ram_total_gb.max(1.0) * 100.0).round()), "%");
    val(&mut c, col3, 22, ORANGE_T, &format!("{:.1}", s.sys_ram_used_gb), "GB");
    val(&mut c, col4, 22, ORANGE_T, &format!("{:.1}", s.sys_commit_gb), "CMT");

    // Row 3: GPU name | GPU load | VRAM | shared.
    c.text(col1, 40, 2, CYAN, &trunc(&short_name(&s.gpu_name), 23));
    val(&mut c, col2, 40, ORANGE_T, &format!("{}", s.gpu_pct), "%");
    val(&mut c, col3, 40, ORANGE_T, &display_gib(s.vram_local.map(|v| v.0)), "GB");
    val(&mut c, col4, 40, ORANGE_T, &display_gib(s.vram_shared), "SH");

    // Row 4: FPS presented/real | 1% low | GPU ms | frame time.
    c.text(col1, 62, 2, PINK, "FPS");
    let shown_fps = s.fg_out_fps.unwrap_or(s.fps);
    if s.fg_out_fps.is_some() {
        val(&mut c, 70, 58, WHITE, &format!("{:.0}/{:.0}", shown_fps.round(), s.fps.round()), "FPS");
    } else {
        val(&mut c, 70, 58, WHITE, &format!("{:.0}", shown_fps.round()), "FPS");
    }
    val(&mut c, col2 + 4, 58, WHITE, &format!("{:.0}", s.low1_fps.round()), "1%");
    val(&mut c, col3, 58, WHITE, &format!("{:.1}", s.gpu_ms), "GPU");
    val(&mut c, col4, 58, WHITE, &format!("{:.1}", s.frame_ms), "MS");

    // Row 5: draws and frame generation | resolution | upscaler.
    let x = val(&mut c, col1, 80, WHITE, &format!("{}", s.draws), "DRAWS");
    let (fg_text, fg_color) = fg_label(s);
    c.text(x + 10, 84, 1, fg_color, &fg_text);
    let (res_text, up_text) = upscale_labels(s);
    c.text(col2, 84, 1, CYAN, &res_text);
    c.text(col4, 84, 1, ORANGE_T, &up_text);

    // Row 6: the frame-time label right against its line (newest on the
    // right, 33 ms at mid-height).
    let label_w = 9 * (GLYPH.0 + 1);
    match s.mark {
        Some(n) => c.text(col1, 104, 1, WHITE, &trunc(&format!("MARK {n}"), 9)),
        None => c.text(col1, 104, 1, PINK, "FRAMETIME"),
    };
    let gx = col1 + label_w + 4;
    let (gy, gh) = (98u32, 18u32);
    let gw = BASE_W - 8 - gx;
    // The whole history stretched over the line's width, from the label on.
    // Native bars in white, displayed (presented) marks in cyan.
    let n = s.history_ms.len();
    let mut last: Option<u32> = None;
    for x in 0..gw {
        let at = (x as usize * n / gw.max(1) as usize).min(n.saturating_sub(1));
        let Some(&ms) = (n > 0).then(|| &s.history_ms[at]) else { break };
        // Over the line, a tick for what happened in that frame (black
        // textures, refusals, compiling): a spike under a pink tick waited
        // on the card's memory.
        if let Some(color) = s.events.get(at).copied().and_then(event_color) {
            c.rect(gx + x, gy - 3, 1, 2, color);
        }
        let frac = (ms / 66.7).clamp(0.0, 1.0);
        let y = gy + gh - 1 - (frac * (gh - 1) as f32) as u32;
        let (top, bottom) = last.map_or((y, y), |l| (l.min(y), l.max(y)));
        c.rect(gx + x, top, 1, bottom - top + 1, WHITE);
        last = Some(y);
        // Cyan mark for the presented frame time, only with frame
        // generation on: with it off the presented frame is the native one.
        if s.fg_out_fps.is_some() {
            let shown = presented_ms(ms, shown_fps, s.fps);
            let sfrac = (shown / 66.7).clamp(0.0, 1.0);
            let sy = gy + gh - 1 - (sfrac * (gh - 1) as f32) as u32;
            c.rect(gx + x, sy, 1, 1, CYAN);
        }
    }
    c
}

/// Logical size of the debug page (as wide as the HUD).
const DEBUG_W: u32 = BASE_W;
const DEBUG_H: u32 = 136;

/// The VRAM bar's span on the debug page.
const BAR: (u32, u32) = (44, DEBUG_W - 8);

/// Paints the debug page: what decides whether textures get the card's
/// memory, and what came of it.
fn paint_debug(d: &DebugPage) -> Canvas {
    let mut c = Canvas::new(DEBUG_W, DEBUG_H, BG);
    c.rect(0, 0, DEBUG_W, 1, BAR_BG);
    // Label then value, small; returns the next x.
    let pair = |c: &mut Canvas, x: u32, y: u32, label: &str, value: &str, color: [u8; 3]| -> u32 {
        let x = c.text(x, y, 1, MUTED, label);
        c.text(x + 4, y, 1, color, value) + 12
    };
    let alarm = |bad: bool| if bad { PINK } else { WHITE };

    // Row 1: title, stamp, marks.
    let x = c.text(8, 4, 1, PINK, "DEBUG");
    c.text(x + 10, 4, 1, MUTED, &d.stamp);
    let marks = match d.mark {
        Some(n) => (format!("MARK {n}"), WHITE),
        None => (format!("F4 MARK  {}", d.marks), MUTED),
    };
    c.text(DEBUG_W - 8 - (marks.0.len() as u32) * (GLYPH.0 + 1), 4, 1, marks.1, &marks.0);

    // Row 2: the card's use against its live budget, the keep and room
    // lines marked on it; red past the textures' line.
    c.text(8, 16, 1, CYAN, "VRAM");
    let (bx, bw) = (BAR.0, BAR.1 - BAR.0);
    c.rect(bx, 16, bw, 7, BAR_BG);
    if let (Some(counted), Some(budget)) = (d.counted, d.budget.filter(|&b| b > 0)) {
        let at = |share: f64| bx + ((share.clamp(0.0, 1.0)) * f64::from(bw)).round() as u32;
        let share = counted as f64 / budget as f64;
        let over = share * 100.0 >= d.room_pct as f64;
        c.rect(bx, 16, at(share) - bx, 7, if over { PINK } else { CYAN });
        if let Some(used) = d.used {
            // The real use, under what the line counts.
            c.rect(bx, 21, at(used as f64 / budget as f64) - bx, 2, WHITE);
        }
        c.rect(at(d.keep_pct as f64 / 100.0), 14, 1, 11, MUTED);
        c.rect(at(d.room_pct as f64 / 100.0), 14, 1, 11, ORANGE_T);
    }

    // Row 3: the numbers of the bar.
    let gb = |b: Option<u64>| b.map_or_else(|| "N/A".to_owned(), |b| format!("{:.1}", gib(b)));
    let pct = match (d.counted, d.budget.filter(|&b| b > 0)) {
        (Some(u), Some(b)) => format!("{:.0}%", u as f64 * 100.0 / b as f64),
        _ => "N/A".to_owned(),
    };
    let mut x = pair(&mut c, 8, 28, "USED", &format!("{}/{} GB", gb(d.used), gb(d.budget)), WHITE);
    x = pair(&mut c, x, 28, "COUNTED", &format!("{} GB {pct}", gb(d.counted)), WHITE);
    let fell = d.budget.map_or(0, |b| d.first_budget.saturating_sub(b));
    x = pair(&mut c, x, 28, "BUDGET DOWN", &format!("{:.1} GB", gib(fell)), alarm(fell >= 1 << 30));
    pair(&mut c, x, 28, "ROOM", if d.room { "YES" } else { "NO" }, if d.room { CYAN } else { PINK });

    // Row 4: what holds the card.
    let mut x = pair(&mut c, 8, 40, "TEX", &gb(Some(d.tex)), WHITE);
    x = pair(&mut c, x, 40, "BUF", &gb(Some(d.buf)), WHITE);
    x = pair(&mut c, x, 40, "RT", &gb(Some(d.rt)), WHITE);
    x = pair(&mut c, x, 40, "OTHER", &gb(d.other), WHITE);
    pair(&mut c, x, 40, "SHARED", &format!("{} GB", gb(d.shared)), WHITE);

    // Row 5: textures per second.
    let [black, blurry, back, refused, changed] = d.rates;
    let mut x = pair(&mut c, 8, 52, "PER S  BLACK", &compact(black), alarm(black > 0.0));
    x = pair(&mut c, x, 52, "BLURRY", &compact(blurry), if blurry > 0.0 { ORANGE_T } else { WHITE });
    x = pair(&mut c, x, 52, "BACK", &compact(back), WHITE);
    x = pair(&mut c, x, 52, "REFUSED", &compact(refused), WHITE);
    pair(&mut c, x, 52, "CHANGED UNNOTICED", &compact(changed), WHITE);

    // Row 6: the same since the start.
    let t = &d.totals;
    let mut x = pair(&mut c, 8, 64, "TOTAL  BLACK", &compact(t.black as f64), alarm(t.black > 0));
    x = pair(&mut c, x, 64, "BLURRY", &compact(t.blurry as f64), WHITE);
    x = pair(&mut c, x, 64, "BACK", &compact(t.back as f64), WHITE);
    x = pair(&mut c, x, 64, "REFUSED", &compact(t.refused as f64), WHITE);
    pair(&mut c, x, 64, "CHANGED", &compact(t.changed as f64), WHITE);

    // Row 7: why refusals were not made blurry (`crate::draw::NotReduced`).
    let [off, not_placed, not_2d, cap, no_texture, has_copy] = t.not_blurry_shares();
    let mut x = c.text(8, 76, 1, MUTED, "NOT BLURRY") + 10;
    for (label, share) in
        [("NOT 2D", not_2d), ("HAD COPY", has_copy), ("CAP", cap), ("NOT PLACED", not_placed), ("NO TEX", no_texture), ("OFF", off)]
    {
        x = pair(&mut c, x, 76, label, &format!("{share}%"), WHITE);
    }

    // Row 8: pipelines and the PC's memory.
    let mut x = pair(&mut c, 8, 88, "PIPELINES", &compact(d.making as f64), if d.making > 0 { CYAN } else { WHITE });
    x = pair(&mut c, x, 88, "DROPPED/FRAME", &compact(d.dropped_per_frame), alarm(d.dropped_per_frame >= 1.0));
    x = pair(&mut c, x, 88, "COMMIT FREE", &format!("{:.1} GB", gib(d.commit_free)), alarm(d.commit_free < 3 << 30));
    pair(&mut c, x, 88, "PRESSURE", &d.pressure.to_string(), alarm(d.pressure > 0));

    // Row 9: the RHI per frame: stalls on the card, copy-back, the swap
    // chain's latency wait; DirectStorage's queue.
    let ms = |v: f64| format!("{v:.1} MS");
    let mut x = pair(&mut c, 8, 100, "SYNC", &ms(d.sync_ms), alarm(d.sync_ms >= 8.0));
    x = pair(&mut c, x, 100, "BACK", &ms(d.back_ms), alarm(d.back_ms >= 4.0));
    x = pair(&mut c, x, 100, "LATENCY", &ms(d.latency_ms), WHITE);
    x = pair(&mut c, x, 100, "DSTORAGE", &compact(d.ds_pending as f64), if d.ds_pending > 0 { CYAN } else { WHITE });
    pair(&mut c, x, 100, "MB/S", &compact(d.ds_mb_s), WHITE);

    // Row 10: texture read feedback (`crate::feedback`).
    let x = c.text(8, 112, 1, MUTED, "FEEDBACK") + 10;
    match d.feedback {
        Some([parked, woken, mb]) => {
            let mut x = pair(&mut c, x, 112, "PARKED", &compact(parked as f64), WHITE);
            x = pair(&mut c, x, 112, "WOKEN", &compact(woken as f64), WHITE);
            pair(&mut c, x, 112, "PARKED MB", &compact(mb as f64), WHITE);
        }
        None => {
            c.text(x, 112, 1, MUTED, "OFF");
        }
    }

    // Row 11: dominant dropped-draw cause (`crate::draw::top_dropped_reason`).
    let x = c.text(8, 124, 1, MUTED, "DROPPED TOP") + 10;
    match d.dropped_top {
        Some((reason, count)) => {
            pair(&mut c, x, 124, reason, &compact(count as f64), alarm(count > 0));
        }
        None => {
            c.text(x, 124, 1, MUTED, "NONE");
        }
    }
    c
}

/// Paints the automatic shader-compilation status banner shown while pipelines
/// are actively being compiled in the background (`crate::pipeline::making() > 0`).
fn paint_compile_banner(remaining: u64, peak: u64) -> Canvas {
    let mut c = Canvas::new(BANNER_W, BANNER_H, BG);
    c.border(0, 0, BANNER_W, BANNER_H, ORANGE);
    let title = format!("COMPILING SHADERS: {remaining} LEFT");
    c.text(14, 8, 2, YELLOW, &trunc(&title, 37));
    c.text(14, 27, 1, MUTED, "PLEASE WAIT - FPS AND LIGHTING SETTLE ONCE DONE");
    let (bx, by, bw, bh) = (14u32, 40u32, BANNER_W - 28, 8u32);
    c.rect(bx, by, bw, bh, BAR_BG);
    let total = peak.max(remaining).max(1);
    let done = total.saturating_sub(remaining);
    let fill = ((done as f64 / total as f64) * bw as f64).round() as u32;
    let fill = fill.clamp(8, bw);
    c.rect(bx, by, fill, bh, YELLOW);
    c
}

/// Top-center origin for the shader-compilation banner, shifting to bottom-center
/// if the F3 HUD is visible and would intersect it on a narrow screen.
fn banner_origin(
    screen: (u32, u32),
    banner: (u32, u32),
    scale: u32,
    hud_box: Option<(u32, u32, u32, u32)>,
) -> (u32, u32) {
    let bw = banner.0.min(screen.0);
    let bh = banner.1.min(screen.1);
    let pad = 12 * scale;
    let x = screen.0.saturating_sub(bw) / 2;
    let top_y = pad.min(screen.1.saturating_sub(bh));
    if let Some((hx, hy, hw, hh)) = hud_box {
        let overlaps = x < hx + hw && x + bw > hx && top_y < hy + hh && top_y + bh > hy;
        if overlaps {
            let bot_y = screen.1.saturating_sub(bh + pad);
            return (x, bot_y);
        }
    }
    (x, top_y)
}

/// The buffers of a box that size and format.
struct Buffers {
    format: DXGI_FORMAT,
    scale: u32,
    width: u32,
    height: u32,
    pitch: u32,
    uploads: Vec<(ID3D12Resource, *mut u8)>,
    card: ID3D12Resource,
    /// The upload written last.
    turn: usize,
    /// It is not in the card's buffer yet.
    fresh: bool,
    /// `card` has already been copied into once and now sits in `COPY_SOURCE`.
    uploaded: bool,
}

// SAFETY: free-threaded resources, and memory only written under the presenter's lock.
unsafe impl Send for Buffers {}

impl Buffers {
    fn new(host: &Host, format: DXGI_FORMAT, scale: u32, logical_w: u32, logical_h: u32) -> Option<Buffers> {
        let width = logical_w * scale;
        let height = logical_h * scale;
        let pitch = (width * bpp(format)? as u32).next_multiple_of(256);
        let bytes = u64::from(pitch) * u64::from(height);
        let uploads = (0..UPLOADS).map(|_| host.upload_buffer(bytes)).collect::<Option<Vec<_>>>()?;
        let heap = D3D12_HEAP_PROPERTIES {
            Type: D3D12_HEAP_TYPE_DEFAULT,
            ..Default::default()
        };
        let desc = D3D12_RESOURCE_DESC {
            Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
            Width: bytes,
            Height: 1,
            DepthOrArraySize: 1,
            MipLevels: 1,
            SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
            Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
            ..Default::default()
        };
        let mut card: Option<ID3D12Resource> = None;
        // SAFETY: plain creation of a buffer.
        unsafe {
            host.device
                .CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COMMON, None, &mut card)
                .ok()?;
        }
        Some(Buffers {
            format,
            scale,
            width,
            height,
            pitch,
            uploads,
            card: card?,
            turn: 0,
            fresh: false,
            uploaded: false,
        })
    }

    fn write_canvas(&mut self, canvas: &Canvas) {
        let picture = canvas.pack(self.scale, self.format, self.pitch as usize);
        self.turn = (self.turn + 1) % UPLOADS;
        // SAFETY: a mapped upload buffer of the picture's size, which the card read a second or more ago.
        unsafe { std::ptr::copy_nonoverlapping(picture.as_ptr(), self.uploads[self.turn].1, picture.len()) };
        self.fresh = true;
    }

    fn copy_to(
        &mut self,
        list: &ID3D12GraphicsCommandList,
        back: &ID3D12Resource,
        (screen_w, screen_h): (u32, u32),
        (dst_x, dst_y): (u32, u32),
    ) {
        // SAFETY: an open list and live resources; the box lies within both.
        unsafe {
            if std::mem::take(&mut self.fresh) {
                if self.uploaded {
                    list.ResourceBarrier(&[transition(
                        &self.card,
                        D3D12_RESOURCE_STATE_COPY_SOURCE,
                        D3D12_RESOURCE_STATE_COPY_DEST,
                    )]);
                }
                list.CopyResource(&self.card, &self.uploads[self.turn].0);
                list.ResourceBarrier(&[transition(
                    &self.card,
                    D3D12_RESOURCE_STATE_COPY_DEST,
                    D3D12_RESOURCE_STATE_COPY_SOURCE,
                )]);
                self.uploaded = true;
            }
            let from = D3D12_TEXTURE_COPY_LOCATION {
                pResource: std::mem::transmute_copy(&self.card),
                Type: D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT,
                Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 {
                    PlacedFootprint: D3D12_PLACED_SUBRESOURCE_FOOTPRINT {
                        Offset: 0,
                        Footprint: D3D12_SUBRESOURCE_FOOTPRINT {
                            Format: self.format,
                            Width: self.width,
                            Height: self.height,
                            Depth: 1,
                            RowPitch: self.pitch,
                        },
                    },
                },
            };
            let to = D3D12_TEXTURE_COPY_LOCATION {
                pResource: std::mem::transmute_copy(back),
                Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
                Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 0 },
            };
            let part = D3D12_BOX {
                left: 0,
                top: 0,
                front: 0,
                right: self.width.min(screen_w.saturating_sub(dst_x)),
                bottom: self.height.min(screen_h.saturating_sub(dst_y)),
                back: 1,
            };
            list.CopyTextureRegion(&to, dst_x, dst_y, 0, &from, Some(&part));
        }
    }
}

/// The panel of a presenter.
pub(super) struct Panel {
    since: Instant,
    frames: u32,
    last: Instant,
    worst: f64,
    /// What this took since the last text.
    cost: Duration,
    before: Counters,
    last_fg_generated: u64,
    history: VecDeque<f32>,
    cpu: CpuMeter,
    last_size: (u32, u32),
    snap: Option<Snapshot>,
    changed: bool,
    buffers: Option<Buffers>,
    failed: bool,
    /// Live shader-compilation banner state (shown automatically whenever `pipeline::making() > 0`).
    compile_making: u64,
    compile_peak: u64,
    compile_since: Instant,
    compile_zero_since: Option<Instant>,
    compile_changed: bool,
    banner: Option<Buffers>,
    banner_failed: bool,
    /// Per frame of `history`: [`EVENT_BLACK`] ...
    events: VecDeque<u8>,
    /// `null_no_room` and `refused_no_room` at the last frame.
    last_black: u64,
    last_refused: u64,
    /// The debug page's totals at the last snapshot, and when.
    tex_before: TexTotals,
    tex_since: Instant,
    /// The mark written last and until when its number is shown.
    mark: Option<(u64, Instant)>,
    debug_snap: Option<DebugPage>,
    debug_changed: bool,
    debug_buffers: Option<Buffers>,
    debug_failed: bool,
}

impl Panel {
    pub(super) fn new() -> Panel {
        let now = Instant::now();
        Panel {
            since: now,
            frames: 0,
            last: now,
            worst: 0.0,
            cost: Duration::ZERO,
            before: Counters::default(),
            last_fg_generated: 0,
            history: VecDeque::with_capacity(HISTORY),
            cpu: CpuMeter::default(),
            last_size: (0, 0),
            snap: None,
            changed: false,
            buffers: None,
            failed: false,
            compile_making: 0,
            compile_peak: 0,
            compile_since: now,
            compile_zero_since: None,
            compile_changed: false,
            banner: None,
            banner_failed: false,
            events: VecDeque::with_capacity(HISTORY),
            last_black: 0,
            last_refused: 0,
            tex_before: TexTotals::default(),
            tex_since: now,
            mark: None,
            debug_snap: None,
            debug_changed: false,
            debug_buffers: None,
            debug_failed: false,
        }
    }

    /// F4: writes a `MARK` line with what the debug page shows to the log,
    /// whether the overlay is shown or not.
    fn write_mark(&mut self, now: Instant) {
        let n = MARKS.fetch_add(1, Ordering::Relaxed) + 1;
        self.mark = Some((n, now + MARK_SHOWN));
        self.changed = true;
        self.debug_changed = true;
        let t = TexTotals::now();
        let memory = super::host().and_then(|h| h.video_memory());
        let (budget, used) = memory.map_or((0, 0), |[budget, used, ..]| (budget, used));
        let counted = used.saturating_sub(crate::pool::texture_room())
            + crate::shadow::card_room_kept()
            + crate::resource::targets_room_kept();
        let frame_ms = self.snap.as_ref().map_or(0.0, |s| s.frame_ms);
        tracing::info!(
            mark = n,
            vram_used_mb = used >> 20,
            vram_budget_mb = budget >> 20,
            vram_counted_mb = counted >> 20,
            first_budget_mb = crate::residency::vram_policy().local_budget_bytes >> 20,
            room = crate::resource::last_room(),
            room_pct = crate::resource::room_percent(),
            keep_pct = crate::residency::base_texture_keep_percent(),
            black = t.black,
            blurry = t.blurry,
            back = t.back,
            refused = t.refused,
            changed = t.changed,
            not_blurry = ?t.not_blurry,
            pipelines_making = crate::pipeline::making(),
            commit_free_mb = crate::residency::available_commit() >> 20,
            pressure = crate::host::current_pressure_level(),
            frame_ms = format_args!("{frame_ms:.1}"),
            "MARK {n} (F4): the player marked this moment"
        );
    }

    /// A frame was presented; `line`: the counters go back to 0 right behind
    /// this call. (Not shown it asks for the key's state and shader queue.)
    pub(super) fn frame(&mut self, line: bool) {
        if pressed() {
            let _ = mode().fetch_update(Ordering::Relaxed, Ordering::Relaxed, |m| Some(next_mode(m)));
            self.debug_changed = true;
        }
        let now = Instant::now();
        if mark_pressed() {
            self.write_mark(now);
        }
        if self.mark.is_some_and(|(_, until)| now >= until) {
            self.mark = None;
            self.changed = true;
            self.debug_changed = true;
        }
        let making = crate::pipeline::making();
        if making > 0 {
            self.compile_zero_since = None;
            if making > self.compile_peak {
                self.compile_peak = making;
            }
            if self.compile_making == 0
                || (self.compile_making != making && now.duration_since(self.compile_since) >= EVERY)
            {
                self.compile_making = making;
                self.compile_since = now;
                self.compile_changed = true;
            }
        } else if self.compile_making != 0 {
            self.compile_making = 0;
            self.compile_zero_since = Some(now);
        } else if let Some(since) = self.compile_zero_since
            && now.duration_since(since) >= Duration::from_secs(2)
        {
            self.compile_peak = 0;
            self.compile_zero_since = None;
        }
        if !shown() {
            self.frames = 0;
            return;
        }
        let dt_ms = (now - self.last).as_secs_f64() * 1e3;
        // What happened in this frame, for the ticks over the frame-time line.
        let black = crate::descriptor::host::TEX_HEALTH[2].load(Ordering::Relaxed);
        let refused = crate::descriptor::host::TEX_HEALTH[4].load(Ordering::Relaxed);
        let events = if black > self.last_black { EVENT_BLACK } else { 0 }
            | if refused > self.last_refused { EVENT_REFUSED } else { 0 }
            | if making > 0 { EVENT_COMPILING } else { 0 };
        (self.last_black, self.last_refused) = (black, refused);
        if self.frames == 0 && now - self.last > 2 * EVERY {
            (self.since, self.last, self.worst, self.before) = (now, now, 0.0, Counters::now());
            (self.tex_before, self.tex_since) = (TexTotals::now(), now);
            self.frames = 0;
            self.cpu.sample();
        } else {
            if self.history.len() == HISTORY {
                self.history.pop_front();
                self.events.pop_front();
            }
            self.history.push_back(dt_ms as f32);
            self.events.push_back(events);
            self.worst = self.worst.max(dt_ms);
            self.last = now;
        }
        self.frames += 1;
        let elapsed = now - self.since;
        if elapsed < EVERY && !(line && elapsed * 2 >= EVERY) {
            return;
        }
        let Some(host) = super::host() else { return };
        self.cpu.sample();
        let frames = f64::from(self.frames);
        let counters = Counters::now();
        let c = counters.since(self.before, frames);
        self.before = counters;

        let ms = elapsed.as_secs_f64() * 1e3 / frames;
        let fps = 1e3 / ms.max(0.001);
        let idle = (c[1] / 1e3).min(ms);
        let gpu_ms = (ms - idle).max(0.0);
        let gpu_pct = ((gpu_ms / ms.max(0.001)) * 100.0).clamp(0.0, 100.0).round() as u32;
        let submit_ms = c[0] / 1e3;

        // 1% low FPS from recent history.
        let low1_fps = if !self.history.is_empty() {
            let mut sorted: Vec<f32> = self.history.iter().copied().collect();
            sorted.sort_by(|a, b| a.total_cmp(b));
            let idx = (sorted.len() * 99 / 100).min(sorted.len() - 1);
            1e3 / f64::from(sorted[idx]).max(0.001)
        } else {
            fps
        };

        let private = process_private_bytes();
        let [local, shared] = host.sample_video_memory();
        let all_tex = crate::resource::HOST_TEXTURES[1].load(Ordering::Relaxed);
        let filled_tex = crate::resource::KINDS[1].load(Ordering::Relaxed);
        let rt_bytes = all_tex.saturating_sub(filled_tex);
        let pool_bytes = crate::pool::memory()[0] << 20;
        let tex_bytes = filled_tex.max(pool_bytes) + crate::tiles::given_total();
        let [buf_bytes, bvh_bytes] = crate::shadow::vram_breakdown();
        let known = rt_bytes + tex_bytes + buf_bytes + bvh_bytes;
        let other = local.map(|s| s.CurrentUsage.saturating_sub(known));
        let (sys_used, sys_total, sys_commit, _) = system_memory();
        let (gpu_name, dedicated) = gpu_info(host);
        let (fg_mode, fg_total) = crate::framegen::hud_status();
        let upscaler = crate::external::upscaler_status();
        let fg_delta = fg_total.saturating_sub(self.last_fg_generated);
        self.last_fg_generated = fg_total;
        let fg_out_fps = (fg_mode != 0 && fg_delta > 0)
            .then(|| (frames + fg_delta as f64) / elapsed.as_secs_f64().max(0.001));

        self.snap = Some(Snapshot {
            fps,
            fg_mode,
            fg_enabled: crate::framegen::enabled(),
            fg_out_fps,
            fg_loaded: crate::framegen::loaded_version(),
            fsr_version: upscaler.0,
            render_size: upscaler.1,
            output_size: upscaler.2,
            frame_ms: ms,
            gpu_ms,
            gpu_pct,
            submit_ms,
            low1_fps,
            max_ms: self.worst,
            draws: c[10].round() as u64,
            dropped: c[8].round() as u64,
            width: self.last_size.0,
            height: self.last_size.1,
            gpu_name,
            vram_local: local.map(|s| (s.CurrentUsage, s.Budget)),
            vram_dedicated: dedicated,
            vram_shared: shared.map(|s| s.CurrentUsage),
            vram_rt_gb: gib(rt_bytes),
            vram_tex_gb: gib(tex_bytes),
            vram_buf_gb: gib(buf_bytes),
            vram_bvh_gb: gib(bvh_bytes),
            vram_other: other,
            cpu_name: cpu_name().to_owned(),
            ram_name: ram_name().to_owned(),
            cpu_pct: self.cpu.total_pct,
            cores_pct: self.cpu.cores_pct.clone(),
            proc_ram_gb: gib(private),
            sys_ram_used_gb: gib(sys_used),
            sys_ram_total_gb: gib(sys_total),
            sys_commit_gb: gib(sys_commit),
            history_ms: self.history.iter().copied().collect(),
            events: self.events.iter().copied().collect(),
            mark: self.mark.map(|(n, _)| n),
        });
        self.changed = true;

        // The debug page, made only while shown (its numbers per second are
        // over the time since the last one made).
        let totals = TexTotals::now();
        if debug_shown() {
            let policy = crate::residency::vram_policy();
            let keep_pct = crate::residency::base_texture_keep_percent();
            let room_pct = if crate::shadow::ram_tight() {
                crate::resource::room_percent().saturating_sub(3)
            } else {
                crate::resource::room_percent()
            };
            let counted = local.map(|s| {
                s.CurrentUsage.saturating_sub(crate::pool::texture_room())
                    + crate::shadow::card_room_kept()
                    + crate::resource::targets_room_kept()
            });
            self.debug_snap = Some(DebugPage {
                stamp: stamp(
                    crate::console::current().name(),
                    policy.tier.label(),
                    keep_pct,
                    room_pct,
                    env!("REDHEX_TRANSLATOR"),
                ),
                keep_pct,
                room_pct,
                used: local.map(|s| s.CurrentUsage),
                budget: local.map(|s| s.Budget),
                first_budget: policy.local_budget_bytes,
                counted,
                room: crate::resource::last_room(),
                tex: tex_bytes,
                buf: buf_bytes,
                rt: rt_bytes,
                other,
                shared: shared.map(|s| s.CurrentUsage),
                totals,
                rates: totals.rates(self.tex_before, (now - self.tex_since).as_secs_f64()),
                making,
                dropped_per_frame: c[8],
                commit_free: crate::residency::available_commit(),
                pressure: crate::host::current_pressure_level(),
                marks: MARKS.load(Ordering::Relaxed),
                mark: self.mark.map(|(n, _)| n),
                feedback: crate::feedback::counters(),
                dropped_top: crate::draw::top_dropped_reason(),
                sync_ms: c[11] / 1e3,
                back_ms: c[5] / 1e3,
                latency_ms: c[12] / 1e3,
                ds_pending: crate::rhi_stats::dstorage_now().0,
                ds_mb_s: c[13] * fps / 1e6,
            });
            self.debug_changed = true;
        }
        (self.tex_before, self.tex_since) = (totals, now);
        (self.since, self.frames, self.worst) = (now, 0, 0.0);
        self.cost = now.elapsed();
    }

    /// Records the copy of the HUD box and/or shader-compilation banner onto
    /// `back`, a buffer of the swap chain of that size and format in the state
    /// to be copied into.
    pub(super) fn draw(
        &mut self,
        host: &Host,
        list: &HostList,
        back: &ID3D12Resource,
        (width, height): (u32, u32),
        format: DXGI_FORMAT,
    ) {
        self.last_size = (width, height);
        let draw_hud = shown() && !self.failed && self.snap.is_some();
        let draw_banner = self.compile_making > 0 && !self.banner_failed;
        if !draw_hud && !draw_banner {
            return;
        }
        let began = Instant::now();
        // Not the title's: the frame recorder leaves it out.
        #[cfg(feature = "diagnostics")]
        let _ours = crate::replay::record::unrecorded();
        let scale = scale(height);
        let mut hud_box = None;

        if draw_hud && let Some(snap) = self.snap.as_ref() {
            if self.buffers.as_ref().is_none_or(|b| (b.format, b.scale) != (format, scale)) {
                // (What the card may still read stays: a picture's size changes once or twice in a run.)
                std::mem::forget(self.buffers.take());
                self.buffers = Buffers::new(host, format, scale, BASE_W, BASE_H);
                self.failed = self.buffers.is_none();
                self.changed = true;
            }
            if let Some(buffers) = &mut self.buffers {
                if std::mem::take(&mut self.changed) {
                    buffers.write_canvas(&paint_hud(snap));
                }
                let (w, h) = size(scale);
                let (dst_x, dst_y) = panel_origin(corner(), (width, height), (w, h));
                buffers.copy_to(&list.list, back, (width, height), (dst_x, dst_y));
                hud_box = Some((dst_x, dst_y, w.min(width), h.min(height)));
            }
        }

        if let Some(hud) = hud_box
            && debug_shown()
            && !self.debug_failed
            && let Some(page) = self.debug_snap.as_ref()
        {
            if self.debug_buffers.as_ref().is_none_or(|b| (b.format, b.scale) != (format, scale)) {
                std::mem::forget(self.debug_buffers.take());
                self.debug_buffers = Buffers::new(host, format, scale, DEBUG_W, DEBUG_H);
                self.debug_failed = self.debug_buffers.is_none();
                self.debug_changed = true;
            }
            if let Some(buffers) = &mut self.debug_buffers {
                if std::mem::take(&mut self.debug_changed) {
                    buffers.write_canvas(&paint_debug(page));
                }
                let (w, h) = (DEBUG_W * scale, DEBUG_H * scale);
                let (x, y) = debug_origin(corner(), hud, (w, h), (width, height));
                buffers.copy_to(&list.list, back, (width, height), (x, y));
                hud_box = Some(union(hud, (x, y, w.min(width), h.min(height))));
            }
        }

        if draw_banner {
            if self.banner.as_ref().is_none_or(|b| (b.format, b.scale) != (format, scale)) {
                std::mem::forget(self.banner.take());
                self.banner = Buffers::new(host, format, scale, BANNER_W, BANNER_H);
                self.banner_failed = self.banner.is_none();
                self.compile_changed = true;
            }
            if let Some(banner) = &mut self.banner {
                if std::mem::take(&mut self.compile_changed) {
                    banner.write_canvas(&paint_compile_banner(self.compile_making, self.compile_peak));
                }
                let bsize = (BANNER_W * scale, BANNER_H * scale);
                let origin = banner_origin((width, height), bsize, scale, hud_box);
                banner.copy_to(&list.list, back, (width, height), origin);
            }
        }

        self.cost += began.elapsed();
    }
}

/// How busy a core was between two reads of its (idle, kernel + user)
/// counters, in percent. A core's counters can step back between two
/// reads (seen on a Ryzen 7 7700): that reads as idle rather than making
/// `clamp(0, negative)` panic on the submitting thread.
fn busy_pct((pi, pt): (i64, i64), (ni, nt): (i64, i64)) -> f32 {
    let span = nt - pt;
    if span <= 0 {
        return 0.0;
    }
    let di = (ni - pi).clamp(0, span) as f32;
    ((1.0 - di / span as f32) * 100.0).clamp(0.0, 100.0)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Every character the HUD uses has its own picture, and no two look alike.
    #[test]
    fn characters_differ() {
        let used: Vec<u8> = (b'0'..=b'9').chain(b'A'..=b'Z').chain(*b"./-|%: ").collect();
        for (i, a) in used.iter().enumerate() {
            assert_ne!(glyph(*a), glyph(b'#'), "{} has a picture", *a as char);
            assert!(glyph(*a).iter().all(|row| row >> GLYPH.0 == 0));
            for b in &used[i + 1..] {
                assert_ne!(glyph(*a), glyph(*b), "{} {}", *a as char, *b as char);
            }
        }
    }


    fn test_snapshot() -> Snapshot {
        Snapshot {
        fps: 32.0,
        fg_mode: 4,
        fg_enabled: true,
        fg_out_fps: Some(64.0),
        fg_loaded: 4,
        fsr_version: 4,
        render_size: [1920, 1080],
        output_size: [3840, 2160],
        frame_ms: 31.2,
        gpu_ms: 28.7,
        gpu_pct: 92,
        submit_ms: 19.8,
        low1_fps: 14.0,
        max_ms: 95.0,
        draws: 8903,
        dropped: 0,
        width: 2560,
        height: 1440,
        gpu_name: "AMD RADEON RX 9070 XT".into(),
        vram_local: Some((11 << 30, 13 << 30)),
        vram_dedicated: Some(16 << 30),
        vram_shared: Some(4 << 30),
        vram_rt_gb: 2.8,
        vram_tex_gb: 3.5,
        vram_buf_gb: 1.2,
        vram_bvh_gb: 0.8,
        vram_other: Some(3 << 30),
        cpu_name: "AMD RYZEN 7 9800X3D".into(),
        ram_name: "32GB DDR5-6000".into(),
        cpu_pct: 34.0,
        cores_pct: vec![60.0, 40.0, 90.0, 20.0],
        proc_ram_gb: 32.4,
        sys_ram_used_gb: 41.2,
        sys_ram_total_gb: 61.4,
        sys_commit_gb: 48.0,
        history_ms: vec![28.0, 31.0, 85.0, 32.0],
        events: vec![0, EVENT_COMPILING, EVENT_BLACK | EVENT_REFUSED, 0],
        mark: None,
    }
    }

    fn test_page() -> DebugPage {
        DebugPage {
            stamp: stamp("Xbox Series S", "16GB", 91, 97, "1a2b3c4d5e6f"),
            keep_pct: 91,
            room_pct: 97,
            used: Some(13_100 << 20),
            budget: Some(14_000 << 20),
            first_budget: 15_419 << 20,
            counted: Some(13_700 << 20),
            room: false,
            tex: 6_400 << 20,
            buf: 3_100 << 20,
            rt: 2_200 << 20,
            other: Some(1_100 << 20),
            shared: Some(3 << 30),
            totals: TexTotals { black: 14_697, refused: 1_923_808, blurry: 16_375, back: 782, changed: 94, not_blurry: [0, 5, 40, 0, 0, 55] },
            rates: [120.0, 140.0, 3.0, 18_000.0, 2.0],
            making: 12,
            dropped_per_frame: 171.0,
            commit_free: 12 << 30,
            pressure: 0,
            marks: 3,
            mark: None,
            feedback: Some([18_000, 2_400, 1_900]),
            dropped_top: Some(("NO PSO", 171)),
            sync_ms: 9.5,
            back_ms: 3.1,
            latency_ms: 0.4,
            ds_pending: 37,
            ds_mb_s: 812.0,
        }
    }

    #[test]
    fn f3_steps_through_hidden_hud_and_debug_page() {
        assert_eq!(next_mode(0), 1);
        assert_eq!(next_mode(1), 2);
        assert_eq!(next_mode(2), 0);
    }

    #[test]
    fn the_debug_page_is_painted_with_the_bar_red_past_the_room_line() {
        let page = test_page();
        let canvas = paint_debug(&page);
        assert_eq!((canvas.w, canvas.h), (DEBUG_W as usize, DEBUG_H as usize));
        // 13.7 of 14.0 GB counted is 97.9 %, past the 97 % line: red.
        assert_eq!(canvas.rgb[18 * canvas.w + BAR.0 as usize + 10], PINK);
        let mut under = page.clone();
        under.counted = Some(10_000 << 20);
        let canvas = paint_debug(&under);
        assert_eq!(canvas.rgb[18 * canvas.w + BAR.0 as usize + 10], CYAN);
        // Without a budget the bar stays empty.
        under.budget = None;
        let canvas = paint_debug(&under);
        assert_eq!(canvas.rgb[18 * canvas.w + BAR.0 as usize + 10], BAR_BG);
        let mut no_drops = page.clone();
        no_drops.dropped_top = None;
        let no_drops_canvas = paint_debug(&no_drops);
        assert_eq!((no_drops_canvas.w, no_drops_canvas.h), (DEBUG_W as usize, DEBUG_H as usize));

        for scale in [1u32, 2] {
            let pitch = (DEBUG_W * scale * 4).next_multiple_of(256) as usize;
            assert_eq!(canvas.pack(scale, DXGI_FORMAT_R8G8B8A8_UNORM, pitch).len(), pitch * (DEBUG_H * scale) as usize);
        }
    }

    /// The RHI row: sync stalls of 8 ms or more a frame are shown in pink,
    /// fewer are not.
    #[test]
    fn the_rhi_row_shows_long_sync_stalls_in_pink() {
        let pink_in_row = |page: &DebugPage| {
            let canvas = paint_debug(page);
            (100..108).any(|y| (0..canvas.w).any(|x| canvas.rgb[y * canvas.w + x] == PINK))
        };
        let mut page = test_page();
        assert!(pink_in_row(&page));
        page.sync_ms = 1.0;
        assert!(!pink_in_row(&page));
    }

    #[test]
    fn the_stamp_uses_only_characters_the_overlay_has() {
        let s = stamp("Xbox Series S", "24GB+", 92, 96, "1a2b3c4d5e6f");
        assert_eq!(s, "SERIES S 24GB KEEP 92 ROOM 96 TR 1A2B3C4D");
        assert!(s.bytes().all(|b| glyph(b) != glyph(b'#')), "{s}");
    }

    #[test]
    fn counts_fit_in_five_characters() {
        assert_eq!(compact(950.0), "950");
        assert_eq!(compact(9_949.0), "9949");
        assert_eq!(compact(18_000.0), "18K");
        assert_eq!(compact(1_923_808.0), "1.9M");
        assert_eq!(compact(12_400_000.0), "12M");
        assert_eq!(compact(-1.0), "0");
    }

    #[test]
    fn rates_and_shares_of_the_texture_totals() {
        let before = TexTotals { black: 100, refused: 1_000, ..Default::default() };
        let now = TexTotals { black: 130, refused: 900, not_blurry: [0, 1, 3, 0, 0, 4], ..Default::default() };
        let rates = now.rates(before, 0.5);
        assert_eq!(rates[0], 60.0);
        // Counters reset to less: none, not a huge number.
        assert_eq!(rates[3], 0.0);
        assert_eq!(now.not_blurry_shares(), [0, 12, 37, 0, 0, 50]);
        assert_eq!(TexTotals::default().not_blurry_shares(), [0; 6]);
    }

    #[test]
    fn frame_events_tick_the_worst_first() {
        assert_eq!(event_color(0), None);
        assert_eq!(event_color(EVENT_COMPILING), Some(CYAN));
        assert_eq!(event_color(EVENT_REFUSED | EVENT_COMPILING), Some(ORANGE_T));
        assert_eq!(event_color(EVENT_BLACK | EVENT_REFUSED), Some(PINK));
        // The HUD with ticks and with a mark is painted.
        let mut s = test_snapshot();
        s.mark = Some(7);
        let canvas = paint_hud(&s);
        assert_eq!(canvas.h, BASE_H as usize);
    }

    #[test]
    fn the_debug_page_sits_under_the_hud_at_the_top_and_over_it_at_the_bottom() {
        let hud = (1350, 0, 570, 120);
        assert_eq!(debug_origin(Corner::TopRight, hud, (570, 100), (1920, 1080)), (1350, 120));
        let hud = (0, 960, 570, 120);
        assert_eq!(debug_origin(Corner::BottomLeft, hud, (570, 100), (1920, 1080)), (0, 860));
        // A screen too short for both: the page stays on it.
        let hud = (0, 0, 570, 120);
        assert_eq!(debug_origin(Corner::TopLeft, hud, (570, 100), (800, 150)), (0, 50));
        assert_eq!(union((1350, 0, 570, 120), (1350, 120, 570, 100)), (1350, 0, 570, 220));
    }

    #[test]
    fn a_box_is_painted() {
        let snap = test_snapshot();
        let canvas = paint_hud(&snap);
        for scale in [1u32, 2] {
            let (width, height) = size(scale);
            let pitch = (width * 4).next_multiple_of(256) as usize;
            let packed = canvas.pack(scale, DXGI_FORMAT_R10G10B10A2_UNORM, pitch);
            assert_eq!(packed.len(), pitch * height as usize);
            let mut border = [0u8; 4];
            encode(DXGI_FORMAT_R10G10B10A2_UNORM, BG, &mut border);
            assert_eq!(&packed[0..4], &border);
        }
    }

    #[test]
    fn memory_type_and_speed_come_from_smbios() {
        // A DDR5 module rated 4800 MT/s running at 6000, an empty slot, the end.
        let mut module = vec![0u8; 0x28];
        module[..4].copy_from_slice(&[17, 0x28, 0x11, 0]);
        module[0x0C..0x0E].copy_from_slice(&16384u16.to_le_bytes());
        module[0x12] = 0x22;
        module[0x15..0x17].copy_from_slice(&4800u16.to_le_bytes());
        module[0x20..0x22].copy_from_slice(&6000u16.to_le_bytes());
        let mut empty = vec![0u8; 0x28];
        empty[..4].copy_from_slice(&[17, 0x28, 0x12, 0]);
        let mut table = Vec::new();
        for s in [&module, &empty] {
            table.extend_from_slice(s);
            table.extend_from_slice(b"DIMM 0\0\0");
        }
        table.extend_from_slice(&[127, 4, 0xFF, 0xFF, 0, 0]);
        assert_eq!(memory_from_smbios(&table), (Some("DDR5"), 6000));
        // No configured speed: the rated one.
        module[0x20..0x22].copy_from_slice(&0u16.to_le_bytes());
        let mut table = module.clone();
        table.extend_from_slice(&[0, 0, 127, 4, 0, 0, 0, 0]);
        assert_eq!(memory_from_smbios(&table), (Some("DDR5"), 4800));
        assert_eq!(memory_from_smbios(&[]), (None, 0));
    }

    #[test]
    fn upscaler_and_frame_generation_labels() {
        let mut s = test_snapshot();
        assert_eq!(upscale_labels(&s), ("1920X1080>3840X2160".to_owned(), "FSR4 PERF".to_owned()));
        assert_eq!(fg_label(&s).0, "FG:ON 4 ML 64FPS");
        (s.render_size, s.fsr_version) = ([2560, 1440], 3);
        assert_eq!(upscale_labels(&s).1, "FSR3 QUALITY");
        s.fsr_version = 0;
        assert_eq!(upscale_labels(&s), ("2560X1440".to_owned(), "NATIVE".to_owned()));
        (s.fg_mode, s.fg_out_fps) = (0, None);
        assert_eq!(fg_label(&s).0, "FG4 WAITING");
        s.fg_loaded = 0;
        assert_eq!(fg_label(&s).0, "FG:OFF");
    }

    #[test]
    fn presented_frame_time_halves_when_fg_doubles() {
        assert!((presented_ms(32.0, 64.0, 32.0) - 16.0).abs() < 0.01);
        assert!((presented_ms(32.0, 32.0, 32.0) - 32.0).abs() < 0.01);
    }

    #[test]
    fn names_are_full_models_without_decorations() {
        assert_eq!(short_name("AMD Ryzen 7 9800X3D 8-Core Processor"), "AMD RYZEN 7 9800X3D");
        assert_eq!(short_name("Intel(R) Core(TM) i5-10400F CPU @ 2.90GHz"), "INTEL CORE I5-10400F");
        assert_eq!(short_name("AMD Radeon RX 9070 XT"), "AMD RADEON RX 9070 XT");
        assert_eq!(short_name("Intel(R) Arc(TM) A770 Graphics"), "INTEL ARC A770 GRAPHICS");
    }

    #[test]
    fn counters_that_went_back_to_nothing_count_from_there() {
        let (mut a, mut b) = (Counters::default(), Counters::default());
        (a.0[0], b.0[0]) = (10, 30);
        (a.0[1], b.0[1]) = (50, 20);
        let c = b.since(a, 10.0);
        assert_eq!((c[0], c[1]), (2.0, 2.0));
    }

    #[test]
    fn panel_origin_places_in_requested_corner() {
        assert_eq!(panel_origin(Corner::TopLeft, (1920, 1080), (540, 354)), (0, 0));
        assert_eq!(panel_origin(Corner::TopRight, (1920, 1080), (540, 354)), (1380, 0));
        assert_eq!(panel_origin(Corner::BottomLeft, (1920, 1080), (540, 354)), (0, 726));
        assert_eq!(panel_origin(Corner::BottomRight, (1920, 1080), (540, 354)), (1380, 726));
        assert_eq!(panel_origin(Corner::TopRight, (300, 200), (540, 354)), (0, 0));
    }

    #[test]
    fn shader_compile_banner_paints_and_avoids_hud_overlap() {
        let canvas = paint_compile_banner(120, 400);
        let pitch = (BANNER_W * 4).next_multiple_of(256) as usize;
        let packed = canvas.pack(1, DXGI_FORMAT_R8G8B8A8_UNORM, pitch);
        assert_eq!(packed.len(), pitch * BANNER_H as usize);
        // On 1080p with top-right HUD (1380..1920), top-center (720..1200) does not overlap.
        assert_eq!(
            banner_origin((1920, 1080), (BANNER_W, BANNER_H), 1, Some((1380, 0, 540, 354))),
            (720, 12),
        );
        // On 720p with top-right HUD (740..1280), top-center (400..880) overlaps -> moves to bottom.
        assert_eq!(
            banner_origin((1280, 720), (BANNER_W, BANNER_H), 1, Some((740, 0, 540, 354))),
            (400, 720 - BANNER_H - 12),
        );
    }
}

#[cfg(test)]
mod busy_tests {
    use super::busy_pct;

    #[test]
    fn busy_is_the_share_of_time_not_idle() {
        assert_eq!(busy_pct((0, 0), (25, 100)), 75.0);
        assert_eq!(busy_pct((0, 0), (100, 100)), 0.0);
    }

    #[test]
    fn counters_that_step_back_do_not_panic() {
        assert_eq!(busy_pct((10, 156_250), (10, 0)), 0.0);
        assert_eq!(busy_pct((500, 1_000), (400, 900)), 0.0);
        assert_eq!(busy_pct((500, 1_000), (400, 1_100)), 100.0);
    }
}
