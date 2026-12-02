//! A per-texture ledger of uploads: what each upload's title memory held, by
//! the same three windows [`super::fingerprint`] reads (the start, the middle
//! and the end of the span), and how the upload compares with the last one of
//! the same texture. It answers one question, for the black asphalt of the
//! road that is uploaded again and again: of two hundred uploads of a
//! texture, is the memory the same all along (the watch missed nothing, the
//! title rewrites it), did it move (the title streams into another page), or
//! was the page under the same address swapped (the title recycled the
//! physical page)?
//!
//! Diagnosis only: nothing reads a class back, and no path changes with it.
//!
//! Ported (the idea only, adapted to this crate's keys and addresses) from
//! [Skrills68/Valhalla-xmem](https://github.com/Skrills68/Valhalla-xmem)
//! `2773fdfa6df5`, `crates/redhex-gpu/src/texture/ledger.rs`, by lobomfz
//! (GPL-3.0): its classification of a reupload by what the memory held. That
//! port's census, replay, mining and placed-memory bookkeeping (its `um`,
//! `gpuvm`, `PLACES` and per-frame line) are not taken: here a key is this
//! crate's resource (a `usize`), the fields are the staging buffer's, and the
//! sampling is [`super::digest`] over [`crate::host::copy_mapped`] reads.
//!
//! `REDHEX_TEXTURE_LEDGER=1` turns it on (diagnostics builds only; off by
//! default, and free when off: [`note_upload`] returns on its first line).

use std::collections::HashMap;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use std::sync::{LazyLock, Mutex};

/// Bytes read at each end and in the middle of a span: the window
/// [`super::fingerprint`] reads.
const WINDOW: usize = 16 << 10;

/// Entries at most in [`LEDGER`]: past it the map is cleared (resource keys
/// are never removed, and this is a diagnosis, not a cache).
const MOST: usize = 4096;

/// Uploads between the summary lines ([`note_upload`]).
const SUMMARY_EVERY: u64 = 1024;

/// Whether the ledger is on (`REDHEX_TEXTURE_LEDGER=1`; off).
///
/// Read through `crate::asked!("REDHEX_TEXTURE_LEDGER")`, so a diagnostics
/// build can turn it on and off while the title runs; a release build has it
/// off for good.
pub(crate) fn on() -> bool {
    #[cfg(feature = "diagnostics")]
    {
        crate::asked!("REDHEX_TEXTURE_LEDGER")
    }
    #[cfg(not(feature = "diagnostics"))]
    false
}

/// The three windows of `len` bytes that are sampled, as (offset in the span,
/// bytes): the same geometry as [`super::fingerprint`] for a span longer than
/// three windows; for a shorter one its whole span is the first window, the
/// second half its second, and the last window (or all of it) its third.
/// A span of none gives three empty windows.
fn windows(len: usize) -> [(usize, usize); 3] {
    if len > 3 * WINDOW {
        [
            (0, WINDOW),
            ((len / 2) & !0xfff, WINDOW),
            (len - WINDOW, WINDOW),
        ]
    } else {
        let tail = WINDOW.min(len);
        [
            (0, len),
            (len / 2, len - len / 2),
            (len.saturating_sub(tail), tail),
        ]
    }
}

/// Whether every byte of `bytes` is zero, eight at a time (the last few one
/// by one): a window of a texture that was not written still holds zeros.
fn all_zero(bytes: &[u8]) -> bool {
    let (words, rest) = bytes.as_chunks::<8>();
    words.iter().all(|word| u64::from_ne_bytes(*word) == 0) && rest.iter().all(|byte| *byte == 0)
}

/// The fingerprints of the three [`windows`] of the title memory at `at`
/// (whose span is `len` bytes), and whether all of them read as zeros (a
/// texture the title has not written yet, or memory not there).
fn sample(at: u64, len: u64) -> ([super::Digest; 3], bool) {
    thread_local! {
        static READ: std::cell::RefCell<Vec<u8>> = const { std::cell::RefCell::new(Vec::new()) };
    }
    let mut print = [super::Digest(0); 3];
    let mut blank = true;
    READ.with(|read| {
        let mut read = read.borrow_mut();
        read.resize(3 * WINDOW, 0);
        for (slot, (from, bytes)) in print.iter_mut().zip(windows(len as usize)) {
            read[..bytes].fill(0);
            crate::host::copy_mapped(
                read.as_mut_ptr(),
                (at as usize + from) as *const u8,
                bytes,
                false,
            );
            blank &= all_zero(&read[..bytes]);
            *slot = super::digest(&read[..bytes]);
        }
    });
    (print, blank)
}

/// What an upload of a texture was, against the last upload of the same one.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Class {
    /// The texture was not streamed yet: no upload of it was noted.
    NeverSeen,
    /// Same content (mesmo conteúdo): the same address, span, first level
    /// and digest as the last upload: the memory did not change.
    SameContent,
    /// Same start, other rest: the first window still holds what it held, a
    /// later one does not (a texture the title writes only in part).
    SameStartOtherRest,
    /// Content changed (conteúdo mudou): the same address and span, other
    /// bytes (the title rewrote this memory in place).
    ContentChanged,
    /// Remapped: the same address and windows, but the digest of the whole
    /// span differs, or the span did: the physical page under the address was
    /// swapped (página física mudou).
    Remapped,
    /// The address moved (endereço virtual mudou) and the windows are the
    /// same: the same content at another virtual address.
    AddressMovedSame,
    /// The address moved and the content differs too: another texture (or
    /// this one streamed over).
    AddressMovedChanged,
    /// Blank: every sampled byte of every window was zero.
    Blank,
}

/// The names of the classes, in [`Class::index`]'s order.
const NAMES: [&str; 8] = [
    "never_seen",
    "same_content",
    "same_start_other_rest",
    "content_changed",
    "remapped",
    "address_moved_same",
    "address_moved_changed",
    "blank",
];

impl Class {
    /// Where the class's counter lives in [`CLASSES`], and its name in
    /// [`NAMES`].
    fn index(self) -> usize {
        match self {
            Class::NeverSeen => 0,
            Class::SameContent => 1,
            Class::SameStartOtherRest => 2,
            Class::ContentChanged => 3,
            Class::Remapped => 4,
            Class::AddressMovedSame => 5,
            Class::AddressMovedChanged => 6,
            Class::Blank => 7,
        }
    }

    /// The class as a log line reads it.
    fn name(self) -> &'static str {
        NAMES[self.index()]
    }

    /// Whether a note of one upload is worth a debug line: the classes that
    /// say the memory the upload read is not where or what it was.
    fn worth_noting(self) -> bool {
        matches!(
            self,
            Class::Remapped | Class::AddressMovedSame | Class::AddressMovedChanged
        )
    }
}

/// The last upload of one texture.
struct Entry {
    /// The staging buffer's serial, as read at the upload.
    serial: u64,
    /// Where the title memory was, and how many bytes were read.
    va: u64,
    len: u64,
    /// The first level read.
    first: u32,
    /// The digest of the whole span when the memory is not watched.
    hash: Option<u128>,
    /// The fingerprints of the three [`windows`].
    print: [u128; 3],
    /// Uploads noted of this texture.
    uploads: u64,
}

/// The ledger: the last upload of every texture, by resource.
static LEDGER: LazyLock<Mutex<HashMap<usize, Entry>>> =
    LazyLock::new(|| Mutex::new(HashMap::new()));

/// Uploads per [`Class`], and all of them; how often the map was cleared at
/// [`MOST`] entries; and how many uploads were noted (the summary's clock).
static CLASSES: [AtomicU64; 8] = [const { AtomicU64::new(0) }; 8];
static TOTAL: AtomicU64 = AtomicU64::new(0);
static CLEARED: AtomicU64 = AtomicU64::new(0);
static NOTED: AtomicU64 = AtomicU64::new(0);

/// [`Class`] of this upload, `prev` being the last one of the same texture.
///
/// A blank upload is said first: memory the title never wrote is no evidence
/// of a change or of a first sighting. Then: no earlier upload, not streamed
/// yet; another address, the content went with it or not; the same address
/// and windows (then the same content if the span and digest agree too;
/// another digest under the same windows is a swapped page, another span a
/// rewrite); other windows, of which the first still matches (the same start,
/// the rest changed) or not (changed).
#[allow(clippy::too_many_arguments)] // what an upload is: `note_upload`'s fields
fn classify(
    prev: Option<&Entry>,
    va: u64,
    len: u64,
    first: u32,
    hash: Option<u128>,
    print: [u128; 3],
    blank: bool,
) -> Class {
    if blank {
        return Class::Blank;
    }
    let Some(prev) = prev else {
        return Class::NeverSeen;
    };
    if prev.va != va {
        return if prev.print == print {
            Class::AddressMovedSame
        } else {
            Class::AddressMovedChanged
        };
    }
    if prev.print == print {
        if prev.hash == hash && prev.len == len && prev.first == first {
            return Class::SameContent;
        }
        return if prev.hash != hash {
            Class::Remapped
        } else {
            Class::ContentChanged
        };
    }
    if prev.print[0] == print[0] {
        Class::SameStartOtherRest
    } else {
        Class::ContentChanged
    }
}

/// [`classify`] this upload, keep it as the texture's last, and count it.
///
/// The map is bounded at [`MOST`] entries: an unseen texture past it clears
/// the map whole first, then is the first entry of the new one (a cleared
/// ledger makes the texture never seen, as it should: nothing is known of
/// it). Resource keys are never removed (a host copy can outlive its use),
/// and the ledger is a diagnosis that may forget.
#[allow(clippy::too_many_arguments)] // as `classify`
fn record_in(
    map: &mut HashMap<usize, Entry>,
    key: usize,
    serial: u64,
    va: u64,
    len: u64,
    first: u32,
    hash: Option<u128>,
    print: [u128; 3],
    blank: bool,
) -> Class {
    if !map.contains_key(&key) && map.len() >= MOST {
        map.clear();
        CLEARED.fetch_add(1, Relaxed);
    }
    let class = classify(map.get(&key), va, len, first, hash, print, blank);
    let uploads = map.get(&key).map_or(0, |entry| entry.uploads) + 1;
    let entry = Entry {
        serial,
        va,
        len,
        first,
        hash,
        print,
        uploads,
    };
    if class.worth_noting() {
        let Entry {
            serial,
            va,
            len,
            first,
            uploads,
            ..
        } = &entry;
        let name = class.name();
        tracing::debug!(
            "texture ledger: {name} at {va:#x}, {len} bytes from level {first}, serial {serial}, {uploads} uploads so far"
        );
    }
    map.insert(key, entry);
    CLASSES[class.index()].fetch_add(1, Relaxed);
    TOTAL.fetch_add(1, Relaxed);
    class
}

/// [`record_in`] under [`LEDGER`]'s lock.
#[allow(clippy::too_many_arguments)] // as `classify`
fn record(
    resource: usize,
    serial: u64,
    va: u64,
    len: u64,
    first: u32,
    hash: Option<u128>,
    print: [u128; 3],
    blank: bool,
) -> Class {
    let mut map = LEDGER.lock().unwrap_or_else(|e| e.into_inner());
    record_in(
        &mut map, resource, serial, va, len, first, hash, print, blank,
    )
}

/// Notes the upload of a texture at `va` (`len` bytes read, from `first` on,
/// `hash` its digest when the memory is not watched): what its memory holds
/// now, against what the last upload of it held (`REDHEX_TEXTURE_LEDGER=1`).
///
/// Free when the ledger is off: the first line returns. Every
/// [`SUMMARY_EVERY`]th upload, the counts so far are printed.
pub(crate) fn note_upload(
    resource: usize,
    serial: u64,
    va: u64,
    len: u64,
    first: u32,
    hash: Option<super::Digest>,
) {
    if !on() {
        return;
    }
    let (print, blank) = sample(va, len);
    record(
        resource,
        serial,
        va,
        len,
        first,
        hash.map(|hash| hash.0),
        print.map(|digest| digest.0),
        blank,
    );
    let noted = NOTED.fetch_add(1, Relaxed) + 1;
    if noted.is_multiple_of(SUMMARY_EVERY) {
        summary();
    }
}

/// The counts so far, one line: all uploads noted, by [`Class`], and how
/// often the map was cleared at [`MOST`] entries.
fn summary() {
    let by_class: Vec<String> = NAMES
        .iter()
        .zip(CLASSES.iter())
        .map(|(name, count)| format!("{name} {}", count.load(Relaxed)))
        .collect();
    tracing::info!(
        "texture ledger, {} uploads noted: {}; {} map clears at {MOST} entries",
        TOTAL.load(Relaxed),
        by_class.join(", "),
        CLEARED.load(Relaxed)
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    /// One upload of texture 7 to a local ledger: 4096 bytes read, from
    /// level 0.
    fn note(
        map: &mut HashMap<usize, Entry>,
        serial: u64,
        va: u64,
        len: u64,
        hash: Option<u128>,
        print: [u128; 3],
    ) -> Class {
        record_in(map, 7, serial, va, len, 0, hash, print, false)
    }

    /// The first upload of a texture is never seen before, and the second
    /// with the same memory is the same content; the later one is kept, with
    /// its address, serial and count.
    #[test]
    fn a_repeat_of_the_same_memory_is_the_same_content() {
        let mut map = HashMap::new();
        let print = [1, 2, 3];
        assert_eq!(
            note(&mut map, 1, 0x1000, 4096, Some(9), print),
            Class::NeverSeen
        );
        assert_eq!(map[&7].uploads, 1);
        assert_eq!(
            note(&mut map, 2, 0x1000, 4096, Some(9), print),
            Class::SameContent
        );
        assert_eq!(map[&7].uploads, 2);
        assert_eq!(map[&7].serial, 2);
    }

    /// Other bytes under the same address and span are a content change, and
    /// one whose first window still matches is the same start and other rest.
    #[test]
    fn a_rewrite_reads_as_changed_or_same_start() {
        let mut map = HashMap::new();
        note(&mut map, 1, 0x1000, 4096, Some(9), [1, 2, 3]);
        assert_eq!(
            note(&mut map, 2, 0x1000, 4096, Some(10), [4, 5, 6]),
            Class::ContentChanged
        );
        assert_eq!(
            note(&mut map, 3, 0x1000, 4096, Some(11), [4, 7, 8]),
            Class::SameStartOtherRest
        );
    }

    /// The same address, span and windows with another digest of the whole
    /// span are the page swapped under the address; another span is another
    /// content.
    #[test]
    fn the_same_windows_over_another_page_are_remapped() {
        let mut map = HashMap::new();
        note(&mut map, 1, 0x1000, 4096, Some(9), [1, 2, 3]);
        assert_eq!(
            note(&mut map, 2, 0x1000, 4096, Some(10), [1, 2, 3]),
            Class::Remapped
        );
        assert_eq!(
            note(&mut map, 3, 0x1000, 8192, Some(10), [1, 2, 3]),
            Class::ContentChanged
        );
    }

    /// Another address with the same windows is the content moved; another
    /// address with other windows is another texture.
    #[test]
    fn another_address_is_a_move() {
        let mut map = HashMap::new();
        note(&mut map, 1, 0x1000, 4096, Some(9), [1, 2, 3]);
        assert_eq!(
            note(&mut map, 2, 0x2000, 4096, Some(9), [1, 2, 3]),
            Class::AddressMovedSame
        );
        assert_eq!(
            note(&mut map, 3, 0x3000, 4096, Some(9), [7, 2, 3]),
            Class::AddressMovedChanged
        );
    }

    /// A window that is all zeros is said first, before any other comparison,
    /// for a texture seen and unseen.
    #[test]
    fn a_blank_upload_is_blank() {
        let mut map = HashMap::new();
        assert_eq!(
            record_in(&mut map, 7, 1, 0x1000, 4096, 0, None, [0; 3], true),
            Class::Blank
        );
        note(&mut map, 2, 0x1000, 4096, Some(9), [1, 2, 3]);
        assert_eq!(
            record_in(&mut map, 7, 3, 0x1000, 4096, 0, None, [0; 3], true),
            Class::Blank
        );
    }

    /// The windows of a span: three empty ones for none, the whole span and
    /// its second half for short ones, and the fingerprint's geometry for a
    /// long one.
    #[test]
    fn the_windows_follow_the_span() {
        assert_eq!(windows(0), [(0, 0); 3]);
        assert_eq!(windows(100), [(0, 100), (50, 50), (0, 100)]);
        let long = 3 * WINDOW + 8192;
        assert_eq!(
            windows(long),
            [
                (0, WINDOW),
                ((long / 2) & !0xfff, WINDOW),
                (long - WINDOW, WINDOW)
            ]
        );
    }

    /// A window reads as zero when it is empty or all zeros, and not when a
    /// byte of the last few or of an earlier word is set.
    #[test]
    fn zeros_are_read_eight_at_a_time() {
        assert!(all_zero(&[]));
        assert!(all_zero(&[0; 20]));
        assert!(!all_zero(&[0, 0, 0, 0, 0, 0, 0, 0, 1]));
        assert!(!all_zero(&[1; 8]));
        assert!(!all_zero(&[0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1]));
    }
}
