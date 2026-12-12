namespace DVPlayer.Fel;

/// <summary>
/// The Dolby Vision composer as ETSI GS CCM 001 V1.1.1 defines it (clause 5.4), written from the specification's
/// pseudo-code in 64-bit integers: the base layer (BL) is mapped to the HDR signal by the RPU's polynomial and MMR
/// curves, and the enhancement layer (EL), up-sampled with the filters of annex B.3, is inverse quantized
/// (NLQ_LINEAR_DZ) and added to it. This is the reference the GPU composer (<see cref="GpuComposer"/>) is checked
/// against, and it computes the per-code tables the GPU composer reads.
/// </summary>
internal static class CcmComposer
{
    /// <summary>Clause 5.4.2.2. A sample at or past the last pivot takes the last piece (the pseudo-code would give
    /// one past it, which has no mapping; its input is clamped to the last pivot either way).</summary>
    public static int PivotIndex(Curve cv, int s)
    {
        int pieces = cv.Pivots.Length - 1;
        for (int idx = 0; idx < pieces; idx++)
            if (s < cv.Pivots[idx + 1]) return idx;
        return pieces - 1;
    }

    /// <summary>Clause 5.4.2.3.2: the polynomial mapping of the BL sample s (16-bit result).</summary>
    public static int MapPoly(ComposerMetadata m, Curve cv, int idx, int s)
    {
        s = Math.Clamp(s, cv.Pivots[0], cv.Pivots[^1]);
        var piece = cv.Pieces[idx];
        long ss = 1, vv = 0;
        int shift = 20; // 2 * (maximum BL_bit_depth)
        for (int i = 0; i <= piece.PolyOrder; i++)
        {
            vv += piece.Poly[i] * (ss << shift);
            ss *= s;
            shift -= m.BlBits;
        }
        if (vv < 0) vv = 0;
        long v = vv >> (4 + m.Denom);
        return v > 0xFFFF ? 0xFFFF : (int)v;
    }

    /// <summary>The terms tt[0..21] of clause 5.4.2.3.3 for the clamped samples s0 (down-sampled luma), s1, s2.</summary>
    public static void MmrTerms(int bl, long s0, long s1, long s2, Span<long> tt)
    {
        tt[0] = 1 << 20;
        tt[1] = s0 << (20 - bl);
        tt[2] = s1 << (20 - bl);
        tt[3] = s2 << (20 - bl);
        tt[4] = (s0 * s1) << (20 - 2 * bl);
        tt[5] = (s0 * s2) << (20 - 2 * bl);
        tt[6] = (s1 * s2) << (20 - 2 * bl);
        tt[7] = (tt[4] * tt[3]) >> 20;
        tt[8] = (s0 * s0) << (20 - 2 * bl);
        tt[9] = (s1 * s1) << (20 - 2 * bl);
        tt[10] = (s2 * s2) << (20 - 2 * bl);
        tt[11] = (tt[4] * tt[4]) >> 20;
        tt[12] = (tt[5] * tt[5]) >> 20;
        tt[13] = (tt[6] * tt[6]) >> 20;
        tt[14] = (tt[7] * tt[7]) >> 20;
        tt[15] = (tt[1] * tt[8]) >> 20;
        tt[16] = (tt[2] * tt[9]) >> 20;
        tt[17] = (tt[3] * tt[10]) >> 20;
        tt[18] = (tt[4] * tt[11]) >> 20;
        tt[19] = (tt[5] * tt[12]) >> 20;
        tt[20] = (tt[6] * tt[13]) >> 20;
        tt[21] = (tt[7] * tt[14]) >> 20;
    }

    /// <summary>Clause 5.4.2.3.3: the MMR mapping of a chroma sample with the given (already clamped) terms.</summary>
    public static int MapMmr(ComposerMetadata m, CurvePiece piece, ReadOnlySpan<long> tt)
    {
        long rr = piece.MmrConstant * tt[0];
        int cnt = 1;
        for (int i = 1; i <= piece.MmrOrder; i++)
            for (int j = 0; j < 7; j++)
                rr += piece.Mmr[i - 1, j] * tt[cnt++];
        if (rr < 0) rr = 0;
        long v = rr >> (4 + m.Denom);
        return v > 0xFFFF ? 0xFFFF : (int)v;
    }

    /// <summary>Clause 5.4.3.2 (NLQ_LINEAR_DZ): the inverse-quantized residual of EL sample e of component cmp.</summary>
    public static int Nlq(ComposerMetadata m, int cmp, int e)
    {
        var q = m.Nlq[cmp];
        long T = q.Threshold, S = q.Slope, R = q.HdrInMax;
        long rr = e - q.Offset;
        if (rr == 0) return 0;
        long sign = rr < 0 ? -1 : 1;
        rr <<= 1;
        rr -= sign;
        rr <<= 10 - m.ElBits;
        long dq = rr * S;
        long TT = (T << (10 - m.ElBits + 1)) * sign;
        dq += TT;
        long RR = R << (10 - m.ElBits + 1);
        if (dq > RR) dq = RR;
        else if (dq < -RR) dq = -RR;
        return (int)(dq >> (m.Denom - 5 - m.ElBits));
    }

    /// <summary>Clause 5.4.3.3: the output sample h from the mapped sample v and the residual r.</summary>
    public static int Output(ComposerMetadata m, long v, long r, bool residual)
    {
        int bits = m.HdrBits; // a PQ base layer (profile 7): out_bit_depth = hdr_bit_depth
        long h = v;
        if (residual) h += r;
        h += 1 << (15 - bits);
        h >>= 16 - bits;
        return (int)Math.Clamp(h, 0, (1 << bits) - 1);
    }

    /// <summary>The luma down-sampled to chroma sample (i, j) for the MMR mapping (clause 5.4.2.3.3), edges replicated.</summary>
    public static int DownsampledLuma(ReadOnlySpan<ushort> y, int w, int h, int i, int j)
    {
        int xa = Math.Clamp(2 * i - 1, 0, w - 1), xb = Math.Clamp(2 * i, 0, w - 1), xc = Math.Clamp(2 * i + 1, 0, w - 1);
        int r0 = Math.Clamp(2 * j, 0, h - 1) * w, r1 = Math.Clamp(2 * j + 1, 0, h - 1) * w;
        int a = (y[r0 + xa] + 2 * y[r0 + xb] + y[r0 + xc] + 2) >> 2;
        int b = (y[r1 + xa] + 2 * y[r1 + xb] + y[r1 + xc] + 2) >> 2;
        return (a + b + 1) >> 1;
    }

    private static int Clip(long v) => (int)Math.Clamp(v, 0, 0xFFFF);

    /// <summary>Annex B.3, vertical: a plane of w x h EL samples to w x 2h (luma or chroma filter), edges replicated.</summary>
    public static int[] UpsampleVertical(int[] y, int w, int h, bool luma)
    {
        var r = new int[w * 2 * h];
        for (int x = 0; x < w; x++)
        {
            int Y(int n) => y[Math.Clamp(n, 0, h - 1) * w + x];
            for (int n = 0; n < h; n++)
            {
                if (luma)
                {
                    r[(2 * n) * w + x] = Clip((-3L * Y(n - 2) + 29L * Y(n - 1) + 111L * Y(n) - 9L * Y(n + 1) + 64) >> 7);
                    r[(2 * n + 1) * w + x] = Clip((-9L * Y(n - 1) + 111L * Y(n) + 29L * Y(n + 1) - 3L * Y(n + 2) + 64) >> 7);
                }
                else
                {
                    r[(2 * n) * w + x] = Clip((64L * Y(n - 1) + 192L * Y(n) + 128) >> 8);
                    r[(2 * n + 1) * w + x] = Clip((192L * Y(n) + 64L * Y(n + 1) + 128) >> 8);
                }
            }
        }
        return r;
    }

    /// <summary>Annex B.2 / B.3, horizontal: w x h to 2w x h, edges replicated.</summary>
    public static int[] UpsampleHorizontal(int[] y, int w, int h)
    {
        var r = new int[2 * w * h];
        for (int row = 0; row < h; row++)
        {
            int o = row * w;
            int Y(int n) => y[o + Math.Clamp(n, 0, w - 1)];
            for (int n = 0; n < w; n++)
            {
                r[row * 2 * w + 2 * n] = Y(n);
                r[row * 2 * w + 2 * n + 1] = Clip((22L * Y(n - 3) + 94L * Y(n - 2) - 524L * Y(n - 1) + 2456L * Y(n) + 2456L * Y(n + 1)
                                                  - 524L * Y(n + 2) + 94L * Y(n + 3) + 22L * Y(n + 4) + 2048) >> 12);
            }
        }
        return r;
    }

    /// <summary>
    /// Composes one picture on the CPU. BL planes: luma w x h, chroma (w/2) x (h/2) (4:2:0), codes of BL_bit_depth.
    /// EL planes (or null): the BL's size or half of it, codes of EL_bit_depth. Returns the output planes h (luma,
    /// Cb, Cr) at the BL's resolution, codes of hdr_bit_depth.
    /// </summary>
    public static (ushort[] Y, ushort[] Cb, ushort[] Cr) Compose(ComposerMetadata m,
        ushort[] blY, ushort[] blCb, ushort[] blCr, int w, int h,
        ushort[]? elY, ushort[]? elCb, ushort[]? elCr, int elW, int elH)
    {
        int cw = (w + 1) / 2, ch = (h + 1) / 2;
        bool residual = !m.DisableResidual && elY != null;
        int[]? ey = null, eb = null, er = null;
        if (residual)
        {
            int[] Ints(ushort[] p) => Array.ConvertAll(p, v => (int)v);
            if (elW == w && elH == h) { ey = Ints(elY!); eb = Ints(elCb!); er = Ints(elCr!); }
            else
            {
                int ecw = (elW + 1) / 2, ech = (elH + 1) / 2;
                ey = Crop(UpsampleHorizontal(UpsampleVertical(Ints(elY!), elW, elH, true), elW, 2 * elH), 2 * elW, 2 * elH, w, h);
                eb = Crop(UpsampleHorizontal(UpsampleVertical(Ints(elCb!), ecw, ech, false), ecw, 2 * ech), 2 * ecw, 2 * ech, cw, ch);
                er = Crop(UpsampleHorizontal(UpsampleVertical(Ints(elCr!), ecw, ech, false), ecw, 2 * ech), 2 * ecw, 2 * ech, cw, ch);
            }
        }

        var outY = new ushort[w * h];
        var cvY = m.Curves[0];
        Parallel.For(0, h, j =>
        {
            for (int i = 0; i < w; i++)
            {
                int s = blY[j * w + i];
                int v = MapPoly(m, cvY, PivotIndex(cvY, s), s);
                int r = residual ? Nlq(m, 0, ey![j * w + i]) : 0;
                outY[j * w + i] = (ushort)Output(m, v, r, residual);
            }
        });

        var outCb = new ushort[cw * ch];
        var outCr = new ushort[cw * ch];
        Parallel.For(0, ch, j =>
        {
            Span<long> tt = stackalloc long[22];
            for (int i = 0; i < cw; i++)
            {
                int s0 = Math.Clamp(DownsampledLuma(blY, w, h, i, j), m.Curves[0].Pivots[0], m.Curves[0].Pivots[^1]);
                int s1 = blCb[j * cw + i], s2 = blCr[j * cw + i];
                int c1 = Math.Clamp(s1, m.Curves[1].Pivots[0], m.Curves[1].Pivots[^1]);
                int c2 = Math.Clamp(s2, m.Curves[2].Pivots[0], m.Curves[2].Pivots[^1]);
                bool termsReady = false;
                for (int cmp = 1; cmp <= 2; cmp++)
                {
                    var cv = m.Curves[cmp];
                    int s = cmp == 1 ? s1 : s2;
                    int idx = PivotIndex(cv, s);
                    var piece = cv.Pieces[idx];
                    int v;
                    if (piece.MappingIdc == 1)
                    {
                        if (!termsReady) { MmrTerms(m.BlBits, s0, c1, c2, tt); termsReady = true; }
                        v = MapMmr(m, piece, tt);
                    }
                    else v = MapPoly(m, cv, idx, s);
                    int r = residual ? Nlq(m, cmp, (cmp == 1 ? eb! : er!)[j * cw + i]) : 0;
                    (cmp == 1 ? outCb : outCr)[j * cw + i] = (ushort)Output(m, v, r, residual);
                }
            }
        });
        return (outY, outCb, outCr);
    }

    private static int[] Crop(int[] p, int pw, int ph, int w, int h)
    {
        if (pw == w && ph == h) return p;
        var r = new int[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++) r[y * w + x] = p[Math.Min(y, ph - 1) * pw + Math.Min(x, pw - 1)];
        return r;
    }
}
