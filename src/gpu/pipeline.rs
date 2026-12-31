//! Shaders, descriptor layouts and pipelines.
use super::*;
use crate::shaders;

#[derive(Clone, Copy)]
pub struct Pipe {
    pub handle: vk::Pipeline,
    pub layout: vk::PipelineLayout,
    pub point: vk::PipelineBindPoint,
    pub push_stages: SH,
}

/// One binding of a descriptor set layout: slot, type, array size.
#[derive(Clone, Copy)]
pub struct Bind(pub u32, pub D, pub u32);

#[derive(Clone, Copy, Default, PartialEq)]
pub enum Blend {
    #[default]
    Off,
    Alpha,
    Additive,
    ReverseSubtract,
}

/// Input of the `siege` mesh pipelines: 32-byte vertices (position, normal, uv) and specialization constants.
#[derive(Clone, Copy)]
pub struct MeshSpec {
    pub variant: u32,
    pub unique: f32,
}

/// A graphics pipeline. Shader names are `<file>.<entry point>`.
#[derive(Clone)]
pub struct Gfx<'a> {
    pub vertex: &'a str,
    /// Replaces the vertex shader.
    pub mesh: &'a str,
    /// Empty = none.
    pub fragment: &'a str,
    pub colors: &'a [F],
    pub depth: F,
    pub stencil: F,
    pub samples: u32,
    pub cull: vk::CullModeFlags,
    pub depth_test: bool,
    pub depth_write: bool,
    pub depth_compare: vk::CompareOp,
    /// Compare and pass operation; the reference is set while recording.
    pub stencil_test: Option<(vk::CompareOp, vk::StencilOp)>,
    pub blend: Blend,
    /// Constant and slope.
    pub depth_bias: Option<(f32, f32)>,
    pub mesh_spec: Option<MeshSpec>,
}
impl Default for Gfx<'_> {
    fn default() -> Self {
        Gfx {
            vertex: "",
            mesh: "",
            fragment: "",
            colors: &[],
            depth: F::UNDEFINED,
            stencil: F::UNDEFINED,
            samples: 1,
            cull: vk::CullModeFlags::NONE,
            depth_test: false,
            depth_write: false,
            depth_compare: vk::CompareOp::LESS,
            stencil_test: None,
            blend: Blend::Off,
            depth_bias: None,
            mesh_spec: None,
        }
    }
}

/// An empty fragment shader, see `Gpu::empty_fragment`.
#[rustfmt::skip]
const EMPTY_FRAGMENT: [u32; 32] = [
    0x07230203, 0x00010000, 0, 5, 0, 0x00020011, 1, 0x0003000E, 0, 1, 0x0005000F, 4, 4, 0x6E69616D, 0, 0x00030010, 4, 7,
    0x00020013, 2, 0x00030021, 3, 2, 0x00050036, 2, 4, 0, 3, 0x000200F8, 1, 0x000100FD, 0x00010038,
];

impl Gpu {
    /// From SPIR-V bytes.
    pub fn shader_from(&self, code: &[u8]) -> Result<vk::ShaderModule> {
        let words: Vec<u32> = code.chunks_exact(4).map(|w| u32::from_le_bytes(w.try_into().unwrap())).collect();
        self.shader_from_words(&words)
    }
    fn shader_from_words(&self, words: &[u32]) -> Result<vk::ShaderModule> {
        unsafe { self.dev.create_shader_module(&vk::ShaderModuleCreateInfo::default().code(words), None) }
            .at("vkCreateShaderModule")
    }
    pub fn free_shader(&self, m: vk::ShaderModule) {
        if !self.failed() {
            unsafe { self.dev.destroy_shader_module(m, None) };
        }
    }

    /// `push`: filled with `Cmd::push` while recording. Otherwise sets come from `Gpu::set`, which suits large arrays.
    pub fn set_layout(&self, push: bool, binds: &[Bind]) -> Result<vk::DescriptorSetLayout> {
        let b: Vec<_> = binds
            .iter()
            .map(|b| {
                vk::DescriptorSetLayoutBinding::default()
                    .binding(b.0)
                    .descriptor_type(b.1)
                    .descriptor_count(b.2)
                    .stage_flags(SH::ALL)
            })
            .collect();
        let flags = if push {
            vk::DescriptorSetLayoutCreateFlags::PUSH_DESCRIPTOR_KHR
        } else {
            vk::DescriptorSetLayoutCreateFlags::empty()
        };
        let info = vk::DescriptorSetLayoutCreateInfo::default().flags(flags).bindings(&b);
        unsafe { self.dev.create_descriptor_set_layout(&info, None) }.at("vkCreateDescriptorSetLayout")
    }
    pub fn layout(&self, push_bytes: u32, stages: SH, sets: &[vk::DescriptorSetLayout]) -> Result<vk::PipelineLayout> {
        let ranges = [vk::PushConstantRange { stage_flags: stages, offset: 0, size: push_bytes }];
        let mut info = vk::PipelineLayoutCreateInfo::default().set_layouts(sets);
        if push_bytes > 0 {
            info = info.push_constant_ranges(&ranges);
        }
        unsafe { self.dev.create_pipeline_layout(&info, None) }.at("vkCreatePipelineLayout")
    }
    /// A descriptor set with a pool of its own.
    pub fn set(&self, layout: vk::DescriptorSetLayout, binds: &[Bind]) -> Result<vk::DescriptorSet> {
        let sizes: Vec<_> = binds.iter().map(|b| vk::DescriptorPoolSize { ty: b.1, descriptor_count: b.2 }).collect();
        let info = vk::DescriptorPoolCreateInfo::default().max_sets(1).pool_sizes(&sizes);
        let pool = unsafe { self.dev.create_descriptor_pool(&info, None) }.at("vkCreateDescriptorPool")?;
        let layouts = [layout];
        let info = vk::DescriptorSetAllocateInfo::default().descriptor_pool(pool).set_layouts(&layouts);
        Ok(unsafe { self.dev.allocate_descriptor_sets(&info) }.at("vkAllocateDescriptorSets")?[0])
    }

    pub fn compute_pipe(&self, shader: &str, layout: vk::PipelineLayout, push_stages: SH) -> Result<Pipe> {
        let m = self.shader_from(shaders::get(shader)?)?;
        let p = self.compute_pipe_from(m, shaders::entry(shader), layout, push_stages);
        self.free_shader(m);
        p
    }
    pub fn compute_pipe_from(
        &self,
        module: vk::ShaderModule,
        entry: &str,
        layout: vk::PipelineLayout,
        push_stages: SH,
    ) -> Result<Pipe> {
        let name = cstring(entry);
        let stage = vk::PipelineShaderStageCreateInfo::default().stage(SH::COMPUTE).module(module).name(&name);
        let info = vk::ComputePipelineCreateInfo::default().stage(stage).layout(layout).base_pipeline_index(-1);
        let r = unsafe { self.dev.create_compute_pipelines(vk::PipelineCache::null(), &[info], None) };
        let handle = r.map_err(|e| e.1).at(&format!("vkCreateComputePipelines {entry}"))?[0];
        Ok(Pipe { handle, layout, point: vk::PipelineBindPoint::COMPUTE, push_stages })
    }

    /// Validation runs only: the layer that comes with Steam (2026) wrongly reports a missing multisample state for every
    /// pipeline without a fragment shader, so depth-only pipelines get an empty one there.
    fn empty_fragment(&self) -> Result<vk::ShaderModule> {
        let mut m = self.empty_fs.lock().unwrap();
        if *m == vk::ShaderModule::null() {
            *m = self.shader_from_words(&EMPTY_FRAGMENT)?;
        }
        Ok(*m)
    }

    pub fn graphics_pipe(&self, g: &Gfx, layout: vk::PipelineLayout, push_stages: SH) -> Result<Pipe> {
        let is_mesh = !g.mesh.is_empty();
        let first = if is_mesh { g.mesh } else { g.vertex };
        let mut stages = vec![(
            if is_mesh { SH::MESH_EXT } else { SH::VERTEX },
            self.shader_from(shaders::get(first)?)?,
            cstring(shaders::entry(first)),
            true,
        )];
        if !g.fragment.is_empty() {
            let m = self.shader_from(shaders::get(g.fragment)?)?;
            stages.push((SH::FRAGMENT, m, cstring(shaders::entry(g.fragment)), true));
        } else if self.validating() {
            stages.push((SH::FRAGMENT, self.empty_fragment()?, cstring("main"), false));
        }

        // Specialization constants 0-7: the first five vary the material code, the rest pick its textures.
        let spec = g.mesh_spec.unwrap_or(MeshSpec { variant: 0, unique: 0.0 });
        let v = spec.variant;
        let data = [v, v & 3, v >> 2 & 1, v >> 3, spec.unique.to_bits(), v & 7, (v + 3) & 7, (v + 5) & 7];
        let data: Vec<u8> = data.iter().flat_map(|d| d.to_ne_bytes()).collect();
        let entries: Vec<_> = (0..8)
            .map(|i| vk::SpecializationMapEntry { constant_id: i, offset: i * 4, size: 4 })
            .collect();
        let special = vk::SpecializationInfo::default().map_entries(&entries).data(&data);
        let stage_infos: Vec<_> = stages
            .iter()
            .map(|(stage, module, name, _)| {
                let s = vk::PipelineShaderStageCreateInfo::default().stage(*stage).module(*module).name(name);
                if g.mesh_spec.is_some() { s.specialization_info(&special) } else { s }
            })
            .collect();

        let bindings = [vk::VertexInputBindingDescription { binding: 0, stride: 32, input_rate: vk::VertexInputRate::VERTEX }];
        let attribute = |location, format, offset| vk::VertexInputAttributeDescription { location, binding: 0, format, offset };
        let attributes = [
            attribute(0, F::R32G32B32_SFLOAT, 0),
            attribute(1, F::R32G32B32_SFLOAT, 12),
            attribute(2, F::R32G32_SFLOAT, 24),
        ];
        let mut input = vk::PipelineVertexInputStateCreateInfo::default();
        if g.mesh_spec.is_some() {
            input = input.vertex_binding_descriptions(&bindings).vertex_attribute_descriptions(&attributes);
        }
        let assembly =
            vk::PipelineInputAssemblyStateCreateInfo::default().topology(vk::PrimitiveTopology::TRIANGLE_LIST);
        let viewport = vk::PipelineViewportStateCreateInfo::default().viewport_count(1).scissor_count(1);
        let bias = g.depth_bias.unwrap_or_default();
        let raster = vk::PipelineRasterizationStateCreateInfo::default()
            .cull_mode(g.cull)
            .front_face(vk::FrontFace::CLOCKWISE) // as in Direct3D
            .depth_bias_enable(g.depth_bias.is_some())
            .depth_bias_constant_factor(bias.0)
            .depth_bias_slope_factor(bias.1)
            .line_width(1.0);
        let samples = vk::PipelineMultisampleStateCreateInfo::default()
            .rasterization_samples(vk::SampleCountFlags::from_raw(g.samples));
        let (compare, pass) = g.stencil_test.unwrap_or((vk::CompareOp::ALWAYS, vk::StencilOp::KEEP));
        let face = vk::StencilOpState {
            pass_op: pass,
            compare_op: compare,
            compare_mask: 0xFF,
            write_mask: 0xFF,
            ..Default::default()
        };
        let depth = vk::PipelineDepthStencilStateCreateInfo::default()
            .depth_test_enable(g.depth_test)
            .depth_write_enable(g.depth_write)
            .depth_compare_op(g.depth_compare)
            .stencil_test_enable(g.stencil_test.is_some())
            .front(face)
            .back(face)
            .max_depth_bounds(1.0);
        let attachments = vec![blend_state(g.blend); g.colors.len()];
        let blend = vk::PipelineColorBlendStateCreateInfo::default().attachments(&attachments);
        let states = [vk::DynamicState::VIEWPORT, vk::DynamicState::SCISSOR, vk::DynamicState::STENCIL_REFERENCE];
        let n = if g.stencil_test.is_some() { 3 } else { 2 };
        let dynamic = vk::PipelineDynamicStateCreateInfo::default().dynamic_states(&states[..n]);
        let mut rendering = vk::PipelineRenderingCreateInfo::default()
            .color_attachment_formats(g.colors)
            .depth_attachment_format(g.depth)
            .stencil_attachment_format(g.stencil);
        let mut info = vk::GraphicsPipelineCreateInfo::default()
            .stages(&stage_infos)
            .viewport_state(&viewport)
            .rasterization_state(&raster)
            .multisample_state(&samples)
            .depth_stencil_state(&depth)
            .color_blend_state(&blend)
            .dynamic_state(&dynamic)
            .layout(layout)
            .base_pipeline_index(-1)
            .push_next(&mut rendering);
        if !is_mesh {
            info = info.vertex_input_state(&input).input_assembly_state(&assembly);
        }
        let r = unsafe { self.dev.create_graphics_pipelines(vk::PipelineCache::null(), &[info], None) };
        stages.iter().filter(|s| s.3).for_each(|s| self.free_shader(s.1));
        let handle = r.map_err(|e| e.1).at(&format!("vkCreateGraphicsPipelines {first} {}", g.fragment))?[0];
        Ok(Pipe { handle, layout, point: vk::PipelineBindPoint::GRAPHICS, push_stages })
    }
    pub fn free_pipe(&self, p: &Pipe) {
        if !self.failed() {
            unsafe { self.dev.destroy_pipeline(p.handle, None) };
        }
    }
}

fn blend_state(b: Blend) -> vk::PipelineColorBlendAttachmentState {
    use vk::{BlendFactor as Bf, BlendOp};
    let (dst, op, dst_alpha) = match b {
        Blend::Off => (Bf::ZERO, BlendOp::ADD, Bf::ZERO),
        Blend::Alpha => (Bf::ONE_MINUS_SRC_ALPHA, BlendOp::ADD, Bf::ONE_MINUS_SRC_ALPHA),
        Blend::Additive => (Bf::ONE, BlendOp::ADD, Bf::ONE),
        Blend::ReverseSubtract => (Bf::ONE, BlendOp::REVERSE_SUBTRACT, Bf::ONE),
    };
    vk::PipelineColorBlendAttachmentState {
        blend_enable: (b != Blend::Off).into(),
        src_color_blend_factor: Bf::SRC_ALPHA,
        dst_color_blend_factor: dst,
        color_blend_op: op,
        src_alpha_blend_factor: Bf::ONE,
        dst_alpha_blend_factor: dst_alpha,
        alpha_blend_op: BlendOp::ADD,
        color_write_mask: vk::ColorComponentFlags::RGBA,
    }
}
