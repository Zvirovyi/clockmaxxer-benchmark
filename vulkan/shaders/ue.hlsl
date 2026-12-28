// entries: cs_6_5 CSReset, cs_6_5 CSCull, cs_6_6 CSVisClear, cs_6_6 CSSwRaster, cs_6_5 CSGi, cs_6_6 CSLight, cs_6_5 CSBloom, cs_6_5 CSTaa, cs_6_5 CSRt, cs_6_5 CSFp16, cs_6_5 CSLds, cs_6_5 CSScalar, cs_6_5 CSPoison, cs_6_5 CSCompare, cs_6_5 CSFill, cs_6_5 CSCopyCheck, vs_6_5 VSShadow, vs_6_5 VSGeo, ps_6_5 PSGeo, vs_6_5 VSBoom, ps_6_5 PSBoom, vs_6_5 VSTone, ps_6_5 PSTone
struct Push { uint frame, clusters, W, H, iters, dw, dh, seed, mask, base, pad0, pad1; };
[[vk::push_constant]] Push pc;

RaytracingAccelerationStructure tlas : register(t0);
StructuredBuffer<float4> giIn : register(t1);
StructuredBuffer<uint64_t> visIn : register(t2);
StructuredBuffer<uint> bufIn : register(t3);
Texture2D<float4> gbNormal : register(t4);
Texture2D<float4> gbAlbedo : register(t5);
Texture2D<float4> gbEmissive : register(t6);
Texture2D<float4> gbVelocity : register(t7);
Texture2D<float4> sceneDepth : register(t8);
Texture2D<float4> shadowMap : register(t9);
Texture2D<float4> srcTex : register(t10);   // scene colour, bloom source or finished frame
Texture2D<float4> histTex : register(t11);
Texture2D<float4> bloomA : register(t12);
Texture2D<float4> bloomB : register(t13);
RWStructuredBuffer<uint> bufOut : register(u0);
RWStructuredBuffer<uint64_t> visOut : register(u1);
RWStructuredBuffer<float4> vecOut : register(u2);
RWTexture2D<float4> imgOut : register(u3);
RWStructuredBuffer<uint> counters : register(u4); // 0-2 wrong RT/FP16/LDS, 3 wrong copy, 4-7 how many values were compared
SamplerState aniso : register(s0);
SamplerState linearClamp : register(s1);
SamplerState shadowClamp : register(s2);
Texture2D<float4> stream[16] : register(t0, space1); // the 16 streamed 4K textures this frame uses

uint Hash(uint x) { x = x * 747796405u + 2891336453u; x = ((x >> ((x >> 28u) + 4u)) ^ x) * 277803737u; return (x >> 22u) ^ x; }

// ---- GPU culling, writes VkDrawIndirectCommand; the cluster id travels in firstInstance ----
[numthreads(1, 1, 1)] void CSReset() { bufOut[0] = 0; }
[numthreads(64, 1, 1)] void CSCull(uint3 id : SV_DispatchThreadID)
{
    uint h = Hash(id.x + (pc.frame / 7u) * 131u);
    if ((h & 7u) == 0u) return;               // about 1 in 8 clusters culled, changing over time
    uint slot; InterlockedAdd(bufOut[0], 1u, slot);
    uint b = 64u + slot * 4u;
    bufOut[b] = 384u; bufOut[b + 1] = 1u; bufOut[b + 2] = 0u; bufOut[b + 3] = id.x;
}

// ---- 64-bit atomic software raster ----
[numthreads(64, 1, 1)] void CSVisClear(uint3 id : SV_DispatchThreadID) { [unroll] for (uint k = 0; k < 4u; k++) visOut[id.x * 4u + k] = 0; }
[numthreads(64, 1, 1)] void CSSwRaster(uint3 id : SV_DispatchThreadID)
{
    uint h = Hash(id.x ^ (pc.frame * 7919u)), h2 = Hash(h);
    int2 o = int2(h % (pc.W - 16u), h2 % (pc.H - 16u));
    float2 a = float2(h2 >> 28u, (h2 >> 24u) & 15u), b = float2((h2 >> 20u) & 15u, (h2 >> 16u) & 15u), c = float2((h >> 28u), (h >> 24u) & 15u);
    float area = (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);
    if (abs(area) < 1.0f) return;
    [loop] for (int y = 0; y < 16; y++)
    [loop] for (int x = 0; x < 16; x++)
    {
        float2 p = float2(x, y) + 0.5f;
        float u = ((b.x - p.x) * (c.y - p.y) - (b.y - p.y) * (c.x - p.x)) / area, v = ((c.x - p.x) * (a.y - p.y) - (c.y - p.y) * (a.x - p.x)) / area;
        if (u < 0 || v < 0 || u + v > 1) continue;
        uint z = (uint)((0.1f + 0.8f * u + 0.05f * v) * 4000000000.0f);
        InterlockedMax(visOut[(uint)(o.y + y) * pc.W + (uint)(o.x + x)], ((uint64_t)z << 32) | (uint64_t)id.x);
    }
}

// ---- geometry ----
struct GeoOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; float3 n : TEXCOORD1; nointerpolation uint mat : TEXCOORD2; };
GeoOut Vert(uint vid, uint cl, float shadow)
{
    uint q = vid / 6u, c = vid % 6u;
    float2 corner = (c == 0u) ? float2(0, 0) : (c == 1u || c == 3u) ? float2(1, 0) : (c == 2u || c == 5u) ? float2(0, 1) : float2(1, 1);
    float2 g = (float2(q % 8u, q / 8u) + corner) / 8.0f;
    uint h = Hash(cl), h2 = Hash(h);
    float2 ctr = float2((h & 4095u) / 2047.5f - 1.0f, ((h >> 12u) & 4095u) / 2047.5f - 1.0f);
    float z = 0.05f + 0.9f * ((h2 & 65535u) / 65535.0f), size = lerp(0.16f, 0.03f, z), t = pc.frame * 0.016f;
    ctr.x += sin(t * 0.5f) * 0.3f * (1.0f - z) * (1.0f - shadow);
    float wave = sin(g.x * 9.0f + t + (h & 63u)) * cos(g.y * 7.0f - t);
    GeoOut o;
    o.pos = float4(ctr + (g - 0.5f) * size * float2(0.75f, 1.2f) + wave * size * 0.05f, saturate(z + wave * 0.004f), 1.0f);
    o.uv = g * 2.0f + float2(h2 >> 24u, (h2 >> 16u) & 255u) / 64.0f; o.n = normalize(float3(cos(g.x * 9.0f), -sin(g.y * 7.0f), 2.0f)); o.mat = h2;
    return o;
}
GeoOut VSGeo(uint vid : SV_VertexID, [[vk::builtin("BaseInstance")]] uint cluster : CLUSTER) { return Vert(vid, cluster, 0.0f); }
float4 VSShadow(uint vid : SV_VertexID, [[vk::builtin("BaseInstance")]] uint cluster : CLUSTER) : SV_Position { return Vert(vid, cluster, 1.0f).pos; }
struct GeoTargets { float4 a : SV_Target0; float4 b : SV_Target1; float4 c : SV_Target2; float2 v : SV_Target3; };
GeoTargets PSGeo(GeoOut i)
{
    uint m = i.mat & 15u, m2 = (i.mat >> 4u) & 15u;
    float4 al = stream[NonUniformResourceIndex(m)].Sample(aniso, i.uv);
    if ((i.mat & 256u) != 0u && al.r < 0.35f) discard;       // foliage-style alpha test
    float4 nm = stream[NonUniformResourceIndex(m2)].Sample(aniso, i.uv * 1.7f), rg = stream[NonUniformResourceIndex(m)].Sample(aniso, i.uv * 4.0f + nm.xy * 0.02f);
    GeoTargets o; float3 n = normalize(i.n + (nm.xyz - 0.5f));
    o.a = float4(n * 0.5f + 0.5f, 1); o.b = float4(al.rgb, rg.g); o.c = float4(rg.rgb * 2.0f, al.a); o.v = float2(ddx(i.uv.x), ddy(i.uv.y));
    return o;
}

// ---- ray-traced global illumination ----
[numthreads(8, 8, 1)] void CSGi(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 960u || id.y >= 540u) return;
    uint h = Hash(id.x + id.y * 960u + pc.frame * 7919u);
    float3 o = float3((id.x / 960.0f - 0.5f) * 60.0f, (id.y / 540.0f - 0.5f) * 50.0f, -35.0f), d = normalize(float3((h & 255u) / 512.0f - 0.25f, ((h >> 8u) & 255u) / 512.0f - 0.25f, 1.0f));
    float3 acc = 0; float w = 1.0f;
    [loop] for (uint b = 0; b < pc.iters; b++)
    {
        RayQuery<RAY_FLAG_NONE> q; RayDesc r; r.Origin = o; r.Direction = d; r.TMin = 0.01f; r.TMax = 200.0f;
        q.TraceRayInline(tlas, 0, 0xFF, r); while (q.Proceed()) { }
        if (q.CommittedStatus() != COMMITTED_TRIANGLE_HIT) { acc += w * float3(0.3f, 0.5f, 0.9f); break; }
        o += d * (q.CommittedRayT() - 0.01f); h = Hash(h + b); w *= 0.6f;
        acc += w * float3(q.CommittedTriangleBarycentrics(), 0.3f);
        d = normalize(float3((h & 255u) / 127.5f - 1.0f, ((h >> 8u) & 255u) / 127.5f - 1.0f, ((h >> 16u) & 255u) / 127.5f - 1.01f));
    }
    vecOut[id.y * 960u + id.x] = float4(acc, 1);
}

// ---- lighting, bloom, temporal anti-aliasing ----
[numthreads(8, 8, 1)] void CSLight(uint3 id : SV_DispatchThreadID)
{
    float2 uv = (id.xy + 0.5f) / float2(pc.W, pc.H);
    float3 n = gbNormal[id.xy].xyz * 2.0f - 1.0f, al = gbAlbedo[id.xy].rgb, em = gbEmissive[id.xy].rgb; float z = sceneDepth[id.xy].r;
    float sh = 0;
    [unroll] for (int k = 0; k < 12; k++) sh += shadowMap.SampleLevel(shadowClamp, uv + float2((k % 4) - 1.5f, (k / 4) - 1.0f) / 2048.0f, 0).r + 0.002f > z ? 1.0f : 0.0f;
    float3 g = giIn[min(id.y / 4u, 539u) * 960u + min(id.x / 4u, 959u)].rgb;
    uint sw = (uint)(visIn[id.y * pc.W + id.x] >> 32);
    float3 c = al * g + em * 0.05f + (sw >> 24) / 2550.0f;
    [loop] for (uint i = 0; i < pc.iters; i++)
    {
        uint h = Hash(i + pc.frame / 16u); float3 lp = float3((h & 255u) / 255.0f, ((h >> 8u) & 255u) / 255.0f, ((h >> 16u) & 255u) / 255.0f) - float3(uv, z);
        float d2 = dot(lp, lp) + 0.01f; float3 ld = lp * rsqrt(d2);
        c += al * saturate(dot(n, ld)) * pow(saturate(1.0f - d2), 3.0f) * (sh / 12.0f) * 0.4f;
    }
    imgOut[id.xy] = float4(c, 1);
}
[numthreads(8, 8, 1)] void CSBloom(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= pc.dw || id.y >= pc.dh) return;
    float2 px = 1.0f / float2(pc.dw, pc.dh), uv = (id.xy + 0.5f) * px; float4 c = 0;
    [unroll] for (int y = -1; y <= 1; y++) [unroll] for (int x = -1; x <= 1; x++) c += srcTex.SampleLevel(linearClamp, uv + float2(x, y) * px * 0.75f, 0);
    imgOut[id.xy] = min(c / 9.0f, 64.0f);
}
[numthreads(8, 8, 1)] void CSTaa(uint3 id : SV_DispatchThreadID)
{
    float2 px = 1.0f / float2(pc.W, pc.H), uv = (id.xy + 0.5f) * px;
    float4 c = srcTex[id.xy], lo = c, hi = c;
    [unroll] for (int y = -1; y <= 1; y++) [unroll] for (int x = -1; x <= 1; x++) { float4 t = srcTex[clamp(int2(id.xy) + int2(x, y), int2(0, 0), int2(pc.W - 1u, pc.H - 1u))]; lo = min(lo, t); hi = max(hi, t); }
    float2 v = clamp(gbVelocity[id.xy].rg, -0.01f, 0.01f); float z = sceneDepth[id.xy].r;
    float4 hist = clamp(histTex.SampleLevel(linearClamp, uv - v * z, 0), lo, hi);
    float4 bl = bloomA.SampleLevel(linearClamp, uv, 0) * 0.05f + bloomB.SampleLevel(linearClamp, uv, 0) * 0.05f;
    imgOut[id.xy] = lerp(hist, c + bl, 0.1f);
}

// ---- explosion: overlapping additive soft particles with animated noise, lit from the streamed textures ----
struct BoomOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; nointerpolation uint h : TEXCOORD1; };
BoomOut VSBoom(uint vid : SV_VertexID)
{
    uint q = vid / 6u, c = vid % 6u, h = Hash(q + 7u), g = Hash(pc.frame / 24u);
    float2 corner = (c == 0u) ? float2(-1, -1) : (c == 1u || c == 3u) ? float2(1, -1) : (c == 2u || c == 5u) ? float2(-1, 1) : float2(1, 1);
    float t = frac((pc.frame % 24u) / 24.0f + (h & 255u) / 255.0f), a = (h >> 8u & 1023u) * 0.00614f;
    float2 ctr = float2((g & 255u) / 255.0f - 0.5f, (g >> 8u & 255u) / 255.0f - 0.5f) + float2(cos(a), sin(a)) * t * 0.5f;
    float r = a + t * 3.0f, sz = 0.05f + t * 0.35f; float2 p = float2(corner.x * cos(r) - corner.y * sin(r), corner.x * sin(r) + corner.y * cos(r));
    BoomOut o; o.pos = float4(ctr + p * sz * float2(0.5625f, 1.0f), 0.1f + t * 0.5f, 1); o.uv = corner * 0.5f + 0.5f; o.h = h; return o;
}
float4 PSBoom(BoomOut i) : SV_Target
{
    float2 d = i.uv * 2.0f - 1.0f; float r2 = dot(d, d); if (r2 > 1.0f) discard;
    float4 f = stream[NonUniformResourceIndex(i.h & 15u)].Sample(aniso, i.uv * 0.25f + (i.h >> 8u & 3u) * 0.25f), g = stream[NonUniformResourceIndex(i.h >> 4u & 15u)].Sample(aniso, i.uv * 0.5f + f.xy * 0.05f);
    float n = 0; [loop] for (uint k = 1; k <= 6u; k++) { float s, c; sincos(i.uv.x * k * 5.0f + f.x * 3.0f + pc.frame * 0.1f, s, c); n += abs(s * c * g.y) * exp2(-(float)k * 0.5f); }
    float soft = saturate(abs(sceneDepth[uint2(i.pos.xy)].r - i.pos.z) * 20.0f), a = saturate(1.0f - r2) * soft;
    return float4(float3(2.5f, 1.1f, 0.3f) * (n + g.rgb * 0.5f), a * 0.12f);
}
// dw x dh = size of the screen image; the frame itself is always stored in a 3840x2160 image
float4 VSTone(uint v : SV_VertexID) : SV_Position { return float4(v == 1u ? 3.0f : -1.0f, v == 2u ? 3.0f : -1.0f, 0, 1); }
float4 PSTone(float4 p : SV_Position) : SV_Target { uint2 q = min(uint2(p.xy * (float2(3840, 2160) / float2(pc.dw, pc.dh))), uint2(3839, 2159)); float3 c = srcTex[q].rgb; return float4(sqrt(c / (1.0f + c)), 1); }

// ---- fixed work whose output must be identical every time ----
[numthreads(32, 1, 1)] void CSRt(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ pc.seed;
    float3 orig = float3(((float)(h & 1023u) / 511.5f - 1.0f) * 30.0f, ((float)((h >> 10) & 1023u) / 511.5f - 1.0f) * 30.0f, -35.0f);
    float3 dir = normalize(float3(((float)((h >> 20) & 255u) / 127.5f - 1.0f), ((float)((h >> 8) & 255u) / 127.5f - 1.0f), 1.0f));
    float16_t4 acc = float16_t4(0, 0, 0, 0);
    [loop] for (uint b = 0; b < pc.iters; b++)
    {
        RayQuery<RAY_FLAG_NONE> q; RayDesc ray; ray.Origin = orig; ray.Direction = dir; ray.TMin = 0.001f; ray.TMax = 150.0f;
        q.TraceRayInline(tlas, 0, 0xFF, ray); while (q.Proceed()) { }
        if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
        {
            float t = q.CommittedRayT(); float2 bary = q.CommittedTriangleBarycentrics();
            acc += float16_t4((float16_t)bary.x, (float16_t)bary.y, (float16_t)(t * 0.01f), 1.0h);
            orig = orig + dir * t; h = h * 1664525u + 1013904223u;
            dir = normalize(float3(((float)(h & 255u) / 127.5f - 1.0f), ((float)((h >> 8) & 255u) / 127.5f - 1.0f), ((float)((h >> 16) & 255u) / 127.5f - 1.0f) + 0.01f));
        }
        else { h = h * 1664525u + 1013904223u; dir = normalize(-dir + float3(0.1f, ((float)(h & 255u) / 255.0f) - 0.5f, 0.2f)); }
    }
    vecOut[id.x & pc.mask] = float4((float)acc.x, (float)acc.y, (float)acc.z, (float)acc.w);
}
[numthreads(32, 1, 1)] void CSFp16(uint3 id : SV_DispatchThreadID)
{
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
    vecOut[id.x & pc.mask] = float4((float)c.x, (float)c.y, (float)d.z, (float)d.w);
}
// Groupshared atomics made deterministic: sources (0-127) are read-only while targets (128-255) accumulate.
groupshared uint lds[256];
[numthreads(64, 1, 1)] void CSLds(uint3 tid : SV_DispatchThreadID, uint3 gtid : SV_GroupThreadID)
{
    uint lid = gtid.x;
    lds[lid] = tid.x ^ pc.seed; lds[lid + 64] = (tid.x * 1664525u) ^ pc.seed; lds[lid + 128] = 0; lds[lid + 192] = 0;
    GroupMemoryBarrierWithGroupSync();
    [loop] for (uint i = 0; i < pc.iters; i++) { InterlockedAdd(lds[128u + ((lid * 3u + i) & 127u)], lds[(lid * 7u + i * 5u) & 127u] ^ i); GroupMemoryBarrierWithGroupSync(); }
    bufOut[tid.x & pc.mask] = lds[128u + lid] ^ (lds[192u + lid] * 31u);
}
// Narrow filler: keeps the clock high instead of idling.
[numthreads(32, 1, 1)] void CSScalar(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ pc.seed; float f = (float)(h & 1023u) * 0.001f + 0.5f;
    [loop] for (uint i = 0; i < pc.iters; i++) { h = (h * 1664525u + 1013904223u); f = f * 0.9993f + (float)(h & 255u) * 0.00001f; if ((h & 7u) == 0u) f = rsqrt(abs(f) + 0.25f); }
    if (id.x == 0u) vecOut[pc.seed & pc.mask] = float4(f, (float)(h & 255u), 0, 1);
}
[numthreads(64, 1, 1)] void CSPoison(uint3 id : SV_DispatchThreadID) { bufOut[pc.base + id.x] = 0xBAD0BEEFu ^ id.x; }
[numthreads(64, 1, 1)] void CSCompare(uint3 id : SV_DispatchThreadID)
{
    uint sec = id.x >> 16u, n = WaveActiveCountBits(true); if (WaveIsFirstLane()) InterlockedAdd(counters[4u + sec], n);
    if (bufOut[pc.base + id.x] != bufOut[id.x]) InterlockedAdd(counters[sec], 1u);
}
[numthreads(64, 1, 1)] void CSFill(uint3 id : SV_DispatchThreadID) { [loop] for (uint k = 0; k < 32u; k++) { uint i = id.x * 32u + k; bufOut[i] = Hash(i); } }
[numthreads(64, 1, 1)] void CSCopyCheck(uint3 id : SV_DispatchThreadID)
{
    uint bad = 0; [loop] for (uint k = 0; k < 32u; k++) { uint i = id.x * 32u + k; if (bufIn[i] != Hash(i)) bad++; }
    uint n = WaveActiveCountBits(true) * 32u; if (WaveIsFirstLane()) InterlockedAdd(counters[7], n);
    if (bad != 0) InterlockedAdd(counters[3], bad);
}
