//! Ray tracing scene shared by several tests: 64 moving instances of a cloud of 16384 triangles.
use crate::error::Result;
use crate::gpu::{Accel, BU, Buf, Cmd, Gpu, Mem};
use crate::rng::Random;

const INSTANCES: u32 = 64;
const TRIANGLES: u32 = 16384;

/// A top-level structure with its own instances and scratch memory, so that each frame in flight can rebuild one.
pub struct Top {
    pub accel: Accel,
    instances: Buf,
    scratch: Buf,
}
pub struct Scene {
    blas: Accel,
    vertices: Buf,
    scratch: Buf,
    pub tops: Vec<Top>,
}

/// Writes one instance: 3x4 row-major transform, ID, bottom-level structure.
pub fn write_instance(to: &Buf, index: usize, m: &[f32; 12], id: u32, blas: &Accel) {
    to.write(index * 64, m);
    to.write(index * 64 + 48, &[id | 0xFF00_0000, 0]);
    to.write(index * 64 + 56, &[blas.address]);
}

impl Scene {
    pub fn new(g: &Gpu, tops: usize) -> Result<Scene> {
        let mut rng = Random::new(42);
        let mut v = Vec::with_capacity(TRIANGLES as usize * 9);
        for _ in 0..TRIANGLES {
            let center = [0; 3].map(|_| (rng.float() * 40.0 - 20.0) as f32);
            for _ in 0..3 {
                v.extend(center.map(|c| c + (rng.float() * 2.5 - 1.25) as f32));
            }
        }
        let input = BU::ACCELERATION_STRUCTURE_BUILD_INPUT_READ_ONLY_KHR | BU::SHADER_DEVICE_ADDRESS;
        let scratch = |size| g.buffer(size, BU::STORAGE_BUFFER | BU::SHADER_DEVICE_ADDRESS, Mem::Gpu);
        let vertices = g.buffer(size_of_val(&v[..]) as u64, input, Mem::Upload)?;
        vertices.write(0, &v);
        let (blas, size) = g.create_accel(false, vertices.address, TRIANGLES)?;
        let mut scene = Scene { blas, vertices, scratch: scratch(size)?, tops: Vec::new() };
        for i in 0..tops {
            let instances = g.buffer(INSTANCES as u64 * 64, input, Mem::Upload)?;
            let (accel, size) = g.create_accel(true, instances.address, INSTANCES)?;
            scene.tops.push(Top { accel, instances, scratch: scratch(size)? });
            scene.animate(i, 0.0);
        }
        Ok(scene)
    }
    /// Moves the instances of one top-level structure. The GPU must have finished with them.
    pub fn animate(&self, top: usize, time: f32) {
        for i in 0..INSTANCES as usize {
            let a = time * (0.4 + (i % 7) as f32 * 0.13);
            let (s, c) = a.sin_cos();
            let grid = |n: usize| (n as f32 - 1.5) * 14.0;
            #[rustfmt::skip]
            let m = [
                c, 0.0, s, grid(i % 4) + (a * 0.7).sin() * 3.0,
                0.0, 1.0, 0.0, grid(i / 4 % 4),
                -s, 0.0, c, grid(i / 16),
            ];
            write_instance(&self.tops[top].instances, i, &m, i as u32, &self.blas);
        }
    }
    pub fn build_bottom(&self, c: &Cmd) {
        c.build_accel(false, &self.blas, self.vertices.address, TRIANGLES, &self.scratch);
    }
    pub fn build_top(&self, c: &Cmd, top: usize) {
        let t = &self.tops[top];
        c.build_accel(true, &t.accel, t.instances.address, INSTANCES, &t.scratch);
    }
}
