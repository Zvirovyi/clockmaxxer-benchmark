// entries: cs_6_5 CSBoost, cs_6_5 CSFp16, cs_6_5 CSLds, cs_6_5 CSHash, cs_6_5 CSPoison, cs_6_5 CSCompare, vs_6_5 VSMain, ps_6_5 PSMain
struct Push { uint iters, seed, mask, pad; };
[[vk::push_constant]] Push pc;
RWStructuredBuffer<uint> outBuf : register(u0);
RWStructuredBuffer<uint> count : register(u1); // 0-2: wrong values per section, 3-5: compared values per section
StructuredBuffer<uint> want : register(t0);
groupshared uint lds[256];

// One or two waves only: lowest power, highest clock.
[numthreads(32, 1, 1)] void CSBoost(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ pc.seed;
    float f = (float)(h & 1023u) * 0.001f + 0.75f;
    [loop] for (uint i = 0; i < pc.iters; i++)
    {
        h = h * 1664525u + 1013904223u;
        f = f * 0.9997f + (float)(h & 255u) * 0.00001f;
        if ((i & 7u) == 0u) f = rsqrt(abs(f) + 0.25f);
    }
    if (id.x == 0u) outBuf[pc.seed & pc.mask] = asuint(f) ^ h;
}

// Whole GPU: half-precision math plus sin/cos
[numthreads(32, 1, 1)] void CSFp16(uint3 id : SV_DispatchThreadID)
{
    uint idx = id.x & pc.mask;
    float16_t4 a = float16_t4(1.011h, 0.989h, 1.019h, 0.981h) + (float16_t)((pc.seed & 15u) * 0.001f);
    float16_t4 b = float16_t4(0.983h, 1.017h, 0.991h, 1.009h);
    float16_t4 c = float16_t4(0.13h, 0.27h, 0.41h, 0.59h), d = float16_t4(0.61h, 0.73h, 0.83h, 0.97h);
    float f = (float)(id.x & 511u) * 0.013f;
    [loop] for (uint i = 0; i < pc.iters; i++)
    {
        c = mad(c, a, d * 0.015h); d = mad(d, b, -c * 0.015h);
        c = mad(c, b, a * 0.011h); d = mad(d, a, -b * 0.011h);
        float s, cs; sincos(f + (float)i * 0.19f, s, cs);
        c = frac(abs(c)) + float16_t4((float16_t)s, (float16_t)cs, (float16_t)(-s), (float16_t)(-cs)) * 0.12h;
        d = rsqrt(abs(d * d) + (float16_t4)0.25h);
    }
    outBuf[idx] = (asuint((float)c.x) ^ asuint((float)c.y)) + (asuint((float)d.z) ^ asuint((float)d.w));
}

// Whole GPU: group-shared atomics with a barrier per step
[numthreads(64, 1, 1)] void CSLds(uint3 tid : SV_DispatchThreadID, uint3 gtid : SV_GroupThreadID)
{
    uint lid = gtid.x;
    lds[lid] = tid.x ^ pc.seed; lds[lid + 64] = (tid.x * 1664525u) ^ pc.seed;
    lds[lid + 128] = 0; lds[lid + 192] = 0;
    GroupMemoryBarrierWithGroupSync();
    [loop] for (uint i = 0; i < pc.iters; i++)
    {
        InterlockedAdd(lds[128u + ((lid * 3u + i) & 127u)], lds[(lid * 7u + i * 5u) & 127u] ^ i);
        GroupMemoryBarrierWithGroupSync();
    }
    outBuf[tid.x & pc.mask] = lds[128u + lid] ^ (lds[192u + lid] * 31u);
}

[numthreads(64, 1, 1)] void CSHash(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ pc.seed;
    uint h2 = (id.x * 2654435761u) ^ (pc.seed * 374761393u);
    [loop] for (uint i = 0; i < pc.iters; i++)
    {
        h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u;
        h = (h >> 22u) ^ h;
        h2 = ((h2 << 13u) ^ h2); h2 = ((h2 >> 17u) ^ h2); h2 = ((h2 << 5u) ^ h2) ^ h;
    }
    outBuf[id.x & pc.mask] = h ^ h2;
}

[numthreads(64, 1, 1)] void CSPoison(uint3 id : SV_DispatchThreadID) { outBuf[id.x] = 0xBAD0BEEFu ^ id.x; }

[numthreads(64, 1, 1)] void CSCompare(uint3 id : SV_DispatchThreadID)
{
    InterlockedAdd(count[3u + (id.x >> 16)], 1u);
    if (outBuf[id.x] != want[id.x]) InterlockedAdd(count[id.x >> 16], 1u);
}

// Overlapping full-screen quads on a 4K 4x MSAA target
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
VSOut VSMain(uint vid : SV_VertexID)
{
    uint c = vid % 6u;
    float2 p = (c == 0u) ? float2(-1, -1) : (c == 1u || c == 3u) ? float2(1, -1) : (c == 2u || c == 5u) ? float2(-1, 1) : float2(1, 1);
    VSOut o; o.pos = float4(p, 0.5f, 1.0f); o.uv = p * 0.5f + 0.5f; return o;
}
float4 PSMain(VSOut i) : SV_Target
{
    float2 p = i.uv * 11.0f + float2((pc.seed & 255u) * 0.01f, ((pc.seed >> 8u) & 255u) * 0.01f);
    float3 acc = float3(0.1f, 0.2f, 0.3f);
    [loop] for (uint k = 0; k < pc.iters; k++)
    {
        float s, c; sincos(p.x + (float)k * 0.37f, s, c);
        acc = frac(abs(acc * 1.13f + float3(s * c, s * s, c * c) * 0.25f));
    }
    return float4(acc, 0.12f);
}
