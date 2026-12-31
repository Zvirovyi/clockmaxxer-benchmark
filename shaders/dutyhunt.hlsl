// entries: cs_6_5 CSMixed, cs_6_5 CSSalu
struct Push { uint iters, seed, mask, mode; };
[[vk::push_constant]] Push pc;
RWStructuredBuffer<float4> outF : register(u0);
RWStructuredBuffer<uint> outU : register(u1);

[numthreads(32, 1, 1)] void CSMixed(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ pc.seed; float f = (float)(h & 1023u) * 0.001f + 0.5f;
    [loop] for (uint i = 0; i < pc.iters; i++) { h = (h * 1664525u + 1013904223u); f = f * 0.9993f + (float)(h & 255u) * 0.00001f; if ((h & 7u) == 0u) f = rsqrt(abs(f) + 0.25f); }
    if (id.x == 0u) outF[pc.seed & pc.mask] = float4(f, (float)(h & 255u), 0, 1);
}
[numthreads(1, 1, 1)] void CSSalu()
{
    uint h = pc.seed; [loop] for (uint i = 0; i < pc.iters; i++) { h = h * 1664525u + 1013904223u; h ^= h >> 7; } outU[pc.seed & pc.mask] = h;
}
