// Draws the composed picture (R'G'B', PQ, BT.2020) into the swap chain: scaled (bicubic Catmull-Rom), tone mapped
// to the display with the BT.2390 EETF when the picture is brighter than the display can show, and written either as
// HDR10 (PQ, BT.2020: the swap chain's colour space is G2084_P2020) or, when Windows HDR is off, as SDR (sRGB, BT.709).

cbuffer Params : register(b0)
{
    float2 SourceSize;   // picture size in pixels
    float2 Pad0;
    float SrcMinPq;      // source black and peak (PQ, 0..1)
    float SrcMaxPq;
    float DstMaxPq;      // display peak (PQ); tone mapping only when below SrcMaxPq
    float Sdr;           // 1: write SDR (gamma 2.2, BT.709), with DstMaxPq the SDR white
};

Texture2D<float4> Picture : register(t0);
SamplerState Linear : register(s0);

struct VsOut { float4 Pos : SV_Position; float2 Uv : TEXCOORD0; };

// One triangle that covers the viewport.
VsOut Vs(uint id : SV_VertexID)
{
    VsOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.Uv = uv;
    o.Pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

static const float M1 = 0.1593017578125, M2 = 78.84375, C1 = 0.8359375, C2 = 18.8515625, C3 = 18.6875;

float3 PqToNits(float3 e)
{
    float3 p = pow(max(e, 0), 1 / M2);
    return 10000 * pow(max(p - C1, 0) / (C2 - C3 * p), 1 / M1);
}

float NitsToPq(float l)
{
    float y = pow(max(l, 0) / 10000, M1);
    return pow((C1 + C2 * y) / (1 + C3 * y), M2);
}

float3 NitsToPq3(float3 l)
{
    float3 y = pow(max(l, 0) / 10000, M1);
    return pow((C1 + C2 * y) / (1 + C3 * y), M2);
}

// ITU-R BT.2390 EETF on a PQ value: a knee and a Hermite spline that bring SrcMaxPq down to DstMaxPq.
float Eetf(float e)
{
    float range = max(SrcMaxPq - SrcMinPq, 1e-6);
    float e1 = saturate((e - SrcMinPq) / range);
    float maxLum = (DstMaxPq - SrcMinPq) / range;
    float ks = 1.5 * maxLum - 0.5;
    float e2 = e1;
    if (e1 > ks)
    {
        float t = (e1 - ks) / (1 - ks), t2 = t * t, t3 = t2 * t;
        e2 = (2 * t3 - 3 * t2 + 1) * ks + (t3 - 2 * t2 + t) * (1 - ks) + (-2 * t3 + 3 * t2) * maxLum;
    }
    return e2 * range + SrcMinPq;
}

// Catmull-Rom with 9 bilinear taps (the usual 5-tap reduction kept simple).
float3 SampleBicubic(float2 uv)
{
    float2 pos = uv * SourceSize;
    float2 c = floor(pos - 0.5) + 0.5;
    float2 f = pos - c, f2 = f * f, f3 = f2 * f;
    float2 w0 = -0.5 * f3 + f2 - 0.5 * f;
    float2 w1 = 1.5 * f3 - 2.5 * f2 + 1;
    float2 w2 = -1.5 * f3 + 2 * f2 + 0.5 * f;
    float2 w3 = 0.5 * f3 - 0.5 * f2;
    float2 w12 = w1 + w2;
    float2 t0 = (c - 1) / SourceSize, t3 = (c + 2) / SourceSize, t12 = (c + w2 / w12) / SourceSize;
    float3 r = 0;
    r += Picture.SampleLevel(Linear, float2(t0.x, t0.y), 0).rgb * w0.x * w0.y;
    r += Picture.SampleLevel(Linear, float2(t12.x, t0.y), 0).rgb * w12.x * w0.y;
    r += Picture.SampleLevel(Linear, float2(t3.x, t0.y), 0).rgb * w3.x * w0.y;
    r += Picture.SampleLevel(Linear, float2(t0.x, t12.y), 0).rgb * w0.x * w12.y;
    r += Picture.SampleLevel(Linear, float2(t12.x, t12.y), 0).rgb * w12.x * w12.y;
    r += Picture.SampleLevel(Linear, float2(t3.x, t12.y), 0).rgb * w3.x * w12.y;
    r += Picture.SampleLevel(Linear, float2(t0.x, t3.y), 0).rgb * w0.x * w3.y;
    r += Picture.SampleLevel(Linear, float2(t12.x, t3.y), 0).rgb * w12.x * w3.y;
    r += Picture.SampleLevel(Linear, float2(t3.x, t3.y), 0).rgb * w3.x * w3.y;
    return saturate(r);
}

float4 Ps(VsOut i) : SV_Target
{
    float3 pq = SampleBicubic(i.Uv);
    bool map = DstMaxPq < SrcMaxPq;
    if (!map && Sdr < 0.5) return float4(pq, 1);

    float3 nits = PqToNits(pq);
    if (map)
    {
        // On the brightest component, so the hue stays: scale the linear light by what the EETF does to it.
        float peak = max(max(nits.r, nits.g), nits.b);
        if (peak > 0)
        {
            float mapped = PqToNits(Eetf(NitsToPq(peak)).xxx).x;
            nits *= mapped / peak;
        }
    }
    if (Sdr < 0.5) return float4(NitsToPq3(nits), 1);

    // SDR: the display peak is SDR white; BT.2020 → BT.709, then gamma 2.2.
    float white = PqToNits(DstMaxPq.xxx).x;
    float3 l = nits / white;
    float3 r709 = float3(dot(float3(1.6605, -0.5876, -0.0728), l),
                         dot(float3(-0.1246, 1.1329, -0.0083), l),
                         dot(float3(-0.0182, -0.1006, 1.1187), l));
    return float4(pow(saturate(r709), 1 / 2.2), 1);
}
