// entries: cs_6_5 CSHash, cs_6_5 CSFp16, cs_6_5 CSLds, cs_6_5 CSPoison, cs_6_5 CSCompare, cs_6_5 CSFill
struct Push { uint iters, seed, mask, mode; };
[[vk::push_constant]] Push pc;
RWStructuredBuffer<uint> outBuf : register(u0);
RWStructuredBuffer<float4> outVec : register(u1);
RWStructuredBuffer<uint> cnt : register(u2);
StructuredBuffer<uint> src : register(t0);

// Fixed-input work whose results must be bit-identical every time.
[numthreads(64, 1, 1)] void CSHash(uint3 id : SV_DispatchThreadID)
{
    uint h = id.x * 747796405u ^ pc.seed;
    [loop] for (uint i = 0; i < min(pc.iters, 256u); i++) { h ^= src[(id.x * 7u + i * 13u) & pc.mask]; h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u; h = (h >> 22u) ^ h; }
    outBuf[id.x] = h;
}
[numthreads(32, 1, 1)] void CSFp16(uint3 id : SV_DispatchThreadID)
{
    uint idx = id.x & pc.mask;
    float16_t4 a = float16_t4(1.01h, 0.99h, 1.02h, 0.98h) + (float16_t)((pc.seed & 15u) * 0.001f);
    float16_t4 b = float16_t4(0.98h, 1.02h, 0.99h, 1.01h), c = float16_t4(0.1h, 0.2h, 0.3h, 0.4h), d = float16_t4(0.5h, 0.6h, 0.7h, 0.8h);
    float f = (float)(id.x & 255u) * 0.01f;
    [loop] for (uint i = 0; i < pc.iters; i++)
    {
        c = mad(c, a, d * 0.01h); d = mad(d, b, -c * 0.01h);
        float s, cs; sincos(f + (float)i * 0.17f, s, cs);
        c = frac(abs(c)) + float16_t4((float16_t)s, (float16_t)cs, (float16_t)(-s), (float16_t)(-cs)) * 0.1h;
        d = rsqrt(abs(d * d) + (float16_t4)0.25h);
    }
    outVec[idx] = float4((float)c.x, (float)c.y, (float)d.z, (float)d.w);
}
groupshared uint lds[256];
[numthreads(64, 1, 1)] void CSLds(uint3 tid : SV_DispatchThreadID, uint3 gtid : SV_GroupThreadID)
{
    uint lid = gtid.x;
    lds[lid] = tid.x ^ pc.seed; lds[lid + 64] = (tid.x * 1664525u) ^ pc.seed; lds[lid + 128] = 0; lds[lid + 192] = 0;
    GroupMemoryBarrierWithGroupSync();
    [loop] for (uint i = 0; i < pc.iters; i++)
    {
        InterlockedAdd(lds[128u + ((lid * 3u + i) & 127u)], lds[(lid * 7u + i * 5u) & 127u] ^ i);
        GroupMemoryBarrierWithGroupSync();
    }
    outBuf[tid.x & pc.mask] = lds[128u + lid] ^ (lds[192u + lid] * 31u);
}
// iters = first value of the block, seed = first value of the reference block
[numthreads(64, 1, 1)] void CSPoison(uint3 id : SV_DispatchThreadID) { outBuf[pc.iters + id.x] = 0xBAD0BEEFu ^ id.x; }
[numthreads(64, 1, 1)] void CSCompare(uint3 id : SV_DispatchThreadID)
{
    InterlockedAdd(cnt[4], 1u); // how many values were really compared
    if (outBuf[pc.iters + id.x] != outBuf[pc.seed + id.x]) InterlockedAdd(cnt[id.x >> 16], 1u);
}
// Two waves only: keeps the GPU clock up between frames without using much of it.
[numthreads(32, 1, 1)] void CSFill(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ pc.seed; float f = (float)(h & 1023u) * 0.001f + 0.5f;
    [loop] for (uint i = 0; i < pc.iters; i++) { h = h * 1664525u + 1013904223u; f = f * 0.9993f + (float)(h & 255u) * 0.00001f; if ((h & 7u) == 0u) f = rsqrt(abs(f) + 0.25f); }
    if (id.x == 0u) outVec[pc.seed & pc.mask] = float4(f, (float)(h & 255u), 0, 1);
}
