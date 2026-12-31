//! Siege-like load: 240 fps, 4K output reconstructed from 1920x1080 with 2x MSAA (checkerboard), 1000-3000 small draws a frame,
//! temporal anti-aliasing in a pixel shader or on async compute, match-load streaming on the copy queue, flashes and idle gaps.
//! `siegeclock`: 120 fps, light scene, a tiny shader fills the gaps, full-weight flashes on top. No game code, files or
//! processes are used.
use crate::error::{Error, Result};
use crate::gpu::*;
use crate::host::{Host, join_for};
use crate::rng::Random;
use std::collections::VecDeque;
use std::f64::consts::PI;
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering::Relaxed};
use std::sync::{Arc, Mutex};
use std::thread::{self, sleep};
use std::time::{Duration, Instant};

/// Frames in flight
const R: usize = 3;
const UW: u32 = 3840;
const UH: u32 = 2160;
const HW: u32 = 1920;
const HH: u32 = 1080;
const SHADOW: u32 = 2048;
const TEX: u32 = 2048;
const TEX_MIPS: usize = 10;
const SETS: usize = 6;
const SET_TEX: usize = 8;
const VARIANTS: u32 = 48;
const MESHES: usize = 32;
const MAX_OBJECTS: usize = 1300;
/// The first objects are walls: they do not move, cast no shadow and never use streamed assets.
const WALLS: usize = 24;
const OBJECT_BYTES: u64 = 256;
const OBJECT_FLOATS: usize = 64;
const FRAME_BYTES: u64 = 256;
const SLOT_BYTES: u64 = FRAME_BYTES + MAX_OBJECTS as u64 * OBJECT_BYTES;
const MAX_ASSETS: u32 = 24;
const ASSET_SLOTS: usize = 32;
const LOADERS: usize = 3;
const ASSET_BYTES: u64 = 4 * MB;
const NOISE_BYTES: usize = 16 * MB as usize;
/// Values per known calculation: hash, FP16 and LDS (which fills only a quarter).
const SECTION: u32 = 65536;
const BLOCK: u32 = SECTION * 3;
const CHECKED: u32 = SECTION * 2 + 16384;
const FILL_BYTES: u64 = 65536;
const TARGET_MS: f64 = 3.5;

const LIT: F = F::B10G11R11_UFLOAT_PACK32;
const HDR: F = F::R16G16B16A16_SFLOAT;
const GBUFFER: [F; 3] = [F::R8G8B8A8_UNORM, F::A2B10G10R10_UNORM_PACK32, F::R16G16_SFLOAT];
const READ: L = L::SHADER_READ_ONLY_OPTIMAL;
const TARGET: L = L::COLOR_ATTACHMENT_OPTIMAL;
const DEPTH: L = L::DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
/// Depth that is sampled and tested at once
const DEPTH_READ: L = L::DEPTH_STENCIL_READ_ONLY_OPTIMAL;
const FC: S = S::from_raw(S::FRAGMENT_SHADER.as_raw() | S::COMPUTE_SHADER.as_raw());
const FC_DONE: Use = (FC, A::NONE);
const FC_READ: Use = (FC, A::SHADER_READ);
const PS_READ: Use = (S::FRAGMENT_SHADER, A::SHADER_READ);
const GFX_STAGES: SH = SH::from_raw(SH::VERTEX.as_raw() | SH::FRAGMENT.as_raw());

pub fn siege(h: &'static Host) -> Result {
    run(h, false)
}
pub fn siegeclock(h: &'static Host) -> Result {
    run(h, true)
}
fn run(h: &'static Host, clocked: bool) -> Result {
    let mut e = Engine::new(h, clocked)?;
    let result = e.schedule();
    let joined = e.stop();
    if h.gpu.failed() {
        return Err(Error::Stopped);
    }
    if let Some(e) = e.loader.error.lock().unwrap().take() {
        crate::bail!("loader thread: {e}");
    }
    if !joined {
        return Err("the loader thread did not stop in 15 s".into());
    }
    result
}

/// What a frame contains.
#[derive(Clone)]
struct Scene {
    objects: usize,
    shadow: usize,
    ui: u32,
    big: u32,
    small: u32,
    weight: f64,
    flash: f32,
    /// Temporal anti-aliasing on the compute queue
    taa_compute: bool,
    loading: bool,
}
impl Default for Scene {
    fn default() -> Self {
        Scene {
            objects: 850,
            shadow: 300,
            ui: 100,
            big: 0,
            small: 0,
            weight: 1.0,
            flash: 0.0,
            taa_compute: false,
            loading: false,
        }
    }
}

// ---- recording many small draws -----------------------------------------------------------------

/// Skips state that is already set, and batches image barriers.
struct Recorder {
    c: Cmd,
    layout: vk::PipelineLayout,
    frame_set: vk::DescriptorSet,
    pipe: vk::Pipeline,
    material: vk::DescriptorSet,
    barriers: Vec<vk::ImageMemoryBarrier2<'static>>,
    draws: u32,
}
impl Recorder {
    fn set(&self, index: u32, set: vk::DescriptorSet, dynamic: &[u32]) {
        self.c.bind_set_at(vk::PipelineBindPoint::GRAPHICS, self.layout, index, set, dynamic);
    }
    /// Binds the common state in a new command buffer.
    fn attach(&mut self, c: Cmd, frame: vk::DescriptorSet, screen: vk::DescriptorSet, material: vk::DescriptorSet) {
        (self.c, self.frame_set) = (c, frame);
        (self.pipe, self.material) = (vk::Pipeline::null(), vk::DescriptorSet::null());
        self.set(2, screen, &[]);
        self.object(0);
        self.material(material);
        self.c.constants_at(self.layout, GFX_STAGES, 0, &[0; 4]);
    }
    fn pipe(&mut self, p: &Pipe) {
        if p.handle != self.pipe {
            self.pipe = p.handle;
            self.c.bind(p);
        }
    }
    fn material(&mut self, set: vk::DescriptorSet) {
        if set != self.material {
            self.material = set;
            self.set(1, set, &[]);
        }
    }
    fn object(&self, index: usize) {
        self.set(0, self.frame_set, &[index as u32 * OBJECT_BYTES as u32]);
    }
    fn constant(&self, index: u32, v: u32) {
        self.c.constants_at(self.layout, GFX_STAGES, index, &[v]);
    }
    fn draw(&mut self, vertices: u32) {
        self.c.draw(vertices);
        self.draws += 1;
    }
    fn draw_mesh(&mut self, m: &Mesh) {
        self.c.draw_indexed(m.indices, m.first, m.base);
        self.draws += 1;
    }
    fn barrier(&mut self, i: &Img, layouts: (L, L), from: Use, to: Use) {
        self.barriers.push(image_barrier(i.handle, i.aspect, layouts, from, to));
    }
    fn swap_barrier(&mut self, image: vk::Image, layouts: (L, L), from: Use, to: Use) {
        self.barriers.push(image_barrier(image, vk::ImageAspectFlags::COLOR, layouts, from, to));
    }
    fn flush(&mut self, c: &Cmd) {
        if !self.barriers.is_empty() {
            c.image_barriers(&self.barriers);
            self.barriers.clear();
        }
    }
}

// ---- streamed assets: created on the loader thread; adopted, retired and destroyed on the render thread ----

/// One streamed "map chunk": two textures, one buffer and one pipeline.
struct Asset {
    textures: [Img; 2],
    buffer: Buf,
    pipe: Pipe,
    copied: u64,
    last_drawn: u64,
    slot: usize,
}
#[derive(Default)]
struct Loader {
    on: AtomicBool,
    stop: AtomicBool,
    live: AtomicU32,
    made: AtomicU32,
    ready: Mutex<VecDeque<Asset>>,
    error: Mutex<Option<String>>,
}
struct LoaderJob {
    g: &'static Gpu,
    shared: Arc<Loader>,
    noise: Arc<Vec<u8>>,
    cmd: [Cmd; LOADERS],
    upload: [Buf; LOADERS],
    done: [u64; LOADERS],
    layout: vk::PipelineLayout,
}

/// Where each mip of a BC7 texture lies in an upload buffer, and the first byte after the data.
fn mip_offsets(mut at: u64) -> ([u64; TEX_MIPS], u64) {
    let offsets = std::array::from_fn(|m| {
        let (blocks, here) = (((TEX >> m) / 4) as u64, at.next_multiple_of(512));
        at = here + blocks * blocks * 16;
        here
    });
    (offsets, at)
}
fn texture_bytes() -> u64 {
    mip_offsets(0).1
}
/// Distance between the parts of a loader's upload buffer
fn upload_stride() -> u64 {
    texture_bytes().next_multiple_of(65536)
}
fn upload_texture(c: &Cmd, t: &Img, src: &Buf, at: u64) {
    c.image_barrier(t, (L::UNDEFINED, L::TRANSFER_DST_OPTIMAL), NONE, COPY_WRITE);
    (0..).zip(mip_offsets(at).0).for_each(|(m, offset)| c.copy_to_mip(src, offset, t, m));
    c.image_barrier(t, (L::TRANSFER_DST_OPTIMAL, READ), COPY_WRITE, ANY_READ);
}
fn new_texture(g: &Gpu) -> Result<Img> {
    g.image(TEX, TEX, TEX_MIPS as u32, F::BC7_UNORM_BLOCK, IU::TRANSFER_DST | IU::SAMPLED, 1)
}
/// Mesh pipeline: tests depth against the depth pre-pass.
fn mesh_pipe(g: &Gpu, layout: vk::PipelineLayout, p: &Gfx, variant: u32, unique: f32) -> Result<Pipe> {
    let p = Gfx {
        vertex: "siege.VSMain",
        depth: F::D32_SFLOAT,
        depth_test: true,
        depth_compare: vk::CompareOp::LESS_OR_EQUAL,
        mesh_spec: Some(MeshSpec { variant, unique }),
        ..p.clone()
    };
    g.graphics_pipe(&p, layout, GFX_STAGES)
}

impl LoaderJob {
    fn run(&mut self) -> Result {
        let (g, sh) = (self.g, self.shared.clone());
        let mut v = 0usize;
        while !sh.stop.load(Relaxed) && !g.failed() {
            if !sh.on.load(Relaxed) || sh.live.load(Relaxed) >= MAX_ASSETS {
                sleep(Duration::from_millis(2));
                continue;
            }
            let asset = self.load(v)?;
            sh.live.fetch_add(1, Relaxed);
            sh.made.fetch_add(1, Relaxed);
            sh.ready.lock().unwrap().push_back(asset);
            v += 1;
        }
        Ok(())
    }
    fn load(&mut self, v: usize) -> Result<Asset> {
        let (g, u) = (self.g, v % LOADERS);
        g.wait(g.transfer, self.done[u], "loader")?; // the GPU must have finished reading this upload buffer
        let (up, stride) = (&self.upload[u], upload_stride());
        for k in 0..2 {
            let from = (v * 2 + k) % 64 * 65536;
            up.write(stride as usize * k, &self.noise[from..from + texture_bytes() as usize]);
        }
        let from = v % 128 * 65536;
        up.write(stride as usize * 2, &self.noise[from..from + ASSET_BYTES as usize]);
        let textures = [new_texture(g)?, new_texture(g)?];
        let buffer = g.buffer(ASSET_BYTES, BU::STORAGE_BUFFER | BU::TRANSFER_DST, Mem::Gpu)?;
        let c = self.cmd[u];
        c.begin()?;
        (0..).zip(&textures).for_each(|(k, t)| upload_texture(&c, t, up, stride * k));
        c.copy(up, stride * 2, &buffer, 0, ASSET_BYTES);
        c.barrier(COPY_WRITE, ANY_READ);
        let copied = c.submit("loader", &[])?;
        self.done[u] = copied;
        // A constant no other pipeline has, so the driver really compiles it. The copy above runs meanwhile. The pause stands
        // for a game's shader compile from text (about 10 ms).
        sleep(Duration::from_millis(10));
        let p = Gfx { fragment: "siege.PSGeoAsset", colors: &GBUFFER, samples: 2, ..Default::default() };
        let unique = 0.17 + (v % 5000) as f32 * 0.0001;
        let pipe = mesh_pipe(g, self.layout, &p, (v % 6) as u32 * 8, unique)?;
        Ok(Asset { textures, buffer, pipe, copied, last_drawn: 0, slot: 0 })
    }
}

// ---- engine -------------------------------------------------------------------------------------

struct Mesh {
    indices: u32,
    first: u32,
    base: i32,
}
struct Object {
    pos: [f32; 3],
    scale: f32,
    angle: f32,
    mesh: usize,
    variant: usize,
    material: usize,
    placed: bool,
}
struct Images {
    gbuffer: [Img; 3],
    depth: Img,
    lit: Img,
    ao: Img,
    shadow: Img,
    resolved: Img,
    history: [Img; 2],
    bloom: [Img; 2],
    textures: Vec<Img>,
    /// Used when the desktop is not 4K: draw at 4K all the same, then scale.
    out: Option<Img>,
}
struct Pipes {
    /// 0-3 solid, 4-7 with alpha test
    pre: Vec<Pipe>,
    shadow: Vec<Pipe>,
    geometry: Vec<Pipe>,
    light: Pipe,
    boom: Pipe,
    resolve: Pipe,
    taa: Pipe,
    bloom_down: Pipe,
    bloom_blur: Pipe,
    tone: Pipe,
    ui: Pipe,
    cs_ao: Pipe,
    cs_lights: Pipe,
    cs_taa: Pipe,
    cs_inspect: Pipe,
    hash: Pipe,
    fp16: Pipe,
    lds: Pipe,
    poison: Pipe,
    compare: Pipe,
    fill: Pipe,
}
struct Slot {
    gfx: [Cmd; 5],
    async_cmd: [Cmd; 2],
    fill_cmd: Cmd,
    acquired: vk::Semaphore,
    gfx_set: vk::DescriptorSet,
    cs_set: vk::DescriptorSet,
    // newest submissions
    v_gfx: u64,
    v_async: u64,
    timed: bool,
    flash: bool,
    check: bool,
}
#[derive(Default)]
struct Stat {
    name: String,
    frames: u64,
    draws: u64,
    seconds: f64,
    gpu: f64,
    gpu_max: f64,
    cpu: f64,
}

struct Engine {
    h: &'static Host,
    g: &'static Gpu,
    clocked: bool,
    fine_sleep: bool,
    limit: f64,
    rec: Recorder,
    im: Images,
    p: Pipes,
    ring: Buf,
    vertices: Buf,
    indices: Buf,
    check: Buf,
    count: Buf,
    back: Buf,
    fill: Option<Buf>,
    meshes: Vec<Mesh>,
    objects: Vec<Object>,
    object_data: Vec<f32>,
    previous_view: Option<([f32; 16], f32)>,
    // one per history parity
    screen: [vk::DescriptorSet; 2],
    uav: [vk::DescriptorSet; 2],
    materials: Vec<vk::DescriptorSet>,
    asset_sets: Vec<vk::DescriptorSet>,
    queries: vk::QueryPool,
    slots: Vec<Slot>,
    misc: Cmd,
    presented: Vec<vk::Semaphore>,
    last_async: u64,
    filled: u64,
    fill_iterations: u32,
    slot: usize,
    frame: u32,
    scale: f64,
    gpu_ms: f64,
    flash_ms: f64,
    cpu_ms: f64,
    next: f64,
    n: u64,
    checks: u64,
    freed: u64,
    stats: Vec<Stat>,
    stat: usize,

    loader: Arc<Loader>,
    loader_thread: Option<thread::JoinHandle<()>>,
    active: VecDeque<Asset>,
    retired: VecDeque<Asset>,
    free: Vec<usize>,
}

/// 32 small lumpy meshes (96-504 triangles), 32-byte vertices, 16-bit indices
fn build_meshes() -> (Vec<Mesh>, Vec<f32>, Vec<u16>) {
    let (mut meshes, mut v, mut ix) = (Vec::new(), Vec::<f32>::new(), Vec::<u16>::new());
    for m in 0..MESHES {
        let (rings, segments) = (6 + m % 5 * 2, 8 + m % 7 * 2);
        let (base, first) = ((v.len() / 8) as i32, ix.len());
        for r in 0..=rings {
            for s in 0..=segments {
                let th = PI * r as f64 / rings as f64;
                let ph = 2.0 * PI * s as f64 / segments as f64;
                let radius = 1.0 + 0.18 * (ph * (2 + m % 4) as f64).sin() * (th * (1 + m % 3) as f64).sin();
                let n = [th.sin() * ph.cos(), th.cos(), th.sin() * ph.sin()].map(|x| x as f32);
                v.extend(n.map(|x| x * radius as f32));
                v.extend(n);
                v.extend([2.0 * s as f32 / segments as f32, r as f32 / rings as f32]);
            }
        }
        for r in 0..rings {
            for s in 0..segments {
                let a = (r * (segments + 1) + s) as u16;
                let b = a + segments as u16 + 1;
                ix.extend([a, a + 1, b, b, a + 1, b + 1]);
            }
        }
        meshes.push(Mesh { indices: (ix.len() - first) as u32, first: first as u32, base });
    }
    (meshes, v, ix)
}
/// Also returns the constants of all objects: matrix, previous matrix, colour, angle.
fn place_objects() -> (Vec<Object>, Vec<f32>) {
    let mut rng = Random::new(9070);
    let mut data = vec![0f32; MAX_OBJECTS * OBJECT_FLOATS];
    let objects = (0..MAX_OBJECTS)
        .map(|i| {
            let wall = i < WALLS;
            let a = (rng.float() * 2.0 - 1.0) * 1.4;
            let d = if wall { 40.0 + rng.float() * 30.0 } else { 4.0 + rng.float().powf(0.7) * 55.0 };
            let y = (rng.float() * 2.0 - 1.0) * if wall { 14.0 } else { 2.0 + d * 0.35 };
            let scale = if wall { 9.0 + rng.float() * 9.0 } else { 0.25 + rng.float() * 1.3 } as f32;
            let angle = rng.float() as f32 * 6.28;
            let mesh = rng.range(0, MESHES as i32) as usize;
            let o = &mut data[i * OBJECT_FLOATS..][..OBJECT_FLOATS];
            o[24..28].fill_with(|| 0.3 + 0.7 * rng.float() as f32);
            o[28] = angle;
            let pos = [a.sin() * d, y, a.cos() * d].map(|x| x as f32);
            let (variant, material) = ((i / 4 * 29 + 7) % VARIANTS as usize, i / 3 % SETS);
            Object { pos, scale, angle, mesh, variant, material, placed: false }
        })
        .collect();
    (objects, data)
}

fn make_images(g: &Gpu) -> Result<Images> {
    let cs = IU::COLOR_ATTACHMENT | IU::SAMPLED;
    let ds = IU::DEPTH_STENCIL_ATTACHMENT | IU::SAMPLED;
    let gb = |f| g.image(HW, HH, 1, f, cs, 2);
    let history = || g.image(UW, UH, 1, HDR, cs | IU::STORAGE, 1);
    let bloom = || g.image(UW / 4, UH / 4, 1, LIT, cs, 1);
    let direct = (g.swap().w, g.swap().h) == (UW, UH);
    let out_use = IU::COLOR_ATTACHMENT | IU::TRANSFER_SRC;
    Ok(Images {
        gbuffer: [gb(GBUFFER[0])?, gb(GBUFFER[1])?, gb(GBUFFER[2])?],
        depth: g.image(HW, HH, 1, F::D32_SFLOAT, ds, 2)?,
        lit: gb(LIT)?,
        ao: g.image(HW / 2, HH / 2, 1, F::R16_SFLOAT, IU::STORAGE | IU::SAMPLED, 1)?,
        shadow: g.image(SHADOW, SHADOW, 1, F::D32_SFLOAT, ds, 1)?,
        resolved: g.image(UW, UH, 1, HDR, cs, 1)?,
        history: [history()?, history()?],
        bloom: [bloom()?, bloom()?],
        textures: (0..SETS * SET_TEX).map(|_| new_texture(g)).collect::<Result<_>>()?,
        out: if direct { None } else { Some(g.image(UW, UH, 1, F::R8G8B8A8_UNORM, out_use, 1)?) },
    })
}

fn make_pipes(
    g: &Gpu,
    gfx: vk::PipelineLayout,
    cs: vk::PipelineLayout,
    checks: vk::PipelineLayout,
    out: F,
) -> Result<Pipes> {
    let pre = Gfx { samples: 2, depth_write: true, ..Default::default() };
    let alpha = Gfx { fragment: "siege.PSAlpha", ..pre.clone() };
    let shadow = Gfx { samples: 1, depth_bias: Some((1000.0, 2.0)), ..pre.clone() };
    let geometry = |v: u32| {
        let cull = if v.is_multiple_of(5) { vk::CullModeFlags::BACK } else { vk::CullModeFlags::NONE };
        let (fragment, depth_write) = ("siege.PSGeo", v.is_multiple_of(6));
        let p = Gfx { fragment, colors: &GBUFFER, samples: 2, depth_write, cull, ..Default::default() };
        mesh_pipe(g, gfx, &p, v, 0.0)
    };
    let full = |vertex, fragment, format, samples, blend, depth: bool| {
        let p = Gfx {
            vertex,
            fragment,
            colors: &[format],
            samples,
            blend,
            depth: if depth { F::D32_SFLOAT } else { F::UNDEFINED },
            depth_test: depth,
            depth_compare: vk::CompareOp::LESS_OR_EQUAL,
            ..Default::default()
        };
        g.graphics_pipe(&p, gfx, GFX_STAGES)
    };
    let screen = |fragment, format, samples| full("siege.VSFull", fragment, format, samples, Blend::Off, false);
    let compute = |n: &str, lay| g.compute_pipe(n, lay, SH::COMPUTE);
    let four = |p: &Gfx| (0..4).map(|v| mesh_pipe(g, gfx, p, v, 0.0)).collect::<Result<Vec<_>>>();
    Ok(Pipes {
        pre: [four(&pre)?, four(&alpha)?].concat(),
        shadow: four(&shadow)?,
        geometry: (0..VARIANTS).map(geometry).collect::<Result<_>>()?,
        light: screen("siege.PSLight", LIT, 2)?,
        boom: full("siege.VSBoom", "siege.PSBoom", LIT, 2, Blend::Additive, true)?,
        resolve: screen("siege.PSResolve", HDR, 1)?,
        taa: screen("siege.PSTaa", HDR, 1)?,
        bloom_down: screen("siege.PSBloomDown", LIT, 1)?,
        bloom_blur: screen("siege.PSBloomBlur", LIT, 1)?,
        tone: screen("siege.PSTone", out, 1)?,
        ui: full("siege.VSUi", "siege.PSUi", out, 1, Blend::Alpha, false)?,
        cs_ao: compute("siege.CSAo", cs)?,
        cs_lights: compute("siege.CSLights", cs)?,
        cs_taa: compute("siege.CSTaa", cs)?,
        cs_inspect: compute("siege.CSInspect", cs)?,
        hash: compute("siege_check.CSHash", checks)?,
        fp16: compute("siege_check.CSFp16", checks)?,
        lds: compute("siege_check.CSLds", checks)?,
        poison: compute("siege_check.CSPoison", checks)?,
        compare: compute("siege_check.CSCompare", checks)?,
        fill: compute("siege_check.CSFill", checks)?,
    })
}

fn halton(mut i: u32, base: u32) -> f32 {
    let (mut f, mut r) = (1.0, 0.0);
    while i > 0 {
        f /= base as f32;
        r += f * (i % base) as f32;
        i /= base;
    }
    r
}

impl Engine {
    // ---- setup ----------------------------------------------------------------------------------

    fn new(h: &'static Host, clocked: bool) -> Result<Engine> {
        let g = &h.gpu;
        // Windows sleeps up to 16 ms unless a finer timer is active.
        let start = Instant::now();
        (0..4).for_each(|_| sleep(Duration::from_millis(1)));
        let fine_sleep = start.elapsed().as_secs_f64() < 0.009;
        for f in GBUFFER.into_iter().chain([LIT]) {
            if !g.supports_2x_msaa(f, IU::COLOR_ATTACHMENT | IU::SAMPLED) {
                crate::bail!("This GPU does not support 2x MSAA for format {f:?}");
            }
        }
        if !g.supports_2x_msaa(F::D32_SFLOAT, IU::DEPTH_STENCIL_ATTACHMENT | IU::SAMPLED) {
            return Err("This GPU does not support 2x MSAA depth".into());
        }
        if !(0.01..10000.0).contains(&g.timestamp_ns) {
            crate::bail!("Unusable timestamp period: {}", g.timestamp_ns);
        }
        if g.swap().fifo {
            h.note(
                "Presentation waits for the display, so GPU times include waiting and the load is lighter than intended",
            );
        }

        // Buffers and images. Random bits are valid BC7 blocks.
        let im = make_images(g)?;
        let (st, src, dst) = (BU::STORAGE_BUFFER, BU::TRANSFER_SRC, BU::TRANSFER_DST);
        let ring = g.buffer(SLOT_BYTES * R as u64, BU::UNIFORM_BUFFER, Mem::Upload)?;
        let count = g.buffer(256 * (R as u64 + 1), st | src | dst, Mem::Gpu)?;
        let mut noise = vec![0; NOISE_BYTES];
        Random::new(77).fill(&mut noise);
        let noise = Arc::new(noise);
        let (meshes, v, ix) = build_meshes();
        let (v_bytes, ix_bytes) = (size_of_val(&v[..]) as u64, size_of_val(&ix[..]) as u64);
        if v_bytes < 16384 * 4 {
            return Err("Vertex data is smaller than the result check expects".into());
        }
        let vertices = g.buffer(v_bytes, BU::VERTEX_BUFFER | st | dst, Mem::Gpu)?;
        let indices = g.buffer(ix_bytes, BU::INDEX_BUFFER | dst, Mem::Gpu)?;

        // Descriptors
        let (aniso, linear) = (g.sampler(true, true, 8.0)?, g.sampler(true, false, 0.0)?);
        let one = |slot, ty| Bind(slot, ty, 1);
        let samplers = [one(S0, D::SAMPLER), one(S0 + 1, D::SAMPLER)];
        let frame_binds = [
            one(B0, D::UNIFORM_BUFFER),
            one(B0 + 1, D::UNIFORM_BUFFER_DYNAMIC),
            one(T0, D::STORAGE_BUFFER),
            samplers[0],
            samplers[1],
        ];
        let material_binds = [Bind(T0, D::SAMPLED_IMAGE, SET_TEX as u32), one(T0 + 8, D::STORAGE_BUFFER)];
        let cs_binds = [
            one(B0, D::UNIFORM_BUFFER),
            one(U0, D::STORAGE_BUFFER),
            one(U0 + 1, D::STORAGE_BUFFER),
            samplers[0],
            samplers[1],
        ];
        let uav_binds = [one(U0, D::STORAGE_IMAGE), one(U0 + 1, D::STORAGE_IMAGE)];
        let screen_binds: [Bind; 12] = std::array::from_fn(|i| one(T0 + i as u32, D::SAMPLED_IMAGE));
        let frame_layout = g.set_layout(false, &frame_binds)?;
        let material_layout = g.set_layout(false, &material_binds)?;
        let cs_set_layout = g.set_layout(false, &cs_binds)?;
        let uav_layout = g.set_layout(false, &uav_binds)?;
        let screen_layout = g.set_layout(false, &screen_binds)?;
        let gfx_layout = g.layout(16, GFX_STAGES, &[frame_layout, material_layout, screen_layout])?;
        let cs_layout = g.layout(0, SH::empty(), &[cs_set_layout, uav_layout, screen_layout])?;
        let check_binds = [U0, U0 + 1, U0 + 2, T0].map(|s| one(s, D::STORAGE_BUFFER));
        let check_layout = g.layout(16, SH::COMPUTE, &[g.set_layout(true, &check_binds)?])?;
        let new_slot = |i: u64| -> Result<Slot> {
            let (at, lights) = (i * SLOT_BYTES, g.buffer(256 * 16, st, Mem::Gpu)?);
            let common = || Writes::new().uniform(B0, &ring, at, FRAME_BYTES).smp(S0, aniso).smp(S0 + 1, linear);
            let gfx_set = g.set(frame_layout, &frame_binds)?;
            let w = common().buf(T0, &lights).dynamic_uniform(B0 + 1, &ring, at + FRAME_BYTES, OBJECT_BYTES);
            g.update(gfx_set, &w);
            let cs_set = g.set(cs_set_layout, &cs_binds)?;
            g.update(cs_set, &common().buf(U0, &lights).part(U0 + 1, &count, 256 * R as u64, 256));
            Ok(Slot {
                gfx: g.cmds(g.graphics)?,
                async_cmd: g.cmds(g.compute)?,
                fill_cmd: g.cmd(g.compute)?,
                acquired: g.semaphore()?,
                gfx_set,
                cs_set,
                v_gfx: 0,
                v_async: 0,
                timed: false,
                flash: false,
                check: false,
            })
        };
        let slots = (0..R as u64).map(new_slot).collect::<Result<Vec<_>>>()?;
        // One screen set per history parity: slot 8 is always the previous history and slot 9 the current one, so no shader
        // names an image that is being written.
        let mut screen = [vk::DescriptorSet::null(); 2];
        let mut uav = screen;
        for cur in 0..2 {
            let [g0, g1, g2] = &im.gbuffer;
            let (old, new) = (&im.history[cur ^ 1], &im.history[cur]);
            let [b0, b1] = &im.bloom;
            let all = [g0, g1, g2, &im.depth, &im.lit, &im.ao, &im.shadow, &im.resolved, old, new, b0, b1];
            let w = (0..).zip(all).fold(Writes::new(), |w, (i, im)| {
                w.tex_in(T0 + i, 0, im.view, if i == 3 || i == 6 { DEPTH_READ } else { READ })
            });
            screen[cur] = g.set(screen_layout, &screen_binds)?;
            g.update(screen[cur], &w);
            uav[cur] = g.set(uav_layout, &uav_binds)?;
            g.update(uav[cur], &Writes::new().storage(U0, im.ao.view).storage(U0 + 1, new.view));
        }
        let materials = im
            .textures
            .chunks(SET_TEX)
            .map(|group| {
                let set = g.set(material_layout, &material_binds)?;
                let w = Writes::new().buf(T0 + 8, &vertices);
                g.update(set, &(0..).zip(group).fold(w, |w, (k, t)| w.tex_in(T0, k, t.view, READ)));
                Ok(set)
            })
            .collect::<Result<Vec<_>>>()?;
        let asset_sets =
            (0..ASSET_SLOTS).map(|_| g.set(material_layout, &material_binds)).collect::<Result<_>>()?;

        let out = if im.out.is_some() { F::R8G8B8A8_UNORM } else { g.swap().format };
        let p = make_pipes(g, gfx_layout, cs_layout, check_layout, out)?;
        let (objects, object_data) = place_objects();
        let mut e = Engine {
            h,
            g,
            clocked,
            fine_sleep,
            limit: if clocked { 120.0 } else { 240.0 },
            rec: Recorder {
                c: slots[0].gfx[0],
                layout: gfx_layout,
                frame_set: slots[0].gfx_set,
                pipe: vk::Pipeline::null(),
                material: vk::DescriptorSet::null(),
                barriers: Vec::new(),
                draws: 0,
            },
            im,
            p,
            ring,
            vertices,
            indices,
            check: g.buffer(BLOCK as u64 * 4 * (1 + R as u64), st | dst, Mem::Gpu)?,
            count,
            back: g.buffer(256 * (R as u64 + 1), dst, Mem::Readback)?,
            fill: if clocked { Some(g.buffer(FILL_BYTES * R as u64, st, Mem::Gpu)?) } else { None },
            meshes,
            objects,
            object_data,
            previous_view: None,
            screen,
            uav,
            materials,
            asset_sets,
            queries: g.timestamps(2 * R as u32)?,
            slots,
            misc: g.cmd(g.compute)?,
            presented: g.semaphores(g.swap().images.len())?,
            last_async: 0,
            filled: 0,
            fill_iterations: 900000,
            slot: 0,
            frame: 0,
            scale: 1.0,
            gpu_ms: 0.0,
            flash_ms: 0.0,
            cpu_ms: 0.0,
            next: 0.0,
            n: 0,
            checks: 0,
            freed: 0,
            stats: Vec::new(),
            stat: 0,
            loader: Arc::default(),
            loader_thread: None,
            active: VecDeque::new(),
            retired: VecDeque::new(),
            free: (0..ASSET_SLOTS).rev().collect(),
        };
        let upload = g.buffer(v_bytes + ix_bytes, src, Mem::Upload)?;
        upload.write(0, &v);
        upload.write(v_bytes as usize, &ix);
        let noise_buf = g.buffer(NOISE_BYTES as u64, src, Mem::Upload)?;
        noise_buf.write(0, &noise);
        let cmd: [Cmd; LOADERS] = g.cmds(g.transfer)?;
        e.first_copies(&cmd[0], &upload, &noise_buf)?;
        g.free_buffer(upload);
        e.references()?;

        let loader_buf = || g.buffer(2 * upload_stride() + ASSET_BYTES, src, Mem::Upload);
        let mut job = LoaderJob {
            g,
            shared: e.loader.clone(),
            noise,
            cmd,
            upload: [loader_buf()?, loader_buf()?, loader_buf()?],
            done: [0; LOADERS],
            layout: gfx_layout,
        };
        e.loader_thread = Some(thread::spawn(move || match job.run() {
            Ok(()) | Err(Error::Stopped) => {}
            Err(Error::Vk(r, at)) => job.g.fail(r, &format!("loader: {at}")),
            Err(e) => *job.shared.error.lock().unwrap() = Some(e.to_string()),
        }));
        Ok(e)
    }

    /// Fills the static data and brings every image into its first layout. Colour images start at zero: the history is read
    /// before it is first written.
    fn first_copies(&self, t: &Cmd, upload: &Buf, noise: &Buf) -> Result {
        let (g, im) = (self.g, &self.im);
        t.begin()?;
        t.copy(upload, 0, &self.vertices, 0, self.vertices.size);
        t.copy(upload, self.vertices.size, &self.indices, 0, self.indices.size);
        for (i, x) in (0..).zip(&im.textures) {
            upload_texture(t, x, noise, i % 16 * 512 * 1024);
        }
        t.barrier(COPY_WRITE, ANY_READ);
        let copied = t.submit("setup copy", &[])?;
        let c = self.slots[0].gfx[0];
        c.begin()?;
        for i in im.gbuffer.iter().chain([&im.lit, &im.resolved]).chain(&im.history).chain(&im.bloom) {
            c.image_barrier(i, (L::UNDEFINED, TARGET), NONE, COLOR_RW);
            c.begin_render(i.w, i.h, &[i.view], Some([0.0; 4]), None);
            c.end_render();
            c.image_barrier(i, (TARGET, READ), COLOR_WRITE, ANY_READ);
        }
        c.image_barrier(&im.ao, (L::UNDEFINED, READ), NONE, ANY_READ);
        c.image_barrier(&im.depth, (L::UNDEFINED, DEPTH_READ), NONE, ANY_READ);
        c.image_barrier(&im.shadow, (L::UNDEFINED, DEPTH_READ), NONE, ANY_READ);
        let v = c.submit("setup layouts", &[(g.transfer, copied)])?;
        g.wait(g.transfer, copied, "setup copy")?;
        g.wait(g.graphics, v, "setup layouts")
    }

    // ---- result checks: fixed-input work whose output must be bit-identical every time ----------

    fn record_checks(&self, c: &Cmd, block: u32) {
        let (at, sec) = (block as u64 * BLOCK as u64 * 4, SECTION as u64 * 4);
        let w = Writes::new().part(U0, &self.check, at, sec).buf(T0, &self.vertices);
        c.run(&self.p.hash, &w, &[48, 4321, 16383, 0], SECTION / 64, 1);
        c.run(&self.p.fp16, &Writes::new().part(U0 + 1, &self.check, at + sec, sec), &[32, 778, 16383, 0], 512, 1);
        c.run(&self.p.lds, &Writes::new().part(U0, &self.check, at + 2 * sec, sec), &[16, 779, 16383, 0], 256, 1);
    }
    /// Poisons block 1 + s, fills it again and compares it with block 0. Counters go to the CPU: wrong hash, FP16 and LDS
    /// values, (unused), compared values.
    fn record_verified_checks(&self, c: &Cmd, s: usize) {
        let (at, first) = (s as u64 * 256, (1 + s as u32) * BLOCK);
        c.fill(&self.count, at, 256, 0);
        c.run(&self.p.poison, &Writes::new().buf(U0, &self.check), &[first, 0, 0, 0], CHECKED / 64, 1);
        c.barrier((S::COMPUTE_SHADER | S::ALL_TRANSFER, A::SHADER_WRITE | A::TRANSFER_WRITE), CS_RW);
        self.record_checks(c, 1 + s as u32);
        c.compute_barrier();
        let w = Writes::new().buf(U0, &self.check).part(U0 + 2, &self.count, at, 256);
        c.run(&self.p.compare, &w, &[first, 0, 0, 0], CHECKED / 64, 1);
        c.barrier(CS_WRITE, COPY_READ);
        c.copy(&self.count, at, &self.back, at, 256);
        c.host_barrier();
    }
    fn counter(&self, s: usize, i: usize) -> u32 {
        self.back.u32(s * 64 + i)
    }
    /// Only after the slot's compute work has finished.
    fn collect(&mut self, s: usize) {
        if !std::mem::take(&mut self.slots[s].check) {
            return;
        }
        self.checks += 1;
        let [hash, fp16, lds, _, n] = [0, 1, 2, 3, 4].map(|i| self.counter(s, i));
        let wrong = hash as u64 + fp16 as u64 + lds as u64;
        if n != CHECKED {
            self.h.result(CHECKED.into(), &format!("check run: only {n} of {CHECKED} values were compared"));
        } else {
            self.h.result(wrong, &format!("checks (hash {hash}, FP16 {fp16}, LDS {lds})"));
        }
    }
    fn references(&mut self) -> Result {
        let (g, c) = (self.g, self.misc);
        c.begin()?;
        // Differs from the poison, so a reference that never ran is noticed.
        c.fill(&self.check, 0, BLOCK as u64 * 4, 0x12345678);
        c.barrier(COPY_WRITE, CS_RW);
        self.record_checks(&c, 0);
        c.barrier(CS_WRITE, (S::COMPUTE_SHADER | S::ALL_TRANSFER, SHADER_RW | A::TRANSFER_WRITE));
        self.record_verified_checks(&c, 0);
        let v = c.submit_and_wait(
            "reference",
            &[(g.transfer, g.value(g.transfer)), (g.graphics, g.value(g.graphics))],
        )?;
        self.slots[0].check = true;
        self.collect(0);
        self.h.trust_checks()?;
        self.last_async = v;
        self.slots.iter_mut().for_each(|s| s.v_async = v);
        Ok(())
    }
    /// Counts what the last frame left in the images. Queues must be drained. `strict`: a frame without geometry, shadows or
    /// light is a test error.
    fn inspect(&mut self, strict: bool) -> Result {
        let (g, c) = (self.g, self.misc);
        let (s, cur) = ((self.slot + R - 1) % R, (self.frame.wrapping_sub(1) & 1) as usize);
        let at = 256 * R as u64;
        c.begin()?;
        c.fill(&self.count, at, 256, 0);
        c.barrier(COPY_WRITE, CS_RW);
        self.bind_cs(&c, &self.p.cs_inspect, s, cur);
        c.dispatch(HW / 8, HH / 8);
        c.barrier(CS_WRITE, COPY_READ);
        c.copy(&self.count, at, &self.back, at, 256);
        c.host_barrier();
        self.last_async = c.submit_and_wait(
            "inspect",
            &[(g.graphics, g.value(g.graphics)), (g.compute, g.value(g.compute))],
        )?;
        let n: [u32; 7] = std::array::from_fn(|i| self.counter(R, i));
        let percent = |i: usize| n[i] as f64 * 100.0 / (HW * HH) as f64;
        self.h.note(format!(
            "Image check  : {} | geometry {:.1}%, textured {:.1}%, shadow map {:.1}%, lit {:.1}%, occluded {:.1}%, not finite {}",
            self.h.phase(),
            percent(1),
            percent(2),
            percent(3),
            percent(4),
            percent(6),
            n[5]
        ));
        if strict && (n[0] != HW * HH || n[1..5].contains(&0)) {
            return Err("the rendered frame is empty or broken, so the load would not be real".into());
        }
        Ok(())
    }

    // ---- streamed assets ------------------------------------------------------------------------

    /// Runs at the start of a frame. Returns the copy-queue value the graphics queue has to wait for (0 = none).
    fn update_assets(&mut self, loading: bool) -> Result<u64> {
        let g = self.g;
        self.loader.on.store(loading, Relaxed);
        // Retire: last used by a frame that is already submitted, so the current queue value covers it.
        for _ in 0..2 {
            if self.active.len() <= if loading { 14 } else { 0 } {
                break;
            }
            if let Some(mut a) = self.active.pop_front() {
                a.last_drawn = g.value(g.graphics);
                self.retired.push_back(a);
            }
        }
        if !self.retired.is_empty() {
            let (drawn, copied) = (g.completed(g.graphics)?, g.completed(g.transfer)?);
            while self.retired.front().is_some_and(|a| a.last_drawn <= drawn && a.copied <= copied) {
                if let Some(a) = self.retired.pop_front() {
                    self.free.push(a.slot);
                    self.destroy(a);
                }
            }
        }
        let mut wait = 0;
        while let Some(&slot) = self.free.last() {
            let Some(mut a) = self.loader.ready.lock().unwrap().pop_front() else { break };
            self.free.pop(); // free slots are never referenced by unfinished frames
            a.slot = slot;
            let w = Writes::new().buf(T0 + 8, &a.buffer);
            let w = (0..SET_TEX).fold(w, |w, k| w.tex_in(T0, k as u32, a.textures[k & 1].view, READ));
            g.update(self.asset_sets[slot], &w);
            wait = wait.max(a.copied);
            self.active.push_back(a);
        }
        Ok(wait)
    }
    fn destroy(&mut self, a: Asset) {
        a.textures.iter().for_each(|t| self.g.free_image(t));
        self.g.free_buffer(a.buffer);
        self.g.free_pipe(&a.pipe);
        self.loader.live.fetch_sub(1, Relaxed);
        self.freed += 1;
    }
    fn asset_for(&self, object: usize) -> Option<&Asset> {
        self.active.get(object.checked_sub(WALLS)? >> 3)
    }
    /// False = the loader thread did not stop.
    fn stop(&mut self) -> bool {
        self.loader.on.store(false, Relaxed);
        self.loader.stop.store(true, Relaxed);
        let joined = self.loader_thread.take().is_none_or(|t| join_for(&t, 15.0));
        if joined && !self.g.failed() && self.g.drain().is_ok() {
            let ready = std::mem::take(&mut *self.loader.ready.lock().unwrap());
            let all: Vec<_> = self.active.drain(..).chain(self.retired.drain(..)).chain(ready).collect();
            all.into_iter().for_each(|a| self.destroy(a));
        }
        joined
    }

    // ---- per-frame CPU data ---------------------------------------------------------------------

    /// This slot's last frame was waited for just before, so the GPU no longer reads this part of the ring.
    fn write_constants(&mut self, s: usize, scene: &Scene, time: f32) {
        let yaw = ((time as f64 * 0.7).sin() * 0.6 + (time as f64 * 2.9).sin() * 0.08) as f32;
        let (sn, cs) = yaw.sin_cos();
        let (cx, cy, cz) = ((time * 0.4).sin() * 1.5, 0.5, (time * 0.3).cos() * 1.5);
        // near 0.1, far 200
        const A: f32 = 1.0005003;
        const B: f32 = -0.10005003;
        const SY: f32 = 16.0 / 9.0;
        let fd = -(sn * cx + cs * cz);
        #[rustfmt::skip]
        let view = [
            cs, 0.0, -sn, -(cs * cx - sn * cz),
            0.0, SY, 0.0, -SY * cy,
            A * sn, 0.0, A * cs, A * fd + B,
            sn, 0.0, cs, fd,
        ];
        #[rustfmt::skip]
        let light = [
            1.0 / 70.0, 0.0, 0.0, 0.0,
            0.0, 0.0, 1.0 / 70.0, -0.4,
            0.0, -1.0 / 80.0, 0.0, 0.5,
            0.0, 0.0, 0.0, 1.0f32,
        ];
        let (old_view, old_time) = self.previous_view.replace((view, time)).unwrap_or((view, time));
        let jitter = |base, size: u32| (halton(self.frame % 16 + 1, base) - 0.5) / size as f32;
        let at = s * SLOT_BYTES as usize;
        self.ring.write(at, &[view, old_view, light]);
        self.ring.write(
            at + 48 * 4,
            &[jitter(2, HW), jitter(3, HH), cx, cz, time, old_time, scene.flash, cy],
        );
        let lights = (24.0 * self.scale * scene.weight).round_ties_even().clamp(1.0, 160.0) as u32;
        self.ring.write(at + 56 * 4, &[self.frame, lights, self.frame & 1, self.frame / 12]);
        self.ring.write(at + 60 * 4, &[HW as f32, HH as f32, UW as f32, UH as f32]);

        let n = scene.objects.min(MAX_OBJECTS);
        for (i, (o, d)) in self.objects.iter_mut().zip(self.object_data.chunks_mut(OBJECT_FLOATS)).take(n).enumerate() {
            let moving = if i < WALLS { 0.0 } else { 1.0 };
            let (sa, ca) = (o.angle + moving * time * (0.2 + (i % 5) as f32 * 0.25)).sin_cos();
            let (sa, ca) = (sa * o.scale, ca * o.scale);
            let [x, y, z] = o.pos;
            let m = [ca, 0.0, sa, x, 0.0, o.scale, 0.0, y + moving * sa * 0.2, -sa, 0.0, ca, z];
            if o.placed {
                d.copy_within(0..12, 12);
            } else {
                d[12..24].copy_from_slice(&m);
                o.placed = true;
            }
            d[..12].copy_from_slice(&m);
        }
        self.ring.write(at + FRAME_BYTES as usize, &self.object_data[..n * OBJECT_FLOATS]);
    }

    // ---- one frame: 5 graphics submissions + 1 or 2 async ones (+ the gap filler) ---------------
    // Barriers are precise instead of full ones, so shadow, AO, TAA and bloom can overlap.

    fn begin_gfx(&mut self, c: &Cmd, s: usize, cur: usize) {
        self.rec.attach(*c, self.slots[s].gfx_set, self.screen[cur], self.materials[0]);
    }
    fn bind_cs(&self, c: &Cmd, p: &Pipe, s: usize, cur: usize) {
        c.bind(p);
        c.bind_set(p, 0, self.slots[s].cs_set);
        c.bind_set(p, 1, self.uav[cur]);
        c.bind_set(p, 2, self.screen[cur]);
    }
    /// With the pipeline and material that are bound.
    fn draw_object(&mut self, i: usize) {
        self.rec.object(i);
        self.rec.draw_mesh(&self.meshes[self.objects[i].mesh]);
    }

    fn render(&mut self, scene: &Scene, verify: bool, time: f32) -> Result {
        let (g, s) = (self.g, self.slot);
        g.wait(g.graphics, self.slots[s].v_gfx, "frame")?;
        g.wait(g.compute, self.slots[s].v_async, "async work")?;
        self.slot = (s + 1) % R;
        self.collect(s);
        if self.clocked {
            // Grow when the GPU ran dry, shrink slowly when it was still busy.
            let idle = g.completed(g.compute)? >= self.filled && g.completed(g.graphics)? >= g.value(g.graphics);
            let k = if idle { 1.10 } else { 0.99 };
            self.fill_iterations = (self.fill_iterations as f64 * k).clamp(5000.0, 1.5e6) as u32;
        }
        let query = s as u32 * 2;
        if self.slots[s].timed
            && let Some((t0, t1)) = g.read_timestamps(self.queries, query)
            && t1 > t0
        {
            self.gpu_ms = (t1 - t0) as f64 * g.timestamp_ns / 1e6;
            if self.slots[s].flash {
                self.flash_ms = self.gpu_ms;
            }
        }
        let cpu_start = Instant::now();
        let cur = (self.frame & 1) as usize;
        let objects = scene.objects.min(MAX_OBJECTS);
        let streamed = self.update_assets(scene.loading)?;
        let old_async = self.slots[s].v_async;
        self.write_constants(s, scene, time);
        self.rec.draws = 0;
        let Slot { gfx, async_cmd, fill_cmd, acquired, .. } = self.slots[s];
        let full_size = |c: &Cmd, view| c.begin_render(UW, UH, &[view], None, None);

        // GRAPHICS 1: depth pre-pass + G-buffer with velocity, both 1920x1080 2x MSAA
        let c = gfx[0];
        c.begin()?;
        c.reset_timestamps(self.queries, query, 2);
        c.timestamp(self.queries, query);
        self.rec.barrier(&self.im.depth, (DEPTH_READ, DEPTH), (FC | DEPTH_STAGES, A::NONE), DEPTH_RW);
        self.im.gbuffer.iter().for_each(|i| self.rec.barrier(i, (READ, TARGET), FC_DONE, COLOR_RW));
        self.rec.barrier(&self.im.ao, (READ, L::GENERAL), FC_DONE, CS_WRITE);
        self.rec.flush(&c);
        self.begin_gfx(&c, s, cur);
        c.mesh_input(&self.vertices, &self.indices);
        c.begin_render(HW, HH, &[], None, Some(Depth { image: &self.im.depth, clear: Some(1.0) }));
        for i in 0..objects {
            let v = if self.asset_for(i).is_some() { 0 } else { self.objects[i].variant };
            self.rec.pipe(&self.p.pre[v & 7]);
            if v & 4 != 0 {
                self.rec.material(self.materials[self.objects[i].material]);
            }
            self.draw_object(i);
        }
        c.end_render();
        // Vulkan does not order depth between two render passes by itself.
        self.rec.barrier(&self.im.depth, (DEPTH, DEPTH), DEPTH_WRITE, DEPTH_RW);
        self.rec.flush(&c);
        let views = [0, 1, 2].map(|i| self.im.gbuffer[i].view);
        c.begin_render(HW, HH, &views, Some([0.0; 4]), Some(Depth { image: &self.im.depth, clear: None }));
        for i in 0..objects {
            let o = &self.objects[i];
            let (pipe, material) = match self.asset_for(i) {
                Some(a) => (a.pipe, self.asset_sets[a.slot]),
                None => (self.p.geometry[o.variant], self.materials[o.material]),
            };
            self.rec.pipe(&pipe);
            self.rec.material(material);
            self.draw_object(i);
        }
        c.end_render();
        let depth_read = (FC | DEPTH_STAGES, A::SHADER_READ | A::DEPTH_STENCIL_ATTACHMENT_READ);
        self.rec.barrier(&self.im.depth, (DEPTH, DEPTH_READ), DEPTH_WRITE, depth_read);
        self.im.gbuffer.iter().for_each(|i| self.rec.barrier(i, (TARGET, READ), COLOR_WRITE, FC_READ));
        self.rec.flush(&c);
        let drawn = c.submit("geometry", &[(g.transfer, streamed), (g.compute, self.last_async)])?;
        self.slots[s].v_gfx = drawn;

        // COMPUTE 1: light list + ambient occlusion, overlapping the shadow pass. The second wait names this slot's last use of
        // the check block; it has long passed.
        let c = async_cmd[0];
        c.begin()?;
        self.bind_cs(&c, &self.p.cs_lights, s, cur);
        c.dispatch(2, 1);
        c.bind(&self.p.cs_ao);
        c.dispatch(HW / 2 / 8, (HH / 2).div_ceil(8));
        if verify {
            self.record_verified_checks(&c, s);
        }
        let ao = c.submit("AO", &[(g.graphics, drawn), (g.compute, old_async)])?;
        self.last_async = ao;
        (self.slots[s].v_async, self.slots[s].check) = (ao, verify);

        // GRAPHICS 2: shadow map
        let c = gfx[1];
        c.begin()?;
        self.rec.barrier(&self.im.shadow, (DEPTH_READ, DEPTH), FC_DONE, DEPTH_RW);
        self.rec.flush(&c);
        self.begin_gfx(&c, s, cur);
        c.mesh_input(&self.vertices, &self.indices);
        self.rec.constant(0, 1);
        c.begin_render(SHADOW, SHADOW, &[], None, Some(Depth { image: &self.im.shadow, clear: Some(1.0) }));
        for i in WALLS..objects.min(WALLS + scene.shadow) {
            let v = if self.asset_for(i).is_some() { 0 } else { self.objects[i].variant & 3 };
            self.rec.pipe(&self.p.shadow[v]);
            self.draw_object(i);
        }
        c.end_render();
        self.rec.barrier(&self.im.shadow, (DEPTH, DEPTH_READ), DEPTH_WRITE, FC_READ);
        self.rec.flush(&c);
        self.slots[s].v_gfx = c.submit("shadow", &[])?;

        // GRAPHICS 3: per-sample lighting, particles, checkerboard resolve to 4K, and temporal anti-aliasing when it is a pixel
        // shader
        let c = gfx[2];
        let (big, small) = (scene.big.min(64), scene.small.min(200));
        c.begin()?;
        self.rec.barrier(&self.im.ao, (L::GENERAL, READ), CS_WRITE, PS_READ);
        self.rec.barrier(&self.im.lit, (READ, TARGET), FC_DONE, COLOR_RW);
        self.rec.flush(&c);
        self.begin_gfx(&c, s, cur);
        c.begin_render(HW, HH, &[self.im.lit.view], None, None);
        self.rec.pipe(&self.p.light);
        self.rec.draw(3);
        c.end_render();
        if big + small > 0 {
            self.rec.barrier(&self.im.lit, (TARGET, TARGET), COLOR_WRITE, COLOR_RW);
            self.rec.flush(&c);
            c.begin_render_read_depth(HW, HH, self.im.lit.view, &self.im.depth);
            self.rec.pipe(&self.p.boom);
            for i in 0..big + small {
                self.rec.material(self.materials[i as usize % SETS]);
                self.rec.constant(1, i);
                self.rec.constant(2, (i < big) as u32);
                self.rec.draw(if i < big { 6 } else { 24 });
            }
            c.end_render();
        }
        let history = &self.im.history[cur];
        self.rec.barrier(&self.im.lit, (TARGET, READ), COLOR_WRITE, PS_READ);
        self.rec.barrier(&self.im.resolved, (READ, TARGET), FC_DONE, COLOR_RW);
        self.rec.flush(&c);
        full_size(&c, self.im.resolved.view);
        self.rec.pipe(&self.p.resolve);
        self.rec.draw(3);
        c.end_render();
        self.rec.barrier(&self.im.resolved, (TARGET, READ), COLOR_WRITE, FC_READ);
        if scene.taa_compute {
            self.rec.barrier(history, (READ, L::GENERAL), FC_DONE, CS_RW);
            self.rec.flush(&c);
        } else {
            self.rec.barrier(history, (READ, TARGET), FC_DONE, COLOR_RW);
            self.rec.flush(&c);
            full_size(&c, history.view);
            self.rec.pipe(&self.p.taa);
            self.rec.draw(3);
            c.end_render();
            self.rec.barrier(history, (TARGET, READ), COLOR_WRITE, FC_READ);
            self.rec.flush(&c);
        }
        let lit = c.submit("light + resolve", &[(g.compute, ao)])?;
        self.slots[s].v_gfx = lit;

        // COMPUTE 2: the same temporal anti-aliasing on the async queue, overlapping bloom
        let mut taa = 0;
        if scene.taa_compute {
            let c = async_cmd[1];
            c.begin()?;
            self.bind_cs(&c, &self.p.cs_taa, s, cur);
            c.dispatch(UW / 8, UH / 8);
            taa = c.submit("async TAA", &[(g.graphics, lit)])?;
            (self.slots[s].v_async, self.last_async) = (taa, taa);
        }

        // GRAPHICS 4: bloom, reads only the resolved image
        let c = gfx[3];
        c.begin()?;
        self.begin_gfx(&c, s, cur);
        for (image, pipe) in self.im.bloom.iter().zip([&self.p.bloom_down, &self.p.bloom_blur]) {
            self.rec.barrier(image, (READ, TARGET), FC_DONE, COLOR_RW);
            self.rec.flush(&c);
            c.begin_render(UW / 4, UH / 4, &[image.view], None, None);
            self.rec.pipe(pipe);
            self.rec.draw(3);
            c.end_render();
            self.rec.barrier(image, (TARGET, READ), COLOR_WRITE, FC_READ);
        }
        self.rec.flush(&c);
        self.slots[s].v_gfx = c.submit("bloom", &[])?;

        // GRAPHICS 5: tone map, HUD, present
        let sw = g.swap();
        let k = g.acquire(acquired)?;
        let c = gfx[4];
        let swap = sw.images[k];
        c.begin()?;
        if scene.taa_compute {
            self.rec.barrier(&self.im.history[cur], (L::GENERAL, READ), CS_WRITE, FC_READ);
        }
        let target = match &self.im.out {
            Some(out) => {
                self.rec.barrier(out, (L::UNDEFINED, TARGET), (S::ALL_TRANSFER, A::NONE), COLOR_RW);
                out.view
            }
            None => {
                self.rec.swap_barrier(swap, (L::UNDEFINED, TARGET), COLOR_DONE, COLOR_RW);
                sw.views[k]
            }
        };
        self.rec.flush(&c);
        self.begin_gfx(&c, s, cur);
        full_size(&c, target);
        self.rec.pipe(&self.p.tone);
        self.rec.draw(3);
        self.rec.pipe(&self.p.ui);
        for i in 0..scene.ui.min(200) {
            self.rec.material(self.materials[i as usize / 8 % SETS]);
            self.rec.constant(1, i);
            self.rec.draw(6);
        }
        c.end_render();
        if let Some(out) = &self.im.out {
            let copy_to = L::TRANSFER_DST_OPTIMAL;
            self.rec.barrier(out, (TARGET, L::TRANSFER_SRC_OPTIMAL), COLOR_WRITE, COPY_READ);
            self.rec.swap_barrier(swap, (L::UNDEFINED, copy_to), COLOR_DONE, COPY_WRITE);
            self.rec.flush(&c);
            c.blit(out, L::TRANSFER_SRC_OPTIMAL, swap, sw.w, sw.h, true);
            self.rec.swap_barrier(swap, (copy_to, L::PRESENT_SRC_KHR), COPY_WRITE, NONE);
        } else {
            self.rec.swap_barrier(swap, (TARGET, L::PRESENT_SRC_KHR), COLOR_WRITE, NONE);
        }
        self.rec.flush(&c);
        c.timestamp(self.queries, query + 1);
        self.slots[s].v_gfx = c.submit_frame("tone map", &[(g.compute, taa)], acquired, self.presented[k])?;
        if let Some(fill) = self.fill.filter(|_| scene.big == 0) {
            // A tiny, bounded shader fills the gap after each frame, so the GPU never idles and the clock stays near its
            // ceiling. Each slot writes its own part of the buffer.
            let c = fill_cmd;
            c.begin()?;
            let w = Writes::new().part(U0 + 1, &fill, s as u64 * FILL_BYTES, FILL_BYTES);
            c.run(&self.p.fill, &w, &[self.fill_iterations, self.frame, 1023, 0], 2, 1);
            self.filled = c.submit("gap filler", &[(g.compute, old_async)])?;
            self.slots[s].v_async = self.filled;
        }
        (self.slots[s].timed, self.slots[s].flash) = (true, big > 0);
        self.frame += 1;
        self.cpu_ms = cpu_start.elapsed().as_secs_f64() * 1000.0;
        g.present(self.presented[k], k)
    }

    // ---- phases ---------------------------------------------------------------------------------

    fn alive(&self) -> bool {
        self.h.alive() && self.loader.error.lock().unwrap().is_none()
    }
    fn drain(&self) -> Result {
        let g = self.g;
        g.wait(g.graphics, g.value(g.graphics), "drain")?;
        g.wait(g.compute, g.value(g.compute), "drain")
    }
    fn begin(&mut self, phase: &str) {
        self.h.set_phase(phase);
        self.stat = self.stats.iter().position(|s| s.name == phase).unwrap_or_else(|| {
            self.stats.push(Stat { name: phase.into(), ..Default::default() });
            self.stats.len() - 1
        });
    }
    /// False = the time is up; nothing was submitted.
    fn frame(&mut self, scene: &Scene, capped: bool) -> Result<bool> {
        if !self.alive() {
            return Ok(false);
        }
        let h = self.h;
        if capped {
            // A late frame does not cause a catch-up burst.
            self.next = (self.next + 1.0 / self.limit).max(h.now() - 1.0 / self.limit);
            loop {
                let left = self.next - h.now();
                if left <= 0.0 {
                    break;
                }
                if left > 0.0025 && self.fine_sleep {
                    sleep(Duration::from_millis(1));
                } else if left > 0.0005 {
                    thread::yield_now();
                } else {
                    (0..40).for_each(|_| std::hint::spin_loop());
                }
            }
        } else {
            self.next = h.now();
        }
        let verify = self.n.is_multiple_of(16);
        self.n += 1;
        let mut scene = scene.clone();
        if self.clocked && scene.big == 0 {
            scene.weight = scene.weight.min(0.15);
        }
        self.render(&scene, verify, h.now() as f32)?;
        h.frame(&if scene.big > 0 { format!("big{}", scene.big) } else { String::new() });
        let (gpu, cpu, draws) = (self.gpu_ms, self.cpu_ms, self.rec.draws as u64);
        let t = &mut self.stats[self.stat];
        t.frames += 1;
        t.draws += draws;
        t.gpu += gpu;
        t.gpu_max = t.gpu_max.max(gpu);
        t.cpu += cpu;
        Ok(true)
    }
    /// GPU time comes from timestamps on the graphics queue (first draw to last), so slow CPU recording does not distort it.
    fn calibrate(&mut self) -> Result<f64> {
        let scene = Scene::default();
        let mut pass = 0;
        loop {
            let (mut sum, mut n) = (0.0, 0);
            for i in 0..50 {
                if !self.alive() {
                    return Err(Error::Stopped);
                }
                self.render(&scene, false, self.h.now() as f32)?;
                self.h.frame("");
                if i >= 10 {
                    sum += self.gpu_ms;
                    n += 1;
                }
            }
            let ms = sum / n as f64;
            pass += 1;
            if pass == 8 || (ms - TARGET_MS).abs() < TARGET_MS * 0.07 {
                return Ok(ms); // never rescale after the last measurement
            }
            let k = (self.scale * (TARGET_MS / ms.max(0.1)).clamp(0.4, 2.5)).clamp(0.05, 6.0);
            if (k - self.scale).abs() < 0.01 {
                return Ok(ms);
            }
            self.scale = k;
        }
    }

    fn schedule(&mut self) -> Result {
        let (h, g) = (self.h, self.g);
        self.begin("Calibrate");
        let ms = self.calibrate()?;
        let scaled = match &self.im.out {
            Some(_) => format!(", scaled to a {}x{} desktop", g.swap().w, g.swap().h),
            None => String::new(),
        };
        h.note(format!(
            "Calibrated   : {ms:.2} ms GPU per 4K frame (target {TARGET_MS:.1}), scale {:.2}, {} draws, {:.2} ms CPU recording{scaled}",
            self.scale, self.rec.draws, self.cpu_ms
        ));
        self.drain()?;
        (0..R).for_each(|i| self.collect(i));
        self.inspect(true)?;

        // A cycle takes at most 25 s, so 60 s covers every phase with both kinds of temporal anti-aliasing.
        h.start_clock();
        let end = h.end();
        let cycle = (end - h.now() - 0.5).clamp(4.0, 25.0);
        let phases = [("Menu", 0.12), ("MatchLoad", 0.26), ("Round", 0.26), ("Flash", 0.18), ("AltTab", 0.18)];
        let mut rng = Random::new(9070);
        let mut flashes = Flashes { layers: 24, ..Default::default() };
        let mut k = 0;
        while self.alive() && end - h.now() > 0.3 {
            // Five phases per cycle, so each phase swaps its TAA path every cycle.
            let (name, share) = phases[k % 5];
            let (taa_compute, odd) = (k % 2 == 1, k / 5 % 2 == 1);
            self.begin(&format!("{name}-{}", if taa_compute { "CS" } else { "PS" }));
            let start = h.now();
            let stop = end.min(start + cycle * share);
            let mut c = Scene { taa_compute, ..Default::default() };
            let before = self.stats[self.stat].frames;
            match k % 5 {
                0 => {
                    (c.objects, c.shadow, c.ui, c.weight) = (400, 150, 160, 0.15);
                    while h.now() < stop && self.frame(&c, odd || self.clocked)? {}
                }
                1 => self.match_load(c, stop, &mut rng)?,
                2 => while h.now() < stop && self.frame(&c, true)? {},
                3 => self.flash(c, stop, &mut rng, &mut flashes)?,
                _ => self.alt_tab(c, stop, &mut rng)?,
            }
            self.stats[self.stat].seconds += h.now() - start;
            self.drain()?;
            (0..R).for_each(|i| self.collect(i));
            let frames = self.stats[self.stat].frames - before;
            if k == 1 && frames > 0 {
                self.inspect(false)?; // first phase with TAA on the compute queue
            }
            println!(
                "[{:>4.0}s] {:<12} {frames:>6} frames | mismatches {}",
                h.now(),
                h.phase(),
                h.mismatches()
            );
            k += 1;
        }
        self.report(&flashes);
        Ok(())
    }
    /// Scene cost jumps about while the map streams in.
    fn match_load(&mut self, mut c: Scene, stop: f64, rng: &mut Random) -> Result {
        let (h, start) = (self.h, self.h.now());
        (c.loading, c.ui) = (true, 60);
        while h.now() < stop && self.alive() {
            c.objects = rng.range(500, 1280) as usize;
            c.shadow = rng.range(100, 340) as usize;
            c.weight = 0.3 + rng.float();
            let segment = stop.min(h.now() + rng.seconds(60, 400));
            while h.now() < segment && self.frame(&c, self.clocked)? {}
        }
        self.loader.on.store(false, Relaxed);
        let failed = self.loader.error.lock().unwrap().is_some();
        if !failed && h.now() - start > 1.0 && self.loader.made.load(Relaxed) == 0 {
            return Err("no map chunk was streamed in, so the loading phase was not tested".into());
        }
        Ok(())
    }
    fn flash(&mut self, mut c: Scene, stop: f64, rng: &mut Random, f: &mut Flashes) -> Result {
        let h = self.h;
        while h.now() < stop && self.alive() {
            (c.big, c.small, c.flash) = (0, 0, 0.0);
            let calm = stop.min(h.now() + rng.seconds(200, 800));
            while h.now() < calm && self.frame(&c, true)? {}
            let (start, length, clock) = (h.now(), rng.seconds(60, 350), h.last_clock());
            c.small = 160;
            if clock > 0 && start < stop {
                f.n += 1;
                f.clock_sum += clock as f64;
                f.high += (clock >= 3300) as u32;
            }
            while h.now() < stop.min(start + length) {
                c.big = f.layers;
                c.flash = (1.0 - (h.now() - start) / length).max(0.0) as f32;
                if !self.frame(&c, false)? {
                    break;
                }
                // Keep a flash frame near 6-12 ms: a hard step, but never a long-running job.
                if self.flash_ms > 12.0 {
                    f.layers = (f.layers - 2).max(4);
                } else if self.flash_ms > 0.0 && self.flash_ms < 6.0 {
                    f.layers = (f.layers + 1).min(64);
                }
            }
        }
        Ok(())
    }
    /// Pauses, then full load at once.
    fn alt_tab(&mut self, mut c: Scene, stop: f64, rng: &mut Random) -> Result {
        let h = self.h;
        (c.objects, c.weight) = (1200, 1.4);
        while h.now() < stop && self.alive() {
            self.drain()?;
            let wake = h.now() + rng.seconds(100, 500);
            while h.now() < wake && self.alive() {
                sleep(Duration::from_millis(5));
            }
            let busy = h.now() + rng.seconds(250, 900);
            while h.now() < busy && self.frame(&c, false)? {}
        }
        Ok(())
    }
    fn report(&self, f: &Flashes) {
        let h = self.h;
        let filler =
            if self.clocked { format!(", gap filler {} loops", self.fill_iterations) } else { String::new() };
        h.note(format!(
            "Work         : {} frames, {} verified, streamed assets made {} / freed {}, scale {:.2}{filler}",
            self.frame,
            self.checks,
            self.loader.made.load(Relaxed),
            self.freed,
            self.scale
        ));
        for t in self.stats.iter().filter(|t| t.name != "Calibrate") {
            let n = t.frames.max(1) as f64;
            h.note(format!(
                "  {:<13} {:>5.0} fps | GPU {:>5.2} ms, max {:>5.2} | CPU {:.2} ms | {:.0} draws",
                t.name,
                t.frames as f64 / t.seconds.max(0.001),
                t.gpu / n,
                t.gpu_max,
                t.cpu / n,
                t.draws as f64 / n
            ));
        }
        if f.n > 0 {
            let avg = f.clock_sum / f.n as f64;
            h.note(format!("Flashes      : {}, clock just before impact avg {avg:.0} MHz, {} at 3300+", f.n, f.high));
        }
    }
}

#[derive(Default)]
struct Flashes {
    /// Full-screen particle layers, adjusted to keep a frame at the right length
    layers: u32,
    n: u32,
    high: u32,
    clock_sum: f64,
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn meshes_fit_16_bit_indices_and_the_checks() {
        let (meshes, v, ix) = build_meshes();
        assert_eq!(meshes.len(), MESHES);
        assert!(v.len() * 4 >= 16384 * 4);
        for m in &meshes {
            let part = &ix[m.first as usize..][..m.indices as usize];
            assert!((96 * 3..=504 * 3).contains(&part.len()));
            assert!(part.iter().all(|i| (m.base as usize + *i as usize) * 8 < v.len()));
        }
    }
    #[test]
    fn mips_do_not_overlap() {
        let (offsets, end) = mip_offsets(100);
        assert_eq!(offsets[0], 512);
        assert!(offsets.windows(2).all(|w| w[0] < w[1] && w[1] % 512 == 0));
        assert!(end + 63 * 65536 <= NOISE_BYTES as u64, "loader reads past the noise");
    }
}
