// entries: vs_6_5 VSMain, vs_6_5 VSFull, vs_6_5 VSBoom, vs_6_5 VSUi, ps_6_5 PSAlpha, ps_6_5 PSGeo, ps_6_5 PSGeoAsset, ps_6_5 PSLight, ps_6_5 PSBoom, ps_6_5 PSResolve, ps_6_5 PSTaa, ps_6_5 PSBloomDown, ps_6_5 PSBloomBlur, ps_6_5 PSTone, ps_6_5 PSUi, cs_6_5 CSLights, cs_6_5 CSAo, cs_6_5 CSTaa, cs_6_5 CSInspect
// Set 0: frame constants, object constants (dynamic offset), lights, samplers. Set 1: materials (compute: storage images). Set 2: screen images.
// Specialization constants: every pipeline is compiled by the driver for its own values.
[[vk::constant_id(0)]] const int VAR = 0;
[[vk::constant_id(1)]] const int VSV = 0;
[[vk::constant_id(2)]] const int ALPHA = 0;
[[vk::constant_id(3)]] const int FEAT = 0;
[[vk::constant_id(4)]] const float UNIQ = 0.17f;   // different for every streamed pipeline
[[vk::constant_id(5)]] const int MA = 0;   // texture slots: VAR & 7, (VAR + 3) & 7, (VAR + 5) & 7
[[vk::constant_id(6)]] const int MB = 3;
[[vk::constant_id(7)]] const int MC = 5;
cbuffer Frame : register(b0) { float4 vp[4]; float4 pvp[4]; float4 lvp[4]; float4 jit; float4 misc; uint4 ui; float4 res; };
// jit: jitter xy, camera xz | misc: time, previous time, flash, camera y | ui: frame, lights, parity, burst seed | res: half w h, full w h
cbuffer Obj : register(b1) { float4 w[3]; float4 pw[3]; float4 col; float4 prm; };
struct Push { uint shadow, index, big, pad; };
[[vk::push_constant]] Push pc;
Texture2D<float4> mat[8] : register(t0, space1);
Texture2DMS<float4> tAlb : register(t0, space2);
Texture2DMS<float4> tNrm : register(t1, space2);
Texture2DMS<float4> tVel : register(t2, space2);
Texture2DMS<float> tDepth : register(t3, space2);
Texture2DMS<float4> tLit : register(t4, space2);
Texture2D<float> tAo : register(t5, space2);
Texture2D<float> tShadow : register(t6, space2);
Texture2D<float4> tRes : register(t7, space2);
Texture2D<float4> tPrev : register(t8, space2);
Texture2D<float4> tCur : register(t9, space2);
Texture2D<float4> tBloom0 : register(t10, space2);
Texture2D<float4> tBloom1 : register(t11, space2);
RWTexture2D<float> uAo : register(u0, space1);
RWTexture2D<float4> uHist : register(u1, space1);
StructuredBuffer<float4> sb : register(t0);           // lights
StructuredBuffer<float4> ab : register(t8, space1);   // streamed buffer, part of the material set
RWStructuredBuffer<float4> ub : register(u0);
RWStructuredBuffer<uint> cnt : register(u1);
SamplerState aniso : register(s0);
SamplerState lin : register(s1);
uint Hash(uint x) { x = x * 747796405u + 2891336453u; x = ((x >> ((x >> 28u) + 4u)) ^ x) * 277803737u; return (x >> 22u) ^ x; }
float U(uint h, uint s) { return ((h >> s) & 255u) / 255.0f; }
float ViewZ(float z) { return -0.10005003f / min(z - 1.0005003f, -0.0004f); }

struct VIn { float3 p : POSITION; float3 n : NORMAL; float2 uv : TEXCOORD0; };
struct V2P { [[vk::ext_decorate(18)]] precise float4 pos : SV_Position; /* 18 = Invariant: pre-pass and G-buffer pass must agree on depth */ float4 cur : TEXCOORD0; float4 prv : TEXCOORD1; float3 n : TEXCOORD2; float2 uv : TEXCOORD3; };
struct PIn { float4 pos : SV_Position; float4 cur : TEXCOORD0; float4 prv : TEXCOORD1; float3 n : TEXCOORD2; float2 uv : TEXCOORD3; };
float3 Deform(VIn v, float t)
{
    float3 p = v.p;
    if (VSV == 1) p.xz += float2(sin(t * 2.0f + p.y * 3.0f + prm.x), cos(t * 1.7f + p.y * 2.0f)) * 0.08f;
    else if (VSV == 2) { [unroll] for (int b = 0; b < 4; b++) { float s, c; sincos(t * (0.6f + b * 0.3f) + prm.x + b, s, c); float k = saturate(1.0f - abs(p.y - (b * 0.5f - 0.75f)) * 2.0f) * 0.15f; p.xy = lerp(p.xy, float2(p.x * c - p.y * s, p.x * s + p.y * c), k); } }
    else if (VSV == 3) p += v.n * sin(t * 3.0f + prm.x) * 0.05f;
    return p;
}
V2P VSMain(VIn v)
{
    float4 p = float4(Deform(v, misc.x), 1), q = float4(Deform(v, misc.y), 1);
    float4 a = float4(dot(w[0], p), dot(w[1], p), dot(w[2], p), 1), b = float4(dot(pw[0], q), dot(pw[1], q), dot(pw[2], q), 1);
    V2P o; o.cur = float4(dot(vp[0], a), dot(vp[1], a), dot(vp[2], a), dot(vp[3], a)); o.prv = float4(dot(pvp[0], b), dot(pvp[1], b), dot(pvp[2], b), dot(pvp[3], b));
    o.pos = o.cur; o.pos.xy += jit.xy * o.pos.w;
    if (pc.shadow == 1u) o.pos = float4(dot(lvp[0], a), dot(lvp[1], a), dot(lvp[2], a), 1);
    o.n = float3(dot(w[0].xyz, v.n), dot(w[1].xyz, v.n), dot(w[2].xyz, v.n)); o.uv = v.uv; return o;
}
void PSAlpha(PIn i) { if (mat[0].Sample(aniso, i.uv * 2.0f).g < 0.3f) discard; }
struct GOut { float4 a : SV_Target0; float4 n : SV_Target1; float2 v : SV_Target2; };
GOut Geo(PIn i, bool asset)
{
    if (ALPHA != 0) { if (mat[0].Sample(aniso, i.uv * 2.0f).g < 0.3f) discard; }
    float2 uv = i.uv * (1.0f + VAR * 0.13f);
    if (FEAT == 4) { [loop] for (int k = 0; k < 8; k++) uv += (mat[3].SampleLevel(lin, uv, 2).rg - 0.5f) * 0.004f; }
    float4 a = mat[MA].Sample(aniso, uv), b = mat[MB].Sample(aniso, uv * 1.7f); float3 n = normalize(i.n + 0.0001f), al = a.rgb * col.rgb;
    if (FEAT >= 1) n = normalize(n + (b.xyz - 0.5f) * 0.8f);
    if (FEAT == 2) al *= 0.5f + mat[MC].Sample(aniso, uv * 6.0f).rgb;
    else if (FEAT == 3) { float3 t = abs(n); t /= t.x + t.y + t.z; al = al * 0.5f + mat[5].Sample(aniso, i.cur.yw * 0.1f).rgb * t.x + mat[5].Sample(aniso, i.cur.xw * 0.1f).rgb * t.y + mat[6].Sample(aniso, i.cur.xy * 0.1f).rgb * t.z; }
    else if (FEAT == 5) { [loop] for (int e = 1; e <= 6; e++) al += abs(sin(uv.x * e * 4.0f + misc.x) * cos(uv.y * e * 3.0f)) * 0.06f; }
    if (asset) { uint4 r = asuint(ab[((uint)i.pos.x + (uint)i.pos.y * 512u) & 262143u]); al = lerp(al, float3(r.xyz & 255u) / 255.0f, 0.25f) + abs(sin(uv.y * UNIQ * 20.0f)) * 0.1f; }
    GOut o; o.a = float4(saturate(al), b.a); o.n = float4(n * 0.5f + 0.5f, 1);
    float2 c = i.cur.xy / max(i.cur.w, 0.05f), p = i.prv.xy / max(i.prv.w, 0.05f); o.v = clamp((c - p) * float2(0.5f, -0.5f), -0.25f, 0.25f); return o;
}
GOut PSGeo(PIn i) { return Geo(i, false); }
GOut PSGeoAsset(PIn i) { return Geo(i, true); }

float4 VSFull(uint v : SV_VertexID) : SV_Position { return float4(v == 1u ? 3.0f : -1.0f, v == 2u ? 3.0f : -1.0f, 0, 1); }
float4 PSLight(float4 p : SV_Position, uint s : SV_SampleIndex) : SV_Target
{
    int2 q = int2(p.xy); float z = tDepth.Load(q, s), vz = ViewZ(z); float4 g = tAlb.Load(q, s); float3 n = normalize(tNrm.Load(q, s).xyz * 2.0f - 1.0f + 0.0001f);
    float2 ndc = p.xy / res.xy * float2(2, -2) + float2(-1, 1); float3 v = float3(ndc.x * vz, ndc.y * vz * 0.5625f, vz), e = -normalize(v);
    float4 wp = float4(vp[0].xyz * v.x + float3(0, 1, 0) * v.y + vp[3].xyz * v.z + float3(jit.z, misc.w, jit.w), 1);
    float3 sp = float3(dot(lvp[0], wp), dot(lvp[1], wp), dot(lvp[2], wp)); float2 su = sp.xy * float2(0.5f, -0.5f) + 0.5f; float sh = 0;
    [unroll] for (int k = 0; k < 4; k++) sh += tShadow.SampleLevel(lin, su + float2(k & 1, k >> 1) / 2048.0f, 0) + 0.003f > sp.z ? 0.25f : 0.0f;
    float ao = tAo.SampleLevel(lin, p.xy / res.xy, 0); float3 c = g.rgb * (0.15f + 0.6f * sh * saturate(n.y * 0.5f + 0.5f)) * ao;
    [loop] for (uint i = 0; i < min(ui.y, 160u); i++)
    {
        float4 L = sb[(i * 2u) & 255u], C = sb[(i * 2u + 1u) & 255u]; float3 d = L.xyz - v; float d2 = dot(d, d) + 0.05f, at = saturate(1.0f - d2 * L.w); d *= rsqrt(d2);
        c += (g.rgb * saturate(dot(n, d)) + g.a * pow(saturate(dot(n, normalize(d + e))), C.w)) * C.rgb * (at * at);
    }
    return float4(min(c, 200.0f), 1);
}

struct Boom { float4 pos : SV_Position; float2 uv : TEXCOORD0; nointerpolation uint h : TEXCOORD1; };
Boom VSBoom(uint vid : SV_VertexID)
{
    uint c = vid % 6u, h = Hash(pc.index * 16u + vid / 6u + ui.w * 977u); float2 k = (c == 0u) ? float2(-1, -1) : (c == 1u || c == 3u) ? float2(1, -1) : (c == 2u || c == 5u) ? float2(-1, 1) : float2(1, 1);
    float big = pc.big, sz = lerp(0.04f + U(h, 0) * 0.16f, 0.7f + U(h, 0) * 0.8f, big), s, r; sincos(U(h, 8) * 6.28f + misc.x, s, r);
    Boom o; o.pos = float4((float2(U(h, 16), U(h, 24)) - 0.5f) * lerp(1.8f, 0.6f, big) + float2(k.x * r - k.y * s, k.x * s + k.y * r) * sz * float2(0.5625f, 1), 0.93f + U(h, 4) * 0.06f, 1); o.uv = k; o.h = h; return o;
}
float4 PSBoom(Boom i) : SV_Target
{
    float r = dot(i.uv, i.uv); if (r > 1.0f) discard;
    float4 t = mat[1].Sample(aniso, i.uv * 0.5f + misc.x * 0.05f), u = mat[2].Sample(aniso, i.uv * 0.9f + t.xy * 0.1f); float n = 0;
    [loop] for (int k = 1; k <= 5; k++) { float s, c; sincos(i.uv.x * k * 4.0f + t.x * 3.0f + misc.x * 6.0f, s, c); n += abs(s * c + u.y * 0.3f) / k; }
    float soft = saturate((ViewZ(tDepth.Load(int2(i.pos.xy), 0)) - ViewZ(i.pos.z)) * 2.0f); return float4(float3(6.0f, 5.0f, 3.5f) * (0.3f + n), saturate(1.0f - r) * soft * 0.15f);
}

// Each 1920x1080 pixel holds two samples on a diagonal, which fill half of its 2x2 block of 4K pixels. The rest comes from neighbours and history.
float4 Lit(int2 h, int s) { return tLit.Load(clamp(h, int2(0, 0), int2(1919, 1079)), s); }
float4 PSResolve(float4 p : SV_Position) : SV_Target
{
    int2 f = int2(p.xy), h = f >> 1, o = f & 1; o.x ^= (int)ui.z;
    if (o.x == o.y) return Lit(h, 1 - o.x);
    float4 a = Lit(h, 0), b = Lit(h, 1), c = Lit(h + int2(o.x == 1 ? 1 : -1, 0), o.y), d = Lit(h + int2(0, o.y == 1 ? 1 : -1), 1 - o.y);
    float4 lo = min(min(a, b), min(c, d)), hi = max(max(a, b), max(c, d)); float2 v = tVel.Load(h, 0).xy, uv = p.xy / res.zw - v;
    float4 m = (a + b + c + d) * 0.25f; if (any(uv != saturate(uv))) return m;
    return lerp(m, clamp(tPrev.SampleLevel(lin, uv, 0), lo, hi), 0.6f);
}
float4 Taa(int2 p)
{
    float4 c = tRes[p], lo = c, hi = c, m = 0;
    [unroll] for (int y = -1; y <= 1; y++) [unroll] for (int x = -1; x <= 1; x++) { float4 t = tRes[clamp(p + int2(x, y), int2(0, 0), int2(3839, 2159))]; lo = min(lo, t); hi = max(hi, t); m += t / 9.0f; }
    int2 h = p >> 1, best = h; float bz = 2.0f;
    [unroll] for (int k = 0; k < 5; k++) { int2 q = clamp(h + int2(k == 1 ? -1 : k == 2 ? 1 : 0, k == 3 ? -1 : k == 4 ? 1 : 0), int2(0, 0), int2(1919, 1079)); float z = tDepth.Load(q, 0); if (z < bz) { bz = z; best = q; } }
    float2 px = 1.0f / res.zw, v = tVel.Load(best, 0).xy, uv = (p + 0.5f) * px - v; if (any(uv != saturate(uv))) return c;
    // sharpened history: centre plus four neighbours
    float4 s = tPrev.SampleLevel(lin, uv, 0) * 1.6f - (tPrev.SampleLevel(lin, uv + float2(px.x, 0), 0) + tPrev.SampleLevel(lin, uv - float2(px.x, 0), 0) + tPrev.SampleLevel(lin, uv + float2(0, px.y), 0) + tPrev.SampleLevel(lin, uv - float2(0, px.y), 0)) * 0.15f;
    s = clamp(s, lerp(lo, m, 0.1f), lerp(hi, m, 0.1f)); return max(lerp(s, c, saturate(0.08f + length(v * res.zw) * 0.01f)), 0.0f);
}
float4 PSTaa(float4 p : SV_Position) : SV_Target { return Taa(int2(p.xy)); }
[numthreads(8, 8, 1)] void CSTaa(uint3 id : SV_DispatchThreadID) { if (id.x < 3840u && id.y < 2160u) uHist[id.xy] = Taa(int2(id.xy)); }

[numthreads(64, 1, 1)] void CSLights(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 128u) return;
    uint h = Hash(id.x + 17u), g = Hash(h); float t = misc.x * (0.3f + U(h, 0)); float r = 4.0f + U(g, 0) * 14.0f;
    ub[id.x * 2u] = float4((U(h, 8) - 0.5f) * 40.0f + sin(t) * 3.0f, (U(h, 16) - 0.5f) * 16.0f + cos(t) * 2.0f, 4.0f + U(h, 24) * 45.0f, 1.0f / (r * r));
    ub[id.x * 2u + 1u] = float4(float3(U(g, 8), U(g, 16), U(g, 24)) * 1.5f + 0.2f, 8.0f + U(g, 4) * 56.0f);
}
[numthreads(8, 8, 1)] void CSAo(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 960u || id.y >= 540u) return;
    int2 p = int2(id.xy) * 2; float z = ViewZ(tDepth.Load(p, 0)), o = 0; uint h = Hash(id.x + id.y * 960u + ui.x * 7919u); float a = U(h, 0) * 6.28f, rad = clamp(200.0f / z, 3.0f, 48.0f);
    [loop] for (int k = 0; k < 16; k++) { float s, c; sincos(a + k * 2.4f, s, c); float d = z - ViewZ(tDepth.Load(clamp(p + int2(float2(c, s) * rad * (k + 1) / 16.0f), int2(0, 0), int2(1919, 1079)), k & 1)); o += (d > 0.03f && d < 1.5f) ? 1.0f : 0.0f; }
    uAo[id.xy] = 1.0f - o / 20.0f;
}

float4 PSBloomDown(float4 p : SV_Position) : SV_Target
{
    float2 uv = p.xy * 4.0f / res.zw, px = 1.0f / res.zw; float4 c = 0;
    [unroll] for (int k = 0; k < 4; k++) c += tRes.SampleLevel(lin, uv + (float2(k & 1, k >> 1) * 2.0f - 1.0f) * px, 0) * 0.25f;
    return max(c - 0.8f, 0.0f);
}
float4 PSBloomBlur(float4 p : SV_Position) : SV_Target
{
    float2 px = 4.0f / res.zw; float4 c = 0;
    [unroll] for (int y = -2; y <= 2; y++) [unroll] for (int x = -2; x <= 2; x++) c += tBloom0.SampleLevel(lin, (p.xy + float2(x, y) * 1.5f) * px, 0) / 25.0f;
    return c;
}
float4 PSTone(float4 p : SV_Position) : SV_Target { float3 c = tCur[int2(p.xy)].rgb + tBloom1.SampleLevel(lin, p.xy / res.zw, 0).rgb * 0.3f + misc.z * 4.0f; return float4(sqrt(c / (1.0f + c)), 1); }

struct Ui { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
Ui VSUi(uint vid : SV_VertexID)
{
    float2 k = (vid == 0u) ? float2(0, 0) : (vid == 1u || vid == 3u) ? float2(1, 0) : (vid == 2u || vid == 5u) ? float2(0, 1) : float2(1, 1); uint i = pc.index;
    float2 o = float2((i % 20u) * 0.095f - 0.95f, (i / 20u & 1u) != 0u ? -0.95f + (i / 40u) * 0.05f : 0.9f - (i / 40u) * 0.05f);
    Ui r; r.pos = float4(o + k * float2(0.08f, 0.035f), 0, 1); r.uv = k; return r;
}
float4 PSUi(Ui i) : SV_Target { float4 t = mat[4].Sample(aniso, i.uv * 0.25f + pc.index * 0.13f); return float4(t.rgb * 0.5f + 0.4f, 0.35f + 0.4f * t.a); }

// Setup check only: counts what the last frame produced, so a test that draws nothing is noticed.
[numthreads(8, 8, 1)] void CSInspect(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 1920u || id.y >= 1080u) return;
    InterlockedAdd(cnt[0], 1u); int2 p = int2(id.xy); float3 c = tCur[p * 2].rgb;
    if (tDepth.Load(p, 0) < 1.0f) InterlockedAdd(cnt[1], 1u);
    if (any(tAlb.Load(p, 0).rgb > 0.0f)) InterlockedAdd(cnt[2], 1u);
    if (tShadow[p] < 1.0f) InterlockedAdd(cnt[3], 1u);
    if (any(c > 0.001f)) InterlockedAdd(cnt[4], 1u);
    if (any((asuint(c) & 0x7F800000u) == 0x7F800000u)) InterlockedAdd(cnt[5], 1u);
    if (tAo[p / 2] < 0.99f) InterlockedAdd(cnt[6], 1u);
}
