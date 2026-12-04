//! Whether a device takes enhanced barriers (`ID3D12GraphicsCommandList7`'s
//! `Barrier`, `.refs/DirectX-Specs/d3d/D3D12EnhancedBarriers.md`): asked in
//! one place, so every barrier written the enhanced way asks the same
//! question the same way.
//!
//! `REDHEX_ENHANCED_BARRIERS=1` (off unless `1`): buffer barriers with
//! precise `SYNC`/`ACCESS` instead of legacy state transitions. Buffers have
//! no layout, so the enhanced path never transitions their state; textures
//! stay on the legacy path (their layout interop with legacy barriers in the
//! same scope costs more than it saves). Effective only where
//! [`wanted`] holds and the list casts to `ID3D12GraphicsCommandList7`;
//! every migrated site keeps the exact legacy path of today otherwise.
//!
//! Phase 2: the list that brings the host copies in the card's memory up to
//! date each submission (`Host::card_record`, `host/upcheck.rs`'s looks,
//! `host/send.rs`'s sends) builds its buffer barriers as a [`Group`], wholly
//! enhanced or wholly legacy for the list, so no buffer of it meets both
//! kinds. Left legacy, with reasons: `host/rec.rs` (it joins the title's own
//! legacy barriers and texture transitions), the card budget's
//! `WriteBufferImmediate` (its sync scope is not in the spec), and every
//! texture.

use windows::Win32::Graphics::Direct3D12::*;
use windows::core::Interface;

/// What `device` answers (`D3D12_OPTIONS12`); false when it does not know
/// the question.
pub(crate) fn supported(device: &ID3D12Device) -> bool {
    let mut o = D3D12_FEATURE_DATA_D3D12_OPTIONS12::default();
    // SAFETY: a feature structure of its size.
    let known = unsafe {
        device.CheckFeatureSupport(
            D3D12_FEATURE_D3D12_OPTIONS12,
            (&raw mut o).cast(),
            size_of::<D3D12_FEATURE_DATA_D3D12_OPTIONS12>() as u32,
        )
    };
    known.is_ok() && o.EnhancedBarriersSupported.as_bool()
}

/// Whether `REDHEX_ENHANCED_BARRIERS=1` was asked for, read once.
pub(crate) fn env_on() -> bool {
    static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ON.get_or_init(|| {
        crate::switch::asks_on(std::env::var_os("REDHEX_ENHANCED_BARRIERS").as_deref())
    })
}

/// Whether the enhanced path is effective for `device`: asked for with
/// `REDHEX_ENHANCED_BARRIERS=1` and answered by the card. Callers also
/// need the list to cast to `ID3D12GraphicsCommandList7`; when it does
/// not, they take the legacy path.
pub(crate) fn wanted(device: &ID3D12Device) -> bool {
    env_on() && supported(device)
}

/// The host's cached decision: what [`wanted`] answers for the host device.
pub(crate) fn host_wanted() -> bool {
    static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ON.get_or_init(|| crate::host::host().is_some_and(|host| wanted(&host.device)))
}

/// The list as `ID3D12GraphicsCommandList7` when the host's enhanced path
/// is effective; `None` (take the legacy path) otherwise.
pub(crate) fn list7(list: &ID3D12GraphicsCommandList) -> Option<ID3D12GraphicsCommandList7> {
    host_wanted().then(|| list.cast::<ID3D12GraphicsCommandList7>().ok()).flatten()
}

/// A borrowed resource pointer for a barrier: the barrier never releases
/// it, and the caller keeps the resource alive for the `Barrier` call,
/// as `crate::host::transition` does for legacy barriers.
fn raw(resource: &ID3D12Resource) -> std::mem::ManuallyDrop<Option<ID3D12Resource>> {
    // SAFETY: a borrowed pointer; the barrier never releases it.
    unsafe { std::mem::transmute_copy(resource) }
}

/// A buffer barrier over the whole buffer (`Offset` 0, `Size` unbounded:
/// sub-ranges stay a future feature per the spec), with no state
/// transition: buffers have no layout.
pub(crate) fn buffer(
    resource: &ID3D12Resource,
    sync_before: D3D12_BARRIER_SYNC,
    access_before: D3D12_BARRIER_ACCESS,
    sync_after: D3D12_BARRIER_SYNC,
    access_after: D3D12_BARRIER_ACCESS,
) -> D3D12_BUFFER_BARRIER {
    D3D12_BUFFER_BARRIER {
        SyncBefore: sync_before,
        SyncAfter: sync_after,
        AccessBefore: access_before,
        AccessAfter: access_after,
        pResource: raw(resource),
        Offset: 0,
        Size: u64::MAX,
    }
}

/// A global barrier: cache flush and synchronization for an access type,
/// with no texture layout and no named resource (the enhanced equivalent
/// of a `NULL` legacy UAV barrier).
pub(crate) fn global(
    sync_before: D3D12_BARRIER_SYNC,
    access_before: D3D12_BARRIER_ACCESS,
    sync_after: D3D12_BARRIER_SYNC,
    access_after: D3D12_BARRIER_ACCESS,
) -> D3D12_GLOBAL_BARRIER {
    D3D12_GLOBAL_BARRIER {
        SyncBefore: sync_before,
        SyncAfter: sync_after,
        AccessBefore: access_before,
        AccessAfter: access_after,
    }
}

/// Compute UAV writes are done before later compute UAV accesses (the
/// compute-scoped equivalent of a legacy `NULL` UAV barrier).
#[cfg(test)]
pub(crate) fn global_uav_compute() -> D3D12_GLOBAL_BARRIER {
    global(
        D3D12_BARRIER_SYNC_COMPUTE_SHADING,
        D3D12_BARRIER_ACCESS_UNORDERED_ACCESS,
        D3D12_BARRIER_SYNC_COMPUTE_SHADING,
        D3D12_BARRIER_ACCESS_UNORDERED_ACCESS,
    )
}

/// Shader writes are done before later shader accesses of the same bytes:
/// all shading stages on both sides, and visible to unordered access, shader
/// resource and constant buffer reads (the enhanced equivalent of a legacy
/// `NULL` UAV barrier where the writers may be any shader stage and the
/// readers bind the bytes as any view).
pub(crate) fn global_uav_shading() -> D3D12_GLOBAL_BARRIER {
    global(
        D3D12_BARRIER_SYNC_ALL_SHADING,
        D3D12_BARRIER_ACCESS_UNORDERED_ACCESS,
        D3D12_BARRIER_SYNC_ALL_SHADING,
        SHADER_READS_AND_UAV,
    )
}

/// What a shader may do with bytes an earlier shader wrote.
const SHADER_READS_AND_UAV: D3D12_BARRIER_ACCESS = D3D12_BARRIER_ACCESS(
    D3D12_BARRIER_ACCESS_UNORDERED_ACCESS.0
        | D3D12_BARRIER_ACCESS_SHADER_RESOURCE.0
        | D3D12_BARRIER_ACCESS_CONSTANT_BUFFER.0,
);

/// Shader writes are done before later copies read or overwrite the same
/// bytes (the enhanced equivalent of a legacy `NULL` UAV barrier ahead of
/// copies).
pub(crate) fn global_uav_to_copy() -> D3D12_GLOBAL_BARRIER {
    global(
        D3D12_BARRIER_SYNC_ALL_SHADING,
        D3D12_BARRIER_ACCESS_UNORDERED_ACCESS,
        D3D12_BARRIER_SYNC_COPY,
        D3D12_BARRIER_ACCESS(D3D12_BARRIER_ACCESS_COPY_SOURCE.0 | D3D12_BARRIER_ACCESS_COPY_DEST.0),
    )
}

/// A copy into `resource` is visible to later copies out of it and to the
/// shaders that read it as constant buffers (`COPY_DEST -> COPY_SOURCE |
/// VERTEX_AND_CONSTANT_BUFFER` in the legacy path: the card copies' scratch
/// buffer, which the constant slots point into).
pub(crate) fn copy_dst_to_copy_src_and_constants(resource: &ID3D12Resource) -> D3D12_BUFFER_BARRIER {
    buffer(
        resource,
        D3D12_BARRIER_SYNC_COPY,
        D3D12_BARRIER_ACCESS_COPY_DEST,
        D3D12_BARRIER_SYNC(D3D12_BARRIER_SYNC_COPY.0 | D3D12_BARRIER_SYNC_ALL_SHADING.0),
        D3D12_BARRIER_ACCESS(D3D12_BARRIER_ACCESS_COPY_SOURCE.0 | D3D12_BARRIER_ACCESS_CONSTANT_BUFFER.0),
    )
}

/// A copy into `resource` is visible to a later copy out of it
/// (`COPY_DEST -> COPY_SOURCE` on the scratch buffer between reads).
pub(crate) fn copy_dst_to_copy_src(resource: &ID3D12Resource) -> D3D12_BUFFER_BARRIER {
    buffer(
        resource,
        D3D12_BARRIER_SYNC_COPY,
        D3D12_BARRIER_ACCESS_COPY_DEST,
        D3D12_BARRIER_SYNC_COPY,
        D3D12_BARRIER_ACCESS_COPY_SOURCE,
    )
}

/// An earlier clamp's indirect-argument reads of `resource` are done
/// before it is written again as unordered access (the scratch buffer one
/// clamp left readable, the next clamp moves straight back).
pub(crate) fn indirect_to_compute_uav(resource: &ID3D12Resource) -> D3D12_BUFFER_BARRIER {
    buffer(
        resource,
        D3D12_BARRIER_SYNC_EXECUTE_INDIRECT,
        D3D12_BARRIER_ACCESS_INDIRECT_ARGUMENT,
        D3D12_BARRIER_SYNC_COMPUTE_SHADING,
        D3D12_BARRIER_ACCESS_UNORDERED_ACCESS,
    )
}

/// Compute shader writes to `resource` are visible to what reads the
/// clamped records as indirect arguments.
pub(crate) fn uav_to_indirect(resource: &ID3D12Resource) -> D3D12_BUFFER_BARRIER {
    buffer(
        resource,
        D3D12_BARRIER_SYNC_COMPUTE_SHADING,
        D3D12_BARRIER_ACCESS_UNORDERED_ACCESS,
        D3D12_BARRIER_SYNC_EXECUTE_INDIRECT,
        D3D12_BARRIER_ACCESS_INDIRECT_ARGUMENT,
    )
}

/// A copy out of `resource` is done before it is overwritten by a copy
/// (a buffer read here, written next: `COPY_SOURCE -> COPY_DEST`).
pub(crate) fn copy_src_to_copy_dst(resource: &ID3D12Resource) -> D3D12_BUFFER_BARRIER {
    buffer(
        resource,
        D3D12_BARRIER_SYNC_COPY,
        D3D12_BARRIER_ACCESS_COPY_SOURCE,
        D3D12_BARRIER_SYNC_COPY,
        D3D12_BARRIER_ACCESS_COPY_DEST,
    )
}

/// Copy writes to `resource` are done and visible to any later access
/// (the enhanced end of a `COPY_DEST -> COMMON` legacy epilogue). Not
/// `SYNC_NONE`: the same list, the levels after it and the title's lists in
/// the same `ExecuteCommandLists` still use the buffer, and the spec forbids
/// any access or barrier after a `SyncAfter = NONE` in that scope.
pub(crate) fn copy_dst_to_done(resource: &ID3D12Resource) -> D3D12_BUFFER_BARRIER {
    buffer(
        resource,
        D3D12_BARRIER_SYNC_COPY,
        D3D12_BARRIER_ACCESS_COPY_DEST,
        D3D12_BARRIER_SYNC_ALL,
        D3D12_BARRIER_ACCESS_COMMON,
    )
}

/// Copy reads of `resource` are done before any later access (the enhanced
/// end of a `COPY_SOURCE -> COMMON` legacy epilogue; not `SYNC_NONE`, as
/// [`copy_dst_to_done`]).
pub(crate) fn copy_src_to_done(resource: &ID3D12Resource) -> D3D12_BUFFER_BARRIER {
    buffer(
        resource,
        D3D12_BARRIER_SYNC_COPY,
        D3D12_BARRIER_ACCESS_COPY_SOURCE,
        D3D12_BARRIER_SYNC_ALL,
        D3D12_BARRIER_ACCESS_COMMON,
    )
}

/// Indirect-argument reads of `resource` are done before any later access
/// (the enhanced end of an `INDIRECT_ARGUMENT -> COMMON` legacy epilogue,
/// for scratch buffers an enhanced clamp left readable).
pub(crate) fn indirect_to_done(resource: &ID3D12Resource) -> D3D12_BUFFER_BARRIER {
    buffer(
        resource,
        D3D12_BARRIER_SYNC_EXECUTE_INDIRECT,
        D3D12_BARRIER_ACCESS_INDIRECT_ARGUMENT,
        D3D12_BARRIER_SYNC_ALL,
        D3D12_BARRIER_ACCESS_COMMON,
    )
}

/// Compute shader reads of `resource` are done before a copy overwrites it
/// (`NON_PIXEL_SHADER_RESOURCE -> COPY_DEST` in the legacy path: the looks
/// of `host/upcheck.rs` read a host copy before the sends overwrite it).
pub(crate) fn compute_read_to_copy_dst(resource: &ID3D12Resource) -> D3D12_BUFFER_BARRIER {
    buffer(
        resource,
        D3D12_BARRIER_SYNC_COMPUTE_SHADING,
        D3D12_BARRIER_ACCESS_SHADER_RESOURCE,
        D3D12_BARRIER_SYNC_COPY,
        D3D12_BARRIER_ACCESS_COPY_DEST,
    )
}

/// A copy into `resource` is visible to compute shaders that write it next
/// (`COPY_DEST -> UNORDERED_ACCESS` in the legacy path: the sends' word
/// pass of `host/send.rs` after their copies).
pub(crate) fn copy_dst_to_compute_uav(resource: &ID3D12Resource) -> D3D12_BUFFER_BARRIER {
    buffer(
        resource,
        D3D12_BARRIER_SYNC_COPY,
        D3D12_BARRIER_ACCESS_COPY_DEST,
        D3D12_BARRIER_SYNC_COMPUTE_SHADING,
        D3D12_BARRIER_ACCESS_UNORDERED_ACCESS,
    )
}

/// A copy into `resource` is visible to the shaders that read it next,
/// in any stage but the pixel one (`COPY_DEST -> NON_PIXEL_SHADER_RESOURCE`
/// in the legacy path: the host copies the hash pass reads after the sends).
pub(crate) fn copy_dst_to_shader_read(resource: &ID3D12Resource) -> D3D12_BUFFER_BARRIER {
    buffer(
        resource,
        D3D12_BARRIER_SYNC_COPY,
        D3D12_BARRIER_ACCESS_COPY_DEST,
        D3D12_BARRIER_SYNC_NON_PIXEL_SHADING,
        D3D12_BARRIER_ACCESS_SHADER_RESOURCE,
    )
}

/// Compute shader writes to `resource` are visible to the shaders that read
/// it next, in any stage but the pixel one (`UNORDERED_ACCESS ->
/// NON_PIXEL_SHADER_RESOURCE` in the legacy path).
pub(crate) fn compute_uav_to_shader_read(resource: &ID3D12Resource) -> D3D12_BUFFER_BARRIER {
    buffer(
        resource,
        D3D12_BARRIER_SYNC_COMPUTE_SHADING,
        D3D12_BARRIER_ACCESS_UNORDERED_ACCESS,
        D3D12_BARRIER_SYNC_NON_PIXEL_SHADING,
        D3D12_BARRIER_ACCESS_SHADER_RESOURCE,
    )
}

/// The barriers of one call, legacy or enhanced as the list takes them:
/// the sites of phase 2 that build a group of buffer barriers over a loop
/// collect into this and emit once. A list is wholly one or the other
/// ([`list7`] answers the same for a list every time), so a resource never
/// sees both kinds in one list.
pub(crate) enum Group {
    Legacy(Vec<D3D12_RESOURCE_BARRIER>),
    Enhanced(ID3D12GraphicsCommandList7, Vec<D3D12_BUFFER_BARRIER>),
}

impl Group {
    /// An empty group for `list`.
    pub(crate) fn for_list(list: &ID3D12GraphicsCommandList) -> Self {
        match list7(list) {
            Some(l7) => Self::Enhanced(l7, Vec::new()),
            None => Self::Legacy(Vec::new()),
        }
    }

    /// Adds the barrier of whichever kind the list takes: `legacy` or
    /// `enhanced` is called, not both.
    pub(crate) fn push(
        &mut self,
        legacy: impl FnOnce() -> D3D12_RESOURCE_BARRIER,
        enhanced: impl FnOnce() -> D3D12_BUFFER_BARRIER,
    ) {
        match self {
            Self::Legacy(b) => b.push(legacy()),
            Self::Enhanced(_, b) => b.push(enhanced()),
        }
    }

    pub(crate) fn is_empty(&self) -> bool {
        match self {
            Self::Legacy(b) => b.is_empty(),
            Self::Enhanced(_, b) => b.is_empty(),
        }
    }

    /// Records the group on `list` (the list it was made for), in one call.
    ///
    /// # Safety
    /// An open list; every barrier borrows a live resource.
    pub(crate) unsafe fn emit(&self, list: &ID3D12GraphicsCommandList) {
        // SAFETY: the caller's.
        unsafe {
            match self {
                Self::Legacy(b) if !b.is_empty() => list.ResourceBarrier(b),
                Self::Legacy(_) => {}
                Self::Enhanced(l7, b) => emit_buffers(l7, b),
            }
        }
    }
}

/// Emits buffer barriers on an enhanced list.
///
/// # Safety
/// An open `ID3D12GraphicsCommandList7`; every barrier borrows a live
/// resource that outlives the call.
pub(crate) unsafe fn emit_buffers(
    list: &ID3D12GraphicsCommandList7,
    barriers: &[D3D12_BUFFER_BARRIER],
) {
    if barriers.is_empty() {
        return;
    }
    // SAFETY: the caller's; the group borrows the slice for the call.
    unsafe {
        list.Barrier(&[D3D12_BARRIER_GROUP {
            Type: D3D12_BARRIER_TYPE_BUFFER,
            NumBarriers: barriers.len() as u32,
            Anonymous: D3D12_BARRIER_GROUP_0 {
                pBufferBarriers: barriers.as_ptr(),
            },
        }]);
    }
}

/// Emits global barriers on an enhanced list.
///
/// # Safety
/// An open `ID3D12GraphicsCommandList7`.
pub(crate) unsafe fn emit_global(
    list: &ID3D12GraphicsCommandList7,
    barriers: &[D3D12_GLOBAL_BARRIER],
) {
    if barriers.is_empty() {
        return;
    }
    // SAFETY: the caller's; the group borrows the slice for the call.
    unsafe {
        list.Barrier(&[D3D12_BARRIER_GROUP {
            Type: D3D12_BARRIER_TYPE_GLOBAL,
            NumBarriers: barriers.len() as u32,
            Anonymous: D3D12_BARRIER_GROUP_0 {
                pGlobalBarriers: barriers.as_ptr(),
            },
        }]);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows::Win32::Graphics::Direct3D::D3D_FEATURE_LEVEL_12_0;
    use windows::Win32::Graphics::Dxgi::Common::DXGI_SAMPLE_DESC;

    /// A device for building barriers against: no adapter is needed, the
    /// barriers only borrow the resource pointer.
    fn device() -> Option<ID3D12Device> {
        // SAFETY: asking for a device at feature level 12.0, if any.
        // Plain creation: enabling the debug layer here would flip it on
        // for the whole test process and every device after it.
        unsafe {
            let mut device: Option<ID3D12Device> = None;
            D3D12CreateDevice(None, D3D_FEATURE_LEVEL_12_0, &mut device).ok()?;
            device
        }
    }

    fn buffer_resource(device: &ID3D12Device) -> ID3D12Resource {
        let mut resource: Option<ID3D12Resource> = None;
        // SAFETY: a plain committed buffer; alive while the test holds it.
        // UAV-capable, as the production buffers the barriers order are.
        unsafe {
            device
                .CreateCommittedResource(
                    &D3D12_HEAP_PROPERTIES {
                        Type: D3D12_HEAP_TYPE_DEFAULT,
                        ..Default::default()
                    },
                    D3D12_HEAP_FLAG_NONE,
                    &D3D12_RESOURCE_DESC {
                        Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
                        Width: 64,
                        Height: 1,
                        DepthOrArraySize: 1,
                        MipLevels: 1,
                        Flags: D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
                        SampleDesc: DXGI_SAMPLE_DESC { Count: 1, ..Default::default() },
                        Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
                        ..Default::default()
                    },
                    D3D12_RESOURCE_STATE_COMMON,
                    None,
                    &mut resource,
                )
                .unwrap();
        }
        resource.unwrap()
    }

    #[test]
    fn barriers_emit_on_a_real_list() {
        let Some(device) = device() else {
            return;
        };
        if !supported(&device) {
            return;
        }
        // SAFETY: a direct allocator and an open list of it, closed below.
        unsafe {
            let allocator: ID3D12CommandAllocator = device
                .CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT)
                .unwrap();
            let list: ID3D12GraphicsCommandList = device
                .CreateCommandList(
                    0,
                    D3D12_COMMAND_LIST_TYPE_DIRECT,
                    &allocator,
                    None,
                )
                .unwrap();
            let l7: ID3D12GraphicsCommandList7 = list.cast().unwrap();
            // One resource per barrier: barriers chained on the same
            // resource in a group must agree on their before/after access.
            let r: Vec<ID3D12Resource> = (0..7).map(|_| buffer_resource(&device)).collect();
            emit_buffers(
                &l7,
                &[
                    copy_dst_to_copy_src(&r[0]),
                    copy_src_to_copy_dst(&r[1]),
                    indirect_to_compute_uav(&r[2]),
                    uav_to_indirect(&r[3]),
                    copy_dst_to_copy_src_and_constants(&r[4]),
                ],
            );
            // The ends keep the buffers usable later in this scope.
            emit_buffers(&l7, &[copy_dst_to_done(&r[5]), copy_src_to_done(&r[6])]);
            emit_buffers(&l7, &[indirect_to_done(&r[3])]);
            emit_global(&l7, &[global_uav_compute(), global_uav_shading(), global_uav_to_copy()]);
            l7.Close().unwrap();
        }
    }

    /// Phase 2's sequence on one buffer of the card copies' list, as
    /// `upcheck::record`, `send::Own::record` and `card_record` emit it: a
    /// compute read, then a copy into it, its word pass, the hash pass's read.
    #[test]
    fn phase_two_sequence_emits_on_a_real_list() {
        let Some(device) = device() else {
            return;
        };
        if !supported(&device) {
            return;
        }
        // SAFETY: a direct allocator and an open list of it, closed below.
        unsafe {
            let allocator: ID3D12CommandAllocator =
                device.CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT).unwrap();
            let list: ID3D12GraphicsCommandList =
                device.CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, &allocator, None).unwrap();
            let l7: ID3D12GraphicsCommandList7 = list.cast().unwrap();
            let r = buffer_resource(&device);
            let other = buffer_resource(&device);
            emit_buffers(&l7, &[compute_read_to_copy_dst(&r)]);
            emit_buffers(&l7, &[copy_dst_to_compute_uav(&r)]);
            emit_buffers(&l7, &[compute_uav_to_shader_read(&r), copy_dst_to_shader_read(&other)]);
            l7.Close().unwrap();
        }
    }

    #[test]
    fn phase_two_barriers_say_what_the_legacy_states_did() {
        let Some(device) = device() else {
            return;
        };
        let r = buffer_resource(&device);
        let b = compute_read_to_copy_dst(&r);
        assert_eq!((b.SyncBefore, b.AccessBefore), (D3D12_BARRIER_SYNC_COMPUTE_SHADING, D3D12_BARRIER_ACCESS_SHADER_RESOURCE));
        assert_eq!((b.SyncAfter, b.AccessAfter), (D3D12_BARRIER_SYNC_COPY, D3D12_BARRIER_ACCESS_COPY_DEST));
        let b = copy_dst_to_compute_uav(&r);
        assert_eq!((b.SyncBefore, b.AccessBefore), (D3D12_BARRIER_SYNC_COPY, D3D12_BARRIER_ACCESS_COPY_DEST));
        assert_eq!((b.SyncAfter, b.AccessAfter), (D3D12_BARRIER_SYNC_COMPUTE_SHADING, D3D12_BARRIER_ACCESS_UNORDERED_ACCESS));
        // `NON_PIXEL_SHADER_RESOURCE`: every stage but the pixel one reads.
        let b = copy_dst_to_shader_read(&r);
        assert_eq!((b.SyncBefore, b.AccessBefore), (D3D12_BARRIER_SYNC_COPY, D3D12_BARRIER_ACCESS_COPY_DEST));
        assert_eq!((b.SyncAfter, b.AccessAfter), (D3D12_BARRIER_SYNC_NON_PIXEL_SHADING, D3D12_BARRIER_ACCESS_SHADER_RESOURCE));
        let b = compute_uav_to_shader_read(&r);
        assert_eq!((b.SyncBefore, b.AccessBefore), (D3D12_BARRIER_SYNC_COMPUTE_SHADING, D3D12_BARRIER_ACCESS_UNORDERED_ACCESS));
        assert_eq!((b.SyncAfter, b.AccessAfter), (D3D12_BARRIER_SYNC_NON_PIXEL_SHADING, D3D12_BARRIER_ACCESS_SHADER_RESOURCE));
        for b in [compute_read_to_copy_dst(&r), copy_dst_to_compute_uav(&r), copy_dst_to_shader_read(&r), compute_uav_to_shader_read(&r)] {
            assert_eq!((b.Offset, b.Size), (0, u64::MAX));
        }
    }

    /// The card copies' list as phase 2 records it, run on the PC's adapter
    /// under the debug layer: no error or corruption message. Ignored: the
    /// layer, once on, is on for every device the process makes after it, so
    /// it runs alone (`-- --ignored --exact
    /// enhanced::tests::debug_layer_accepts_the_phase_two_list`).
    #[test]
    #[ignore = "turns on the debug layer for the whole process"]
    fn debug_layer_accepts_the_phase_two_list() {
        use windows::Win32::System::Threading::{CreateEventW, INFINITE, WaitForSingleObject};
        // SAFETY: plain creation, a list closed and run, waited for.
        unsafe {
            let mut layer: Option<ID3D12Debug> = None;
            if D3D12GetDebugInterface(&mut layer).is_err() {
                return;
            }
            let Some(layer) = layer else { return };
            layer.EnableDebugLayer();
            let Some(device) = device() else { return };
            if !supported(&device) {
                return;
            }
            let info: ID3D12InfoQueue = device.cast().unwrap();
            let upload = {
                let mut made: Option<ID3D12Resource> = None;
                device
                    .CreateCommittedResource(
                        &D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_UPLOAD, ..Default::default() },
                        D3D12_HEAP_FLAG_NONE,
                        &D3D12_RESOURCE_DESC {
                            Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
                            Width: 64,
                            Height: 1,
                            DepthOrArraySize: 1,
                            MipLevels: 1,
                            SampleDesc: DXGI_SAMPLE_DESC { Count: 1, ..Default::default() },
                            Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
                            ..Default::default()
                        },
                        D3D12_RESOURCE_STATE_GENERIC_READ,
                        None,
                        &mut made,
                    )
                    .unwrap();
                made.unwrap()
            };
            let shadow = buffer_resource(&device);
            let plain = buffer_resource(&device);
            let queue: ID3D12CommandQueue = device
                .CreateCommandQueue(&D3D12_COMMAND_QUEUE_DESC { Type: D3D12_COMMAND_LIST_TYPE_DIRECT, ..Default::default() })
                .unwrap();
            let allocator: ID3D12CommandAllocator =
                device.CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT).unwrap();
            let list: ID3D12GraphicsCommandList =
                device.CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, &allocator, None).unwrap();
            let l7: ID3D12GraphicsCommandList7 = list.cast().unwrap();
            // The looks read `shadow` (compute), then the sends copy into
            // it, its word pass writes it, and the hash pass reads it; a
            // buffer the sends only copy into goes straight to the hash pass.
            emit_buffers(&l7, &[compute_read_to_copy_dst(&shadow)]);
            list.CopyBufferRegion(&shadow, 0, &upload, 0, 64);
            list.CopyBufferRegion(&plain, 0, &upload, 0, 64);
            emit_buffers(&l7, &[copy_dst_to_compute_uav(&shadow)]);
            emit_buffers(&l7, &[compute_uav_to_shader_read(&shadow), copy_dst_to_shader_read(&plain)]);
            list.Close().unwrap();
            queue.ExecuteCommandLists(&[Some(list.cast().unwrap())]);
            let fence: ID3D12Fence = device.CreateFence(0, D3D12_FENCE_FLAG_NONE).unwrap();
            queue.Signal(&fence, 1).unwrap();
            let event = CreateEventW(None, false, false, None).unwrap();
            fence.SetEventOnCompletion(1, event).unwrap();
            WaitForSingleObject(event, INFINITE);
            device.GetDeviceRemovedReason().unwrap();
            let mut errors = Vec::new();
            for i in 0..info.GetNumStoredMessages() {
                let mut size = 0;
                if info.GetMessage(i, None, &mut size).is_err() {
                    continue;
                }
                let mut buffer = vec![0u64; size.div_ceil(8)];
                let message = buffer.as_mut_ptr().cast::<D3D12_MESSAGE>();
                if info.GetMessage(i, Some(message), &mut size).is_ok()
                    && (*message).Severity.0 <= D3D12_MESSAGE_SEVERITY_ERROR.0
                {
                    let m = &*message;
                    let text = std::slice::from_raw_parts(m.pDescription, m.DescriptionByteLength);
                    errors.push(String::from_utf8_lossy(text).into_owned());
                }
            }
            assert!(errors.is_empty(), "debug layer: {errors:#?}");
        }
    }

    /// Off (the switch is unset in tests), a group is the legacy barriers,
    /// built only from the legacy closures and recorded in one call.
    #[test]
    fn a_group_is_legacy_when_the_switch_is_off() {
        if env_on() {
            return;
        }
        let Some(device) = device() else {
            return;
        };
        let r = buffer_resource(&device);
        // SAFETY: a direct allocator and an open list of it, closed below.
        unsafe {
            let allocator: ID3D12CommandAllocator =
                device.CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT).unwrap();
            let list: ID3D12GraphicsCommandList =
                device.CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, &allocator, None).unwrap();
            let mut group = Group::for_list(&list);
            assert!(group.is_empty());
            group.push(
                || crate::host::transition(&r, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST),
                || panic!("the enhanced barrier is built only on an enhanced list"),
            );
            assert!(matches!(&group, Group::Legacy(b) if b.len() == 1));
            group.emit(&list);
            list.Close().unwrap();
        }
    }

    #[test]
    fn switch_is_off_unless_one() {
        assert!(!crate::switch::asks_on(None));
        assert!(crate::switch::asks_on(Some(std::ffi::OsStr::new("1"))));
        for value in ["0", "", "true", "yes", "2"] {
            assert!(
                !crate::switch::asks_on(Some(std::ffi::OsStr::new(value))),
                "{value:?}"
            );
        }
    }

    #[test]
    fn buffer_barriers_cover_the_whole_buffer() {
        let Some(device) = device() else {
            return;
        };
        let resource = buffer_resource(&device);
        for barrier in [
            copy_dst_to_copy_src(&resource),
            copy_src_to_copy_dst(&resource),
            indirect_to_compute_uav(&resource),
            uav_to_indirect(&resource),
            copy_dst_to_copy_src_and_constants(&resource),
            indirect_to_done(&resource),
            copy_dst_to_done(&resource),
            copy_src_to_done(&resource),
        ] {
            assert_eq!(barrier.Offset, 0);
            assert_eq!(barrier.Size, u64::MAX);
        }
    }

    #[test]
    fn copy_to_copy_stays_in_the_copy_scope() {
        let Some(device) = device() else {
            return;
        };
        let resource = buffer_resource(&device);
        let barrier = copy_dst_to_copy_src(&resource);
        assert_eq!(barrier.SyncBefore, D3D12_BARRIER_SYNC_COPY);
        assert_eq!(barrier.AccessBefore, D3D12_BARRIER_ACCESS_COPY_DEST);
        assert_eq!(barrier.SyncAfter, D3D12_BARRIER_SYNC_COPY);
        assert_eq!(barrier.AccessAfter, D3D12_BARRIER_ACCESS_COPY_SOURCE);
    }

    #[test]
    fn indirect_reads_order_before_rewrite() {
        let Some(device) = device() else {
            return;
        };
        let resource = buffer_resource(&device);
        let barrier = indirect_to_compute_uav(&resource);
        assert_eq!(barrier.SyncBefore, D3D12_BARRIER_SYNC_EXECUTE_INDIRECT);
        assert_eq!(barrier.AccessBefore, D3D12_BARRIER_ACCESS_INDIRECT_ARGUMENT);
        assert_eq!(barrier.SyncAfter, D3D12_BARRIER_SYNC_COMPUTE_SHADING);
        assert_eq!(barrier.AccessAfter, D3D12_BARRIER_ACCESS_UNORDERED_ACCESS);
    }

    #[test]
    fn compute_uav_to_indirect_argument() {
        let Some(device) = device() else {
            return;
        };
        let resource = buffer_resource(&device);
        let barrier = uav_to_indirect(&resource);
        assert_eq!(barrier.SyncBefore, D3D12_BARRIER_SYNC_COMPUTE_SHADING);
        assert_eq!(barrier.AccessBefore, D3D12_BARRIER_ACCESS_UNORDERED_ACCESS);
        assert_eq!(barrier.SyncAfter, D3D12_BARRIER_SYNC_EXECUTE_INDIRECT);
        assert_eq!(barrier.AccessAfter, D3D12_BARRIER_ACCESS_INDIRECT_ARGUMENT);
    }

    #[test]
    fn copy_source_to_dest_stays_in_copy() {
        let Some(device) = device() else {
            return;
        };
        let resource = buffer_resource(&device);
        let barrier = copy_src_to_copy_dst(&resource);
        assert_eq!(barrier.SyncBefore, D3D12_BARRIER_SYNC_COPY);
        assert_eq!(barrier.AccessBefore, D3D12_BARRIER_ACCESS_COPY_SOURCE);
        assert_eq!(barrier.SyncAfter, D3D12_BARRIER_SYNC_COPY);
        assert_eq!(barrier.AccessAfter, D3D12_BARRIER_ACCESS_COPY_DEST);
    }

    #[test]
    fn global_uav_compute_is_compute_scoped() {
        let barrier = global_uav_compute();
        assert_eq!(barrier.SyncBefore, D3D12_BARRIER_SYNC_COMPUTE_SHADING);
        assert_eq!(barrier.SyncAfter, D3D12_BARRIER_SYNC_COMPUTE_SHADING);
        assert_eq!(barrier.AccessBefore, D3D12_BARRIER_ACCESS_UNORDERED_ACCESS);
        assert_eq!(barrier.AccessAfter, D3D12_BARRIER_ACCESS_UNORDERED_ACCESS);
    }

    #[test]
    fn global_uav_shading_covers_all_shading_stages() {
        let barrier = global_uav_shading();
        assert_eq!(barrier.SyncBefore, D3D12_BARRIER_SYNC_ALL_SHADING);
        assert_eq!(barrier.SyncAfter, D3D12_BARRIER_SYNC_ALL_SHADING);
        assert_eq!(barrier.AccessBefore, D3D12_BARRIER_ACCESS_UNORDERED_ACCESS);
        let after = barrier.AccessAfter.0;
        for read in [
            D3D12_BARRIER_ACCESS_UNORDERED_ACCESS,
            D3D12_BARRIER_ACCESS_SHADER_RESOURCE,
            D3D12_BARRIER_ACCESS_CONSTANT_BUFFER,
        ] {
            assert_eq!(after & read.0, read.0, "{read:?}");
        }
    }

    #[test]
    fn global_uav_to_copy_orders_shaders_before_copies() {
        let barrier = global_uav_to_copy();
        assert_eq!(barrier.SyncBefore, D3D12_BARRIER_SYNC_ALL_SHADING);
        assert_eq!(barrier.SyncAfter, D3D12_BARRIER_SYNC_COPY);
        assert_eq!(barrier.AccessBefore, D3D12_BARRIER_ACCESS_UNORDERED_ACCESS);
        assert_ne!(barrier.AccessAfter.0 & D3D12_BARRIER_ACCESS_COPY_SOURCE.0, 0);
    }

    /// The spec forbids any access or barrier after `SyncAfter = NONE` in
    /// the same `ExecuteCommandLists`: the ends keep the buffer usable.
    #[test]
    fn done_barriers_leave_the_buffer_usable() {
        let Some(device) = device() else {
            return;
        };
        let resource = buffer_resource(&device);
        let dst = copy_dst_to_done(&resource);
        assert_eq!(dst.SyncBefore, D3D12_BARRIER_SYNC_COPY);
        assert_eq!(dst.AccessBefore, D3D12_BARRIER_ACCESS_COPY_DEST);
        assert_eq!(dst.SyncAfter, D3D12_BARRIER_SYNC_ALL);
        assert_eq!(dst.AccessAfter, D3D12_BARRIER_ACCESS_COMMON);
        let src = copy_src_to_done(&resource);
        assert_eq!(src.SyncBefore, D3D12_BARRIER_SYNC_COPY);
        assert_eq!(src.AccessBefore, D3D12_BARRIER_ACCESS_COPY_SOURCE);
        assert_eq!(src.SyncAfter, D3D12_BARRIER_SYNC_ALL);
        assert_eq!(src.AccessAfter, D3D12_BARRIER_ACCESS_COMMON);
        let ind = indirect_to_done(&resource);
        assert_eq!(ind.SyncBefore, D3D12_BARRIER_SYNC_EXECUTE_INDIRECT);
        assert_eq!(ind.SyncAfter, D3D12_BARRIER_SYNC_ALL);
    }
}
