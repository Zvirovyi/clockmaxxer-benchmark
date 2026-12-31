//! UE5-style 4K frame: GPU culling + indirect draws, 64-bit atomic software raster, shadow map, 4-target G-buffer with 64
//! streamed 4K BC7 textures, async ray-traced GI, compute lighting, async bloom + temporal pass, present.
//!
//! Eight submissions per frame on the graphics, compute and transfer queues, joined by timeline semaphores. All work is bounded
//! and every shared resource is synchronised, so a hang is not caused by an endless shader or a race.
use crate::error::Result;
use crate::gpu::*;
use crate::host::Host;
use crate::rng::Random;
use crate::scene::Scene;
use std::thread::sleep;
use std::time::{Duration, Instant};

const UW: u32 = 3840;
const UH: u32 = 2160;
const SHADOW: u32 = 4096;
const TEX: u32 = 4096;
const MAX_CLUSTERS: u32 = 32768;
/// Values per known calculation: ray tracing, FP16 and LDS (which fills only a quarter).
const SEC: u32 = 65536;
const BLOCK: u32 = SEC * 3;
const CHECKED: u32 = SEC * 2 + 16384;
const R: usize = 3;
/// The scene has one top-level structure per frame in flight, plus a fixed one for the checks.
const STATIC: usize = R;
const TEXTURES: usize = 64;
const TEX_SETS: usize = 4;
const PER_SET: usize = TEXTURES / TEX_SETS;
const TEX_MIPS: u32 = 11;
const BLOOM_MIPS: u32 = 6;
const COPY_BYTES: u64 = 256 * MB;
const COPY_UINTS: u32 = (COPY_BYTES / 4) as u32;
const LOAD_REGION: u64 = 16 * MB;
/// Where the ray tracing results start in the readback buffer, in uints. The counters are before them.
const RESULTS_AT: usize = 64;

const HDR: F = F::R16G16B16A16_SFLOAT;
const GBUFFER: [F; 4] = [F::A2B10G10R10_UNORM_PACK32, F::R8G8B8A8_UNORM, HDR, F::R16G16_SFLOAT];
const READ: L = L::SHADER_READ_ONLY_OPTIMAL;
const TARGET: L = L::COLOR_ATTACHMENT_OPTIMAL;
const DEPTH: L = L::DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
const ACCEL_READ: Use = (S::COMPUTE_SHADER, A::ACCELERATION_STRUCTURE_READ_KHR);

fn cs_and_fragment() -> S {
    S::COMPUTE_SHADER | S::FRAGMENT_SHADER
}

struct Pipes {
    reset: Pipe,
    cull: Pipe,
    vis_clear: Pipe,
    sw_raster: Pipe,
    gi: Pipe,
    light: Pipe,
    bloom: Pipe,
    taa: Pipe,
    rt: Pipe,
    fp16: Pipe,
    lds: Pipe,
    scalar: Pipe,
    poison: Pipe,
    compare: Pipe,
    fill: Pipe,
    copy_check: Pipe,
    shadow: Pipe,
    geometry: Pipe,
    boom: Pipe,
    tone: Pipe,
}
struct Slot {
    gfx: [Cmd; 5],
    async_cmd: [Cmd; 2],
    copy: Cmd,
    gi: Buf,
    acquired: vk::Semaphore,
    // newest submissions
    v_gfx: u64,
    v_async: u64,
    v_copy: u64,
}

/// The shared push constants.
#[derive(Clone, Copy, Default)]
struct Push {
    frame: u32,
    clusters: u32,
    w: u32,
    h: u32,
    iterations: u32,
    dw: u32,
    dh: u32,
    seed: u32,
    mask: u32,
    base: u32,
}
impl Push {
    fn words(&self) -> [u32; 12] {
        let p = self;
        [p.frame, p.clusters, p.w, p.h, p.iterations, p.dw, p.dh, p.seed, p.mask, p.base, 0, 0]
    }
}

struct Engine {
    h: &'static Host,
    g: &'static Gpu,
    p: Pipes,
    aniso: vk::Sampler,
    linear: vk::Sampler,
    shadow_sampler: vk::Sampler,
    gbuffer: Vec<Img>,
    history: Vec<Img>,
    textures: Vec<Img>,
    tex_sets: Vec<vk::DescriptorSet>,
    depth: Img,
    shadow: Img,
    hdr: Img,
    bloom: Img,
    args: Buf,
    vis: Buf,
    src: Buf,
    dst: Buf,
    load: Buf,
    check: Buf,
    count: Buf,
    back: Buf,
    scene: Scene,
    slots: Vec<Slot>,
    presented: Vec<vk::Semaphore>,
    prev_async: u64,
    prev_copy: u64,
    slot: usize,
    frame: u32,
    checks_pending: u32,
    copy_checks_pending: u32,
    scale: f64,
    /// Internal render scale; low values keep power down so clocks can rise.
    resolution: f64,
    /// Explosion quads over the lit scene
    particles: u32,
    /// Narrow-shader iterations after each frame
    filler: u32,
    frames: u64,
    submissions: u64,
    queue_waits: u64,
}

impl Engine {
    // ---- setup ----------------------------------------------------------------------------------

    fn new(h: &'static Host) -> Result<Engine> {
        let g = &h.gpu;
        if !g.ray_tracing() {
            return Err("This test needs ray tracing support".into());
        }
        let mut binds = vec![Bind(T0, D::ACCELERATION_STRUCTURE_KHR, 1), Bind(U0 + 3, D::STORAGE_IMAGE, 1)];
        binds.extend((1..=3).map(|i| Bind(T0 + i, D::STORAGE_BUFFER, 1)));
        binds.extend((4..=13).map(|i| Bind(T0 + i, D::SAMPLED_IMAGE, 1)));
        binds.extend([0, 1, 2, 4].map(|i| Bind(U0 + i, D::STORAGE_BUFFER, 1)));
        binds.extend((0..3).map(|i| Bind(S0 + i, D::SAMPLER, 1)));
        let tex_bind = [Bind(T0, D::SAMPLED_IMAGE, PER_SET as u32)];
        let tex_layout = g.set_layout(false, &tex_bind)?;
        let lay = g.layout(48, SH::ALL, &[g.set_layout(true, &binds)?, tex_layout])?;

        let linear = g.sampler(true, false, 0.0)?;
        let shadow_sampler = if g.linear_filter(F::D32_SFLOAT) {
            linear
        } else {
            h.note("Shadow map  : no linear filtering of depth images on this GPU, nearest is used");
            g.sampler(false, false, 0.0)?
        };
        let textures = (0..TEXTURES)
            .map(|_| g.image(TEX, TEX, TEX_MIPS, F::BC7_UNORM_BLOCK, IU::SAMPLED | IU::TRANSFER_DST, 1))
            .collect::<Result<Vec<_>>>()?;
        // One descriptor set per group of 16 textures. A frame binds only its own group, never the one being uploaded.
        let tex_sets = textures
            .chunks(PER_SET)
            .map(|group| {
                let set = g.set(tex_layout, &tex_bind)?;
                let all = (0..).zip(group).fold(Writes::new(), |w, (i, t)| w.tex_in(T0, i, t.view, READ));
                g.update(set, &all);
                Ok(set)
            })
            .collect::<Result<_>>()?;

        let cs = |n: &str| g.compute_pipe(&format!("ue.{n}"), lay, SH::ALL);
        let gfx = |vertex, fragment, colors: &[F], depth: bool, blend| {
            let depth_format = if depth { F::D32_SFLOAT } else { F::UNDEFINED };
            let p = Gfx {
                vertex,
                fragment,
                colors,
                blend,
                depth: depth_format,
                depth_test: depth,
                depth_write: depth,
                ..Default::default()
            };
            g.graphics_pipe(&p, lay, SH::ALL)
        };
        let p = Pipes {
            reset: cs("CSReset")?,
            cull: cs("CSCull")?,
            vis_clear: cs("CSVisClear")?,
            sw_raster: cs("CSSwRaster")?,
            gi: cs("CSGi")?,
            light: cs("CSLight")?,
            bloom: cs("CSBloom")?,
            taa: cs("CSTaa")?,
            rt: cs("CSRt")?,
            fp16: cs("CSFp16")?,
            lds: cs("CSLds")?,
            scalar: cs("CSScalar")?,
            poison: cs("CSPoison")?,
            compare: cs("CSCompare")?,
            fill: cs("CSFill")?,
            copy_check: cs("CSCopyCheck")?,
            shadow: gfx("ue.VSShadow", "", &[], true, Blend::Off)?,
            geometry: gfx("ue.VSGeo", "ue.PSGeo", &GBUFFER, true, Blend::Off)?,
            boom: gfx("ue.VSBoom", "ue.PSBoom", &[HDR], false, Blend::Additive)?,
            tone: gfx("ue.VSTone", "ue.PSTone", &[g.swap().format], false, Blend::Off)?,
        };

        let (st, src, dst) = (BU::STORAGE_BUFFER, BU::TRANSFER_SRC, BU::TRANSFER_DST);
        let slot = || -> Result<Slot> {
            Ok(Slot {
                gfx: g.cmds(g.graphics)?,
                async_cmd: g.cmds(g.compute)?,
                copy: g.cmd(g.transfer)?,
                gi: g.buffer(960 * 540 * 16, st, Mem::Gpu)?,
                acquired: g.semaphore()?,
                v_gfx: 0,
                v_async: 0,
                v_copy: 0,
            })
        };
        let history_use = IU::SAMPLED | IU::STORAGE | IU::TRANSFER_DST;
        let depth_use = IU::DEPTH_STENCIL_ATTACHMENT | IU::SAMPLED;
        let target = |f, extra| g.image(UW, UH, 1, f, IU::COLOR_ATTACHMENT | IU::SAMPLED | extra, 1);
        Ok(Engine {
            h,
            g,
            p,
            aniso: g.sampler(true, true, 16.0)?,
            linear,
            shadow_sampler,
            gbuffer: GBUFFER.iter().map(|f| target(*f, IU::empty())).collect::<Result<_>>()?,
            history: (0..2).map(|_| g.image(UW, UH, 1, HDR, history_use, 1)).collect::<Result<_>>()?,
            textures,
            tex_sets,
            depth: g.image(UW, UH, 1, F::D32_SFLOAT, depth_use, 1)?,
            shadow: g.image(SHADOW, SHADOW, 1, F::D32_SFLOAT, depth_use, 1)?,
            hdr: target(HDR, IU::STORAGE)?,
            bloom: g.image(UW / 2, UH / 2, BLOOM_MIPS, HDR, history_use, 1)?,
            args: g.buffer(256 + MAX_CLUSTERS as u64 * 16, st | BU::INDIRECT_BUFFER, Mem::Gpu)?,
            vis: g.buffer(UW as u64 * UH as u64 * 8, st | src | dst, Mem::Gpu)?,
            src: g.buffer(COPY_BYTES, st | src, Mem::Gpu)?,
            dst: g.buffer(COPY_BYTES, st | dst, Mem::Gpu)?,
            load: g.buffer(LOAD_REGION * R as u64, st, Mem::Gpu)?,
            check: g.buffer((BLOCK * (1 + R as u32)) as u64 * 4, st | src | dst, Mem::Gpu)?,
            count: g.buffer(256, st | src | dst, Mem::Gpu)?,
            back: g.buffer(256 + SEC as u64 * 4, dst, Mem::Readback)?,
            scene: Scene::new(g, R + 1)?,
            slots: (0..R).map(|_| slot()).collect::<Result<_>>()?,
            presented: g.semaphores(g.swap().images.len())?,
            prev_async: 0,
            prev_copy: 0,
            slot: 0,
            frame: 0,
            checks_pending: 0,
            copy_checks_pending: 0,
            scale: 0.25,
            resolution: 1.0,
            particles: 0,
            filler: 0,
            frames: 0,
            submissions: 0,
            queue_waits: 0,
        })
    }

    /// Builds the scene and gives every image defined contents.
    fn prepare_scene(&self) -> Result<u64> {
        let c = self.slots[0].gfx[0];
        c.begin()?;
        self.scene.build_bottom(&c);
        c.barrier(AS_WRITE, AS_RW);
        (0..=R).for_each(|t| self.scene.build_top(&c, t));
        // Zeros, copied into the images that are not render targets
        c.fill(&self.vis, 0, self.vis.size, 0);
        c.barrier(COPY_WRITE, COPY_READ);
        for i in self.history.iter().chain([&self.bloom]) {
            c.image_barrier(i, (L::UNDEFINED, L::TRANSFER_DST_OPTIMAL), NONE, COPY_WRITE);
            (0..i.mips).for_each(|m| c.copy_to_mip(&self.vis, 0, i, m));
            c.image_barrier(i, (L::TRANSFER_DST_OPTIMAL, READ), COPY_WRITE, ANY_READ);
        }
        let colors: Vec<&Img> = self.gbuffer.iter().chain([&self.hdr]).collect();
        let depths = [&self.depth, &self.shadow];
        colors.iter().for_each(|i| c.image_barrier(i, (L::UNDEFINED, TARGET), NONE, COLOR_WRITE));
        depths.iter().for_each(|i| c.image_barrier(i, (L::UNDEFINED, DEPTH), NONE, DEPTH_RW));
        let views: Vec<_> = colors.iter().map(|i| i.view).collect();
        c.begin_render(UW, UH, &views, Some([0.0; 4]), Some(Depth { image: &self.depth, clear: Some(1.0) }));
        c.end_render();
        c.begin_render(SHADOW, SHADOW, &[], None, Some(Depth { image: &self.shadow, clear: Some(1.0) }));
        c.end_render();
        colors.iter().for_each(|i| c.image_barrier(i, (TARGET, READ), COLOR_WRITE, ANY_READ));
        depths.iter().for_each(|i| c.image_barrier(i, (DEPTH, READ), DEPTH_WRITE, ANY_READ));
        c.full_barrier();
        c.submit_and_wait("Scene", &[])
    }
    /// Makes the reference results and checks them, then fills all textures.
    fn prepare(&mut self) -> Result {
        let g = self.g;
        let (q, a, t) = (g.graphics, g.compute, g.transfer);
        let v = self.prepare_scene()?;
        self.h.alive();

        // Marked first, so results that were never written cannot pass as a reference.
        let c = self.slots[0].async_cmd[0];
        let copy = self.slots[0].copy;
        c.begin()?;
        c.fill(&self.check, 0, self.check.size, 0x5AFE5AFE);
        c.fill(&self.count, 0, 256, 0);
        c.barrier(COPY_WRITE, CS_RW);
        c.run(&self.p.fill, &Writes::new().buf(U0, &self.src), &[], COPY_UINTS / 32 / 64, 1);
        self.record_checks(&c, 0);
        let v = c.submit_and_wait("Reference", &[(q, v)])?;
        copy.begin()?;
        copy.copy(&self.src, 0, &self.dst, 0, COPY_BYTES);
        let v = copy.submit_and_wait("Initial copy", &[(a, v)])?;
        c.begin()?;
        c.full_barrier();
        self.record_verified_checks(&c, 1);
        c.barrier(CS_WRITE, COPY_READ);
        c.copy(&self.check, 0, &self.back, RESULTS_AT as u64 * 4, SEC as u64 * 4);
        c.host_barrier();
        c.submit_and_wait("Reference recheck", &[(t, v)])?;
        let hit = |i: &usize| {
            let w = self.back.f32(RESULTS_AT + i * 4 + 3);
            w > 0.0 && w <= 4.0
        };
        let hits = (0..SEC as usize / 4).filter(hit).count();
        if hits < SEC as usize / 16 {
            crate::bail!("The ray tracing reference has only {hits} rays that hit something, so it would not test anything");
        }
        self.verify()?;
        self.h.trust_checks()?;

        for i in (0..TEXTURES).step_by(4) {
            copy.begin()?;
            (i..i + 4).for_each(|k| self.upload(&copy, k, k as u32, L::UNDEFINED));
            copy.submit_and_wait("Texture fill", &[(a, g.value(a))])?;
            self.h.alive();
        }
        for s in &mut self.slots {
            (s.v_gfx, s.v_async, s.v_copy) = (g.value(q), g.value(a), g.value(t));
        }
        (self.prev_async, self.prev_copy) = (g.value(a), g.value(t));
        Ok(())
    }

    // ---- recording helpers ----------------------------------------------------------------------

    fn upload(&self, c: &Cmd, texture: usize, variant: u32, from: L) {
        let i = &self.textures[texture];
        let mut offset = (variant % 8) as u64 * 24 * MB; // random bits are valid BC7 blocks
        c.image_barrier(i, (from, L::TRANSFER_DST_OPTIMAL), (S::ALL_TRANSFER, A::NONE), COPY_WRITE);
        for m in 0..TEX_MIPS {
            let blocks = ((TEX >> m) / 4) as u64;
            c.copy_to_mip(&self.src, offset, i, m);
            offset = (offset + blocks * blocks * 16).next_multiple_of(512);
        }
        c.image_barrier(i, (L::TRANSFER_DST_OPTIMAL, READ), COPY_WRITE, ANY_READ);
    }
    /// Fixed-input RT / FP16 / LDS work whose output must be bit-identical every time. Block 0 = reference.
    fn record_checks(&self, c: &Cmd, block: u32) {
        let (at, sec) = (block as u64 * BLOCK as u64 * 4, SEC as u64 * 4);
        let push = |iterations, seed| Push { iterations, seed, mask: 16383, ..Default::default() }.words();
        let tlas = &self.scene.tops[STATIC].accel;
        c.run(&self.p.rt, &Writes::new().accel(T0, tlas).part(U0 + 2, &self.check, at, sec), &push(4, 777), 512, 1);
        c.run(&self.p.fp16, &Writes::new().part(U0 + 2, &self.check, at + sec, sec), &push(96, 778), 512, 1);
        c.run(&self.p.lds, &Writes::new().part(U0, &self.check, at + 2 * sec, sec), &push(32, 779), 256, 1);
    }
    /// Overwrites the old (correct) results first, so a check that silently does nothing is caught too.
    fn record_verified_checks(&mut self, c: &Cmd, block: u32) {
        let push = Push { base: block * BLOCK, ..Default::default() }.words();
        c.run(&self.p.poison, &Writes::new().buf(U0, &self.check), &push, CHECKED / 64, 1);
        c.compute_barrier();
        self.record_checks(c, block);
        c.compute_barrier();
        let w = Writes::new().buf(U0, &self.check).buf(U0 + 4, &self.count);
        c.run(&self.p.compare, &w, &push, CHECKED / 64, 1);
        c.compute_barrier();
        self.checks_pending += 1;
    }
    /// Counts what is submitted, for the report.
    fn tally(&mut self, waits: u64) {
        self.submissions += 1;
        self.queue_waits += waits;
    }

    /// Reads the counters filled since the last call, checks the copied data, and resets the counters.
    fn verify(&mut self) -> Result {
        let g = self.g;
        g.drain()?;
        let c = self.slots[0].async_cmd[0];
        c.begin()?;
        c.full_barrier();
        let w = Writes::new().buf(T0 + 3, &self.dst).buf(U0 + 4, &self.count);
        c.run(&self.p.copy_check, &w, &Push::default().words(), COPY_UINTS / 32 / 64, 1);
        self.copy_checks_pending += 1;
        c.barrier(CS_WRITE, COPY_READ);
        c.copy(&self.count, 0, &self.back, 0, 32);
        c.barrier(COPY_RW, COPY_WRITE);
        c.fill(&self.count, 0, 32, 0);
        c.barrier(COPY_WRITE, (S::HOST | S::COMPUTE_SHADER, A::HOST_READ | SHADER_RW));
        c.submit_and_wait("Result check", &[(g.graphics, g.value(g.graphics)), (g.transfer, g.value(g.transfer))])?;
        let (fixed, copies) = (self.checks_pending, self.copy_checks_pending);
        let parts = [
            ("ray tracing", SEC, fixed),
            ("half-precision math", SEC, fixed),
            ("groupshared atomics", 16384, fixed),
            ("copied data", COPY_UINTS, copies),
        ];
        for (i, (name, each, times)) in parts.into_iter().enumerate() {
            let want = each.wrapping_mul(times);
            let (wrong, compared) = (self.back.u32(i) as u64, self.back.u32(4 + i));
            if want == 0 && compared == 0 {
                continue; // no check was due in this block
            }
            if compared != want {
                self.h.note(format!("Check count  : {name} compared {compared} values, expected {want}"));
            }
            self.h.result(if compared != want { wrong.max(1) } else { wrong }, name);
        }
        (self.checks_pending, self.copy_checks_pending) = (0, 0);
        Ok(())
    }

    // ---- one frame ------------------------------------------------------------------------------

    fn frame(&mut self, load: f64, rt_load: f64, verify: bool) -> Result {
        let g = self.g;
        let (q, a, t) = (g.graphics, g.compute, g.transfer);
        let s = self.slot;
        self.slot = (s + 1) % R;
        let old = &self.slots[s];
        g.wait(q, old.v_gfx, "Graphics")?;
        g.wait(a, old.v_async, "Compute")?;
        g.wait(t, old.v_copy, "Copy")?;
        // This slot's previous frame: already finished, but the GPU needs the memory dependency as well.
        let (old_q, old_a, old_t) = ((q, old.v_gfx), (a, old.v_async), (t, old.v_copy));
        let (gfx, async_cmd, copy, acquired, gi) = (old.gfx, old.async_cmd, old.copy, old.acquired, old.gi);

        let f = self.frame;
        self.frame += 1;
        let (cur, set) = ((f & 1) as usize, f as usize % TEX_SETS);
        let (prev, k) = (cur ^ 1, self.scale * load);
        let full = self.resolution >= 1.0;
        let scaled = |n: u32, step: u32| (n as f64 * self.resolution) as u32 & !(step - 1);
        let rw = scaled(UW, 128).min(UW).max(256);
        let rh = if full { UH } else { scaled(UH, 64).max(128) };
        let clusters = (16384.0 * k).clamp(256.0, MAX_CLUSTERS as f64) as u32 & !63;
        let mut push = Push { frame: f, clusters, w: rw, h: rh, ..Default::default() };

        // COPY: stream two textures into the set used by the NEXT frame. That set was last read three frames ago.
        let n = f as usize;
        let texture = (n + 1) % TEX_SETS * PER_SET + n / TEX_SETS * 2 % PER_SET;
        copy.begin()?;
        self.upload(&copy, texture, f, READ);
        self.upload(&copy, texture + 1, f + 3, READ);
        let v_copy = copy.submit("Stream", &[old_q, old_t])?;
        self.slots[s].v_copy = v_copy;
        self.tally(1);

        // GRAPHICS 1: top-level BVH, GPU culling, 64-bit software raster
        let c = gfx[0];
        self.scene.animate(s, f as f32 * 0.016);
        c.begin()?;
        // Last frame's draws read the arguments, its lighting read the visibility buffer.
        let build = S::ACCELERATION_STRUCTURE_BUILD_KHR;
        c.barrier(
            (S::DRAW_INDIRECT | S::COMPUTE_SHADER | build, A::SHADER_WRITE | A::ACCELERATION_STRUCTURE_WRITE_KHR),
            (S::COMPUTE_SHADER | build, SHADER_RW | AS_RW.1),
        );
        self.scene.build_top(&c, s);
        c.barrier(AS_WRITE, ACCEL_READ);
        let args = Writes::new().buf(U0, &self.args);
        let vis = Writes::new().buf(U0 + 1, &self.vis);
        c.run(&self.p.reset, &args, &push.words(), 1, 1);
        c.compute_barrier();
        c.run(&self.p.cull, &args, &push.words(), clusters / 64, 1);
        c.run(&self.p.vis_clear, &vis, &push.words(), rw * rh / 256, 1);
        c.compute_barrier();
        c.run(&self.p.sw_raster, &vis, &push.words(), clusters / 8, 1);
        // Also covers the later submissions on this queue
        c.barrier(CS_WRITE, (S::DRAW_INDIRECT | S::COMPUTE_SHADER, A::INDIRECT_COMMAND_READ | A::SHADER_READ));
        let culled = c.submit("Cull", &[old_a, old_q])?;
        self.tally(1);

        // COMPUTE 1: ray-traced GI, overlapping shadow + G-buffer raster
        let c = async_cmd[0];
        c.begin()?;
        push.iterations = (4.0 * rt_load).round_ties_even().clamp(1.0, 12.0) as u32;
        let w = Writes::new().accel(T0, &self.scene.tops[s].accel).buf(U0 + 2, &gi);
        c.run(&self.p.gi, &w, &push.words(), (120 * rw).div_ceil(UW).max(1), (68 * rh).div_ceil(UH).max(1));
        if verify {
            self.record_verified_checks(&c, 1 + s as u32);
        }
        let gi_done = c.submit("GI", &[(q, culled), old_a])?;
        self.tally(1);

        // GRAPHICS 2: shadow map. Last frame's lighting was its last reader.
        let c = gfx[1];
        c.begin()?;
        c.image_barrier(&self.shadow, (READ, DEPTH), CS_DONE, DEPTH_RW);
        c.begin_render(SHADOW, SHADOW, &[], None, Some(Depth { image: &self.shadow, clear: Some(1.0) }));
        c.bind(&self.p.shadow);
        c.constants(&self.p.shadow, &push.words());
        c.draw_indirect_count(&self.args, 256, clusters);
        c.end_render();
        c.image_barrier(&self.shadow, (DEPTH, READ), DEPTH_WRITE, CS_READ);
        c.submit("Shadow", &[])?;
        self.tally(0);

        // GRAPHICS 3: tone map and present the PREVIOUS frame. Waiting here instead of at the end of the frame lets this frame's
        // culling, GI and shadows overlap the previous frame's post-processing, as real UE5 frames do.
        let sw = g.swap();
        let b = g.acquire(acquired)?;
        let c = gfx[2];
        c.begin()?;
        c.swap_barrier(sw.images[b], (L::UNDEFINED, TARGET), COLOR_DONE, COLOR_WRITE);
        (push.dw, push.dh) = (sw.w, sw.h);
        c.begin_render(sw.w, sw.h, &[sw.views[b]], Some([0.0; 4]), None);
        c.bind(&self.p.tone);
        c.push(&self.p.tone, &Writes::new().tex(T0 + 10, self.history[prev].view));
        c.constants(&self.p.tone, &push.words());
        c.draw(3);
        c.end_render();
        c.swap_barrier(sw.images[b], (TARGET, L::PRESENT_SRC_KHR), COLOR_WRITE, NONE);
        c.submit_frame("Present", &[(a, self.prev_async)], acquired, self.presented[b])?;
        self.tally(1);
        g.present(self.presented[b], b)?;
        self.frames += 1;

        // GRAPHICS 4: G-buffer. The previous post pass read depth and velocity, hence the wait for it.
        let c = gfx[3];
        c.begin()?;
        for i in &self.gbuffer {
            c.image_barrier(i, (READ, TARGET), CS_DONE, COLOR_RW);
        }
        c.image_barrier(&self.depth, (READ, DEPTH), (cs_and_fragment(), A::NONE), DEPTH_RW);
        let views: Vec<_> = self.gbuffer.iter().map(|i| i.view).collect();
        c.begin_render(UW, UH, &views, None, Some(Depth { image: &self.depth, clear: Some(1.0) }));
        c.viewport(rw, rh);
        c.bind(&self.p.geometry);
        c.bind_set(&self.p.geometry, 1, self.tex_sets[set]);
        c.push(&self.p.geometry, &Writes::new().smp(S0, self.aniso));
        c.constants(&self.p.geometry, &push.words());
        c.draw_indirect_count(&self.args, 256, clusters);
        c.end_render();
        for i in &self.gbuffer {
            c.image_barrier(i, (TARGET, READ), COLOR_WRITE, CS_READ);
        }
        c.image_barrier(&self.depth, (DEPTH, READ), DEPTH_WRITE, (cs_and_fragment(), A::SHADER_READ));
        c.submit("GBuffer", &[(t, self.prev_copy), (a, self.prev_async)])?;
        self.tally(2);

        // GRAPHICS 5: compute lighting, needs this frame's GI
        let c = gfx[4];
        c.begin()?;
        c.image_barrier(&self.hdr, (READ, L::GENERAL), CS_DONE, CS_WRITE);
        push.iterations = (8.0 * k).round_ties_even().clamp(1.0, 32.0) as u32;
        let w = Writes::new()
            .buf(T0 + 1, &gi)
            .buf(T0 + 2, &self.vis)
            .tex(T0 + 4, self.gbuffer[0].view)
            .tex(T0 + 5, self.gbuffer[1].view)
            .tex(T0 + 6, self.gbuffer[2].view)
            .tex(T0 + 8, self.depth.view)
            .tex(T0 + 9, self.shadow.view)
            .storage(U0 + 3, self.hdr.view)
            .smp(S0 + 2, self.shadow_sampler);
        c.run(&self.p.light, &w, &push.words(), rw / 8, rh / 8);
        if self.particles > 0 {
            c.image_barrier(&self.hdr, (L::GENERAL, TARGET), CS_WRITE, COLOR_RW);
            c.begin_render(rw, rh, &[self.hdr.view], None, None);
            c.bind(&self.p.boom);
            c.bind_set(&self.p.boom, 1, self.tex_sets[set]);
            c.push(&self.p.boom, &Writes::new().tex(T0 + 8, self.depth.view).smp(S0, self.aniso));
            c.constants(&self.p.boom, &push.words());
            c.draw(self.particles.min(4000) * 6);
            c.end_render();
            c.image_barrier(&self.hdr, (TARGET, READ), COLOR_WRITE, CS_READ);
        } else {
            c.image_barrier(&self.hdr, (L::GENERAL, READ), CS_WRITE, CS_READ);
        }
        let lit = c.submit("Lighting", &[(a, gi_done)])?;
        self.tally(1);
        self.slots[s].v_gfx = lit;

        // COMPUTE 2: bloom chain with per-mip barriers, then temporal accumulation
        let c = async_cmd[1];
        c.begin()?;
        for m in 0..BLOOM_MIPS {
            (push.dw, push.dh) = ((rw / 2) >> m, (rh / 2) >> m);
            c.mip_barrier(&self.bloom, m, (READ, L::GENERAL), CS_DONE, CS_WRITE);
            let input = if m == 0 { self.hdr.view } else { self.bloom.mip_views[m as usize - 1] };
            let output = self.bloom.mip_views[m as usize];
            let w = Writes::new().tex(T0 + 10, input).storage(U0 + 3, output).smp(S0 + 1, self.linear);
            c.run(&self.p.bloom, &w, &push.words(), push.dw.div_ceil(8), push.dh.div_ceil(8));
            c.mip_barrier(&self.bloom, m, (L::GENERAL, READ), CS_WRITE, CS_READ);
        }
        c.image_barrier(&self.history[cur], (READ, L::GENERAL), CS_DONE, CS_WRITE);
        let w = Writes::new()
            .tex(T0 + 7, self.gbuffer[3].view)
            .tex(T0 + 8, self.depth.view)
            .tex(T0 + 10, self.hdr.view)
            .tex(T0 + 11, self.history[prev].view)
            .tex(T0 + 12, self.bloom.mip_views[2])
            .tex(T0 + 13, self.bloom.mip_views[5])
            .storage(U0 + 3, self.history[cur].view)
            .smp(S0 + 1, self.linear);
        c.run(&self.p.taa, &w, &push.words(), rw / 8, rh / 8);
        // Read next by the compute queue and, after a semaphore, by the present pass
        c.image_barrier(&self.history[cur], (L::GENERAL, READ), CS_WRITE, CS_READ);
        if self.filler > 0 {
            let w = Writes::new().part(U0 + 2, &self.load, s as u64 * LOAD_REGION, LOAD_REGION);
            let push = Push { iterations: self.filler, seed: f, mask: 1048575, ..Default::default() };
            c.run(&self.p.scalar, &w, &push.words(), 2, 1);
        }
        let post = c.submit("Post", &[(q, lit), old_a])?;
        self.tally(1);
        self.slots[s].v_async = post;
        (self.prev_async, self.prev_copy) = (post, v_copy);
        Ok(())
    }

    /// Sizes the frame to about `target` ms of GPU time.
    fn calibrate(&mut self, target: f64) -> Result {
        const N: u32 = 24;
        self.h.set_phase("Calibrate");
        let mut pass = 0;
        let ms = loop {
            let start = Instant::now();
            for _ in 0..N {
                self.h.alive();
                self.frame(1.0, 1.0, false)?;
            }
            self.g.drain()?;
            let ms = start.elapsed().as_secs_f64() * 1000.0 / N as f64;
            pass += 1;
            if (ms - target).abs() < target * 0.1 || pass == 8 || self.h.now() > 13.0 {
                break ms; // never rescale after the last measurement
            }
            self.scale = (self.scale * (target / ms).clamp(0.4, 2.5)).clamp(0.02, 4.0);
        };
        self.h.note(format!("Calibrated   : {ms:.1} ms per 4K frame at scale {:.3}", self.scale));
        Ok(())
    }

    fn start(h: &'static Host) -> Result<Engine> {
        h.set_phase("Setup");
        let mut e = Engine::new(h)?;
        h.alive();
        e.prepare()?;
        e.calibrate(10.0)?;
        h.start_clock();
        Ok(e)
    }
    /// One frame of a schedule; every fourth is checked.
    fn step(&mut self, load: f64, rt_load: f64, tag: &str) -> Result {
        let verify = self.frames.is_multiple_of(4);
        self.frame(load, rt_load, verify)?;
        self.h.frame(tag);
        Ok(())
    }
}

/// Camera-cut style load changes: each segment picks a new scene cost, ray-tracing cost and frame-rate cap, so the GPU moves
/// between partial (not power-limited) and full load the way a game does.
pub fn ue(h: &'static Host) -> Result {
    #[derive(Clone, Copy, PartialEq)]
    enum Kind {
        Spike,
        Boost,
        Partial,
        Full,
        Cuts,
    }
    use Kind::*;
    let kinds = [("UE-Spike", Spike), ("UE-Boost", Boost), ("UE-Partial", Partial), ("UE-Full", Full), ("UE-Cuts", Cuts)];
    let mut e = Engine::start(h)?;
    let mut rng = Random::new(9070);
    let block = f64::min(12.0, h.seconds / 5.0); // all five kinds run even in a short run
    let start = h.now();
    let mut n = 0;
    while h.alive() {
        let (name, kind) = kinds[n % kinds.len()];
        n += 1;
        h.set_phase(name);
        let block_end = start + n as f64 * block;
        let (mut light, mut slam) = (8, 0);
        while h.alive() && h.now() < block_end {
            let mut load = match kind {
                Spike | Cuts => rng.pick(&[0.15, 0.35, 0.6, 1.0, 1.5]),
                Boost => 0.05,
                Partial => 0.35,
                Full => 1.0,
            };
            let mut rt = match kind {
                Boost => 0.25,
                Cuts => rng.pick(&[0.25, 1.0, 2.0]),
                _ => 1.0,
            };
            let mut pause = match kind {
                Boost => rng.range(3, 10),
                Partial => 2,
                Full => 0,
                Spike | Cuts => rng.pick(&[0, 0, 2, 5]),
            };
            let segment_end = block_end.min(h.now() + rng.seconds(80, 900));
            while h.now() < segment_end && h.alive() {
                e.filler = 0;
                if kind == Spike {
                    // Several light frames held at high clock, then 2-3 full-weight frames with no gap.
                    pause = 0;
                    if light > 0 {
                        light -= 1;
                        (load, rt) = (0.05, 0.25);
                        e.filler = rng.range(200000, 900000) as u32;
                        if light == 0 {
                            slam = rng.range(2, 4);
                        }
                    } else {
                        (load, rt) = (1.5, 2.0);
                        slam -= 1;
                        if slam <= 0 {
                            light = rng.range(5, 40);
                        }
                    }
                }
                e.step(load, rt, "")?;
                if pause > 0 {
                    sleep(Duration::from_millis(pause as u64));
                }
            }
        }
        e.verify()?;
    }
    h.note(format!(
        "Frames       : {}, {} GPU submissions, {} cross-queue waits",
        e.frames, e.submissions, e.queue_waits
    ));
    Ok(())
}

/// Steers average board power to a level by adjusting how much narrow filler work runs after each frame.
struct Governor {
    filler: f64,
    target: f64,
    gain: f64,
    next: f64,
}
impl Governor {
    fn steer(&mut self, h: &Host) {
        let t = h.now();
        if t < self.next {
            return;
        }
        self.next = t + 0.1;
        let p = h.recent_power(0.4);
        if p > 0.0 {
            let change = 1.0 + self.gain * (p - self.target) / self.target;
            self.filler = (self.filler * change.clamp(0.8, 1.25)).clamp(5000.0, 2.5e6);
        }
    }
}

/// "Just below the power limit" test: holds average board power at set levels while the GPU stays busy, then fires sudden
/// particle explosions on top.
pub fn edge(h: &'static Host) -> Result {
    let mut e = Engine::start(h)?;
    let watts = h.power_levels([290, 270, 250, 230, 200]);
    let block = h.seconds / watts.len() as f64;
    let start = h.now();
    let mut rng = Random::new(9070);
    let mut gov = Governor { filler: 200000.0, target: 0.0, gain: 1.0, next: 0.0 };
    let mut bursts = 0;
    for (i, target) in watts.into_iter().enumerate() {
        if !h.alive() {
            break;
        }
        h.set_phase(&format!("Edge-{target}W"));
        (gov.target, gov.next) = (target as f64, 0.0);
        let end = start + (i + 1) as f64 * block;
        let (mut boom, mut boom_at, mut boom_end) = (0, h.now() + f64::min(1.0, block * 0.3), 0.0);
        while h.alive() && h.now() < end {
            let t = h.now();
            if t >= boom_at {
                boom = rng.range(300, 2500) as u32;
                boom_end = t + rng.seconds(60, 400);
                boom_at = boom_end + rng.seconds(200, 1500);
                bursts += 1;
            }
            let on = t < boom_end;
            e.particles = if on { boom } else { 0 };
            // Steer only on calm frames, so an explosion is a real, uncompensated power step.
            if !on && t > boom_end + 0.4 {
                gov.steer(h);
            }
            e.filler = gov.filler as u32;
            e.step(0.35, 1.0, if on { "boom" } else { "" })?;
        }
        e.verify()?;
    }
    h.note(format!("Frames       : {}, {bursts} explosions, {} GPU submissions", e.frames, e.submissions));
    Ok(())
}

/// High-clock test. Clock follows power (about 3340 MHz below 110 W on an RX 9070 XT), so calm frames render at a low internal
/// resolution with power steered to a low target; then full 4K frames and explosions land while the clock is at its peak.
pub fn peak(h: &'static Host) -> Result {
    let mut e = Engine::start(h)?;
    let watts = h.power_levels([110, 125, 145, 170]);
    let block = h.seconds / watts.len() as f64;
    let start = h.now();
    let mut rng = Random::new(9070);
    let mut gov = Governor { filler: 600000.0, target: 0.0, gain: 2.0, next: 0.0 };
    let mut all = 0;
    for (i, target) in watts.into_iter().enumerate() {
        if !h.alive() {
            break;
        }
        let phase = format!("Peak-{target}W");
        h.set_phase(&phase);
        (gov.target, gov.next) = (target as f64, 0.0);
        let end = start + (i + 1) as f64 * block;
        let (mut hit_at, mut calm_from) = (h.now() + f64::min(1.5, block * 0.3), 0.0);
        let (mut hits, mut over, mut clock_max, mut clock_sum) = (0, 0, 0, 0.0);
        while h.alive() && h.now() < end {
            let t = h.now();
            if t >= hit_at {
                let clock = h.last_clock();
                hits += 1;
                clock_sum += clock as f64;
                clock_max = clock_max.max(clock);
                over += (clock >= 3300) as u32;
                // Frames only, explosions only, or both. The first three hits cover all three.
                let kind = if all < 3 { all } else { rng.range(0, 3) };
                all += 1;
                let hit_end = t + rng.seconds(15, 90);
                e.resolution = 1.0;
                e.filler = 0;
                e.particles = if kind == 0 { 0 } else { rng.range(300, 2500) as u32 };
                let (load, rt) = if kind == 1 { (0.1, 0.25) } else { (1.5, 2.0) };
                loop {
                    e.step(load, rt, "hit")?;
                    if h.now() >= hit_end || !h.alive() {
                        break;
                    }
                }
                calm_from = h.now();
                hit_at = calm_from + rng.seconds(250, 1200);
            }
            if t > calm_from + 0.6 {
                gov.steer(h);
            }
            e.resolution = 0.3;
            e.particles = 0;
            e.filler = gov.filler as u32;
            e.step(0.05, 0.25, "")?;
        }
        if hits > 0 {
            h.note(format!(
                "  {phase}: {hits} sudden hits, clock at impact avg {:.0} / max {clock_max} MHz, {over} at 3300+ | filler {:.0}",
                clock_sum / hits as f64,
                gov.filler
            ));
        }
        e.verify()?;
    }
    h.note(format!("Frames       : {}, {} GPU submissions", e.frames, e.submissions));
    Ok(())
}
