// entries: cs_6_5 CSRender1440, cs_6_5 CSUpscale4K, cs_6_5 CSOpticalFlow, cs_6_5 CSInterpolate4K, cs_6_5 CSCompare
struct Push { uint frame, w, h, srcW, srcH, slot, pad1, pad2; };
[[vk::push_constant]] Push pc;
SamplerState linClamp : register(s0);
RWTexture2D<float4> outTex : register(u0);
float Luma(float3 c) { return dot(c, float3(0.299f, 0.587f, 0.114f)); }

// 1) Light 1440p animated scene with moving high-contrast blocks/bars for realistic optical flow
[numthreads(8, 8, 1)] void CSRender1440(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= pc.w || id.y >= pc.h) return;
    float2 uv = (float2(id.xy) + 0.5f) / float2((float)pc.w, (float)pc.h);
    float t = (float)pc.frame * 0.012f;
    float2 p = uv + float2(sin(t) * 0.15f, cos(t * 0.7f) * 0.08f);
    float grid = (frac(p.x * 16.0f) < 0.08f || frac(p.y * 9.0f) < 0.08f) ? 0.85f : 0.15f;
    float2 c1 = float2(0.5f + 0.28f * sin(t * 1.9f), 0.5f + 0.22f * cos(t * 1.3f));
    float d1 = length((uv - c1) * float2(1.777f, 1.0f));
    float orb = smoothstep(0.14f, 0.11f, d1);
    float3 col = float3(grid * 0.35f + orb * 0.65f, 0.20f + 0.55f * frac(p.x * 4.0f + t * 0.2f), 0.30f + 0.50f * orb);
    outTex[id.xy] = float4(saturate(col), 1.0f);
}

// 2) Light 1440p -> 4K temporal upscale with neighbourhood clamping against 4K history (FSR-like)
Texture2D<float4> src1440 : register(t0);
Texture2D<float4> hist4K : register(t1);
[numthreads(8, 8, 1)] void CSUpscale4K(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= pc.w || id.y >= pc.h) return;
    float2 uv = (float2(id.xy) + 0.5f) / float2((float)pc.w, (float)pc.h);
    float2 texel = 1.0f / float2((float)pc.srcW, (float)pc.srcH);
    float3 c  = src1440.SampleLevel(linClamp, uv, 0).rgb;
    float3 n0 = src1440.SampleLevel(linClamp, uv + float2( texel.x, 0), 0).rgb;
    float3 n1 = src1440.SampleLevel(linClamp, uv + float2(-texel.x, 0), 0).rgb;
    float3 n2 = src1440.SampleLevel(linClamp, uv + float2(0,  texel.y), 0).rgb;
    float3 n3 = src1440.SampleLevel(linClamp, uv + float2(0, -texel.y), 0).rgb;
    float3 lo = min(c, min(min(n0, n1), min(n2, n3)));
    float3 hi = max(c, max(max(n0, n1), max(n2, n3)));
    float3 sharp = saturate(c * 1.4f - 0.1f * (n0 + n1 + n2 + n3));
    float3 hCol = clamp(hist4K.SampleLevel(linClamp, uv, 0).rgb, lo, hi);
    float3 res = lerp(hCol, sharp, 0.25f);
    outTex[id.xy] = float4(res, 1.0f);
}

// 3) 1/8-res (480x270) block-matching optical flow
Texture2D<float4> prev4K : register(t0);
Texture2D<float4> curr4K : register(t1);
RWTexture2D<float2> flowOut : register(u0);
[numthreads(8, 8, 1)] void CSOpticalFlow(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= pc.w || id.y >= pc.h) return;
    float2 uv = (float2(id.xy) + 0.5f) / float2((float)pc.w, (float)pc.h);
    float2 stepUv = 1.0f / float2((float)pc.w, (float)pc.h); // 1 block = 8x8 pixels at 4K

    // 4-tap reference signature in curr4K
    float r0 = Luma(curr4K.SampleLevel(linClamp, uv + stepUv * float2(-0.25f, -0.25f), 0).rgb);
    float r1 = Luma(curr4K.SampleLevel(linClamp, uv + stepUv * float2( 0.25f, -0.25f), 0).rgb);
    float r2 = Luma(curr4K.SampleLevel(linClamp, uv + stepUv * float2(-0.25f,  0.25f), 0).rgb);
    float r3 = Luma(curr4K.SampleLevel(linClamp, uv + stepUv * float2( 0.25f,  0.25f), 0).rgb);

    float bestSad = 1e9f;
    float2 bestMv = float2(0.0f, 0.0f);
    // Bounded 5x5 block-matching search window (+/- 2 blocks = +/- 16 px at 4K)
    [loop] for (int dy = -2; dy <= 2; dy++)
    {
        [loop] for (int dx = -2; dx <= 2; dx++)
        {
            float2 off = float2((float)dx, (float)dy) * stepUv;
            float2 pUv = uv + off;
            float p0 = Luma(prev4K.SampleLevel(linClamp, pUv + stepUv * float2(-0.25f, -0.25f), 0).rgb);
            float p1 = Luma(prev4K.SampleLevel(linClamp, pUv + stepUv * float2( 0.25f, -0.25f), 0).rgb);
            float p2 = Luma(prev4K.SampleLevel(linClamp, pUv + stepUv * float2(-0.25f,  0.25f), 0).rgb);
            float p3 = Luma(prev4K.SampleLevel(linClamp, pUv + stepUv * float2( 0.25f,  0.25f), 0).rgb);
            float sad = abs(r0 - p0) + abs(r1 - p1) + abs(r2 - p2) + abs(r3 - p3) + 0.002f * (dx * dx + dy * dy);
            if (sad < bestSad) { bestSad = sad; bestMv = off; }
        }
    }
    flowOut[id.xy] = bestMv;
}

// 4) 4K motion-compensated interpolated frame (t = 0.5 between prev4K and curr4K)
Texture2D<float2> flow18 : register(t2);
[numthreads(8, 8, 1)] void CSInterpolate4K(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= pc.w || id.y >= pc.h) return;
    float2 uv = (float2(id.xy) + 0.5f) / float2((float)pc.w, (float)pc.h);
    float2 mv = flow18.SampleLevel(linClamp, uv, 0);
    float3 a = prev4K.SampleLevel(linClamp, saturate(uv + mv * 0.5f), 0).rgb;
    float3 b = curr4K.SampleLevel(linClamp, saturate(uv - mv * 0.5f), 0).rgb;
    outTex[id.xy] = float4(0.5f * (a + b), 1.0f);
}

// Result check (not in the D3D12 version): got = t0, recomputed = t1. Every pass writes alpha 1 and the poison has alpha 0.
RWStructuredBuffer<uint> counts : register(u1); // per slot: wrong pixels, compared pixels
[numthreads(8, 8, 1)] void CSCompare(uint3 id : SV_DispatchThreadID)
{
    bool inside = id.x < pc.w && id.y < pc.h;
    float4 a = prev4K.Load(int3(id.xy, 0)), b = curr4K.Load(int3(id.xy, 0));
    uint bad = WaveActiveCountBits(inside && (any(a != b) || a.a != 1.0f)), n = WaveActiveCountBits(inside);
    if (WaveIsFirstLane()) { InterlockedAdd(counts[pc.slot * 2], bad); InterlockedAdd(counts[pc.slot * 2 + 1], n); }
}
