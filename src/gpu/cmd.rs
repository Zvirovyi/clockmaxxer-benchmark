//! Recording commands.
use super::*;
use std::ffi::c_void;

/// A command buffer with its own pool. Copies name the same command buffer.
#[derive(Clone, Copy)]
pub struct Cmd {
    g: &'static Gpu,
    pub raw: vk::CommandBuffer,
    pool: vk::CommandPool,
    q: Q,
}

/// Depth (and stencil) attachment of a render pass.
pub struct Depth<'a> {
    pub image: &'a Img,
    /// None keeps the contents.
    pub clear: Option<f32>,
}

pub(super) fn range(aspect: vk::ImageAspectFlags, mip: u32, n: u32) -> vk::ImageSubresourceRange {
    vk::ImageSubresourceRange { aspect_mask: aspect, base_mip_level: mip, level_count: n, base_array_layer: 0, layer_count: 1 }
}
fn layer(aspect: vk::ImageAspectFlags, mip: u32) -> vk::ImageSubresourceLayers {
    vk::ImageSubresourceLayers { aspect_mask: aspect, mip_level: mip, base_array_layer: 0, layer_count: 1 }
}
const COLOR: vk::ImageAspectFlags = vk::ImageAspectFlags::COLOR;
fn corner(w: u32, h: u32) -> vk::Offset3D {
    vk::Offset3D { x: w as i32, y: h as i32, z: 1 }
}

pub(super) fn level(top: bool) -> vk::AccelerationStructureTypeKHR {
    if top { vk::AccelerationStructureTypeKHR::TOP_LEVEL } else { vk::AccelerationStructureTypeKHR::BOTTOM_LEVEL }
}
pub(super) fn geometry(top: bool, data: u64, count: u32) -> vk::AccelerationStructureGeometryKHR<'static> {
    let address = vk::DeviceOrHostAddressConstKHR { device_address: data };
    let g = vk::AccelerationStructureGeometryKHR::default().flags(vk::GeometryFlagsKHR::OPAQUE);
    if top {
        g.geometry_type(vk::GeometryTypeKHR::INSTANCES).geometry(vk::AccelerationStructureGeometryDataKHR {
            instances: vk::AccelerationStructureGeometryInstancesDataKHR::default().data(address),
        })
    } else {
        g.geometry_type(vk::GeometryTypeKHR::TRIANGLES).geometry(vk::AccelerationStructureGeometryDataKHR {
            triangles: vk::AccelerationStructureGeometryTrianglesDataKHR::default()
                .vertex_format(F::R32G32B32_SFLOAT)
                .vertex_data(address)
                .vertex_stride(12)
                .max_vertex(count * 3 - 1)
                .index_type(vk::IndexType::NONE_KHR),
        })
    }
}
pub(super) fn build_info<'a>(
    top: bool,
    g: &'a [vk::AccelerationStructureGeometryKHR<'a>],
) -> vk::AccelerationStructureBuildGeometryInfoKHR<'a> {
    use vk::BuildAccelerationStructureFlagsKHR as Fl;
    vk::AccelerationStructureBuildGeometryInfoKHR::default()
        .ty(level(top))
        .flags(if top { Fl::PREFER_FAST_BUILD } else { Fl::PREFER_FAST_TRACE })
        .geometries(g)
}

/// Collects descriptor writes for `Cmd::push` or `Gpu::update`. Offsets and sizes in bytes; size 0 = rest of the buffer.
#[derive(Default)]
pub struct Writes(Vec<(u32, u32, D, Item)>); // binding, array index, type, resource
enum Item {
    Buf(vk::DescriptorBufferInfo),
    Img(vk::DescriptorImageInfo),
    As(vk::AccelerationStructureKHR),
}
impl Writes {
    pub fn new() -> Writes {
        Writes::default()
    }
    fn add(mut self, slot: u32, index: u32, ty: D, item: Item) -> Self {
        self.0.push((slot, index, ty, item));
        self
    }
    fn buffer(self, slot: u32, ty: D, b: &Buf, offset: u64, size: u64) -> Self {
        let range = if size == 0 { vk::WHOLE_SIZE } else { size };
        self.add(slot, 0, ty, Item::Buf(vk::DescriptorBufferInfo { buffer: b.handle, offset, range }))
    }
    fn image(self, slot: u32, index: u32, ty: D, image_view: vk::ImageView, image_layout: L) -> Self {
        self.add(slot, index, ty, Item::Img(vk::DescriptorImageInfo { image_view, image_layout, ..Default::default() }))
    }
    pub fn buf(self, slot: u32, b: &Buf) -> Self {
        self.buffer(slot, D::STORAGE_BUFFER, b, 0, 0)
    }
    pub fn part(self, slot: u32, b: &Buf, offset: u64, size: u64) -> Self {
        self.buffer(slot, D::STORAGE_BUFFER, b, offset, size)
    }
    pub fn uniform(self, slot: u32, b: &Buf, offset: u64, size: u64) -> Self {
        self.buffer(slot, D::UNIFORM_BUFFER, b, offset, size)
    }
    /// Uniform buffer whose offset is given at bind time.
    pub fn dynamic_uniform(self, slot: u32, b: &Buf, offset: u64, size: u64) -> Self {
        self.buffer(slot, D::UNIFORM_BUFFER_DYNAMIC, b, offset, size)
    }
    /// Sampled image in the shader-read layout.
    pub fn tex(self, slot: u32, view: vk::ImageView) -> Self {
        self.tex_in(slot, 0, view, L::SHADER_READ_ONLY_OPTIMAL)
    }
    pub fn tex_in(self, slot: u32, index: u32, view: vk::ImageView, layout: L) -> Self {
        self.image(slot, index, D::SAMPLED_IMAGE, view, layout)
    }
    pub fn storage(self, slot: u32, view: vk::ImageView) -> Self {
        self.image(slot, 0, D::STORAGE_IMAGE, view, L::GENERAL)
    }
    pub fn smp(self, slot: u32, sampler: vk::Sampler) -> Self {
        self.add(slot, 0, D::SAMPLER, Item::Img(vk::DescriptorImageInfo { sampler, ..Default::default() }))
    }
    pub fn accel(self, slot: u32, a: &Accel) -> Self {
        self.add(slot, 0, D::ACCELERATION_STRUCTURE_KHR, Item::As(a.handle))
    }
    pub(super) fn with<R>(&self, set: vk::DescriptorSet, f: impl FnOnce(&[vk::WriteDescriptorSet]) -> R) -> R {
        // Kept apart because the writes point into it.
        let accels: Vec<_> = self
            .0
            .iter()
            .map(|w| match &w.3 {
                Item::As(a) => vk::WriteDescriptorSetAccelerationStructureKHR::default()
                    .acceleration_structures(std::slice::from_ref(a)),
                _ => vk::WriteDescriptorSetAccelerationStructureKHR::default(),
            })
            .collect();
        let writes: Vec<_> = self
            .0
            .iter()
            .zip(&accels)
            .map(|((slot, index, ty, item), accel)| {
                let mut w = vk::WriteDescriptorSet::default()
                    .dst_set(set)
                    .dst_binding(*slot)
                    .dst_array_element(*index)
                    .descriptor_type(*ty)
                    .descriptor_count(1);
                match item {
                    Item::Buf(b) => w = w.buffer_info(std::slice::from_ref(b)),
                    Item::Img(i) => w = w.image_info(std::slice::from_ref(i)),
                    Item::As(_) => w.p_next = std::ptr::from_ref(accel).cast::<c_void>(),
                }
                w
            })
            .collect();
        f(&writes)
    }
}

impl Gpu {
    pub fn cmd(&'static self, q: Q) -> Result<Cmd> {
        let info = vk::CommandPoolCreateInfo::default().queue_family_index(self.queues[q.0].family);
        let pool = unsafe { self.dev.create_command_pool(&info, None) }.at("vkCreateCommandPool")?;
        let info = vk::CommandBufferAllocateInfo::default().command_pool(pool).command_buffer_count(1);
        let raw = unsafe { self.dev.allocate_command_buffers(&info) }.at("vkAllocateCommandBuffers")?[0];
        Ok(Cmd { g: self, raw, pool, q })
    }
    pub fn cmds<const N: usize>(&'static self, q: Q) -> Result<[Cmd; N]> {
        let v: Vec<Cmd> = (0..N).map(|_| self.cmd(q)).collect::<Result<_>>()?;
        Ok(v.try_into().ok().expect("N command buffers"))
    }
    pub fn update(&self, set: vk::DescriptorSet, w: &Writes) {
        w.with(set, |w| unsafe { self.dev.update_descriptor_sets(w, &[]) });
    }
}

impl Cmd {
    /// Only call when the previous use of this command buffer has finished.
    pub fn begin(&self) -> Result {
        self.g.running()?;
        let r = unsafe { self.g.dev.reset_command_pool(self.pool, vk::CommandPoolResetFlags::empty()) };
        self.g.live(r, || "vkResetCommandPool".into())?;
        let info = vk::CommandBufferBeginInfo::default().flags(vk::CommandBufferUsageFlags::ONE_TIME_SUBMIT);
        self.g.live(unsafe { self.g.dev.begin_command_buffer(self.raw, &info) }, || "vkBeginCommandBuffer".into())
    }
    /// Ends and submits. The result is the value to wait for on this queue.
    pub fn submit(&self, what: &str, waits: &[(Q, u64)]) -> Result<u64> {
        self.g.submit(self.q, self.raw, what, waits, None)
    }
    /// As `submit`, for work that draws to a swapchain image.
    pub fn submit_frame(
        &self,
        what: &str,
        waits: &[(Q, u64)],
        acquired: vk::Semaphore,
        done: vk::Semaphore,
    ) -> Result<u64> {
        self.g.submit(self.q, self.raw, what, waits, Some((acquired, done)))
    }
    pub fn submit_and_wait(&self, what: &str, waits: &[(Q, u64)]) -> Result<u64> {
        let v = self.submit(what, waits)?;
        self.g.wait(self.q, v, what)?;
        Ok(v)
    }

    // ---- barriers -------------------------------------------------------------------------------

    pub fn barrier(&self, from: Use, to: Use) {
        let m = [vk::MemoryBarrier2::default()
            .src_stage_mask(from.0)
            .src_access_mask(from.1)
            .dst_stage_mask(to.0)
            .dst_access_mask(to.1)];
        let d = vk::DependencyInfo::default().memory_barriers(&m);
        unsafe { self.g.dev.cmd_pipeline_barrier2(self.raw, &d) };
    }
    pub fn full_barrier(&self) {
        self.barrier((S::ALL_COMMANDS, A::MEMORY_WRITE), (S::ALL_COMMANDS, A::MEMORY_READ | A::MEMORY_WRITE));
    }
    /// Orders two compute passes that touch the same data.
    pub fn compute_barrier(&self) {
        self.barrier(CS_WRITE, CS_RW);
    }
    /// Makes copied data visible to the CPU.
    pub fn host_barrier(&self) {
        self.barrier(COPY_WRITE, HOST_READ);
    }
    pub fn image_barrier(&self, i: &Img, layouts: (L, L), from: Use, to: Use) {
        self.image_barriers(&[image_barrier(i.handle, i.aspect, layouts, from, to)]);
    }
    pub fn mip_barrier(&self, i: &Img, mip: u32, layouts: (L, L), from: Use, to: Use) {
        self.image_barriers(&[
            image_barrier(i.handle, i.aspect, layouts, from, to).subresource_range(range(i.aspect, mip, 1))
        ]);
    }
    /// For swapchain images.
    pub fn swap_barrier(&self, image: vk::Image, layouts: (L, L), from: Use, to: Use) {
        self.image_barriers(&[image_barrier(image, COLOR, layouts, from, to)]);
    }
    pub fn image_barriers(&self, b: &[vk::ImageMemoryBarrier2]) {
        let d = vk::DependencyInfo::default().image_memory_barriers(b);
        unsafe { self.g.dev.cmd_pipeline_barrier2(self.raw, &d) };
    }

    // ---- pipelines ------------------------------------------------------------------------------

    pub fn bind(&self, p: &Pipe) {
        unsafe { self.g.dev.cmd_bind_pipeline(self.raw, p.point, p.handle) };
    }
    pub fn bind_set(&self, p: &Pipe, index: u32, set: vk::DescriptorSet) {
        self.bind_set_at(p.point, p.layout, index, set, &[]);
    }
    pub fn bind_set_at(
        &self,
        point: vk::PipelineBindPoint,
        layout: vk::PipelineLayout,
        index: u32,
        set: vk::DescriptorSet,
        dynamic: &[u32],
    ) {
        unsafe { self.g.dev.cmd_bind_descriptor_sets(self.raw, point, layout, index, &[set], dynamic) };
    }
    pub fn push(&self, p: &Pipe, w: &Writes) {
        w.with(vk::DescriptorSet::null(), |w| unsafe {
            self.g.push.cmd_push_descriptor_set(self.raw, p.point, p.layout, 0, w)
        });
    }
    pub fn constants(&self, p: &Pipe, v: &[u32]) {
        self.constants_at(p.layout, p.push_stages, 0, v);
    }
    pub fn constants_at(&self, layout: vk::PipelineLayout, stages: SH, first: u32, v: &[u32]) {
        let bytes = unsafe { std::slice::from_raw_parts(v.as_ptr().cast::<u8>(), size_of_val(v)) };
        unsafe { self.g.dev.cmd_push_constants(self.raw, layout, stages, first * 4, bytes) };
    }
    pub fn dispatch(&self, x: u32, y: u32) {
        unsafe { self.g.dev.cmd_dispatch(self.raw, x, y, 1) };
    }
    /// One compute pass: binds everything and dispatches.
    pub fn run(&self, p: &Pipe, w: &Writes, constants: &[u32], x: u32, y: u32) {
        self.bind(p);
        self.push(p, w);
        if !constants.is_empty() {
            self.constants(p, constants);
        }
        self.dispatch(x, y);
    }

    // ---- drawing --------------------------------------------------------------------------------

    /// `clear` = None keeps the colours. Sets viewport and scissor to w x h.
    pub fn begin_render(&self, w: u32, h: u32, colors: &[vk::ImageView], clear: Option<[f32; 4]>, depth: Option<Depth>) {
        let depth = depth.map(|d| {
            let clear = vk::ClearDepthStencilValue { depth: d.clear.unwrap_or(0.0), stencil: 0 };
            let a = attachment(d.image.mip_views[0], L::DEPTH_STENCIL_ATTACHMENT_OPTIMAL, d.clear.is_some())
                .clear_value(vk::ClearValue { depth_stencil: clear });
            (a, d.image.aspect.contains(vk::ImageAspectFlags::STENCIL))
        });
        let colors: Vec<_> = colors
            .iter()
            .map(|v| {
                let color = vk::ClearColorValue { float32: clear.unwrap_or_default() };
                attachment(*v, L::COLOR_ATTACHMENT_OPTIMAL, clear.is_some()).clear_value(vk::ClearValue { color })
            })
            .collect();
        self.begin_rendering(w, h, &colors, depth.as_ref().map(|d| &d.0), depth.as_ref().filter(|d| d.1).map(|d| &d.0));
    }
    /// Colour is kept; depth is tested but never written, so shaders may read the same depth image.
    pub fn begin_render_read_depth(&self, w: u32, h: u32, color: vk::ImageView, depth: &Img) {
        let c = [attachment(color, L::COLOR_ATTACHMENT_OPTIMAL, false)];
        let d = attachment(depth.view, L::DEPTH_STENCIL_READ_ONLY_OPTIMAL, false).store_op(vk::AttachmentStoreOp::NONE);
        self.begin_rendering(w, h, &c, Some(&d), None);
    }
    fn begin_rendering(
        &self,
        w: u32,
        h: u32,
        colors: &[vk::RenderingAttachmentInfo],
        depth: Option<&vk::RenderingAttachmentInfo>,
        stencil: Option<&vk::RenderingAttachmentInfo>,
    ) {
        let area = vk::Extent2D { width: w, height: h }.into();
        let mut info = vk::RenderingInfo::default().render_area(area).layer_count(1).color_attachments(colors);
        if let Some(d) = depth {
            info = info.depth_attachment(d);
        }
        if let Some(s) = stencil {
            info = info.stencil_attachment(s);
        }
        unsafe { self.g.dev.cmd_begin_rendering(self.raw, &info) };
        self.viewport(w, h);
    }
    /// Viewport and scissor, with y pointing up as in Direct3D, for which the shaders were written.
    pub fn viewport(&self, w: u32, h: u32) {
        let (fw, fh) = (w as f32, h as f32);
        let v = vk::Viewport { x: 0.0, y: fh, width: fw, height: -fh, min_depth: 0.0, max_depth: 1.0 };
        unsafe {
            self.g.dev.cmd_set_viewport(self.raw, 0, &[v]);
            self.g.dev.cmd_set_scissor(self.raw, 0, &[vk::Extent2D { width: w, height: h }.into()]);
        }
    }
    pub fn end_render(&self) {
        unsafe { self.g.dev.cmd_end_rendering(self.raw) };
    }
    pub fn draw(&self, vertices: u32) {
        unsafe { self.g.dev.cmd_draw(self.raw, vertices, 1, 0, 0) };
    }
    pub fn draw_indexed(&self, indices: u32, first: u32, base_vertex: i32) {
        unsafe { self.g.dev.cmd_draw_indexed(self.raw, indices, 1, first, base_vertex, 0) };
    }
    pub fn draw_mesh(&self, groups: u32) {
        let f = self.g.mesh.as_ref().expect("mesh shader support");
        unsafe { f.cmd_draw_mesh_tasks(self.raw, groups, 1, 1) };
    }
    /// Commands are 4 uints: vertexCount, instanceCount, firstVertex, firstInstance. The count is at the start of `args`.
    pub fn draw_indirect_count(&self, args: &Buf, offset: u64, max: u32) {
        unsafe { self.g.dev.cmd_draw_indirect_count(self.raw, args.handle, offset, args.handle, 0, max, 16) };
    }
    pub fn stencil_ref(&self, r: u32) {
        unsafe { self.g.dev.cmd_set_stencil_reference(self.raw, vk::StencilFaceFlags::FRONT_AND_BACK, r) };
    }
    /// 16-bit indices.
    pub fn mesh_input(&self, vertices: &Buf, indices: &Buf) {
        unsafe {
            self.g.dev.cmd_bind_vertex_buffers(self.raw, 0, &[vertices.handle], &[0]);
            self.g.dev.cmd_bind_index_buffer(self.raw, indices.handle, 0, vk::IndexType::UINT16);
        }
    }

    // ---- copies ---------------------------------------------------------------------------------

    pub fn fill(&self, b: &Buf, offset: u64, size: u64, v: u32) {
        unsafe { self.g.dev.cmd_fill_buffer(self.raw, b.handle, offset, size, v) };
    }
    pub fn copy(&self, s: &Buf, src_offset: u64, d: &Buf, dst_offset: u64, size: u64) {
        let r = vk::BufferCopy { src_offset, dst_offset, size };
        unsafe { self.g.dev.cmd_copy_buffer(self.raw, s.handle, d.handle, &[r]) };
    }
    /// Fills one mip. The image must be in TRANSFER_DST_OPTIMAL.
    pub fn copy_to_mip(&self, s: &Buf, offset: u64, d: &Img, mip: u32) {
        let r = vk::BufferImageCopy::default()
            .buffer_offset(offset)
            .image_subresource(layer(d.aspect, mip))
            .image_extent(vk::Extent3D { width: (d.w >> mip).max(1), height: (d.h >> mip).max(1), depth: 1 });
        unsafe {
            self.g.dev.cmd_copy_buffer_to_image(self.raw, s.handle, d.handle, L::TRANSFER_DST_OPTIMAL, &[r])
        };
    }
    /// Scales a colour image onto a swapchain image, which must be in TRANSFER_DST_OPTIMAL.
    pub fn blit(&self, s: &Img, layout: L, dst: vk::Image, w: u32, h: u32, linear: bool) {
        let r = vk::ImageBlit {
            src_subresource: layer(COLOR, 0),
            src_offsets: [vk::Offset3D::default(), corner(s.w, s.h)],
            dst_subresource: layer(COLOR, 0),
            dst_offsets: [vk::Offset3D::default(), corner(w, h)],
        };
        let filter = if linear { vk::Filter::LINEAR } else { vk::Filter::NEAREST };
        unsafe {
            self.g.dev.cmd_blit_image(self.raw, s.handle, layout, dst, L::TRANSFER_DST_OPTIMAL, &[r], filter)
        };
    }
    /// Combines the samples of an image. Layouts: TRANSFER_SRC_OPTIMAL to TRANSFER_DST_OPTIMAL.
    pub fn resolve(&self, s: &Img, d: &Img) {
        let r = vk::ImageResolve::default()
            .src_subresource(layer(COLOR, 0))
            .dst_subresource(layer(COLOR, 0))
            .extent(vk::Extent3D { width: d.w, height: d.h, depth: 1 });
        let (from, to) = (L::TRANSFER_SRC_OPTIMAL, L::TRANSFER_DST_OPTIMAL);
        unsafe { self.g.dev.cmd_resolve_image(self.raw, s.handle, from, d.handle, to, &[r]) };
    }
    /// The image must be in GENERAL.
    pub fn clear(&self, i: &Img, color: [f32; 4]) {
        let color = vk::ClearColorValue { float32: color };
        unsafe {
            self.g.dev.cmd_clear_color_image(self.raw, i.handle, L::GENERAL, &color, &[range(i.aspect, 0, i.mips)])
        };
    }

    // ---- ray tracing and timestamps -------------------------------------------------------------

    pub fn build_accel(&self, top: bool, dst: &Accel, data: u64, count: u32, scratch: &Buf) {
        let g = [geometry(top, data, count)];
        let info = build_info(top, &g)
            .dst_acceleration_structure(dst.handle)
            .scratch_data(vk::DeviceOrHostAddressKHR { device_address: scratch.address.next_multiple_of(256) });
        let ranges = [vk::AccelerationStructureBuildRangeInfoKHR::default().primitive_count(count)];
        let f = self.g.accel.as_ref().expect("ray tracing support");
        unsafe { f.cmd_build_acceleration_structures(self.raw, &[info], &[&ranges]) };
    }
    pub fn reset_timestamps(&self, pool: vk::QueryPool, first: u32, n: u32) {
        unsafe { self.g.dev.cmd_reset_query_pool(self.raw, pool, first, n) };
    }
    pub fn timestamp(&self, pool: vk::QueryPool, query: u32) {
        unsafe { self.g.dev.cmd_write_timestamp2(self.raw, S::ALL_COMMANDS, pool, query) };
    }
}

fn attachment(view: vk::ImageView, layout: L, clear: bool) -> vk::RenderingAttachmentInfo<'static> {
    vk::RenderingAttachmentInfo::default()
        .image_view(view)
        .image_layout(layout)
        .load_op(if clear { vk::AttachmentLoadOp::CLEAR } else { vk::AttachmentLoadOp::LOAD })
        .store_op(vk::AttachmentStoreOp::STORE)
}

/// A barrier for all mips, to batch several with `Cmd::image_barriers`.
pub fn image_barrier(
    image: vk::Image,
    aspect: vk::ImageAspectFlags,
    layouts: (L, L),
    from: Use,
    to: Use,
) -> vk::ImageMemoryBarrier2<'static> {
    vk::ImageMemoryBarrier2::default()
        .src_stage_mask(from.0)
        .src_access_mask(from.1)
        .dst_stage_mask(to.0)
        .dst_access_mask(to.1)
        .old_layout(layouts.0)
        .new_layout(layouts.1)
        .src_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
        .dst_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
        .image(image)
        .subresource_range(range(aspect, 0, vk::REMAINING_MIP_LEVELS))
}
