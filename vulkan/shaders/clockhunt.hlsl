// entries: cs_6_5 CSSalu, cs_6_5 CSDep, cs_6_5 CSMem, cs_6_5 CSInt, cs_6_5 CSFp32, vs_6_5 VSTiny, ps_6_5 PSTiny, vs_6_5 VSSpin, ps_6_5 PSSpin
struct Push { uint iters, seed, mode, pad; };
[[vk::push_constant]] Push pc;
RWStructuredBuffer<uint> outBuf : register(u0); // 256 values, one range per dispatch
StructuredBuffer<uint> chase : register(t0);    // 1M values, read only

// 1 lane, scalar integer loop
[numthreads(1, 1, 1)] void CSSalu(uint3 id : SV_DispatchThreadID)
{
    uint a = pc.seed ^ 0x9E3779B9u;
    uint b = (pc.seed * 2654435761u) ^ 1u;
    [loop] for (uint i = 0; i < pc.iters; i++) { a = (a ^ (a >> 13)) + b; b = (b ^ (b << 7)) + a + i; }
    outBuf[pc.seed & 255u] = a ^ b;
}
// 1 lane, every step depends on the last one
[numthreads(1, 1, 1)] void CSDep(uint3 id : SV_DispatchThreadID)
{
    float x = 1.0f + (float)(pc.seed & 255u) * 0.001f;
    [loop] for (uint i = 0; i < pc.iters; i++) x = rcp(x + 0.5f) + 0.381966f;
    outBuf[pc.seed & 255u] = asuint(x);
}
// 1 lane, waiting for memory most of the time
[numthreads(1, 1, 1)] void CSMem(uint3 id : SV_DispatchThreadID)
{
    uint idx = pc.seed & 1048575u, acc = pc.seed;
    [loop] for (uint i = 0; i < pc.iters; i++) { uint v = chase[idx]; acc ^= v + i; idx = (v + i * 2654435761u + 131071u) & 1048575u; }
    outBuf[pc.seed & 255u] = acc;
}
// 32 lanes, integer only
[numthreads(32, 1, 1)] void CSInt(uint3 id : SV_DispatchThreadID)
{
    uint a = (id.x + 1u) * 747796405u ^ pc.seed;
    uint b = a ^ 0xA5A5A5A5u;
    [loop] for (uint i = 0; i < pc.iters; i++) { a = a * 1664525u + 1013904223u; b = (b ^ a) + i; }
    if (id.x == 0u) outBuf[pc.seed & 255u] = a ^ b;
}
// 32 lanes, 32-bit float multiply-add only
[numthreads(32, 1, 1)] void CSFp32(uint3 id : SV_DispatchThreadID)
{
    float x = (float)(id.x + 1u) * 0.013f + (float)(pc.seed & 255u) * 0.001f;
    float y = 0.99991f;
    [loop] for (uint i = 0; i < pc.iters; i++) { x = mad(x, y, 0.00017f); x = mad(x, 0.99993f, 0.00011f); }
    if (id.x == 0u) outBuf[pc.seed & 255u] = asuint(x);
}

// About 4x4 pixels in the top-left corner of a 1280x720 target
float2 Corner(uint vid) { return (vid == 0u) ? float2(-1.0f, 1.0f) : (vid == 1u) ? float2(-0.993f, 1.0f) : float2(-1.0f, 0.988f); }
float4 VSTiny(uint vid : SV_VertexID) : SV_Position { return float4(Corner(vid), 0.5f, 1.0f); }
float4 PSTiny(float4 pos : SV_Position) : SV_Target
{
    uint a = pc.seed ^ (uint)pos.x ^ ((uint)pos.y << 8);
    float x = (float)(a & 255u) * 0.003f + 0.1f;
    [loop] for (uint i = 0; i < pc.iters; i++) { a = a * 1664525u + 1013904223u; x = mad(x, 0.9999f, (float)(a & 63u) * 0.00001f); }
    return float4(frac(x), (a & 255u) / 255.0f, 0.2f, 1.0f);
}
// The loop runs in the vertex shader instead
struct VOut { float4 pos : SV_Position; float3 col : TEXCOORD0; };
VOut VSSpin(uint vid : SV_VertexID)
{
    uint a = pc.seed ^ (vid * 2654435761u);
    float x = 0.25f + vid * 0.1f;
    [loop] for (uint i = 0; i < pc.iters; i++) { a = a * 1664525u + 1013904223u; x = mad(x, 0.9999f, (float)(a & 31u) * 0.00001f); }
    VOut o; o.pos = float4(Corner(vid), 0.5f, 1.0f); o.col = float3(frac(x), (a & 255u) / 255.0f, 0.5f); return o;
}
float4 PSSpin(VOut i) : SV_Target { return float4(i.col, 1.0f); }
