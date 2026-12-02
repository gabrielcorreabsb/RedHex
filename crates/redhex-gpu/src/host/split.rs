//! A submission's preparing and its sending, on two threads in a row
//! (`REDHEX_SUBMIT_SPLIT=1`, off by default).
//!
//! The line's thread prepares a submission as before, takes what goes up to
//! copies in the card's memory and publishes it; the thread here
//! (`redhex-send`) records that list, waits for the heaps' records, sends the
//! lists and signals the fence value, while the line's thread prepares the
//! next submission.
//!
//! Only with the relay's second stage, its fetches on the copy queue and the
//! sends taken at preparing ([`super::relay_exact`], `relay_copy`,
//! `send::own`), and a copy queue that really exists
//! ([`super::Host::relay_copying`]). The relay does keep a way out: when
//! [`super::fetchguard`] refuses the copy queue for a fetch (a submission
//! still in the air writes one of the copies), that fetch goes to the drawing
//! queue instead. Two counters keep it in order under the split, and both
//! read exactly what they read today when nothing is published:
//! - [`super::ON_QUEUE`], the highest send whose list is really on the drawing
//!   queue. Without the split it is the queue's order itself; with it,
//!   `card_take` numbers a send on the line's thread while the list goes up
//!   later on this one, so a fetch trusting the number alone could be told
//!   that sends were behind it which are not on the queue yet.
//! - [`super::SENT_FENCE`], the highest value really signalled. The line's
//!   `target` takes a published submission's fence as soon as it is in the
//!   line, before its lists are given: a fetch that waited for that would run
//!   ahead of a flight it must follow.
//!
//! One thread prepared and sent both, some 7 ms of a 47 ms frame after the
//! submission was prepared: the lists that send to copies in the card's
//! memory and the compare, the wait for the heaps' records, the slots that
//! wait for textures, the lists' sending. None of the next submission's
//! preparing needs any of that.
//!
//! What the next submission's preparing may assume of a published one:
//! - It is in the air. Whatever asks what flights write (the line's ranges,
//!   the copies done on the card, bottom-of-pipe writes, `writes_pending`)
//!   sees it, so the next one waits for it to land where it would have, or
//!   has the card read behind it. Such a wait ends: the relay lands it once
//!   the card reached its fence, and the sender here needs nothing the waiter
//!   holds (below).
//! - Its CPU work is done: title memory its steps wrote, its declared ranges
//!   and snapshots, its bytes for copies in the card's memory (taken, so the
//!   next one's refreshes of those CPU sides do not reach it), its placed
//!   copies' references.
//! - Not done: nothing of it is on the queue, its compare plan is not made
//!   (only the landing reads it, once the card ran it), its slots that wait
//!   for textures are not made.
//!
//! Order: no submission of ours goes to the queue ahead of a published one.
//! Every other one (a waited-for submission, the present's copy) first waits,
//! under the submission lock, until every published one was sent
//! ([`wait_sent`]), and gets a higher fence value. The relay's fetches go to
//! the copy queue and know their order from their plans' numbers, not from
//! the drawing queue.
//!
//! Locks: this thread never takes the submission lock nor waits for the
//! line's thread, only for landings of flights it sent
//! ([`Host::card_results_low`]) and for the thread that makes the heaps'
//! records. So a holder of the submission lock may wait for published flights
//! to land (a title's thread at a blocking fence wait, a submission that is
//! waited for, the line's thread).
//!
//! A published submission is sent or the host fails: this thread alone takes
//! from [`SENDS`] and does every one; a failed send or signal, a lost card or
//! a panic on it is `fail`, as on the one thread before.

use super::*;

/// A published submission, for [`sender`].
pub(super) struct Handoff {
    /// Its number among the submissions started, and its fence value.
    pub(super) number: u64,
    pub(super) fence: u64,
    pub(super) lists: Vec<Option<ID3D12CommandList>>,
    /// Where each run's lists begin in `lists`, and the runs at which another
    /// part begins ([`Host::submit_with`]'s `parts`).
    pub(super) firsts: Vec<usize>,
    pub(super) parts: Vec<usize>,
    pub(super) take: Option<super::CardTake>,
    pub(super) flown: bool,
    /// The heaps' records, waited for here.
    pub(super) heaps: Option<crate::descriptor::SyncedHeaps>,
    /// The slots its steps on the card fill, for this thread to write
    /// ([`crate::host::off_line`]), before its lists go to the queue.
    pub(super) slots: Option<crate::host::card_steps::Slots>,
    /// The place of the submission's stamps in the timeline.
    #[cfg(feature = "diagnostics")]
    pub(super) stamp: Option<usize>,
}

// SAFETY: D3D12 objects are free-threaded; a handoff is touched by the thread
// that publishes it until it is handed over, and then by this one alone, one
// owner after the other.
unsafe impl Send for Handoff {}

/// Submissions published and not taken by [`sender`] yet, oldest first; how
/// many were published, and how many sent.
static SENDS: (Mutex<(std::collections::VecDeque<Handoff>, u64, u64)>, std::sync::Condvar) =
    (Mutex::new((std::collections::VecDeque::new(), 0, 0)), std::sync::Condvar::new());

/// Whether anything was ever published ([`publish`]): until then [`wait_sent`]
/// has nothing to wait for and takes no lock, so a run without
/// `REDHEX_SUBMIT_SPLIT` never touches [`SENDS`].
static EVER_PUBLISHED: AtomicBool = AtomicBool::new(false);

/// Publishes so far, and sends this thread finished: read before [`SENDS`]'
/// lock, so a run whose submissions were all sent (or which published none)
/// never stands at it. Both move while that lock is held, and a publish
/// happens under the submission lock, which every caller of [`wait_sent`]
/// holds: a wait is never missed.
static SENDS_PUBLISHED: AtomicU64 = AtomicU64::new(0);
static SENDS_SENT: AtomicU64 = AtomicU64::new(0);

/// Since the last frame-rate line, of this thread: submissions sent,
/// microseconds it worked, of them waiting for landings; microseconds other
/// submissions waited for it ([`wait_sent`]).
pub(super) static SEND_STATS: [AtomicU64; 4] = [const { AtomicU64::new(0) }; 4];

/// Whether anything was ever published (the split ran at least once): the
/// relay's fetches of the drawing queue ask it before trusting
/// `QUEUE_ORDER`'s number alone ([`super::ON_QUEUE`]).
pub(super) fn ever_published() -> bool {
    EVER_PUBLISHED.load(Ordering::Relaxed)
}

/// Whether the switch asks for the split (`REDHEX_SUBMIT_SPLIT=1`), safe to
/// read before a host is made (the frame line asks it too).
pub(super) fn asked() -> bool {
    crate::asked!("REDHEX_SUBMIT_SPLIT")
}

/// A submission is published: the thread here sends it.
pub(super) fn publish(handoff: Handoff) {
    static STARTED: std::sync::Once = std::sync::Once::new();
    STARTED.call_once(|| {
        if let Err(e) = std::thread::Builder::new().name("redhex-send".into()).spawn(sender) {
            fail(format_args!("no thread to send prepared submissions (REDHEX_SUBMIT_SPLIT): {e}"));
        }
        tracing::info!("submissions are sent by a thread of their own, the next one prepared meanwhile (REDHEX_SUBMIT_SPLIT)");
    });
    EVER_PUBLISHED.store(true, Ordering::Relaxed);
    let mut sends = SENDS.0.lock().unwrap_or_else(|e| e.into_inner());
    sends.0.push_back(handoff);
    sends.1 += 1;
    SENDS_PUBLISHED.store(sends.1, Ordering::Release);
    drop(sends);
    SENDS.1.notify_all();
}

/// Waits until [`sender`] has sent every submission published so far.
pub(super) fn wait_sent() {
    // (Set by the thread that publishes, under the submission lock, which
    // every caller of this holds: never missed by one that must wait.)
    if !EVER_PUBLISHED.load(Ordering::Relaxed) {
        return;
    }
    if SENDS_PUBLISHED.load(Ordering::Acquire) == SENDS_SENT.load(Ordering::Acquire) {
        return;
    }
    let waiting = std::time::Instant::now();
    let _waiting = crate::timeline::span("waiting for published submissions to be sent");
    let mut sends = SENDS.0.lock().unwrap_or_else(|e| e.into_inner());
    while sends.1 != sends.2 {
        sends = SENDS.1.wait(sends).unwrap_or_else(|e| e.into_inner());
    }
    drop(sends);
    SEND_STATS[3].fetch_add(waiting.elapsed().as_micros() as u64, Ordering::Relaxed);
}

/// The thread that sends published submissions, in order.
fn sender() {
    crate::cores::keep_on_fast_cores("redhex-send");
    // It does work the line of the title's submissions waits for.
    crate::queue::no_drain_here();
    let Some(host) = host() else {
        // (Nothing published could ever be sent, and every submission that
        // waits for one would stand for good: the split is only asked for
        // after a host was made, so this is a failure, not a skip.)
        fail(format_args!("no host device to send prepared submissions (REDHEX_SUBMIT_SPLIT)"));
    };
    let mut priority = crate::cores::Priority::new();
    let ended = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        loop {
            let handoff = {
                let mut sends = SENDS.0.lock().unwrap_or_else(|e| e.into_inner());
                loop {
                    if let Some(handoff) = sends.0.pop_front() {
                        break handoff;
                    }
                    sends = SENDS.1.wait(sends).unwrap_or_else(|e| e.into_inner());
                }
            };
            priority.keep();
            host.send_published(handoff);
            crate::phase2_prof::flush_tls();
            let mut sends = SENDS.0.lock().unwrap_or_else(|e| e.into_inner());
            sends.2 += 1;
            SENDS_SENT.store(sends.2, Ordering::Release);
            drop(sends);
            SENDS.1.notify_all();
        }
    }));
    if ended.is_err() {
        // Nothing published would ever be sent, nor land.
        fail(format_args!("the thread that sends prepared submissions panicked (REDHEX_SUBMIT_SPLIT)"));
    }
}

/// As [`relay_wait`], for [`sender`], which holds no submission lock: the wait
/// alone. None of that thread's counts are touched, which are the lock
/// holder's and may be moving on its thread at this moment: whether it works
/// or stands ([`WORKING`], the card's clock), the settles and their waits by
/// reason ([`LATE_STATS`], `LATE_WAITED`), the frame line's wait for the card
/// ([`SUBMISSION_US`]), and what the lock holder last named as the memory it
/// waits for. This wait has its own count ([`SEND_STATS`]).
pub(super) fn sender_wait(done: impl Fn(&Line) -> bool) {
    let mut line = line();
    if done(&line) {
        return;
    }
    let _waiting = crate::timeline::span("waiting for landings: lists in the air");
    while !done(&line) {
        line = LINE_LANDED.wait(line).unwrap_or_else(|e| e.into_inner());
    }
}

impl Host {
    /// The thread that sends prepared submissions: the rest of
    /// [`Host::submit_with`] for a published one, without the submission lock.
    pub(super) fn send_published(&self, mut h: Handoff) {
        let began = std::time::Instant::now();
        #[cfg(feature = "diagnostics")]
        let parts = Split::begin_sending();
        let mut stage = crate::timeline::span("sending: copies in the card's memory");
        // The compare's results start from the beginning only when no plan is
        // out: until every flight ahead of this one has landed. Those
        // published behind it have no plan yet, and only this thread sends
        // them. Ahead of it is every flight with a lower fence value, each
        // sent by now, so the wait ends: the values are given under the
        // submission lock in the order of publishing, this thread sends the
        // published ones in that order, and one sent under the lock (the
        // present's copy, a submission from before the split was switched on)
        // was on the queue before the lock was let go, which is before this
        // one was published. Those hold plans too: left out, their plans
        // stayed out and the results never started again.
        if h.flown && self.card_results_low() {
            let waiting = std::time::Instant::now();
            sender_wait(|line| !line.settling && !line.line.iter().any(|l| matches!(l, Late::Run(f) if f.fence < h.fence)));
            SEND_STATS[2].fetch_add(waiting.elapsed().as_micros() as u64, Ordering::Relaxed);
        }
        // The order of the queue is held from here through the recording, as
        // on the line's thread: `card_record` puts its list on the queue and
        // counts it in `ON_QUEUE` under this same lock, so a fetch of the
        // drawing queue never steps between the two, nor uploads its slots
        // against a changed count.
        let order = crate::phase2_prof::lock_mutex(crate::phase2_prof::lock::L_QUEUE_ORDER, &QUEUE_ORDER);
        let card = h.take.take().and_then(|take| self.card_record(take, Some(order), h.flown));
        if let Some(check) = card.as_ref().and_then(|c| c.check.clone()) {
            h.lists.push(Some(check));
        }
        // The plan goes with its flight before the card can reach it.
        if let Some(card) = card {
            let mut line = line();
            match line.line.iter_mut().find_map(|l| match l {
                Late::Run(f) if f.number == h.number => Some(f),
                _ => None,
            }) {
                Some(flight) => flight.card = Some(card),
                None => fail(format_args!("a published submission is not in the line (REDHEX_SUBMIT_SPLIT)")),
            }
        }
        #[cfg(feature = "diagnostics")]
        parts.part(4);
        stage.next("sending: waiting for the heaps' records");
        let heaps_began = std::time::Instant::now();
        if let Some(heaps) = h.heaps.take() {
            let on = crate::port_journal::on();
            drop(heaps);
            crate::port_journal::heaps_waited(heaps_began.elapsed().as_nanos() as u64, on);
        }
        // The slots that waited for a texture's host copy, before the lists
        // that may read them run.
        crate::descriptor::make_waiting();
        // The slots its steps on the card fill, after the records and before
        // the lists that read them.
        if let Some(slots) = h.slots.take() {
            stage.next("sending: the slots steps on the card fill");
            slots.write();
        }
        #[cfg(feature = "diagnostics")]
        parts.part(15);
        stage.next("sending: the lists");
        // When it runs on the card, for the timeline.
        #[cfg(feature = "diagnostics")]
        let sending = crate::timeline::ticks();
        #[cfg(feature = "diagnostics")]
        if let Some((ahead, behind)) = h.stamp.and_then(stamps::lists) {
            h.lists.insert(0, Some(ahead));
            h.lists.push(Some(behind));
            h.firsts.iter_mut().for_each(|first| *first += 1);
        }
        let cuts: Vec<usize> = h.parts.iter().filter_map(|&n| h.firsts.get(n).copied()).collect();
        // SAFETY: closed lists; the fence is ours, and its value was given
        // under the submission lock, in the order of this thread's sends.
        let signalled = unsafe {
            let mut from = 0;
            for to in cuts.into_iter().chain([h.lists.len()]) {
                self.queue.ExecuteCommandLists(&h.lists[from..to]);
                from = to;
            }
            self.queue.Signal(&self.fence, h.fence)
        };
        awake::sent(&self.device);
        #[cfg(feature = "diagnostics")]
        crate::timeline::sent(sending, h.fence, h.stamp);
        self.card_sent();
        // Its lists are on the queue and signalled: a fetch of the drawing
        // queue may count every flight up to it as behind it ([`SENT_FENCE`]).
        if signalled.is_ok() {
            SENT_FENCE.store(h.fence, Ordering::Release);
        }
        if let Err(e) = signalled {
            fail(format_args!("a submission sent ahead could not be followed by a signal ({e})"));
        }
        #[cfg(feature = "diagnostics")]
        parts.part(5);
        SEND_STATS[0].fetch_add(1, Ordering::Relaxed);
        SEND_STATS[1].fetch_add(began.elapsed().as_micros() as u64, Ordering::Relaxed);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Unset, as in every run without the switch: no submission is published,
    /// and every one is prepared and sent by the thread that asked for it.
    #[test]
    fn the_split_is_off_unless_asked() {
        let None = std::env::var_os("REDHEX_SUBMIT_SPLIT") else {
            // (The test's own environment asked for it: nothing to check.)
            return;
        };
        assert!(!asked());
    }

    /// The commonest case has nothing published ([`EVER_PUBLISHED`]): the
    /// values the fetches of the drawing queue read are then exactly what they
    /// were before the split.
    #[test]
    fn without_publishing_the_queue_counts_are_as_before() {
        if ever_published() {
            // (Another test in this binary published: nothing to check.)
            return;
        }
        assert!(!ever_published());
        assert_eq!(crate::host::ON_QUEUE.load(Ordering::Relaxed), 0);
        assert_eq!(crate::host::SENT_FENCE.load(Ordering::Relaxed), 0);
    }

    /// The sending thread's parts are counted apart from the submitting
    /// thread's, into `SEND_SPLIT`.
    #[cfg(feature = "diagnostics")]
    #[test]
    fn the_sending_parts_are_counted_apart() {
        // (13 is a part neither path sets before a test asks it.)
        let sending_before = SEND_SPLIT[13].swap(0, Ordering::Relaxed);
        let sending_run = Split::begin_sending();
        sending_run.part(13);
        assert!(SEND_SPLIT[13].load(Ordering::Relaxed) > 0, "begin_sending() counts into SEND_SPLIT");
        let _ = SEND_SPLIT[13].swap(0, Ordering::Relaxed);
        assert_eq!(sending_before, 0, "nothing else sets part 13 of SEND_SPLIT");
        let submitting_before = SPLIT[13].swap(0, Ordering::Relaxed);
        let own = Split::begin();
        own.part(13);
        assert!(SPLIT[13].load(Ordering::Relaxed) > 0, "begin() counts into SPLIT");
        let _ = SPLIT[13].swap(submitting_before, Ordering::Relaxed);
    }
}
