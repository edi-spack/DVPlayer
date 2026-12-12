// The Dolby Vision composer of ETSI GS CCM 001 V1.1.1 (clause 5.4) on the GPU, in integers, as CcmComposer.cs
// computes it on the CPU. The base layer (BL) and enhancement layer (EL) are P010 textures read as raw 16-bit codes.
//
//  ElVerticalLuma / ElVerticalChroma   annex B.3, vertical pass of the EL (half the BL's size) to the BL's height
//  ComposeLuma                         per luma sample: polynomial mapping (table) + NLQ residual (table), clause 5.4.3.3
//  ComposeChroma                       per chroma sample: MMR (exact) or polynomial mapping + NLQ residual
//  ToRgb                               the composed YCbCr (4:2:0) to R'G'B' with the RPU's matrix, for display

cbuffer Params : register(b0)
{
    int2 BlSize;        // BL luma samples
    int2 ElSize;        // EL picture (luma samples)
    int HdrBits;
    int BlBits;
    int Residual;       // 1: add the inverse-quantized EL
    int ElRatio;        // 1: the EL has the BL's size, 2: half of it
    int MmrShift;       // 4 + coefficient_log2_denom
    int BlShift;        // 16 - BL_bit_depth: P010 holds the code in its high bits
    int ElShift;
    int Pad0;
    int4 PivotLo;       // pivot_value[cmp][0]
    int4 PivotHi;       // pivot_value[cmp][last]
    int4 Pieces;        // .y .z: pieces of Cb and Cr
    int4 MmrMask;       // .y .z: bit i set when piece i of Cb / Cr is an MMR mapping
    int4 Interior[2][2];// the interior pivots of Cb and Cr: piece = number of them <= s
    int4 Order[2][2];   // MMR order of each piece of Cb and Cr
    int4 Coef[2][8][22];// MMR coefficient of each term: (C & 0xFFFF, (C >> 16) & 0xFFFF, C >> 32), C fixed point
    // ToRgb
    float4 Matrix0;     // ycc_to_rgb rows (xyz)
    float4 Matrix1;
    float4 Matrix2;
    float4 Offsets;     // ycc_to_rgb offsets (xyz), of a signal normalized as code / 2^HdrBits
    float4 ChromaSite;  // where a chroma sample sits, in luma samples from the even column / row (xy)
};

Texture2D<uint> BlY : register(t0);
Texture2D<uint2> BlC : register(t1);
Texture2D<uint> ElY : register(t2);
Texture2D<uint2> ElC : register(t3);
Texture2D<int> Lut : register(t4);        // rows 0-2 polynomial mapping of BL code s; rows 3-5 NLQ of EL code e
Texture2D<uint> ElVY : register(t5);      // vertical pass outputs
Texture2D<uint2> ElVC : register(t6);
Texture2D<uint> OutYIn : register(t7);    // composed planes, for ToRgb
Texture2D<uint2> OutCIn : register(t8);

RWTexture2D<uint> OutY : register(u0);
RWTexture2D<uint2> OutC : register(u1);
RWTexture2D<uint> ElVYOut : register(u2);
RWTexture2D<uint2> ElVCOut : register(u3);
RWTexture2D<unorm float4> Rgb : register(u4);

static const int LutWidth = 2048;

int Clip16(int v) { return clamp(v, 0, 65535); }

// Annex B.3, vertical, luma: output row y of the EL column x (EL rows 0..ElSize.y-1, replicated past the edges).
[numthreads(16, 16, 1)]
void ElVerticalLuma(uint3 id : SV_DispatchThreadID)
{
    int x = id.x, y = id.y;
    if (x >= ElSize.x || y >= BlSize.y) return;
    int last = ElSize.y - 1, n = y >> 1;
    int a = ElY.Load(int3(x, clamp(n - 2, 0, last), 0)) >> ElShift;
    int b = ElY.Load(int3(x, clamp(n - 1, 0, last), 0)) >> ElShift;
    int c = ElY.Load(int3(x, clamp(n, 0, last), 0)) >> ElShift;
    int d = ElY.Load(int3(x, clamp(n + 1, 0, last), 0)) >> ElShift;
    int f = ElY.Load(int3(x, clamp(n + 2, 0, last), 0)) >> ElShift;
    int v = (y & 1) ? ((-9 * b + 111 * c + 29 * d - 3 * f + 64) >> 7)
                    : ((-3 * a + 29 * b + 111 * c - 9 * d + 64) >> 7);
    ElVYOut[int2(x, y)] = Clip16(v);
}

// Annex B.3, vertical, chroma (both components).
[numthreads(16, 16, 1)]
void ElVerticalChroma(uint3 id : SV_DispatchThreadID)
{
    int x = id.x, y = id.y;
    int ecw = (ElSize.x + 1) >> 1, ech = (ElSize.y + 1) >> 1, ch = (BlSize.y + 1) >> 1;
    if (x >= ecw || y >= ch) return;
    int last = ech - 1, n = y >> 1;
    int2 b = (int2)(ElC.Load(int3(x, clamp(n - 1, 0, last), 0)) >> ElShift);
    int2 c = (int2)(ElC.Load(int3(x, clamp(n, 0, last), 0)) >> ElShift);
    int2 d = (int2)(ElC.Load(int3(x, clamp(n + 1, 0, last), 0)) >> ElShift);
    int2 v = (y & 1) ? ((192 * c + 64 * d + 128) >> 8) : ((64 * b + 192 * c + 128) >> 8);
    ElVCOut[int2(x, y)] = uint2(Clip16(v.x), Clip16(v.y));
}

// Annex B.2 / B.3, horizontal: the up-sampled EL at column x of a row of the vertical pass (last: its last column).
int HorizontalY(int x, int y, int last)
{
    int n = x >> 1;
    if ((x & 1) == 0) return ElVY.Load(int3(clamp(n, 0, last), y, 0));
    int s = 22 * (int)ElVY.Load(int3(clamp(n - 3, 0, last), y, 0)) + 94 * (int)ElVY.Load(int3(clamp(n - 2, 0, last), y, 0))
          - 524 * (int)ElVY.Load(int3(clamp(n - 1, 0, last), y, 0)) + 2456 * (int)ElVY.Load(int3(clamp(n, 0, last), y, 0))
          + 2456 * (int)ElVY.Load(int3(clamp(n + 1, 0, last), y, 0)) - 524 * (int)ElVY.Load(int3(clamp(n + 2, 0, last), y, 0))
          + 94 * (int)ElVY.Load(int3(clamp(n + 3, 0, last), y, 0)) + 22 * (int)ElVY.Load(int3(clamp(n + 4, 0, last), y, 0));
    return Clip16((s + 2048) >> 12);
}

int2 HorizontalC(int x, int y, int last)
{
    int n = x >> 1;
    if ((x & 1) == 0) return (int2)ElVC.Load(int3(clamp(n, 0, last), y, 0));
    int2 s = 22 * (int2)ElVC.Load(int3(clamp(n - 3, 0, last), y, 0)) + 94 * (int2)ElVC.Load(int3(clamp(n - 2, 0, last), y, 0))
           - 524 * (int2)ElVC.Load(int3(clamp(n - 1, 0, last), y, 0)) + 2456 * (int2)ElVC.Load(int3(clamp(n, 0, last), y, 0))
           + 2456 * (int2)ElVC.Load(int3(clamp(n + 1, 0, last), y, 0)) - 524 * (int2)ElVC.Load(int3(clamp(n + 2, 0, last), y, 0))
           + 94 * (int2)ElVC.Load(int3(clamp(n + 3, 0, last), y, 0)) + 22 * (int2)ElVC.Load(int3(clamp(n + 4, 0, last), y, 0));
    s = (s + 2048) >> 12;
    return int2(Clip16(s.x), Clip16(s.y));
}

int Nlq(int cmp, int e) { return Lut.Load(int3(clamp(e, 0, LutWidth - 1), 3 + cmp, 0)); }

// Clause 5.4.3.3
uint Output(int v)
{
    int h = (v + (1 << (15 - HdrBits))) >> (16 - HdrBits);
    return (uint)clamp(h, 0, (1 << HdrBits) - 1);
}

[numthreads(16, 16, 1)]
void ComposeLuma(uint3 id : SV_DispatchThreadID)
{
    int x = id.x, y = id.y;
    if (x >= BlSize.x || y >= BlSize.y) return;
    int s = BlY.Load(int3(x, y, 0)) >> BlShift;
    int v = Lut.Load(int3(s, 0, 0));
    if (Residual)
    {
        int e = ElRatio == 2 ? HorizontalY(x, y, ElSize.x - 1) : (int)(ElY.Load(int3(x, y, 0)) >> ElShift);
        v += Nlq(0, e);
    }
    OutY[int2(x, y)] = Output(v);
}

// (a * b) >> 20 for a, b <= 2^20, exactly in 32 bits: a * (b >> 10) and a * (b & 1023) are below 2^31.
uint Mul20(uint a, uint b) { return (a * (b >> 10) + ((a * (b & 1023u)) >> 10)) >> 10; }

// Adds x << s (0 < s < 32) to the 64-bit value (lo, hi).
void Add64(inout uint lo, inout uint hi, uint x, uint s)
{
    uint add = x << s;
    uint sum = lo + add;
    hi += (x >> (32 - s)) + (sum < lo ? 1u : 0u);
    lo = sum;
}

// Clause 5.4.2.3.3: sum of C_k tt[k] >> (4 + denom), clamped to 0..0xFFFF, with the 64-bit sum built from 16-bit
// limbs of the coefficients and 11-bit limbs of the terms (each partial sum fits 32 bits).
int Mmr(int ci, int piece, uint tt[22])
{
    int terms = 1 + 7 * Order[ci][piece >> 2][piece & 3];
    uint a00 = 0, a01 = 0, a10 = 0, a11 = 0;
    int a20 = 0, a21 = 0;
    [loop] for (int k = 0; k < terms; k++)
    {
        int4 c = Coef[ci][piece][k];
        uint t0 = tt[k] & 2047u, t1 = tt[k] >> 11;
        a00 += (uint)c.x * t0;
        a01 += (uint)c.x * t1;
        a10 += (uint)c.y * t0;
        a11 += (uint)c.y * t1;
        a20 += c.z * (int)t0;
        a21 += c.z * (int)t1;
    }
    uint lo = a00, hi = 0;
    Add64(lo, hi, a01, 11);
    Add64(lo, hi, a10, 16);
    Add64(lo, hi, a11, 27);
    hi += (uint)a20;
    hi += (uint)a21 << 11;
    if ((hi >> 31) != 0) return 0;                  // negative: rr = 0
    uint s = (uint)MmrShift, vlo, vhi;
    if (s >= 32) { vlo = hi >> (s - 32); vhi = 0; }
    else { vlo = (lo >> s) | (hi << (32 - s)); vhi = hi >> s; }
    return (vhi != 0 || vlo > 0xFFFFu) ? 0xFFFF : (int)vlo;
}

[numthreads(16, 16, 1)]
void ComposeChroma(uint3 id : SV_DispatchThreadID)
{
    int x = id.x, y = id.y;
    int cw = (BlSize.x + 1) >> 1, ch = (BlSize.y + 1) >> 1;
    if (x >= cw || y >= ch) return;

    // The luma down-sampled to this chroma sample (clause 5.4.2.3.3), edges replicated.
    int xa = clamp(2 * x - 1, 0, BlSize.x - 1), xb = clamp(2 * x, 0, BlSize.x - 1), xc = clamp(2 * x + 1, 0, BlSize.x - 1);
    int r0 = clamp(2 * y, 0, BlSize.y - 1), r1 = clamp(2 * y + 1, 0, BlSize.y - 1);
    int da = ((int)(BlY.Load(int3(xa, r0, 0)) >> BlShift) + 2 * (int)(BlY.Load(int3(xb, r0, 0)) >> BlShift)
            + (int)(BlY.Load(int3(xc, r0, 0)) >> BlShift) + 2) >> 2;
    int db = ((int)(BlY.Load(int3(xa, r1, 0)) >> BlShift) + 2 * (int)(BlY.Load(int3(xb, r1, 0)) >> BlShift)
            + (int)(BlY.Load(int3(xc, r1, 0)) >> BlShift) + 2) >> 2;
    int s0 = (da + db + 1) >> 1;
    int2 sc = (int2)(BlC.Load(int3(x, y, 0)) >> BlShift);

    uint3 u = (uint3)clamp(int3(s0, sc), PivotLo.xyz, PivotHi.xyz);
    uint tt[22];
    uint sh1 = 20 - BlBits, sh2 = 20 - 2 * BlBits;
    tt[0] = 1u << 20;
    tt[1] = u.x << sh1; tt[2] = u.y << sh1; tt[3] = u.z << sh1;
    tt[4] = (u.x * u.y) << sh2; tt[5] = (u.x * u.z) << sh2; tt[6] = (u.y * u.z) << sh2;
    tt[7] = Mul20(tt[4], tt[3]);
    tt[8] = (u.x * u.x) << sh2; tt[9] = (u.y * u.y) << sh2; tt[10] = (u.z * u.z) << sh2;
    tt[11] = Mul20(tt[4], tt[4]); tt[12] = Mul20(tt[5], tt[5]); tt[13] = Mul20(tt[6], tt[6]); tt[14] = Mul20(tt[7], tt[7]);
    tt[15] = Mul20(tt[1], tt[8]); tt[16] = Mul20(tt[2], tt[9]); tt[17] = Mul20(tt[3], tt[10]);
    tt[18] = Mul20(tt[4], tt[11]); tt[19] = Mul20(tt[5], tt[12]); tt[20] = Mul20(tt[6], tt[13]); tt[21] = Mul20(tt[7], tt[14]);

    int2 v;
    [unroll] for (int ci = 0; ci < 2; ci++)
    {
        int s = sc[ci];
        int piece = 0;
        int interior = (ci == 0 ? Pieces.y : Pieces.z) - 1;
        [loop] for (int i = 0; i < interior; i++) piece += s >= Interior[ci][i >> 2][i & 3] ? 1 : 0;
        int mask = ci == 0 ? MmrMask.y : MmrMask.z;
        [branch] if ((mask >> piece) & 1) v[ci] = Mmr(ci, piece, tt);
        else v[ci] = Lut.Load(int3(s, 1 + ci, 0));
    }
    if (Residual)
    {
        int2 e = ElRatio == 2 ? HorizontalC(x, y, ((ElSize.x + 1) >> 1) - 1) : (int2)(ElC.Load(int3(x, y, 0)) >> ElShift);
        v += int2(Nlq(1, e.x), Nlq(2, e.y));
    }
    OutC[int2(x, y)] = uint2(Output(v.x), Output(v.y));
}

// The composed picture (4:2:0) to full-resolution R'G'B' (PQ, BT.2020) with the RPU's ycc_to_rgb matrix and
// offsets. The chroma is up-sampled with a Catmull-Rom filter in both directions, from where the stream says its
// chroma samples sit (ChromaSite: H.273 chroma sample location type).
float4 CatmullRomWeights(float t)
{
    float t2 = t * t, t3 = t2 * t;
    return 0.5 * float4(-t3 + 2 * t2 - t, 3 * t3 - 5 * t2 + 2, -3 * t3 + 4 * t2 + t, t3 - t2);
}

[numthreads(16, 16, 1)]
void ToRgb(uint3 id : SV_DispatchThreadID)
{
    int x = id.x, y = id.y;
    if (x >= BlSize.x || y >= BlSize.y) return;
    int cw = (BlSize.x + 1) >> 1, ch = (BlSize.y + 1) >> 1;
    // This pixel in chroma sample units: chroma sample n sits at luma 2n + ChromaSite.
    float2 c = (float2(x, y) - ChromaSite.xy) * 0.5;
    float2 b = floor(c);
    float4 wx = CatmullRomWeights(c.x - b.x), wy = CatmullRomWeights(c.y - b.y);
    float2 sum = 0;
    [unroll] for (int j = 0; j < 4; j++)
    {
        int cy = clamp((int)b.y - 1 + j, 0, ch - 1);
        float2 row = 0;
        [unroll] for (int i = 0; i < 4; i++)
            row += wx[i] * (float2)OutCIn.Load(int3(clamp((int)b.x - 1 + i, 0, cw - 1), cy, 0));
        sum += wy[j] * row;
    }
    float scale = 1.0 / (1 << HdrBits);
    float3 ycc = float3((float)OutYIn.Load(int3(x, y, 0)), sum) * scale - Offsets.xyz;
    float3 rgb = float3(dot(Matrix0.xyz, ycc), dot(Matrix1.xyz, ycc), dot(Matrix2.xyz, ycc));
    Rgb[int2(x, y)] = float4(saturate(rgb), 1);
}
