//! Raster stress: 4x MSAA colour + depth/stencil, fast clears, 64 pipelines plus a mesh shader every frame, resolve, and an image
//! that goes copy target -> storage (compute queue) -> render target -> texture within each frame. 5 small submissions per frame
//! on two queues. Between submissions images rest in the shader-read layout, so storage and render target use are real
//! transitions.
use crate::error::Result;
use crate::gpu::*;
use crate::host::Host;

const W: u32 = 1920;
const H: u32 = 1080;
const N: u32 = W * H;
const CHECK_FRAME: u32 = 1000;
const R: usize = 3;
const COLOR: F = F::R8G8B8A8_UNORM;
const DEPTH: F = F::D32_SFLOAT_S8_UINT; // D24S8 is not available on AMD in Vulkan

const READ: L = L::SHADER_READ_ONLY_OPTIMAL;
const TARGET: L = L::COLOR_ATTACHMENT_OPTIMAL;

/// How an image in this layout is used.
fn usage(l: L) -> Use {
    match l {
        L::COLOR_ATTACHMENT_OPTIMAL => COLOR_RW,
        L::GENERAL => CS_RW,
        L::TRANSFER_SRC_OPTIMAL => COPY_READ,
        L::TRANSFER_DST_OPTIMAL => COPY_WRITE,
        L::SHADER_READ_ONLY_OPTIMAL => (S::ALL_COMMANDS, A::SHADER_READ),
        _ => (S::ALL_COMMANDS, A::MEMORY_WRITE),
    }
}
fn shift(c: &Cmd, i: &Img, from: L, to: L) {
    c.image_barrier(i, (from, to), usage(from), usage(to));
}

struct Slot {
    first: Cmd,
    second: Cmd,
    overlay: Cmd,
    show: Cmd,
    blend: Cmd,
    sharpen: Cmd,
    gfx_done: u64,
    compute_done: u64,
}
struct Engine {
    h: &'static Host,
    g: &'static Gpu,
    smp: vk::Sampler,
    msaa: Img,
    depth: Img,
    images: [Img; 2],
    want: Buf,
    count: Buf,
    back: Buf,
    mask: Pipe,
    pipes: Vec<Pipe>,
    mesh: Pipe,
    overlay: Pipe,
    blend: Pipe,
    sharpen: Pipe,
    compare: Pipe,
    slots: Vec<Slot>,
    slot: usize,
    wipe: Cmd,
    look: Cmd,
    wiped: u64,
    looked: u64,
    pending: bool,
    acquired: Vec<vk::Semaphore>,
    presented: Vec<vk::Semaphore>,
    frames: u64,
}

impl Engine {
    fn new(h: &'static Host) -> Result<Engine> {
        let g = &h.gpu;
        if !g.mesh_shaders() {
            return Err("This test needs mesh shaders (VK_EXT_mesh_shader)".into());
        }
        let binds = [
            Bind(T0, D::SAMPLED_IMAGE, 1),
            Bind(U0, D::STORAGE_IMAGE, 1),
            Bind(U0 + 1, D::STORAGE_BUFFER, 1),
            Bind(U0 + 2, D::STORAGE_BUFFER, 1),
            Bind(S0, D::SAMPLER, 1),
        ];
        let lay = g.layout(32, SH::ALL, &[g.set_layout(true, &binds)?])?;
        let result_use =
            IU::COLOR_ATTACHMENT | IU::STORAGE | IU::SAMPLED | IU::TRANSFER_SRC | IU::TRANSFER_DST;
        let image = || g.image(W, H, 1, COLOR, result_use, 1);

        // Stencil write, 64 different pipelines (8 pixel shaders, 4 blend modes, 2 stencil tests, 3 cull modes), mesh shader,
        // compute, overlay
        use vk::{CompareOp as Cmp, StencilOp as Op};
        let base = Gfx {
            vertex: "raster.VSMain",
            colors: &[COLOR],
            depth: DEPTH,
            stencil: DEPTH,
            samples: 4,
            depth_test: true,
            ..Default::default()
        };
        // Drawn only where the mask is, and not in front of it.
        let inside = Gfx {
            depth_write: true,
            depth_compare: Cmp::LESS_OR_EQUAL,
            stencil_test: Some((Cmp::EQUAL, Op::KEEP)),
            ..base.clone()
        };
        let outside = Gfx { stencil_test: Some((Cmp::NOT_EQUAL, Op::INCREMENT_AND_CLAMP)), ..base.clone() };
        let gfx = |p: &Gfx| g.graphics_pipe(p, lay, SH::ALL);
        let mask = Gfx {
            fragment: "raster.PSStencil",
            depth_write: true,
            stencil_test: Some((Cmp::ALWAYS, Op::REPLACE)),
            ..base.clone()
        };
        let mask = gfx(&mask)?;
        let culls = [vk::CullModeFlags::NONE, vk::CullModeFlags::FRONT, vk::CullModeFlags::BACK];
        let blends = [Blend::Off, Blend::Alpha, Blend::Additive, Blend::ReverseSubtract];
        let mut pipes = Vec::new();
        for p in 0..64 {
            let kind = if p >> 5 & 1 == 0 { &inside } else { &outside };
            let fragment = format!("raster.PSMain{}", p & 7);
            pipes.push(gfx(&Gfx { fragment: &fragment, blend: blends[p >> 3 & 3], cull: culls[p % 3], ..kind.clone() })?);
            if p & 7 == 7 {
                h.check_alive()?;
            }
        }
        let overlay = Gfx {
            vertex: "raster.VSOverlay",
            fragment: "raster.PSOverlay",
            colors: &[COLOR],
            blend: Blend::Alpha,
            ..Default::default()
        };
        let cs = |n: &str| g.compute_pipe(n, lay, SH::ALL);
        let slot = || -> Result<Slot> {
            let ([first, second, overlay, show], [blend, sharpen]) = (g.cmds(g.graphics)?, g.cmds(g.compute)?);
            Ok(Slot { first, second, overlay, show, blend, sharpen, gfx_done: 0, compute_done: 0 })
        };
        let (st, src, dst) = (BU::STORAGE_BUFFER, BU::TRANSFER_SRC, BU::TRANSFER_DST);
        let e = Engine {
            h,
            g,
            smp: g.sampler(true, false, 0.0)?,
            msaa: g.image(W, H, 1, COLOR, IU::COLOR_ATTACHMENT | IU::TRANSFER_SRC, 4)?,
            depth: g.image(W, H, 1, DEPTH, IU::DEPTH_STENCIL_ATTACHMENT, 4)?,
            images: [image()?, image()?],
            want: g.buffer(N as u64 * 4, st, Mem::Gpu)?,
            count: g.buffer(256, st | src | dst, Mem::Gpu)?,
            back: g.buffer(256, dst, Mem::Readback)?,
            mask,
            pipes,
            mesh: gfx(&Gfx { mesh: "raster.MSMain", fragment: "raster.PSMesh", ..inside })?,
            overlay: gfx(&overlay)?,
            blend: cs("raster.CSPost")?,
            sharpen: cs("raster.CSSharpen")?,
            compare: cs("raster.CSCheck")?,
            slots: (0..R).map(|_| slot()).collect::<Result<_>>()?,
            slot: 0,
            wipe: g.cmd(g.graphics)?,
            look: g.cmd(g.compute)?,
            wiped: 0,
            looked: 0,
            pending: false,
            acquired: g.semaphores(R)?,
            presented: g.semaphores(g.swap().images.len())?,
            frames: 0,
        };
        let c = g.cmd(g.graphics)?;
        c.begin()?;
        c.image_barrier(&e.msaa, (L::UNDEFINED, TARGET), NONE, COLOR_RW);
        c.image_barrier(&e.depth, (L::UNDEFINED, L::DEPTH_STENCIL_ATTACHMENT_OPTIMAL), NONE, DEPTH_RW);
        c.submit("init", &[])?;
        Ok(e)
    }

    /// Everything submitted to the other queue so far.
    fn after(&self, q: Q) -> [(Q, u64); 1] {
        [(q, self.g.value(q))]
    }

    fn render(&mut self, f: u32) -> Result {
        let g = self.g;
        self.slot = (self.slot + 1) % R;
        let i = self.slot;
        g.wait(g.graphics, self.slots[i].gfx_done, "frame (graphics)")?;
        g.wait(g.compute, self.slots[i].compute_done, "frame (compute)")?;
        let s = &self.slots[i];
        let cur = (f & 1) as usize;
        let (to, old) = (&self.images[cur], &self.images[cur ^ 1]);
        let constants = |pipeline: u32| [f, pipeline, cur as u32 ^ 1, cur as u32, W, H, 0, 0];
        let history = || Writes::new().tex(T0, old.view).smp(S0, self.smp);
        let draw = |c: &Cmd, p: usize| {
            c.bind(&self.pipes[p]);
            if p == 32 {
                c.push(&self.pipes[p], &history());
            }
            c.stencil_ref(1);
            c.constants(&self.pipes[p], &constants(p as u32));
            c.draw(12 * 6);
        };

        // 1 (graphics): fast clears, stencil write, pipelines 1-32
        let c = s.first;
        c.begin()?;
        c.full_barrier();
        shift(&c, old, READ, READ);
        let depth = Depth { image: &self.depth, clear: Some(1.0) };
        c.begin_render(W, H, &[self.msaa.view], Some([0.0, 0.0, 0.0, 1.0]), Some(depth));
        c.bind(&self.mask);
        c.push(&self.mask, &history());
        c.stencil_ref(1);
        c.constants(&self.mask, &constants(0));
        c.draw(32 * 6);
        (0..32).for_each(|p| draw(&c, p));
        c.end_render();
        c.submit("clears and pipelines 1-32", &self.after(g.compute))?;

        // 2 (graphics): pipelines 33-64, mesh shader, resolve
        let c = s.second;
        c.begin()?;
        c.full_barrier();
        c.begin_render(W, H, &[self.msaa.view], None, Some(Depth { image: &self.depth, clear: None }));
        (32..64).for_each(|p| draw(&c, p));
        c.bind(&self.mesh);
        c.stencil_ref(1);
        c.constants(&self.mesh, &constants(64));
        c.draw_mesh(256); // 256 groups * 32 triangles
        c.end_render();
        shift(&c, &self.msaa, TARGET, L::TRANSFER_SRC_OPTIMAL);
        shift(&c, to, READ, L::TRANSFER_DST_OPTIMAL);
        c.resolve(&self.msaa, to);
        shift(&c, &self.msaa, L::TRANSFER_SRC_OPTIMAL, TARGET);
        shift(&c, to, L::TRANSFER_DST_OPTIMAL, READ);
        c.submit("pipelines 33-64, mesh shader, resolve", &[])?;

        // 3 (compute): blend with the previous image, in place
        let in_place = || Writes::new().tex(T0, old.view).storage(U0, to.view);
        let c = s.blend;
        c.begin()?;
        c.full_barrier();
        shift(&c, to, READ, L::GENERAL);
        c.run(&self.blend, &in_place(), &constants(64), W.div_ceil(8), H.div_ceil(8));
        c.submit("blend pass", &self.after(g.graphics))?;

        // 4 (compute): sharpen, in place
        let c = s.sharpen;
        c.begin()?;
        c.full_barrier();
        c.run(&self.sharpen, &in_place(), &constants(64), W.div_ceil(8), H.div_ceil(8));
        shift(&c, to, L::GENERAL, READ);
        let compute_done = c.submit("sharpen pass", &[])?;

        // 5 (graphics): the same image as a render target
        let c = s.overlay;
        c.begin()?;
        c.full_barrier();
        shift(&c, to, READ, TARGET);
        c.begin_render(W, H, &[to.view], None, None);
        c.bind(&self.overlay);
        c.push(&self.overlay, &history());
        c.constants(&self.overlay, &constants(64));
        c.draw(3);
        c.end_render();
        shift(&c, to, TARGET, READ);
        let gfx_done = c.submit("overlay pass", &self.after(g.compute))?;
        let s = &mut self.slots[i];
        (s.gfx_done, s.compute_done) = (gfx_done, compute_done);
        self.frames += 1;
        Ok(())
    }

    /// Clears the history, renders two fixed frames through the normal path, then stores or compares the result on the compute
    /// queue. Leaves images[1] as the newest image, so the next frame number must be even.
    fn check(&mut self, store: bool) -> Result {
        let g = self.g;
        g.wait(g.graphics, self.wiped, "check")?;
        g.wait(g.compute, self.looked, "check")?;
        let c = self.wipe;
        c.begin()?;
        c.full_barrier();
        for i in &self.images {
            c.image_barrier(i, (L::UNDEFINED, TARGET), usage(L::UNDEFINED), COLOR_RW);
            c.begin_render(W, H, &[i.view], Some([0.0, 0.0, 0.0, 1.0]), None);
            c.end_render();
            shift(&c, i, TARGET, READ);
        }
        self.wiped = c.submit("check (clear)", &self.after(g.compute))?;
        self.render(CHECK_FRAME)?;
        self.render(CHECK_FRAME + 1)?;
        self.back.write(0, &[0u32; 3]);
        let c = self.look;
        c.begin()?;
        c.full_barrier();
        c.fill(&self.count, 0, 16, 0);
        c.barrier(COPY_WRITE, CS_RW);
        let w = Writes::new().tex(T0, self.images[1].view).buf(U0 + 1, &self.want).buf(U0 + 2, &self.count);
        c.run(&self.compare, &w, &[0, 0, 0, 0, W, H, store as u32, 0], W.div_ceil(8), H.div_ceil(8));
        c.barrier(CS_WRITE, COPY_READ);
        c.copy(&self.count, 0, &self.back, 0, 16);
        c.host_barrier();
        self.looked = c.submit("check (compare)", &self.after(g.graphics))?;
        self.pending = true;
        Ok(())
    }
    /// Wrong, compared and lit pixels of the last check.
    fn counts(&mut self) -> Result<[u32; 3]> {
        self.g.wait(self.g.compute, self.looked, "check")?;
        self.pending = false;
        Ok([0, 1, 2].map(|i| self.back.u32(i)))
    }
    fn collect(&mut self) -> Result {
        if self.pending {
            let [wrong, compared, _] = self.counts()?;
            self.h.result(if compared != N { N } else { wrong } as u64, "image of two fixed frames");
        }
        Ok(())
    }
    /// Not part of the workload: shows the newest image in the window.
    fn present(&mut self, image: usize) -> Result {
        let (g, sw, i) = (self.g, self.g.swap(), self.slot);
        let k = g.acquire(self.acquired[i])?;
        let (c, im) = (self.slots[i].show, &self.images[image]);
        c.begin()?;
        c.full_barrier();
        shift(&c, im, READ, L::TRANSFER_SRC_OPTIMAL);
        c.swap_barrier(sw.images[k], (L::UNDEFINED, L::TRANSFER_DST_OPTIMAL), COLOR_DONE, COPY_WRITE);
        c.blit(im, L::TRANSFER_SRC_OPTIMAL, sw.images[k], sw.w, sw.h, true);
        c.swap_barrier(sw.images[k], (L::TRANSFER_DST_OPTIMAL, L::PRESENT_SRC_KHR), COPY_WRITE, NONE);
        shift(&c, im, L::TRANSFER_SRC_OPTIMAL, READ);
        self.slots[i].gfx_done = c.submit_frame("present", &[], self.acquired[i], self.presented[k])?;
        g.present(self.presented[k], k)
    }

    /// False = the image of the same two frames varies, so it cannot be used as a check.
    fn reference(&mut self) -> Result<bool> {
        self.check(true)?;
        let [_, stored, lit] = self.counts()?;
        if stored != N || lit < N / 10 {
            crate::bail!("reference image is not usable: {stored} pixels stored, {lit} lit, of {N}");
        }
        for _ in 0..4 {
            self.check(false)?;
            let [wrong, compared, _] = self.counts()?;
            if compared != N {
                return Err("compare pass did not cover the image".into());
            }
            if wrong != 0 {
                self.h.note(format!(
                    "Image check  : OFF, the same two frames gave {wrong} different pixels before the load started"
                ));
                return Ok(false);
            }
        }
        Ok(true)
    }
    fn load(&mut self, checks: bool) -> Result {
        let h = self.h;
        let (mut next_check, mut next_show) = (h.now() + 0.5, 0.0);
        let mut frame = 0u32;
        while h.alive() {
            if checks && h.now() >= next_check && frame.is_multiple_of(2) {
                next_check = h.now() + 2.0;
                self.collect()?;
                self.check(false)?;
            }
            self.render(frame)?;
            if h.now() >= next_show {
                next_show = h.now() + 1.0 / 60.0;
                self.present(frame as usize & 1)?;
            }
            frame += 1;
            h.frame("");
        }
        self.collect()
    }
}

pub fn run(h: &'static Host) -> Result {
    let mut e = Engine::new(h)?;
    h.set_phase("Reference");
    let checks = e.reference()?;
    h.start_clock();
    h.set_phase("Raster");
    e.frames = 0;
    let start = h.now();
    let result = e.load(checks);
    let (n, seconds) = (e.frames, (h.now() - start).max(0.001));
    h.note(format!(
        "Raster       : {n} frames ({:.1} per second), {} submissions, {} pipeline switches",
        n as f64 / seconds,
        n * 5,
        n * 66
    ));
    result
}
