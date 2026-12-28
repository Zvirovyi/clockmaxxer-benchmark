// entries: cs_6_5 CSLight, cs_6_5 CSHeavy, cs_6_5 CSCompare
struct Push { uint iters, seed, count, pad; };
[[vk::push_constant]] Push pc;
RWStructuredBuffer<uint> outBuf : register(u0);
RWStructuredBuffer<uint> wrong : register(u1);
StructuredBuffer<uint> want : register(t0);

// Two waves only: keeps the clock at its ceiling at about 100 W.
[numthreads(32, 1, 1)] void CSLight(uint3 id : SV_DispatchThreadID)
{
    uint h = (id.x * 747796405u + 2891336453u) ^ pc.seed; float f = (float)(h & 1023u) * 0.001f + 0.5f;
    [loop] for (uint i = 0; i < pc.iters; i++) { h = h * 1664525u + 1013904223u; f = f * 0.9993f + (float)(h & 255u) * 0.00001f; if ((h & 7u) == 0u) f = rsqrt(abs(f) + 0.25f); }
    if (id.x == 0u) outBuf[0] = h ^ asuint(f);
}
// Whole GPU: half-precision math plus sin/cos. One result per invocation, always the same for the same seed.
[numthreads(32, 1, 1)] void CSHeavy(uint3 id : SV_DispatchThreadID)
{
    float16_t4 a = float16_t4(1.01h, 0.99h, 1.02h, 0.98h) + (float16_t)((pc.seed & 15u) * 0.001f), b = float16_t4(0.98h, 1.02h, 0.99h, 1.01h), c = float16_t4(0.1h, 0.2h, 0.3h, 0.4h), d = float16_t4(0.5h, 0.6h, 0.7h, 0.8h);
    float f = (float)(id.x & 65535u) * 0.01f; uint h = id.x * 2654435761u ^ pc.seed;
    [loop] for (uint i = 0; i < pc.iters; i++)
    {
        c = mad(c, a, d * 0.01h); d = mad(d, b, -c * 0.01h); float s, cs; sincos(f + (float)i * 0.17f, s, cs);
        c = frac(abs(c)) + float16_t4((float16_t)s, (float16_t)cs, (float16_t)(-s), (float16_t)(-cs)) * 0.1h; d = rsqrt(abs(d * d) + (float16_t4)0.25h); h = h * 1664525u + 1013904223u;
    }
    outBuf[id.x] = asuint((float)c.x + (float)c.y * 3.0f) ^ asuint((float)d.z - (float)d.w * 5.0f) ^ h;
}
[numthreads(64, 1, 1)] void CSCompare(uint3 id : SV_DispatchThreadID) { if (id.x < pc.count) { InterlockedAdd(wrong[1], 1u); if (outBuf[id.x] != want[id.x]) InterlockedAdd(wrong[0], 1u); } }
