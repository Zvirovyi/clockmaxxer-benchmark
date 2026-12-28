// entries: cs_6_6 CSPattern, cs_6_5 CSTrace, cs_6_5 CSCountPixels, cs_6_6 CSAtomic64, vs_6_5 VSMain, ps_6_5 PSMain, ms_6_5 MSMain
struct Push { uint a, b, c, d; };
[[vk::push_constant]] Push pc;
RWStructuredBuffer<uint> outBuf : register(u0);
RWStructuredBuffer<uint64_t> out64 : register(u1);
RaytracingAccelerationStructure tlas : register(t0);
Texture2D<float4> tex : register(t1);
SamplerState smp : register(s0);

[numthreads(64, 1, 1)] void CSPattern(uint3 id : SV_DispatchThreadID) { outBuf[pc.b + id.x] = id.x * 2654435761u ^ pc.a; }
[numthreads(64, 1, 1)] void CSAtomic64(uint3 id : SV_DispatchThreadID) { InterlockedMax(out64[id.x & 7u], ((uint64_t)id.x << 32) | 5u); }
// One vertical ray per invocation against a single triangle at height 2; counts hits at the right distance.
[numthreads(64, 1, 1)] void CSTrace(uint3 id : SV_DispatchThreadID)
{
    RayDesc r; r.Origin = float3((id.x % 64u) / 32.0f - 1.0f, (id.x / 64u) / 32.0f - 1.0f, 0); r.Direction = float3(0, 0, 1); r.TMin = 0.01f; r.TMax = 100.0f;
    RayQuery<RAY_FLAG_NONE> q; q.TraceRayInline(tlas, 0, 0xFF, r); while (q.Proceed()) { }
    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT && abs(q.CommittedRayT() - 2.0f) < 0.001f) InterlockedAdd(outBuf[pc.b], 1u);
}
[numthreads(8, 8, 1)] void CSCountPixels(uint3 id : SV_DispatchThreadID)
{
    float4 c = tex.SampleLevel(smp, (id.xy + 0.5f) / float2(pc.c, pc.d), 0); if (c.g > 0.9f) InterlockedAdd(outBuf[pc.b], 1u); if (c.r > 0.9f) InterlockedAdd(outBuf[pc.b + 1u], 1u);
}
float4 VSMain(uint v : SV_VertexID) : SV_Position { return float4((v & 1u) ? 0.0f : -1.0f, (v & 2u) ? 1.0f : -1.0f, 0.5f, 1); } // half of the left side
float4 PSMain() : SV_Target { return float4(pc.a ? 1 : 0, pc.a ? 0 : 1, 0, 1); }
struct MOut { float4 pos : SV_Position; };
[numthreads(1, 1, 1)] [outputtopology("triangle")]
void MSMain(out vertices MOut v[4], out indices uint3 t[2])
{
    SetMeshOutputCounts(4, 2); v[0].pos = float4(0, -1, 0.5f, 1); v[1].pos = float4(1, -1, 0.5f, 1); v[2].pos = float4(0, 1, 0.5f, 1); v[3].pos = float4(1, 1, 0.5f, 1); t[0] = uint3(0, 1, 2); t[1] = uint3(2, 1, 3);
}
