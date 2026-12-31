// entries: cs_6_5 CSRays, cs_6_5 CSFp16, cs_6_5 CSLds, cs_6_5 CSScalar, cs_6_5 CSHash, cs_6_5 CSPoison, cs_6_5 CSCompare, cs_6_5 CSFill, cs_6_5 CSCopyCheck, vs_6_5 VSMain, ps_6_5 PSMain
// Same shaders as src\Dx12Omega2.cs, modes quick and game.
struct Push { uint iters, seed, mask, mode; };
[[vk::push_constant]] Push pc;
RaytracingAccelerationStructure tlas : register(t0);
StructuredBuffer<uint> copied : register(t1);
RWStructuredBuffer<uint> outU : register(u0);   // each entry uses only one of these two
RWStructuredBuffer<float4> outF : register(u0);

// Groupshared atomics made deterministic: sources (0-127) are read-only while targets (128-255) accumulate.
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
    outU[tid.x & pc.mask] = lds[128u + lid] ^ (lds[192u + lid] * 31u);
}

// iters = block offset, seed = reference offset, mask = counter offset. Counters 0-2: wrong values per section, 4: values compared.
[numthreads(64, 1, 1)] void CSCompare(uint3 id : SV_DispatchThreadID)
{
    InterlockedAdd(outU[pc.mask + 4u], 1u);
    if (outU[pc.iters + id.x] != outU[pc.seed + id.x]) InterlockedAdd(outU[pc.mask + (id.x >> 16)], 1u);
}
[numthreads(64, 1, 1)] void CSPoison(uint3 id : SV_DispatchThreadID) { outU[pc.iters + id.x] = 0xBAD0BEEFu ^ id.x; }

uint Pattern(uint i) { uint h = i * 747796405u + 2891336453u; h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u; return (h >> 22u) ^ h; }
[numthreads(64, 1, 1)] void CSFill(uint3 id : SV_DispatchThreadID) { [loop] for (uint k = 0; k < 32u; k++) { uint i = id.x * 32u + k; outU[i] = Pattern(i); } }
// Counter mask: wrong values, mask + 2: values compared
[numthreads(64, 1, 1)] void CSCopyCheck(uint3 id : SV_DispatchThreadID)
{
    uint bad = 0;
    [loop] for (uint k = 0; k < 32u; k++) { uint i = id.x * 32u + k; if (copied[i] != Pattern(i)) bad++; }
    if (bad != 0) InterlockedAdd(outU[pc.mask], bad);
    InterlockedAdd(outU[pc.mask + 2u], 32u);
}

// Bouncing rays through about 1M triangles
[numthreads(32, 1, 1)] void CSRays(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ pc.seed;
    float3 orig = float3(((float)(h & 1023u)/511.5f - 1.0f)*30.0f, ((float)((h>>10)&1023u)/511.5f - 1.0f)*30.0f, -35.0f);
    float3 dir  = normalize(float3(((float)((h>>20)&255u)/127.5f - 1.0f), ((float)((h>>8)&255u)/127.5f - 1.0f), 1.0f));
    float16_t4 acc = float16_t4(0,0,0,0);
    [loop] for (uint b = 0; b < pc.iters; b++)
    {
        RayQuery<RAY_FLAG_NONE> q; RayDesc ray; ray.Origin = orig; ray.Direction = dir; ray.TMin = 0.001f; ray.TMax = 150.0f;
        q.TraceRayInline(tlas, 0, 0xFF, ray); while (q.Proceed()) { }
        if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
        {
            float t = q.CommittedRayT(); float2 bary = q.CommittedTriangleBarycentrics();
            acc += float16_t4((float16_t)bary.x, (float16_t)bary.y, (float16_t)(t*0.01f), 1.0h);
            orig = orig + dir * t; h = h * 1664525u + 1013904223u;
            dir = normalize(float3(((float)(h&255u)/127.5f-1.0f), ((float)((h>>8)&255u)/127.5f-1.0f), ((float)((h>>16)&255u)/127.5f-1.0f)+0.01f));
        }
        else { h = h * 1664525u + 1013904223u; dir = normalize(-dir + float3(0.1f, ((float)(h&255u)/255.0f)-0.5f, 0.2f)); }
    }
    outF[id.x & pc.mask] = float4((float)acc.x, (float)acc.y, (float)acc.z, (float)acc.w);
}

// Half-precision math plus sin/cos. The burst thread of the game test replaces the constant 0.17f to get unique shaders.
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
    outF[idx] = float4((float)c.x, (float)c.y, (float)d.z, (float)d.w);
}

// Two waves only: lets the clock rise between heavy frames
[numthreads(32, 1, 1)] void CSScalar(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ pc.seed; float f = (float)(h & 1023u) * 0.001f + 0.5f;
    [loop] for (uint i = 0; i < pc.iters; i++) { h = (h * 1664525u + 1013904223u); f = f * 0.9993f + (float)(h & 255u) * 0.00001f; if ((h & 7u) == 0u) f = rsqrt(abs(f) + 0.25f); }
    if (id.x == 0u) outF[pc.seed & pc.mask] = float4(f, (float)(h & 255u), 0, 1);
}

// Integer hash, recomputed on the CPU. mode 0 = store, 1 = XOR onto the earlier frames.
[numthreads(64, 1, 1)] void CSHash(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ pc.seed, h2 = (id.x * 2654435761u) ^ (pc.seed * 374761393u);
    [loop] for (uint i = 0; i < pc.iters; i++) { h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u; h = (h >> 22u) ^ h; h2 = ((h2 << 13u) ^ h2); h2 = ((h2 >> 17u) ^ h2); h2 = ((h2 << 5u) ^ h2) ^ h; }
    uint res = h ^ h2;
    if (pc.mode == 0u) outU[id.x] = res; else outU[id.x] ^= res;
}

// Large additive quads with a ray query in every pixel
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; float phase : TEXCOORD1; };
VSOut VSMain(uint vid : SV_VertexID)
{
    uint qid = vid / 6u, cid = vid % 6u, h = qid * 1664525u + pc.seed * 1013904223u;
    float cx = ((float)(h & 1023u)/511.5f) - 1.0f, cy = ((float)((h>>10)&1023u)/511.5f) - 1.0f;
    float sz = 0.25f + ((float)((h>>20)&255u)/255.0f) * 0.55f;
    float2 corner = (cid==0u) ? float2(-1,-1) : (cid==1u||cid==3u) ? float2(1,-1) : (cid==2u||cid==5u) ? float2(-1,1) : float2(1,1);
    VSOut o; o.pos = float4(cx + corner.x * sz, cy + corner.y * sz, 0.0f, 1.0f); o.uv = corner * 0.5f + 0.5f; o.phase = (float)((h>>8)&255u)*0.0245f; return o;
}
float4 PSMain(VSOut i) : SV_Target
{
    float2 d = i.uv - 0.5f; float r = sqrt(dot(d, d) + 0.0001f);
    RayQuery<RAY_FLAG_NONE> q; RayDesc ray;
    ray.Origin = float3(d.x * 20.0f, d.y * 20.0f, -30.0f);
    ray.Direction = normalize(float3(d.x, d.y, 1.0f));
    ray.TMin = 0.001f; ray.TMax = 100.0f;
    q.TraceRayInline(tlas, 0, 0xFF, ray); while (q.Proceed()) { }
    float hitT = (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT) ? q.CommittedRayT() * 0.01f : 0.0f;
    float acc = hitT;
    [loop] for (uint k = 0; k < pc.iters; k++) { float s, c; sincos(r * 14.0f + i.phase + (float)k * 0.6f, s, c); acc += exp2(-r * 2.5f) * (s * s + c * 0.5f); }
    float a = saturate(1.0f - r * 2.0f);
    return float4(acc * 0.08f, a * 0.2f, hitT * 0.2f, a * 0.12f);
}
