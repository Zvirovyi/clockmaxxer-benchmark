//! Shared Vulkan 1.3 layer for all tests.
//!
//! Rules it relies on:
//!  - Queues are joined with timeline semaphores (one per queue, value = submission number).
//!  - A resource last used on another queue needs a wait on that queue in `submit`. Waiting on the CPU alone is not enough.
//!  - Separate submissions on the SAME queue are not ordered in memory. If a submission touches something an earlier one
//!    wrote or read, begin it with `full_barrier` (or a precise one).
//!  - Resources are created CONCURRENT across the queue families in use, so no ownership transfers are needed. Images that are
//!    only render targets (not sampled, storage or copy destination) are the exception: use them on the graphics queue only.
//!  - GPU objects are left to process exit: after a hang, destroying them can block. So `Gpu` lives for the whole process.

mod cmd;
mod pipeline;
pub mod validation;

pub use cmd::{Cmd, Depth, Writes, image_barrier};
pub use pipeline::{Bind, Blend, Gfx, MeshSpec, Pipe};

use crate::error::{At, Error, Result};
use crate::platform::Window;
pub use ash::vk;
use ash::{ext, khr};
use std::collections::BTreeMap;
use std::ffi::{CStr, CString};
use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, Ordering};
use validation::Validation;

pub use vk::{
    AccessFlags2 as A, BufferUsageFlags as BU, DescriptorType as D, Format as F, ImageLayout as L, ImageUsageFlags as IU,
    PipelineStageFlags2 as S, ShaderStageFlags as SH,
};

/// Register shifts used when the shaders are compiled: t0 -> binding 100, u0 -> 200, s0 -> 300, b0 -> 400
pub const T0: u32 = 100;
pub const U0: u32 = 200;
pub const S0: u32 = 300;
pub const B0: u32 = 400;

/// Pipeline stages and what they do to memory there.
pub type Use = (S, A);
const fn both(a: A, b: A) -> A {
    A::from_raw(a.as_raw() | b.as_raw())
}
pub const SHADER_RW: A = both(A::SHADER_READ, A::SHADER_WRITE);
pub const NONE: Use = (S::NONE, A::NONE);
pub const CS_READ: Use = (S::COMPUTE_SHADER, A::SHADER_READ);
pub const CS_WRITE: Use = (S::COMPUTE_SHADER, A::SHADER_WRITE);
pub const CS_RW: Use = (S::COMPUTE_SHADER, SHADER_RW);
/// Earlier use only read, so there is nothing to make visible.
pub const CS_DONE: Use = (S::COMPUTE_SHADER, A::NONE);
pub const COPY_READ: Use = (S::ALL_TRANSFER, A::TRANSFER_READ);
pub const COPY_WRITE: Use = (S::ALL_TRANSFER, A::TRANSFER_WRITE);
pub const COPY_RW: Use = (S::ALL_TRANSFER, both(A::TRANSFER_READ, A::TRANSFER_WRITE));
pub const HOST_READ: Use = (S::HOST, A::HOST_READ);
pub const COLOR_WRITE: Use = (S::COLOR_ATTACHMENT_OUTPUT, A::COLOR_ATTACHMENT_WRITE);
pub const COLOR_RW: Use = (S::COLOR_ATTACHMENT_OUTPUT, both(A::COLOR_ATTACHMENT_READ, A::COLOR_ATTACHMENT_WRITE));
pub const COLOR_DONE: Use = (S::COLOR_ATTACHMENT_OUTPUT, A::NONE);
pub const DEPTH_STAGES: S = S::from_raw(S::EARLY_FRAGMENT_TESTS.as_raw() | S::LATE_FRAGMENT_TESTS.as_raw());
pub const DEPTH_WRITE: Use = (DEPTH_STAGES, A::DEPTH_STENCIL_ATTACHMENT_WRITE);
pub const DEPTH_RW: Use = (DEPTH_STAGES, both(A::DEPTH_STENCIL_ATTACHMENT_READ, A::DEPTH_STENCIL_ATTACHMENT_WRITE));
pub const ANY_READ: Use = (S::ALL_COMMANDS, A::MEMORY_READ);
pub const AS_WRITE: Use = (S::ACCELERATION_STRUCTURE_BUILD_KHR, A::ACCELERATION_STRUCTURE_WRITE_KHR);
pub const AS_RW: Use =
    (S::ACCELERATION_STRUCTURE_BUILD_KHR, both(A::ACCELERATION_STRUCTURE_READ_KHR, A::ACCELERATION_STRUCTURE_WRITE_KHR));

/// Names one of the GPU's queues. Several names may stand for the same queue.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub struct Q(usize);

struct Queue {
    handle: vk::Queue,
    family: u32,
    timeline: vk::Semaphore,
    name: &'static str,
    state: Mutex<QueueState>, // also guards the queue itself
}
#[derive(Default)]
struct QueueState {
    value: u64,
    marks: BTreeMap<u64, vk::Semaphore>, // validation runs only
}

/// Where the CPU side of a buffer lives.
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Mem {
    Gpu,
    /// The CPU writes.
    Upload,
    /// The CPU reads.
    Readback,
}

#[derive(Clone, Copy)]
pub struct Buf {
    pub handle: vk::Buffer,
    memory: vk::DeviceMemory, // null when the buffer lives in a `VramBlock`
    pub size: u64,
    pub address: u64,
    map: *mut u8,
}
// The mapping stays valid for the life of the buffer; who may touch it when is up to the tests' GPU waits.
unsafe impl Send for Buf {}
unsafe impl Sync for Buf {}
impl Buf {
    fn at(&self, offset: usize, bytes: usize) -> *mut u8 {
        assert!(!self.map.is_null() && offset + bytes <= self.size as usize, "CPU access outside a mapped buffer");
        unsafe { self.map.add(offset) }
    }
    /// The 32-bit value number `index`.
    pub fn u32(&self, index: usize) -> u32 {
        unsafe { self.at(index * 4, 4).cast::<u32>().read_volatile() }
    }
    pub fn f32(&self, index: usize) -> f32 {
        f32::from_bits(self.u32(index))
    }
    pub fn set_u32(&self, index: usize, v: u32) {
        unsafe { self.at(index * 4, 4).cast::<u32>().write_volatile(v) }
    }
    /// Copies plain numbers to a byte offset.
    pub fn write<T: Copy>(&self, offset: usize, data: &[T]) {
        let bytes = size_of_val(data);
        unsafe { std::ptr::copy_nonoverlapping(data.as_ptr().cast::<u8>(), self.at(offset, bytes), bytes) }
    }
}

#[derive(Clone)]
pub struct Img {
    pub handle: vk::Image,
    memory: vk::DeviceMemory,
    pub view: vk::ImageView,
    pub mip_views: Vec<vk::ImageView>,
    pub w: u32,
    pub h: u32,
    pub mips: u32,
    pub aspect: vk::ImageAspectFlags,
}

/// Ray tracing acceleration structure.
#[derive(Clone, Copy)]
pub struct Accel {
    pub handle: vk::AccelerationStructureKHR,
    pub address: u64,
}

pub struct Swapchain {
    pub handle: vk::SwapchainKHR,
    pub images: Vec<vk::Image>,
    pub views: Vec<vk::ImageView>,
    pub w: u32,
    pub h: u32,
    pub format: F,
    pub mode: &'static str,
    pub fifo: bool,
}

pub struct Failure {
    pub result: vk::Result,
    pub at: String,
}

pub struct Gpu {
    _entry: ash::Entry,
    entry_surface: Option<khr::surface::Instance>,
    instance: ash::Instance,
    pd: vk::PhysicalDevice,
    pub(crate) dev: ash::Device,
    push: khr::push_descriptor::Device,
    accel: Option<khr::acceleration_structure::Device>,
    mesh: Option<ext::mesh_shader::Device>,
    swap_fn: Option<khr::swapchain::Device>,
    memory: vk::PhysicalDeviceMemoryProperties,
    families: Vec<u32>,
    queues: Vec<Queue>,
    pub name: String,
    pub driver: String,
    /// PCI vendor ID
    pub vendor: u32,
    /// "0000:03:00.0", used to find the sensors of the same card.
    pub pci: Option<String>,
    pub timestamp_ns: f64,
    pub graphics: Q,
    pub compute: Q,
    pub compute_high: Q,
    pub transfer: Q,
    swapchain: Option<Swapchain>,
    validation: Option<Box<Validation>>,
    empty_fs: Mutex<vk::ShaderModule>,
    failed: AtomicBool,
    failure: Mutex<Option<Failure>>,
}

fn fixed_str(s: &[std::ffi::c_char]) -> String {
    let bytes: Vec<u8> = s.iter().take_while(|c| **c != 0).map(|c| *c as u8).collect();
    String::from_utf8_lossy(&bytes).into_owned()
}

impl Gpu {
    /// Without a window there is no swapchain.
    pub fn new(window: Option<&Window>, validate: bool) -> Result<Gpu> {
        let entry = unsafe { ash::Entry::load() }.map_err(|e| format!("The Vulkan loader was not found: {e}"))?;
        let mut exts: Vec<&CStr> = Vec::new();
        let mut layers: Vec<&CStr> = Vec::new();
        if let Some(w) = window {
            exts.extend([khr::surface::NAME, w.surface_extension()]);
        }
        if validate {
            validation::find_layer(&entry)?;
            layers.push(validation::LAYER);
            exts.push(ext::debug_utils::NAME);
        }
        let ptrs = |v: &[&CStr]| v.iter().map(|s| s.as_ptr()).collect::<Vec<_>>();
        let (ext_ptrs, layer_ptrs) = (ptrs(&exts), ptrs(&layers));
        let app = vk::ApplicationInfo::default().application_name(c"clockmaxxer").api_version(vk::API_VERSION_1_3);
        let info = vk::InstanceCreateInfo::default()
            .application_info(&app)
            .enabled_extension_names(&ext_ptrs)
            .enabled_layer_names(&layer_ptrs);
        let instance = unsafe { entry.create_instance(&info, None) }.at("vkCreateInstance")?;
        let validation = if validate { Some(Validation::install(&entry, &instance)?) } else { None };

        let pd = pick_gpu(&instance)?;
        let available: Vec<String> = unsafe { instance.enumerate_device_extension_properties(pd) }
            .at("vkEnumerateDeviceExtensionProperties")?
            .iter()
            .map(|e| fixed_str(&e.extension_name))
            .collect();
        let have = |n: &CStr| available.iter().any(|a| a.as_bytes() == n.to_bytes());

        let (name, driver, pci, timestamp_ns) = describe(&instance, pd, have(ext::pci_bus_info::NAME));
        if !have(khr::push_descriptor::NAME) {
            return Err("VK_KHR_push_descriptor is required".into());
        }
        let mut ray_tracing = have(khr::acceleration_structure::NAME)
            && have(khr::ray_query::NAME)
            && have(khr::deferred_host_operations::NAME);
        let mut mesh_shaders = have(ext::mesh_shader::NAME);

        // Ask what the GPU supports, then enable all of it except robust access, which would slow shaders down.
        let mut f11 = vk::PhysicalDeviceVulkan11Features::default();
        let mut f12 = vk::PhysicalDeviceVulkan12Features::default();
        let mut f13 = vk::PhysicalDeviceVulkan13Features::default();
        let mut fas = vk::PhysicalDeviceAccelerationStructureFeaturesKHR::default();
        let mut frq = vk::PhysicalDeviceRayQueryFeaturesKHR::default();
        let mut fms = vk::PhysicalDeviceMeshShaderFeaturesEXT::default();
        let mut f2 = vk::PhysicalDeviceFeatures2::default().push_next(&mut f11).push_next(&mut f12).push_next(&mut f13);
        if ray_tracing {
            f2 = f2.push_next(&mut fas).push_next(&mut frq);
        }
        if mesh_shaders {
            f2 = f2.push_next(&mut fms);
        }
        unsafe { instance.get_physical_device_features2(pd, &mut f2) };
        let mut features = f2.features;
        features.robust_buffer_access = vk::FALSE;
        ray_tracing &= fas.acceleration_structure != 0 && frq.ray_query != 0;
        mesh_shaders &= fms.mesh_shader != 0;
        f13.robust_image_access = vk::FALSE;
        f12.buffer_device_address_capture_replay = vk::FALSE;
        fas.acceleration_structure_capture_replay = vk::FALSE;
        fms.multiview_mesh_shader = vk::FALSE;
        fms.primitive_fragment_shading_rate_mesh_shader = vk::FALSE;
        fms.mesh_shader_queries = vk::FALSE;

        let mut use_exts = vec![khr::push_descriptor::NAME];
        if window.is_some() {
            use_exts.push(khr::swapchain::NAME);
        }
        if ray_tracing {
            use_exts.extend([
                khr::acceleration_structure::NAME,
                khr::ray_query::NAME,
                khr::deferred_host_operations::NAME,
            ]);
        }
        if mesh_shaders {
            use_exts.push(ext::mesh_shader::NAME);
        }
        if have(ext::memory_budget::NAME) {
            use_exts.push(ext::memory_budget::NAME);
        }

        let plan = QueuePlan::new(&unsafe { instance.get_physical_device_queue_family_properties(pd) })?;
        let priorities = [0.5f32, 1.0, 0.5];
        let queue_infos: Vec<_> = plan
            .counts
            .iter()
            .map(|(&f, &n)| {
                vk::DeviceQueueCreateInfo::default().queue_family_index(f).queue_priorities(&priorities[..n as usize])
            })
            .collect();
        let use_ptrs = ptrs(&use_exts);
        // The structures still point at each other from the query above.
        f11.p_next = std::ptr::null_mut();
        f12.p_next = std::ptr::null_mut();
        f13.p_next = std::ptr::null_mut();
        fas.p_next = std::ptr::null_mut();
        frq.p_next = std::ptr::null_mut();
        fms.p_next = std::ptr::null_mut();
        let mut info = vk::DeviceCreateInfo::default()
            .queue_create_infos(&queue_infos)
            .enabled_extension_names(&use_ptrs)
            .enabled_features(&features)
            .push_next(&mut f11)
            .push_next(&mut f12)
            .push_next(&mut f13);
        if ray_tracing {
            info = info.push_next(&mut fas).push_next(&mut frq);
        }
        if mesh_shaders {
            info = info.push_next(&mut fms);
        }
        let dev = unsafe { instance.create_device(pd, &info, None) }.at("vkCreateDevice")?;

        let mut queues = Vec::new();
        for &(family, index, name) in &plan.queues {
            queues.push(Queue {
                handle: unsafe { dev.get_device_queue(family, index) },
                family,
                timeline: timeline(&dev)?,
                name,
                state: Mutex::default(),
            });
        }
        let mut gpu = Gpu {
            entry_surface: window.map(|_| khr::surface::Instance::new(&entry, &instance)),
            push: khr::push_descriptor::Device::new(&instance, &dev),
            accel: ray_tracing.then(|| khr::acceleration_structure::Device::new(&instance, &dev)),
            mesh: mesh_shaders.then(|| ext::mesh_shader::Device::new(&instance, &dev)),
            swap_fn: window.map(|_| khr::swapchain::Device::new(&instance, &dev)),
            memory: unsafe { instance.get_physical_device_memory_properties(pd) },
            families: plan.counts.keys().copied().collect(),
            queues,
            name,
            driver,
            vendor: unsafe { instance.get_physical_device_properties(pd) }.vendor_id,
            pci,
            timestamp_ns,
            graphics: Q(plan.graphics),
            compute: Q(plan.compute),
            compute_high: Q(plan.compute_high),
            transfer: Q(plan.transfer),
            swapchain: None,
            validation,
            empty_fs: Mutex::default(),
            failed: AtomicBool::new(false),
            failure: Mutex::new(None),
            _entry: entry,
            instance,
            pd,
            dev,
        };
        if let Some(w) = window {
            gpu.create_swapchain(w)?;
        }
        Ok(gpu)
    }

    pub fn ray_tracing(&self) -> bool {
        self.accel.is_some()
    }
    pub fn mesh_shaders(&self) -> bool {
        self.mesh.is_some()
    }
    pub fn queue_name(&self, q: Q) -> &'static str {
        self.queues[q.0].name
    }

    // ---- failures -------------------------------------------------------------------------------

    /// Records the first run-time failure. DEVICE_LOST is a real hang; TIMEOUT is a stall.
    pub fn fail(&self, result: vk::Result, at: &str) {
        let mut f = self.failure.lock().unwrap();
        if f.is_none() {
            *f = Some(Failure { result, at: at.into() });
            self.failed.store(true, Ordering::Release);
        }
    }
    pub fn failed(&self) -> bool {
        self.failed.load(Ordering::Acquire)
    }
    pub fn failure(&self) -> std::sync::MutexGuard<'_, Option<Failure>> {
        self.failure.lock().unwrap()
    }
    /// For calls made while the test runs: a failure is recorded and stops the test.
    fn live<T>(&self, r: ash::prelude::VkResult<T>, at: impl FnOnce() -> String) -> Result<T> {
        match r {
            Ok(v) if !self.failed() => Ok(v),
            Ok(_) => Err(Error::Stopped),
            Err(e) => {
                self.fail(e, &at());
                Err(Error::Stopped)
            }
        }
    }
    fn running(&self) -> Result {
        if self.failed() { Err(Error::Stopped) } else { Ok(()) }
    }

    pub fn validating(&self) -> bool {
        self.validation.is_some()
    }
    /// Errors, warnings and the first messages of the validation layer.
    pub fn validation_log(&self) -> (u32, u32, Vec<String>) {
        self.validation.as_ref().map_or((0, 0, Vec::new()), |v| v.log())
    }

    // ---- memory ---------------------------------------------------------------------------------

    fn memory_type(&self, bits: u32, need: vk::MemoryPropertyFlags, prefer: vk::MemoryPropertyFlags) -> Result<u32> {
        // Slow types meant for debugging on AMD
        let skip = vk::MemoryPropertyFlags::DEVICE_COHERENT_AMD | vk::MemoryPropertyFlags::DEVICE_UNCACHED_AMD;
        let types = self.memory.memory_types_as_slice();
        [need | prefer, need]
            .iter()
            .find_map(|w| {
                types.iter().enumerate().position(|(i, t)| {
                    bits >> i & 1 != 0 && t.property_flags.contains(*w) && !t.property_flags.intersects(skip)
                })
            })
            .map(|i| i as u32)
            .ok_or_else(|| "No suitable memory type".into())
    }
    fn allocate(&self, req: vk::MemoryRequirements, size: u64, mem: Mem, address: bool) -> Result<vk::DeviceMemory> {
        use vk::MemoryPropertyFlags as P;
        let host = P::HOST_VISIBLE | P::HOST_COHERENT;
        let (need, prefer) = match mem {
            Mem::Gpu => (P::DEVICE_LOCAL, P::empty()),
            Mem::Upload => (host, P::empty()),
            Mem::Readback => (host, P::HOST_CACHED),
        };
        let mut flags = vk::MemoryAllocateFlagsInfo::default().flags(vk::MemoryAllocateFlags::DEVICE_ADDRESS);
        let mut info = vk::MemoryAllocateInfo::default()
            .allocation_size(size)
            .memory_type_index(self.memory_type(req.memory_type_bits, need, prefer)?);
        if address {
            info = info.push_next(&mut flags);
        }
        unsafe { self.dev.allocate_memory(&info, None) }.at("vkAllocateMemory")
    }
    fn raw_buffer(&self, size: u64, usage: BU) -> Result<vk::Buffer> {
        let mut info = vk::BufferCreateInfo::default().size(size).usage(usage);
        if self.families.len() > 1 {
            info = info.sharing_mode(vk::SharingMode::CONCURRENT).queue_family_indices(&self.families);
        }
        unsafe { self.dev.create_buffer(&info, None) }.at("vkCreateBuffer")
    }
    pub fn buffer(&self, size: u64, usage: BU, mem: Mem) -> Result<Buf> {
        let handle = self.raw_buffer(size, usage)?;
        let req = unsafe { self.dev.get_buffer_memory_requirements(handle) };
        let address = usage.contains(BU::SHADER_DEVICE_ADDRESS);
        let memory = self.allocate(req, req.size, mem, address).inspect_err(|_| unsafe {
            self.dev.destroy_buffer(handle, None);
        })?;
        let mut b = Buf { handle, memory, size, address: 0, map: std::ptr::null_mut() };
        unsafe {
            self.dev.bind_buffer_memory(handle, memory, 0).at("vkBindBufferMemory")?;
            if mem != Mem::Gpu {
                let map = self.dev.map_memory(memory, 0, vk::WHOLE_SIZE, vk::MemoryMapFlags::empty());
                b.map = map.at("vkMapMemory")?.cast();
            }
            if address {
                b.address = self.dev.get_buffer_device_address(&vk::BufferDeviceAddressInfo::default().buffer(handle));
            }
        }
        Ok(b)
    }
    /// The GPU must have finished with it. After a failure nothing is freed.
    pub fn free_buffer(&self, b: Buf) {
        if !self.failed() {
            unsafe {
                self.dev.destroy_buffer(b.handle, None);
                self.dev.free_memory(b.memory, None);
            }
        }
    }

    pub fn image(&self, w: u32, h: u32, mips: u32, format: F, usage: IU, samples: u32) -> Result<Img> {
        use vk::ImageAspectFlags as Asp;
        let aspect = match format {
            F::D32_SFLOAT => Asp::DEPTH,
            F::D24_UNORM_S8_UINT | F::D32_SFLOAT_S8_UINT => Asp::DEPTH | Asp::STENCIL,
            _ => Asp::COLOR,
        };
        let mut info = vk::ImageCreateInfo::default()
            .image_type(vk::ImageType::TYPE_2D)
            .format(format)
            .extent(vk::Extent3D { width: w, height: h, depth: 1 })
            .mip_levels(mips)
            .array_layers(1)
            .samples(vk::SampleCountFlags::from_raw(samples))
            .usage(usage);
        // Pure render targets stay on the graphics queue, which keeps them compressed.
        if self.families.len() > 1 && usage.intersects(IU::SAMPLED | IU::STORAGE | IU::TRANSFER_DST) {
            info = info.sharing_mode(vk::SharingMode::CONCURRENT).queue_family_indices(&self.families);
        }
        let handle = unsafe { self.dev.create_image(&info, None) }.at("vkCreateImage")?;
        let req = unsafe { self.dev.get_image_memory_requirements(handle) };
        let memory = self.allocate(req, req.size, Mem::Gpu, false)?;
        unsafe { self.dev.bind_image_memory(handle, memory, 0) }.at("vkBindImageMemory")?;
        let mut img = Img { handle, memory, view: vk::ImageView::null(), mip_views: Vec::new(), w, h, mips, aspect };
        if usage.intersects(!(IU::TRANSFER_SRC | IU::TRANSFER_DST)) {
            // A shader may only see one aspect of a depth/stencil image.
            let sampled_depth = aspect.contains(Asp::DEPTH) && usage.contains(IU::SAMPLED);
            img.view = self.view(handle, format, if sampled_depth { Asp::DEPTH } else { aspect }, 0, mips)?;
            img.mip_views = if mips == 1 {
                vec![img.view]
            } else {
                (0..mips).map(|m| self.view(handle, format, aspect, m, 1)).collect::<Result<_>>()?
            };
        }
        Ok(img)
    }
    fn view(&self, image: vk::Image, format: F, aspect: vk::ImageAspectFlags, mip: u32, n: u32) -> Result<vk::ImageView> {
        let info = vk::ImageViewCreateInfo::default()
            .image(image)
            .view_type(vk::ImageViewType::TYPE_2D)
            .format(format)
            .subresource_range(cmd::range(aspect, mip, n));
        unsafe { self.dev.create_image_view(&info, None) }.at("vkCreateImageView")
    }
    pub fn free_image(&self, i: &Img) {
        if self.failed() {
            return;
        }
        unsafe {
            if i.mips > 1 {
                i.mip_views.iter().for_each(|v| self.dev.destroy_image_view(*v, None));
            }
            self.dev.destroy_image_view(i.view, None);
            self.dev.destroy_image(i.handle, None);
            self.dev.free_memory(i.memory, None);
        }
    }
    pub fn sampler(&self, linear: bool, wrap: bool, aniso: f32) -> Result<vk::Sampler> {
        let filter = if linear { vk::Filter::LINEAR } else { vk::Filter::NEAREST };
        let mip = if linear { vk::SamplerMipmapMode::LINEAR } else { vk::SamplerMipmapMode::NEAREST };
        let edge = if wrap { vk::SamplerAddressMode::REPEAT } else { vk::SamplerAddressMode::CLAMP_TO_EDGE };
        let info = vk::SamplerCreateInfo::default()
            .mag_filter(filter)
            .min_filter(filter)
            .mipmap_mode(mip)
            .address_mode_u(edge)
            .address_mode_v(edge)
            .address_mode_w(edge)
            .anisotropy_enable(aniso > 1.0)
            .max_anisotropy(aniso)
            .max_lod(1000.0);
        unsafe { self.dev.create_sampler(&info, None) }.at("vkCreateSampler")
    }

    /// For each heap: whether it is GPU memory, its size, bytes used and bytes available.
    fn budgets(&self) -> Vec<(bool, u64, u64, u64)> {
        let mut b = vk::PhysicalDeviceMemoryBudgetPropertiesEXT::default();
        let mut p = vk::PhysicalDeviceMemoryProperties2::default().push_next(&mut b);
        unsafe { self.instance.get_physical_device_memory_properties2(self.pd, &mut p) };
        let heaps = p.memory_properties;
        heaps
            .memory_heaps_as_slice()
            .iter()
            .enumerate()
            .map(|(i, h)| (h.flags.contains(vk::MemoryHeapFlags::DEVICE_LOCAL), h.size, b.heap_usage[i], b.heap_budget[i]))
            .collect()
    }
    /// Bytes used by and available to this process in GPU memory. (0, 0) without VK_EXT_memory_budget. Counts the largest heap:
    /// without Resizable BAR, some drivers list the part that the CPU can reach as a small one of its own.
    pub fn budget(&self) -> (u64, u64) {
        self.budgets().iter().filter(|h| h.0).max_by_key(|h| h.1).map_or((0, 0), |h| (h.2, h.3))
    }
    /// Budget of the largest heap in system memory. 0 = none.
    pub fn system_budget(&self) -> u64 {
        self.budgets().iter().filter(|h| !h.0).map(|h| h.3).max().unwrap_or(0)
    }

    const VRAM_USAGE: BU =
        BU::from_raw(BU::STORAGE_BUFFER.as_raw() | BU::TRANSFER_SRC.as_raw() | BU::TRANSFER_DST.as_raw());
    /// One block of video memory with room for buffers of `chunk` bytes, back to back.
    pub fn vram_block(&self, size: u64, chunk: u64) -> Result<vk::DeviceMemory> {
        let b = self.raw_buffer(chunk, Self::VRAM_USAGE)?;
        let req = unsafe { self.dev.get_buffer_memory_requirements(b) };
        unsafe { self.dev.destroy_buffer(b, None) };
        if req.size != chunk || !chunk.is_multiple_of(req.alignment) {
            return Err("buffers cannot be packed into a memory block on this driver".into());
        }
        self.allocate(req, size, Mem::Gpu, false)
    }
    /// A buffer inside a block. Freeing it leaves the block alone.
    pub fn vram_buffer(&self, block: vk::DeviceMemory, offset: u64, size: u64) -> Result<Buf> {
        let handle = self.raw_buffer(size, Self::VRAM_USAGE)?;
        unsafe { self.dev.bind_buffer_memory(handle, block, offset) }.at("vkBindBufferMemory")?;
        Ok(Buf { handle, memory: vk::DeviceMemory::null(), size, address: 0, map: std::ptr::null_mut() })
    }
    pub fn vram_free(&self, block: vk::DeviceMemory) {
        if !self.failed() {
            unsafe { self.dev.free_memory(block, None) };
        }
    }

    // ---- what the GPU supports ------------------------------------------------------------------

    pub fn linear_filter(&self, format: F) -> bool {
        let p = unsafe { self.instance.get_physical_device_format_properties(self.pd, format) };
        p.optimal_tiling_features.contains(vk::FormatFeatureFlags::SAMPLED_IMAGE_FILTER_LINEAR)
    }
    pub fn supports_2x_msaa(&self, format: F, usage: IU) -> bool {
        let p = unsafe {
            self.instance.get_physical_device_image_format_properties(
                self.pd,
                format,
                vk::ImageType::TYPE_2D,
                vk::ImageTiling::OPTIMAL,
                usage,
                vk::ImageCreateFlags::empty(),
            )
        };
        p.is_ok_and(|p| p.sample_counts.contains(vk::SampleCountFlags::TYPE_2))
    }

    // ---- queues ---------------------------------------------------------------------------------

    /// Number of the newest submission on a queue.
    pub fn value(&self, q: Q) -> u64 {
        self.queues[q.0].state.lock().unwrap().value
    }
    pub fn completed(&self, q: Q) -> Result<u64> {
        let r = unsafe { self.dev.get_semaphore_counter_value(self.queues[q.0].timeline) };
        self.live(r, || "vkGetSemaphoreCounterValue".into())
    }
    /// Waits up to 10 s for a submission. Longer counts as a stall.
    pub fn wait(&self, q: Q, value: u64, what: &str) -> Result {
        self.running()?;
        if value == 0 {
            return Ok(());
        }
        let (sems, values) = ([self.queues[q.0].timeline], [value]);
        let info = vk::SemaphoreWaitInfo::default().semaphores(&sems).values(&values);
        self.live(unsafe { self.dev.wait_semaphores(&info, 10_000_000_000) }, || format!("{what} wait"))
    }
    /// Waits for everything submitted so far on all queues.
    pub fn drain(&self) -> Result {
        [self.graphics, self.compute, self.compute_high, self.transfer]
            .into_iter()
            .try_for_each(|q| self.wait(q, self.value(q), self.queue_name(q)))
    }

    /// Validation runs only. The layer reports a false race when a wait skips over earlier values of a timeline semaphore, so
    /// each submission also signals a semaphore of its own and waits use that one. Missing waits are still reported.
    fn mark(&self, q: Q, state: &mut QueueState) -> Result<vk::Semaphore> {
        let (value, mark) = (state.value + 1, timeline(&self.dev)?);
        let done = self.completed(q)?;
        state.marks.insert(value, mark);
        while state.marks.len() > 16384 {
            let first = *state.marks.keys().next().unwrap();
            if first + 1 >= done {
                break;
            }
            unsafe { self.dev.destroy_semaphore(state.marks.remove(&first).unwrap(), None) };
        }
        Ok(mark)
    }
    fn wait_target(&self, q: Q, value: u64) -> (vk::Semaphore, u64) {
        let queue = &self.queues[q.0];
        if self.validating() {
            let state = queue.state.lock().unwrap();
            // Dropped long ago: use the oldest one kept.
            let oldest = state.marks.iter().next().filter(|(k, _)| **k > value).map(|(_, m)| m);
            if let Some(m) = state.marks.get(&value).or(oldest) {
                return (*m, 1);
            }
        }
        (queue.timeline, value)
    }
    /// Returns the value to wait for. `swap` = binary semaphores to wait for and to signal, for the swapchain only.
    fn submit(
        &self,
        q: Q,
        c: vk::CommandBuffer,
        what: &str,
        waits: &[(Q, u64)],
        swap: Option<(vk::Semaphore, vk::Semaphore)>,
    ) -> Result<u64> {
        self.live(unsafe { self.dev.end_command_buffer(c) }, || format!("{what} vkEndCommandBuffer"))?;
        let info = |s, v, stage| vk::SemaphoreSubmitInfo::default().semaphore(s).value(v).stage_mask(stage);
        let mut wait: Vec<_> = waits
            .iter()
            .filter(|w| w.1 != 0)
            .map(|w| {
                let (sem, value) = self.wait_target(w.0, w.1);
                info(sem, value, S::ALL_COMMANDS)
            })
            .collect();
        let queue = &self.queues[q.0];
        let mut state = queue.state.lock().unwrap();
        let mut signal = vec![info(queue.timeline, state.value + 1, S::ALL_COMMANDS)];
        if let Some((acquired, done)) = swap {
            wait.push(info(acquired, 0, S::COLOR_ATTACHMENT_OUTPUT));
            signal.push(info(done, 0, S::ALL_COMMANDS));
        }
        if self.validating() {
            signal.push(info(self.mark(q, &mut state)?, 1, S::ALL_COMMANDS));
        }
        let cmds = [vk::CommandBufferSubmitInfo::default().command_buffer(c)];
        let submit = vk::SubmitInfo2::default()
            .wait_semaphore_infos(&wait)
            .command_buffer_infos(&cmds)
            .signal_semaphore_infos(&signal);
        validation::set_current(if self.validating() { what } else { "" });
        let r = unsafe { self.dev.queue_submit2(queue.handle, &[submit], vk::Fence::null()) };
        validation::set_current("");
        self.live(r, || format!("{what} vkQueueSubmit2"))?;
        state.value += 1;
        Ok(state.value)
    }

    // ---- ray tracing ----------------------------------------------------------------------------

    /// `data`: address of float3 vertices (bottom level) or 64-byte instances (top level). `count`: triangles or instances.
    /// Also returns the scratch size, which includes room for alignment.
    pub fn create_accel(&self, top: bool, data: u64, count: u32) -> Result<(Accel, u64)> {
        let f = self.accel.as_ref().ok_or("This GPU has no ray tracing")?;
        let geometry = [cmd::geometry(top, data, count)];
        let info = cmd::build_info(top, &geometry);
        let mut size = vk::AccelerationStructureBuildSizesInfoKHR::default();
        unsafe {
            let device = vk::AccelerationStructureBuildTypeKHR::DEVICE;
            f.get_acceleration_structure_build_sizes(device, &info, &[count], &mut size);
        }
        let bytes = size.acceleration_structure_size;
        let storage =
            self.buffer(bytes, BU::ACCELERATION_STRUCTURE_STORAGE_KHR | BU::SHADER_DEVICE_ADDRESS, Mem::Gpu)?;
        let create =
            vk::AccelerationStructureCreateInfoKHR::default().buffer(storage.handle).size(bytes).ty(cmd::level(top));
        let handle =
            unsafe { f.create_acceleration_structure(&create, None) }.at("vkCreateAccelerationStructureKHR")?;
        let query = vk::AccelerationStructureDeviceAddressInfoKHR::default().acceleration_structure(handle);
        let address = unsafe { f.get_acceleration_structure_device_address(&query) };
        Ok((Accel { handle, address }, size.build_scratch_size + 256))
    }

    // ---- timestamps -----------------------------------------------------------------------------

    pub fn timestamps(&self, n: u32) -> Result<vk::QueryPool> {
        let info = vk::QueryPoolCreateInfo::default().query_type(vk::QueryType::TIMESTAMP).query_count(n);
        unsafe { self.dev.create_query_pool(&info, None) }.at("vkCreateQueryPool")
    }
    /// Two neighbouring timestamps. None = not available yet.
    pub fn read_timestamps(&self, pool: vk::QueryPool, first: u32) -> Option<(u64, u64)> {
        let mut t = [0u64; 2];
        match unsafe { self.dev.get_query_pool_results(pool, first, &mut t, vk::QueryResultFlags::TYPE_64) } {
            Ok(()) => Some((t[0], t[1])),
            Err(vk::Result::NOT_READY) => None,
            Err(e) => {
                self.fail(e, "vkGetQueryPoolResults");
                None
            }
        }
    }

    // ---- window ---------------------------------------------------------------------------------

    fn create_swapchain(&mut self, window: &Window) -> Result {
        let (sf, wf) = match (&self.entry_surface, &self.swap_fn) {
            (Some(s), Some(w)) => (s, w),
            _ => return Err("the GPU was opened without window support".into()),
        };
        let surface = window.create_surface(&self._entry, &self.instance)?;
        let family = self.queues[self.graphics.0].family;
        let (caps, formats, modes) = unsafe {
            if !sf.get_physical_device_surface_support(self.pd, family, surface).at("surface support")? {
                return Err("The graphics queue cannot present".into());
            }
            (
                sf.get_physical_device_surface_capabilities(self.pd, surface).at("surface capabilities")?,
                sf.get_physical_device_surface_formats(self.pd, surface).at("surface formats")?,
                sf.get_physical_device_surface_present_modes(self.pd, surface).at("present modes")?,
            )
        };
        let extent = match caps.current_extent {
            e if e.width != u32::MAX => e,
            // On Wayland the window takes the size of its images.
            _ => vk::Extent2D { width: window.size().0, height: window.size().1 },
        };
        let format = formats
            .iter()
            .find(|f| matches!(f.format, F::R8G8B8A8_UNORM | F::B8G8R8A8_UNORM))
            .ok_or("No 8-bit swapchain format")?;
        use vk::PresentModeKHR as M;
        let (mode, name) = [(M::IMMEDIATE, "immediate (uncapped)"), (M::MAILBOX, "mailbox (uncapped)")]
            .into_iter()
            .find(|m| modes.contains(&m.0))
            .unwrap_or((M::FIFO, "fifo (display rate)"));
        let mut count = caps.min_image_count.max(3);
        if mode == M::MAILBOX {
            count = count.max(4); // one more, so rendering never waits for the display
        }
        if caps.max_image_count != 0 {
            count = count.min(caps.max_image_count);
        }
        let info = vk::SwapchainCreateInfoKHR::default()
            .surface(surface)
            .min_image_count(count)
            .image_format(format.format)
            .image_color_space(format.color_space)
            .image_extent(extent)
            .image_array_layers(1)
            .image_usage(IU::COLOR_ATTACHMENT | IU::TRANSFER_DST)
            .pre_transform(vk::SurfaceTransformFlagsKHR::IDENTITY)
            .composite_alpha(vk::CompositeAlphaFlagsKHR::OPAQUE)
            .present_mode(mode)
            .clipped(true);
        let handle = unsafe { wf.create_swapchain(&info, None) }.at("vkCreateSwapchainKHR")?;
        let images = unsafe { wf.get_swapchain_images(handle) }.at("vkGetSwapchainImagesKHR")?;
        let views = images
            .iter()
            .map(|i| self.view(*i, format.format, vk::ImageAspectFlags::COLOR, 0, 1))
            .collect::<Result<_>>()?;
        self.swapchain = Some(Swapchain {
            handle,
            images,
            views,
            w: extent.width,
            h: extent.height,
            format: format.format,
            mode: name,
            fifo: mode == M::FIFO,
        });
        Ok(())
    }
    /// Only for tests that run with a window.
    pub fn swap(&self) -> &Swapchain {
        self.swapchain.as_ref().expect("this test needs a window")
    }
    pub fn has_swapchain(&self) -> bool {
        self.swapchain.is_some()
    }
    /// Binary semaphore, for the swapchain.
    pub fn semaphore(&self) -> Result<vk::Semaphore> {
        unsafe { self.dev.create_semaphore(&vk::SemaphoreCreateInfo::default(), None) }.at("vkCreateSemaphore")
    }
    pub fn semaphores(&self, n: usize) -> Result<Vec<vk::Semaphore>> {
        (0..n).map(|_| self.semaphore()).collect()
    }
    /// A suboptimal swapchain is accepted.
    pub fn acquire(&self, semaphore: vk::Semaphore) -> Result<usize> {
        self.running()?;
        let f = self.swap_fn.as_ref().expect("window support");
        let r = unsafe { f.acquire_next_image(self.swap().handle, 10_000_000_000, semaphore, vk::Fence::null()) };
        Ok(self.live(r, || "vkAcquireNextImageKHR".into())?.0 as usize)
    }
    pub fn present(&self, wait: vk::Semaphore, index: usize) -> Result {
        self.running()?;
        let f = self.swap_fn.as_ref().expect("window support");
        let (waits, chains, indices) = ([wait], [self.swap().handle], [index as u32]);
        let info =
            vk::PresentInfoKHR::default().wait_semaphores(&waits).swapchains(&chains).image_indices(&indices);
        let queue = &self.queues[self.graphics.0];
        let r = {
            let _guard = queue.state.lock().unwrap();
            unsafe { f.queue_present(queue.handle, &info) }
        };
        self.live(r, || "vkQueuePresentKHR".into()).map(|_| ())
    }
}

fn timeline(dev: &ash::Device) -> Result<vk::Semaphore> {
    let mut t = vk::SemaphoreTypeCreateInfo::default().semaphore_type(vk::SemaphoreType::TIMELINE);
    unsafe { dev.create_semaphore(&vk::SemaphoreCreateInfo::default().push_next(&mut t), None) }.at("vkCreateSemaphore")
}

/// The real GPU with Vulkan 1.3 and the most memory of its own; discrete cards first.
fn pick_gpu(instance: &ash::Instance) -> Result<vk::PhysicalDevice> {
    let score = |d: &vk::PhysicalDevice| unsafe {
        let p = instance.get_physical_device_properties(*d);
        if p.device_type == vk::PhysicalDeviceType::CPU || p.api_version < vk::API_VERSION_1_3 {
            return None;
        }
        let local = instance
            .get_physical_device_memory_properties(*d)
            .memory_heaps_as_slice()
            .iter()
            .filter(|h| h.flags.contains(vk::MemoryHeapFlags::DEVICE_LOCAL))
            .map(|h| h.size)
            .max();
        Some((p.device_type == vk::PhysicalDeviceType::DISCRETE_GPU, local))
    };
    unsafe { instance.enumerate_physical_devices() }
        .at("vkEnumeratePhysicalDevices")?
        .into_iter()
        .filter_map(|d| Some((score(&d)?, d)))
        .max_by_key(|x| x.0)
        .map(|x| x.1)
        .ok_or_else(|| "No Vulkan 1.3 GPU found".into())
}

/// Name, driver, PCI address and nanoseconds per timestamp tick.
fn describe(instance: &ash::Instance, pd: vk::PhysicalDevice, has_pci: bool) -> (String, String, Option<String>, f64) {
    let mut drv = vk::PhysicalDeviceDriverProperties::default();
    let mut bus = vk::PhysicalDevicePCIBusInfoPropertiesEXT::default();
    let mut p2 = vk::PhysicalDeviceProperties2::default().push_next(&mut drv);
    if has_pci {
        p2 = p2.push_next(&mut bus);
    }
    unsafe { instance.get_physical_device_properties2(pd, &mut p2) };
    let p = p2.properties;
    let driver = format!("{} {} (0x{:08X})", fixed_str(&drv.driver_name), fixed_str(&drv.driver_info), p.driver_version);
    let pci = has_pci
        .then(|| format!("{:04x}:{:02x}:{:02x}.{:x}", bus.pci_domain, bus.pci_bus, bus.pci_device, bus.pci_function));
    (fixed_str(&p.device_name), driver, pci, p.limits.timestamp_period as f64)
}

/// Which queues to create, and which of them each role uses.
struct QueuePlan {
    counts: BTreeMap<u32, u32>,
    queues: Vec<(u32, u32, &'static str)>, // family, index, name
    graphics: usize,
    compute: usize,
    compute_high: usize,
    transfer: usize,
}
impl QueuePlan {
    fn new(families: &[vk::QueueFamilyProperties]) -> Result<QueuePlan> {
        use vk::QueueFlags as QF;
        let main = QF::GRAPHICS | QF::COMPUTE | QF::TRANSFER;
        // Encoding, and NVIDIA's optical flow
        let video = QF::VIDEO_DECODE_KHR | QF::from_raw(0x40) | QF::from_raw(0x100);
        let find = |test: &dyn Fn(QF) -> bool| {
            families.iter().position(|f| f.queue_count > 0 && test(f.queue_flags)).map(|i| i as u32)
        };
        let g = find(&|f| f.contains(QF::GRAPHICS | QF::COMPUTE)).ok_or("No graphics queue")?;
        let c = find(&|f| f.contains(QF::COMPUTE) && !f.contains(QF::GRAPHICS));
        let t = find(&|f| f & main == QF::TRANSFER && !f.intersects(video));

        let mut p = QueuePlan {
            counts: BTreeMap::from([(g, 1)]),
            queues: vec![(g, 0, "graphics")],
            graphics: 0,
            compute: 0,
            compute_high: 0,
            transfer: 0,
        };
        let mut add = |family: u32, index: u32, name| {
            p.counts.insert(family, index + 1);
            p.queues.push((family, index, name));
            p.queues.len() - 1
        };
        let available = c.map_or(0, |c| families[c as usize].queue_count);
        if let Some(c) = c {
            p.compute = add(c, 0, "compute");
            p.compute_high = if available > 1 { add(c, 1, "compute (high priority)") } else { p.compute };
        }
        p.transfer = match (t, c) {
            (Some(t), _) => add(t, 0, "transfer"),
            // Mesa's RADV has no transfer queue by default. A compute queue of its own keeps copies running next to other work.
            (None, Some(c)) if available > 2 => add(c, 2, "transfer (on a compute queue)"),
            _ => p.compute,
        };
        Ok(p)
    }
}

/// Bytes per megabyte.
pub const MB: u64 = 1 << 20;

fn cstring(s: &str) -> CString {
    CString::new(s).expect("name without NUL")
}

#[cfg(test)]
mod tests {
    use super::*;
    use vk::QueueFlags as QF;
    fn family(flags: QF, n: u32) -> vk::QueueFamilyProperties {
        vk::QueueFamilyProperties { queue_flags: flags, queue_count: n, ..Default::default() }
    }

    #[test]
    fn radv_gets_a_compute_queue_for_transfers() {
        let gct = QF::GRAPHICS | QF::COMPUTE | QF::TRANSFER;
        let p = QueuePlan::new(&[
            family(gct, 1),
            family(QF::COMPUTE | QF::TRANSFER, 4),
            family(QF::VIDEO_DECODE_KHR | QF::TRANSFER, 1),
        ])
        .unwrap();
        assert_eq!(p.counts, BTreeMap::from([(0, 1), (1, 3)]));
        assert_eq!((p.graphics, p.compute, p.compute_high, p.transfer), (0, 1, 2, 3));
    }
    #[test]
    fn dedicated_transfer_queue_is_used() {
        let gct = QF::GRAPHICS | QF::COMPUTE | QF::TRANSFER;
        let p =
            QueuePlan::new(&[family(gct, 1), family(QF::COMPUTE | QF::TRANSFER, 2), family(QF::TRANSFER, 1)]).unwrap();
        assert_eq!(p.queues[p.transfer].0, 2);
        assert_eq!(p.counts[&1], 2);
    }
    #[test]
    fn nvidia_copies_on_its_transfer_queue() {
        let ct = QF::COMPUTE | QF::TRANSFER;
        // The order of the driver, and with optical flow first
        for flow_first in [false, true] {
            let mut f = vec![
                family(QF::GRAPHICS | ct, 16),
                family(QF::TRANSFER, 2),
                family(ct, 8),
                family(QF::VIDEO_DECODE_KHR | QF::TRANSFER, 1),
                family(QF::from_raw(0x40) | QF::TRANSFER, 1),
                family(QF::from_raw(0x100) | QF::TRANSFER, 1),
            ];
            if flow_first {
                f.swap(1, 5);
            }
            let p = QueuePlan::new(&f).unwrap();
            assert_eq!(p.queues[p.transfer].0, if flow_first { 5 } else { 1 });
            assert_eq!((p.queues[p.compute].0, p.queues[p.compute_high].1), (2, 1));
        }
    }
    #[test]
    fn one_queue_for_everything_works() {
        let p = QueuePlan::new(&[family(QF::GRAPHICS | QF::COMPUTE, 1)]).unwrap();
        assert_eq!((p.queues.len(), p.compute, p.compute_high, p.transfer), (1, 0, 0, 0));
    }
}
