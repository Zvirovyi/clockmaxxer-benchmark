// entries: cs_6_5 CSVerify
struct Push { uint seed, uintCount, mask, pad; };
[[vk::push_constant]] Push pc;
RWStructuredBuffer<uint> dataBuf : register(u0);
RWStructuredBuffer<uint> counters : register(u1); // 0 wrong, 1 compared

uint Pattern(uint idx, uint s)
{
    uint h = (idx * 747796405u + 2891336453u) ^ s;
    h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u;
    return (h >> 22u) ^ h;
}

// 65536 invocations = 4096 blocks (one per 16 KB across 64 MB) * 16 lanes * 16 words = 1M words, on every 64 KB page.
// Each checked word is written back XORed with 0x5A5A5A5A. mask = the XOR value the data carries from earlier passes (0 = fresh).
[numthreads(64, 1, 1)] void CSVerify(uint3 id : SV_DispatchThreadID)
{
    uint block = id.x >> 4u, lane = id.x & 15u, baseIdx = block * 4096u + lane * 16u, bad = 0u, seen = 0u;
    [loop] for (uint k = 0u; k < 16u; k++)
    {
        uint idx = baseIdx + k; if (idx >= pc.uintCount) break;
        uint got = dataBuf[idx]; seen++;
        if (got != (Pattern(idx, pc.seed) ^ pc.mask)) bad++;
        dataBuf[idx] = got ^ 0x5A5A5A5Au;
    }
    if (bad != 0u) InterlockedAdd(counters[0], bad);
    InterlockedAdd(counters[1], seen);
}
