// entries: vs_6_5 VSMain, ps_6_5 PSStencil, ps_6_5 PSMain0, ps_6_5 PSMain1, ps_6_5 PSMain2, ps_6_5 PSMain3, ps_6_5 PSMain4, ps_6_5 PSMain5, ps_6_5 PSMain6, ps_6_5 PSMain7, ms_6_5 MSMain, ps_6_5 PSMesh, cs_6_5 CSPost, cs_6_5 CSSharpen, vs_6_5 VSOverlay, ps_6_5 PSOverlay, cs_6_5 CSCheck
struct Push { uint frame, psoIdx, srcIdx, dstIdx, w, h, store, pad; };
[[vk::push_constant]] Push pc;
Texture2D<float4> srvTex : register(t0);
RWTexture2D<float4> uavTex : register(u0);
RWStructuredBuffer<uint> want : register(u1);
RWStructuredBuffer<uint> count : register(u2); // 0 wrong, 1 compared, 2 clearly not black
SamplerState linClamp : register(s0);

struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; float z : TEXCOORD1; };
VSOut VSMain(uint vid : SV_VertexID)
{
    uint q = vid / 6u, c = vid % 6u;
    uint seed = (q + pc.psoIdx * 37u + pc.frame * 13u) * 747796405u + 2891336453u;
    seed = ((seed >> ((seed >> 28u) + 4u)) ^ seed) * 277803737u;
    float cx = ((seed & 1023u) / 511.5f) - 1.0f;
    float cy = (((seed >> 10u) & 1023u) / 511.5f) - 1.0f;
    float sz = 0.08f + (((seed >> 20u) & 255u) / 255.0f) * 0.22f;
    float z  = 0.10f + (((seed >> 8u) & 255u) / 255.0f) * 0.80f;
    float2 corner = (c == 0u) ? float2(-1, -1) : (c == 1u || c == 3u) ? float2(1, -1) : (c == 2u || c == 5u) ? float2(-1, 1) : float2(1, 1);
    VSOut o; o.pos = float4(cx + corner.x * sz, cy + corner.y * sz, z, 1.0f); o.uv = corner * 0.5f + 0.5f; o.z = z; return o;
}
float4 PSStencil(VSOut i) : SV_Target { return float4(i.uv.x, i.uv.y, i.z, 1.0f); }

// Eight different pixel shaders: the constants end up as literals in each one.
float4 Variant(VSOut i, float shift, float freq, float tint)
{
    float2 uv = frac(i.uv + float2(shift, (pc.frame & 63u) * 0.005f));
    float4 prev = srvTex.Sample(linClamp, uv);
    float s, c; sincos(i.uv.x * freq + i.z * 5.0f + pc.frame * 0.03f, s, c);
    float3 col = saturate(prev.rgb * 0.5f + float3(abs(s), abs(c), frac(i.z + tint)) * 0.5f);
    return float4(col, 0.35f);
}
float4 PSMain0(VSOut i) : SV_Target { return Variant(i, 0.000f, 6.0f, 0.000f); }
float4 PSMain1(VSOut i) : SV_Target { return Variant(i, 0.070f, 9.0f, 0.110f); }
float4 PSMain2(VSOut i) : SV_Target { return Variant(i, 0.140f, 12.0f, 0.220f); }
float4 PSMain3(VSOut i) : SV_Target { return Variant(i, 0.210f, 15.0f, 0.330f); }
float4 PSMain4(VSOut i) : SV_Target { return Variant(i, 0.280f, 18.0f, 0.440f); }
float4 PSMain5(VSOut i) : SV_Target { return Variant(i, 0.350f, 21.0f, 0.550f); }
float4 PSMain6(VSOut i) : SV_Target { return Variant(i, 0.420f, 24.0f, 0.660f); }
float4 PSMain7(VSOut i) : SV_Target { return Variant(i, 0.490f, 27.0f, 0.770f); }

// 32 triangles per group, straight into the 4x MSAA targets
struct MSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; float3 tint : TEXCOORD1; };
[numthreads(32, 1, 1)] [outputtopology("triangle")]
void MSMain(uint gtid : SV_GroupThreadID, uint gid : SV_GroupID, out vertices MSOut verts[96], out indices uint3 tris[32])
{
    SetMeshOutputCounts(96, 32);
    uint h = (gid * 32u + gtid + pc.frame * 17u) * 747796405u + 2891336453u;
    h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u;
    float cx = ((h & 1023u) / 511.5f) - 1.0f;
    float cy = (((h >> 10u) & 1023u) / 511.5f) - 1.0f;
    float z  = 0.15f + (((h >> 20u) & 255u) / 255.0f) * 0.70f;
    float r  = 0.03f + (((h >> 8u) & 63u) / 63.0f) * 0.06f;
    float a  = (float)(gtid) * 0.19635f + pc.frame * 0.02f;
    float3 tint = float3((h & 255u) / 255.0f, ((h >> 8u) & 255u) / 255.0f, ((h >> 16u) & 255u) / 255.0f);
    uint vb = gtid * 3u;
    [unroll] for (uint k = 0u; k < 3u; k++)
    {
        float ang = a + k * 2.094395f; float s, c; sincos(ang, s, c);
        verts[vb + k].pos  = float4(cx + c * r, cy + s * r, z, 1.0f);
        verts[vb + k].uv   = float2(c * 0.5f + 0.5f, s * 0.5f + 0.5f);
        verts[vb + k].tint = tint;
    }
    tris[gtid] = uint3(vb, vb + 1u, vb + 2u);
}
float4 PSMesh(MSOut i) : SV_Target { float4 prev = srvTex.Sample(linClamp, i.uv); return float4(saturate(prev.rgb * 0.4f + i.tint * 0.6f), 0.75f); }

[numthreads(8, 8, 1)] void CSPost(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= pc.w || id.y >= pc.h) return;
    float4 cur = uavTex[id.xy];
    float4 prv = srvTex[id.xy];
    float4 mixc = lerp(prv, cur, 0.65f);
    uavTex[id.xy] = saturate(mixc + float4(0.002f, 0.001f, 0.003f, 0.0f));
}
[numthreads(8, 8, 1)] void CSSharpen(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= pc.w || id.y >= pc.h) return;
    float4 c = uavTex[id.xy];
    uint2 p1 = uint2(min(id.x + 1u, pc.w - 1u), id.y);
    uint2 p2 = uint2(id.x, min(id.y + 1u, pc.h - 1u));
    float4 n = 0.5f * (srvTex[p1] + srvTex[p2]);
    uavTex[id.xy] = saturate(c * 1.15f - n * 0.15f);
}

float4 VSOverlay(uint vid : SV_VertexID) : SV_Position { return float4(vid == 1u ? 3.0f : -1.0f, vid == 2u ? 3.0f : -1.0f, 0.0f, 1.0f); }
float4 PSOverlay(float4 pos : SV_Position) : SV_Target
{
    float2 uv = pos.xy / float2((float)pc.w, (float)pc.h);
    float4 s = srvTex.Sample(linClamp, uv);
    return float4(s.rgb * 0.98f, 0.25f);
}

// store = 1: keep the image as the reference. store = 0: compare every pixel with the reference.
[numthreads(8, 8, 1)] void CSCheck(uint3 id : SV_DispatchThreadID)
{
    uint bad = 0u, seen = 0u, lit = 0u;
    if (id.x < pc.w && id.y < pc.h)
    {
        uint4 c = (uint4)(srvTex[id.xy] * 255.0f + 0.5f); uint p = c.r | (c.g << 8u) | (c.b << 16u) | (c.a << 24u), i = id.y * pc.w + id.x;
        seen = 1u; lit = max(c.r, max(c.g, c.b)) > 15u ? 1u : 0u;
        if (pc.store != 0u) want[i] = p; else bad = want[i] != p ? 1u : 0u;
    }
    bad = WaveActiveSum(bad); seen = WaveActiveSum(seen); lit = WaveActiveSum(lit);
    if (WaveIsFirstLane()) { InterlockedAdd(count[0], bad); InterlockedAdd(count[1], seen); InterlockedAdd(count[2], lit); }
}
