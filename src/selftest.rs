//! Uses every feature of the Vulkan layer once and checks the result on the CPU. Needs well under a second of GPU time.
use crate::error::{Error, Result};
use crate::gpu::*;
use crate::platform::Window;
use crate::scene::write_instance;
use std::time::Instant;

const N: u32 = 65536;

#[derive(Default)]
struct Checks {
    bad: u32,
}
impl Checks {
    fn say(&mut self, what: &str, ok: bool, detail: impl std::fmt::Display) {
        self.bad += !ok as u32;
        println!("  {what:<30} {}  {detail}", if ok { "OK  " } else { "FAIL" });
    }
}

pub enum Show {
    Nothing,
    Window,
    FullScreen,
}

pub fn run(validate: bool, show: Show) -> i32 {
    let open = |size| Window::open("clockmaxxer self-test", size).map(Some);
    let win = match show {
        Show::Nothing => Ok(None),
        Show::Window => open(Some((640, 360))),
        Show::FullScreen => open(None),
    };
    let (win, g) = match win.and_then(|w| Gpu::new(w.as_ref(), validate).map(|g| (w, g))) {
        Ok(x) => x,
        Err(e) => {
            println!("VULKAN SETUP FAILED: {e}");
            return 1;
        }
    };
    let g: &'static Gpu = Box::leak(Box::new(g));
    println!(
        "{} | {} | ray tracing {}, mesh shaders {}, validation {validate}",
        g.name,
        g.driver,
        g.ray_tracing(),
        g.mesh_shaders()
    );
    let names = [g.graphics, g.compute, g.compute_high, g.transfer].map(|q| g.queue_name(q));
    println!("  queues: {}", names.join(", "));
    let mut checks = Checks::default();
    let sensors = crate::platform::Sensors::open(g.vendor, g.pci.as_deref());
    let reading = sensors.as_ref().and_then(|s| s.read());
    let detail = match (&sensors, reading) {
        (Some(s), Some(r)) => format!("{}: {} MHz, {} mV, {} W, {} C", s.name(), r.clock, r.millivolt, r.watt, r.hot),
        _ => "unavailable (needs the driver of AMD or NVIDIA); tests still run".into(),
    };
    println!("  {:<30} {}  {detail}", "sensors", if reading.is_some() { "OK  " } else { "none" });

    let mut result = body(g, &mut checks);
    if let (Ok(()), Some(w)) = (&result, &win) {
        result = present(g, w, &mut checks);
    }
    result = result.and_then(|_| g.drain());
    if let Err(e) = &result
        && !matches!(e, Error::Stopped)
    {
        checks.say("error", false, e);
    }
    let mut lost = false;
    if let Some(f) = &*g.failure() {
        checks.say("device", false, format!("{:?} at {}", f.result, f.at));
        lost = f.result == vk::Result::ERROR_DEVICE_LOST;
    }
    let (errors, warnings, text) = g.validation_log();
    let detail = if validate { format!("{errors} errors, {warnings} warnings") } else { "off".into() };
    checks.say("validation layer", errors == 0, detail);
    text.iter().for_each(|t| println!("    {}", t.chars().take(600).collect::<String>()));
    match checks.bad {
        0 => println!("SELF-TEST PASSED"),
        n => println!("SELF-TEST FAILED: {n}"),
    }
    if checks.bad == 0 {
        0
    } else if lost {
        2
    } else {
        1
    }
}

fn body(g: &'static Gpu, say: &mut Checks) -> Result {
    let storage = BU::STORAGE_BUFFER | BU::TRANSFER_SRC | BU::TRANSFER_DST;
    let set = g.set_layout(
        true,
        &[
            Bind(U0, D::STORAGE_BUFFER, 1),
            Bind(U0 + 1, D::STORAGE_BUFFER, 1),
            Bind(T0 + 1, D::SAMPLED_IMAGE, 1),
            Bind(S0, D::SAMPLER, 1),
        ],
    )?;
    let lay = g.layout(16, SH::ALL, &[set])?;
    let pipe = |name: &str| g.compute_pipe(name, lay, SH::ALL);
    let dev = g.buffer(N as u64 * 4, storage, Mem::Gpu)?;
    let back = g.buffer(N as u64 * 4, BU::TRANSFER_DST, Mem::Readback)?;
    let (c, t, gc) = (g.cmd(g.compute)?, g.cmd(g.transfer)?, g.cmd(g.graphics)?);

    // compute on one queue, copy on another, joined by a semaphore
    c.begin()?;
    c.run(&pipe("selftest.CSPattern")?, &Writes::new().buf(U0, &dev), &[77, 0, 0, 0], N / 64, 1);
    let v = c.submit("pattern", &[])?;
    t.begin()?;
    t.copy(&dev, 0, &back, 0, N as u64 * 4);
    t.host_barrier();
    let v = t.submit_and_wait("copy", &[(g.compute, v)])?;
    let bad = (0..N).filter(|i| back.u32(*i as usize) != i.wrapping_mul(2654435761) ^ 77).count();
    say.say("compute + copy queue", bad == 0, format!("{bad} wrong of {N}"));

    c.begin()?;
    c.full_barrier();
    c.fill(&dev, 0, 64, 0);
    c.barrier(COPY_WRITE, CS_RW);
    c.run(&pipe("selftest.CSAtomic64")?, &Writes::new().buf(U0 + 1, &dev), &[], 16, 1);
    c.barrier(CS_WRITE, COPY_READ);
    c.copy(&dev, 0, &back, 0, 64);
    c.host_barrier();
    c.submit_and_wait("atomic64", &[(g.transfer, v)])?;
    let bad = (0..8).filter(|i| back.u32(i * 2) != 5 || back.u32(i * 2 + 1) != 1016 + *i as u32).count();
    say.say("64-bit atomics", bad == 0, format!("{bad} wrong of 8"));

    // Left half drawn with a vertex shader (green), right half with a mesh shader (red), then counted by a compute shader.
    let (color, ds) = (F::R8G8B8A8_UNORM, F::D32_SFLOAT_S8_UINT);
    let im = g.image(64, 64, 1, color, IU::COLOR_ATTACHMENT | IU::SAMPLED, 1)?;
    let depth = g.image(64, 64, 1, ds, IU::DEPTH_STENCIL_ATTACHMENT, 1)?;
    let base = Gfx {
        fragment: "selftest.PSMain",
        colors: &[color],
        depth: ds,
        stencil: ds,
        depth_test: true,
        depth_write: true,
        ..Default::default()
    };
    let stencil = Some((vk::CompareOp::ALWAYS, vk::StencilOp::REPLACE));
    let vertex = Gfx { vertex: "selftest.VSMain", stencil_test: stencil, ..base.clone() };
    let gp = g.graphics_pipe(&vertex, lay, SH::ALL)?;
    let mp = match g.mesh_shaders() {
        true => Some(g.graphics_pipe(&Gfx { mesh: "selftest.MSMain", ..base }, lay, SH::ALL)?),
        false => None,
    };
    gc.begin()?;
    gc.image_barrier(&im, (L::UNDEFINED, L::COLOR_ATTACHMENT_OPTIMAL), NONE, COLOR_WRITE);
    gc.image_barrier(&depth, (L::UNDEFINED, L::DEPTH_STENCIL_ATTACHMENT_OPTIMAL), NONE, DEPTH_RW);
    gc.begin_render(64, 64, &[im.view], Some([0.0, 0.0, 0.0, 1.0]), Some(Depth { image: &depth, clear: Some(1.0) }));
    gc.bind(&gp);
    gc.constants(&gp, &[0, 0, 0, 0]);
    gc.stencil_ref(1);
    gc.draw(3);
    if let Some(mp) = &mp {
        gc.bind(mp);
        gc.constants(mp, &[1, 0, 0, 0]);
        gc.draw_mesh(1);
    }
    gc.end_render();
    let to_read = (L::COLOR_ATTACHMENT_OPTIMAL, L::SHADER_READ_ONLY_OPTIMAL);
    gc.image_barrier(&im, to_read, COLOR_WRITE, (S::ALL_COMMANDS, A::SHADER_READ));
    let v = gc.submit("draw", &[])?;
    c.begin()?;
    c.full_barrier();
    c.fill(&dev, 0, 8, 0);
    c.barrier(COPY_WRITE, CS_RW);
    let w = Writes::new().buf(U0, &dev).tex(T0 + 1, im.view).smp(S0, g.sampler(false, false, 0.0)?);
    c.run(&pipe("selftest.CSCountPixels")?, &w, &[0, 0, 64, 64], 8, 8);
    c.barrier(CS_WRITE, COPY_READ);
    c.copy(&dev, 0, &back, 0, 8);
    c.host_barrier();
    c.submit_and_wait("count", &[(g.graphics, v)])?;
    let (green, red) = (back.u32(0), back.u32(1));
    let about = (901..1150).contains(&green);
    say.say("graphics + depth/stencil", about, format!("{green} green pixels, about 1024 expected"));
    if mp.is_some() {
        say.say("mesh shader", red == 2048, format!("{red} red pixels, 2048 expected"));
    }

    if g.ray_tracing() {
        let input = BU::ACCELERATION_STRUCTURE_BUILD_INPUT_READ_ONLY_KHR | BU::SHADER_DEVICE_ADDRESS;
        let vb = g.buffer(256, input, Mem::Upload)?;
        let ib = g.buffer(256, input, Mem::Upload)?;
        vb.write(0, &[-10f32, -10.0, 2.0, 10.0, -10.0, 2.0, 0.0, 10.0, 2.0]);
        let (blas, s1) = g.create_accel(false, vb.address, 1)?;
        let identity = [1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        write_instance(&ib, 0, &identity, 0, &blas);
        let (tlas, s2) = g.create_accel(true, ib.address, 1)?;
        let scratch = g.buffer(s1.max(s2), BU::STORAGE_BUFFER | BU::SHADER_DEVICE_ADDRESS, Mem::Gpu)?;
        let set = g.set_layout(true, &[Bind(U0, D::STORAGE_BUFFER, 1), Bind(T0, D::ACCELERATION_STRUCTURE_KHR, 1)])?;
        let trace = g.compute_pipe("selftest.CSTrace", g.layout(16, SH::ALL, &[set])?, SH::ALL)?;
        c.begin()?;
        c.full_barrier();
        c.build_accel(false, &blas, vb.address, 1, &scratch);
        c.barrier(AS_WRITE, AS_RW);
        c.build_accel(true, &tlas, ib.address, 1, &scratch);
        c.barrier(AS_WRITE, (S::COMPUTE_SHADER, A::ACCELERATION_STRUCTURE_READ_KHR));
        c.fill(&dev, 0, 8, 0);
        c.barrier(COPY_WRITE, CS_RW);
        c.run(&trace, &Writes::new().buf(U0, &dev).accel(T0, &tlas), &[0, 0, 0, 0], 64, 1);
        c.barrier(CS_WRITE, COPY_READ);
        c.copy(&dev, 0, &back, 0, 8);
        c.host_barrier();
        c.submit_and_wait("trace", &[])?;
        let hits = back.u32(0);
        say.say("ray tracing", hits == 4096, format!("{hits} hits, 4096 expected"));
    }
    let (used, budget) = g.budget();
    say.say("memory budget", budget > 0, format!("{} of {} MB", used / MB, budget / MB));
    Ok(())
}

fn present(g: &'static Gpu, win: &Window, say: &mut Checks) -> Result {
    const R: usize = 3;
    let (sw, cmd) = (g.swap(), g.cmds::<R>(g.graphics)?);
    let (acquired, done) = (g.semaphores(R)?, g.semaphores(sw.images.len())?);
    let mut value = [0; R];
    let start = Instant::now();
    const FRAMES: usize = 120;
    for n in 0..FRAMES {
        let (s, c) = (n % R, cmd[n % R]);
        win.pump();
        g.wait(g.graphics, value[s], "frame")?;
        let k = g.acquire(acquired[s])?;
        c.begin()?;
        c.swap_barrier(sw.images[k], (L::UNDEFINED, L::COLOR_ATTACHMENT_OPTIMAL), COLOR_DONE, COLOR_WRITE);
        c.begin_render(sw.w, sw.h, &[sw.views[k]], Some([0.1, n as f32 / FRAMES as f32, 0.4, 1.0]), None);
        c.end_render();
        c.swap_barrier(sw.images[k], (L::COLOR_ATTACHMENT_OPTIMAL, L::PRESENT_SRC_KHR), COLOR_WRITE, NONE);
        value[s] = c.submit_frame("frame", &[], acquired[s], done[k])?;
        g.present(done[k], k)?;
    }
    let fps = FRAMES as f64 / start.elapsed().as_secs_f64();
    say.say("on-screen presentation", true, format!("{} {}x{}, {}, {fps:.0} fps", win.system(), sw.w, sw.h, sw.mode));
    Ok(())
}
