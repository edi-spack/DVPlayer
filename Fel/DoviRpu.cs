using System.Runtime.InteropServices;

namespace DVPlayer.Fel;

/// <summary>
/// One piece of a component's mapping curve (ETSI GS CCM 001 V1.1.1, clause 5.3.3): a polynomial of order 1 or 2, or
/// for the chroma an MMR mapping of order 1 to 3. Coefficients are fixed point with coefficient_log2_denom fractional
/// bits, as the clause defines fp_poly_coef, fp_mmr_constant and fp_mmr_coef.
/// </summary>
internal sealed class CurvePiece
{
    public int MappingIdc;                 // 0 polynomial, 1 MMR
    public int PolyOrder;                  // 1 or 2
    public long[] Poly = new long[3];      // fp_poly_coef[0..order]
    public int MmrOrder;                   // 1 to 3
    public long MmrConstant;               // fp_mmr_constant
    public long[,] Mmr = new long[3, 7];   // fp_mmr_coef[order - 1][j]
}

internal sealed class Curve
{
    public int[] Pivots = Array.Empty<int>();     // pivot_value (accumulated, clause 5.3.2)
    public CurvePiece[] Pieces = Array.Empty<CurvePiece>();
}

/// <summary>NLQ_LINEAR_DZ parameters of one component (clause 5.3.4).</summary>
internal readonly record struct NlqParams(int Offset, long HdrInMax, long Slope, long Threshold);

/// <summary>The composing metadata of one picture: what the composer (clause 5.4) needs.</summary>
internal sealed class ComposerMetadata
{
    public int BlBits, ElBits, HdrBits, Denom;
    public bool DisableResidual;
    public int NlqMethod = -1;                     // 0 = NLQ_LINEAR_DZ, -1 = no NLQ (single layer)
    public Curve[] Curves = { new(), new(), new() };
    public NlqParams[] Nlq = new NlqParams[3];

    /// <summary>The base layer alone, as 12-bit: identity mappings and no residual (for pictures without usable metadata).</summary>
    public static ComposerMetadata Identity(int blBits = 10)
    {
        var m = new ComposerMetadata { BlBits = blBits, ElBits = 10, HdrBits = 12, Denom = 23, DisableResidual = true };
        for (int c = 0; c < 3; c++)
        {
            var piece = new CurvePiece { MappingIdc = 0, PolyOrder = 1 };
            piece.Poly[1] = 1L << m.Denom;
            m.Curves[c] = new Curve { Pivots = new[] { 0, (1 << blBits) - 1 }, Pieces = new[] { piece } };
        }
        return m;
    }

    /// <summary>Why the composer can't compose a picture with this metadata, or null if it can.</summary>
    public string? Unsupported()
    {
        if (BlBits is not (8 or 10)) return $"BL_bit_depth {BlBits}";
        if (HdrBits is not (10 or 12)) return $"hdr_bit_depth {HdrBits}";
        if (Denom < 1 || Denom > 32) return $"coefficient_log2_denom {Denom}";
        if (!DisableResidual)
        {
            if (ElBits is not (8 or 10)) return $"EL_bit_depth {ElBits}";
            if (NlqMethod != 0) return "the inverse quantization is not NLQ_LINEAR_DZ";
            if (Denom < ElBits + 5) return "coefficient_log2_denom is below EL_bit_depth + 5";
        }
        int max = (1 << BlBits) - 1;
        for (int c = 0; c < 3; c++)
        {
            var cv = Curves[c];
            if (cv.Pivots.Length < 2 || cv.Pivots.Length > 9) return $"{cv.Pivots.Length} pivots";
            for (int i = 0; i < cv.Pivots.Length; i++)
                if (cv.Pivots[i] > max || (i > 0 && cv.Pivots[i] < cv.Pivots[i - 1])) return "pivots that go down or past the base layer's codes";
            foreach (var p in cv.Pieces)
            {
                if (p.MappingIdc == 0 && p.PolyOrder is not (1 or 2)) return $"a polynomial of order {p.PolyOrder}";
                if (p.MappingIdc == 1 && (c == 0 || p.MmrOrder is < 1 or > 3)) return c == 0 ? "MMR on the luma" : $"MMR of order {p.MmrOrder}";
                if (p.MappingIdc is not (0 or 1)) return $"mapping_idc {p.MappingIdc}";
                // The GPU evaluates MMR with coefficients of up to 40 bits (with sign) exactly.
                if (Math.Abs(p.MmrConstant) >= 1L << 40) return "an MMR coefficient out of range";
                foreach (var v in p.Mmr) if (Math.Abs(v) >= 1L << 40) return "an MMR coefficient out of range";
                foreach (var v in p.Poly) if (Math.Abs(v) >= 1L << 40) return "a polynomial coefficient out of range";
            }
        }
        return null;
    }
}

/// <summary>The display management metadata of one picture that DV Player uses to show the composed picture.</summary>
internal sealed class DisplayMetadata
{
    /// <summary>ycc_to_rgb matrix (row major) and offsets, for a signal normalized as code / 2^bits.</summary>
    public double[] YccToRgb = new double[9];
    public double[] YccOffsets = new double[3];
    public int SignalColorSpace;             // 0 YCbCr, 1 RGB, 2 IPT
    public int SourceMinPq, SourceMaxPq;     // 12-bit PQ codes of the mastering display
    public int? L1Min, L1Max, L1Avg;         // 12-bit PQ codes of the shot
    public int? MasteringMaxNits, MaxCll, MaxFall; // level 6
}

/// <summary>
/// The level 1 metadata of one picture: the darkest, average and brightest pixel of its shot as 12-bit PQ codes,
/// whether a new scene starts with it, and the mastering display's peak (12-bit PQ).
/// </summary>
internal readonly record struct RpuLevel1(ushort Min, ushort Avg, ushort Max, bool SceneStart, ushort SourceMaxPq);

/// <summary>
/// Reads Dolby Vision RPUs with libdovi (quietvoid's dovi_tool library, MIT, the same dovi.dll the profile 7 → 8.1
/// conversion uses), through its C API: dovi_rpu_get_header, dovi_rpu_get_data_mapping and dovi_rpu_get_vdr_dm_data.
/// </summary>
internal static unsafe class DoviRpu
{
    private static readonly object Gate = new();
    private static bool _tried, _loaded;
    private static delegate* unmanaged<byte*, nuint, IntPtr> _parse;
    private static delegate* unmanaged<byte*, nuint, IntPtr> _parseObu; // AV1 (profile 10); null in an older libdovi
    private static delegate* unmanaged<IntPtr, IntPtr> _error;
    private static delegate* unmanaged<IntPtr, void> _free;
    private static delegate* unmanaged<IntPtr, Header*> _header;
    private static delegate* unmanaged<Header*, void> _freeHeader;
    private static delegate* unmanaged<IntPtr, Mapping*> _mapping;
    private static delegate* unmanaged<Mapping*, void> _freeMapping;
    private static delegate* unmanaged<IntPtr, VdrDm*> _dm;
    private static delegate* unmanaged<VdrDm*, void> _freeDm;

    // The structures of libdovi 3.x's C API (dolby_vision/src/c_structs), field by field.
    [StructLayout(LayoutKind.Sequential)] private struct U16Data { public ushort* Data; public nuint Len; }
    [StructLayout(LayoutKind.Sequential)] private struct U8Data { public byte* Data; public nuint Len; }
    [StructLayout(LayoutKind.Sequential)] private struct U64Data { public ulong* Data; public nuint Len; }
    [StructLayout(LayoutKind.Sequential)] private struct I64Data { public long* Data; public nuint Len; }
    [StructLayout(LayoutKind.Sequential)] private struct U64Data2D { public U64Data** List; public nuint Len; }
    [StructLayout(LayoutKind.Sequential)] private struct I64Data2D { public I64Data** List; public nuint Len; }
    [StructLayout(LayoutKind.Sequential)] private struct U64Data3D { public U64Data2D** List; public nuint Len; }
    [StructLayout(LayoutKind.Sequential)] private struct I64Data3D { public I64Data2D** List; public nuint Len; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public byte GuessedProfile;
        public IntPtr ElType;
        public byte RpuNalPrefix, RpuType;
        public ushort RpuFormat;
        public byte VdrRpuProfile, VdrRpuLevel;
        [MarshalAs(UnmanagedType.U1)] public bool VdrSeqInfoPresent, ChromaResamplingExplicitFilter;
        public byte CoefficientDataType;
        public ulong CoefficientLog2Denom;
        public byte VdrRpuNormalizedIdc;
        [MarshalAs(UnmanagedType.U1)] public bool BlVideoFullRange;
        public ulong BlBitDepthMinus8, ElBitDepthMinus8, VdrBitDepthMinus8;
        [MarshalAs(UnmanagedType.U1)] public bool SpatialResamplingFilter;
        public byte ReservedZero3Bits;
        [MarshalAs(UnmanagedType.U1)] public bool ElSpatialResamplingFilter, DisableResidual, VdrDmMetadataPresent, UsePrevVdrRpu;
        public ulong PrevVdrRpuId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReshapingCurve
    {
        public ulong NumPivotsMinus2;
        public U16Data Pivots;
        public byte MappingIdc;
        public Polynomial* Polynomial;
        public Mmr* Mmr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Polynomial
    {
        public U64Data PolyOrderMinus1;
        public U8Data LinearInterpFlag;
        public I64Data2D PolyCoefInt;
        public U64Data2D PolyCoef;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mmr
    {
        public U8Data MmrOrderMinus1;
        public I64Data MmrConstantInt;
        public U64Data MmrConstant;
        public I64Data3D MmrCoefInt;
        public U64Data3D MmrCoef;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mapping
    {
        public ulong VdrRpuId, MappingColorSpace, MappingChromaFormatIdc, NumXPartitionsMinus1, NumYPartitionsMinus1;
        public ReshapingCurve Curve0, Curve1, Curve2;
        public int NlqMethodIdc, NlqNumPivotsMinus2;
        public U16Data NlqPredPivotValue;
        public Nlq* Nlq;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Nlq
    {
        public fixed ushort Offset[3];
        public fixed ulong VdrInMaxInt[3];
        public fixed ulong VdrInMax[3];
        public fixed ulong SlopeInt[3];
        public fixed ulong Slope[3];
        public fixed ulong ThresholdInt[3];
        public fixed ulong Threshold[3];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VdrDm
    {
        [MarshalAs(UnmanagedType.U1)] public bool Compressed;
        public ulong AffectedDmMetadataId, CurrentDmMetadataId, SceneRefreshFlag;
        public fixed short YccToRgb[9];
        public fixed uint YccOffset[3];
        public fixed short RgbToLms[9];
        public ushort SignalEotf, SignalEotfParam0, SignalEotfParam1;
        public uint SignalEotfParam2;
        public byte SignalBitDepth, SignalColorSpace, SignalChromaFormat, SignalFullRange;
        public ushort SourceMinPq, SourceMaxPq, SourceDiagonal;
        public DmData Dm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlockList { public IntPtr List; public nuint Len; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DmData
    {
        public ulong NumExtBlocks;
        public ushort* Level1;          // min_pq, max_pq, avg_pq
        public BlockList Level2;
        public IntPtr Level3, Level4, Level5;
        public ushort* Level6;          // max/min mastering luminance, MaxCLL, MaxFALL
        public BlockList Level8;
        public IntPtr Level9;
        public BlockList Level10;
        public IntPtr Level11, Level254, Level255, Level253;
    }

    public static string Folder { get; set; } = Path.Combine(AppContext.BaseDirectory, "dovi");

    public static bool Available
    {
        get
        {
            lock (Gate)
            {
                if (_tried) return _loaded;
                _tried = true;
                try
                {
                    var lib = NativeLibrary.Load(Path.Combine(Folder, "dovi.dll"));
                    _parse = (delegate* unmanaged<byte*, nuint, IntPtr>)NativeLibrary.GetExport(lib, "dovi_parse_unspec62_nalu");
                    _error = (delegate* unmanaged<IntPtr, IntPtr>)NativeLibrary.GetExport(lib, "dovi_rpu_get_error");
                    _free = (delegate* unmanaged<IntPtr, void>)NativeLibrary.GetExport(lib, "dovi_rpu_free");
                    _header = (delegate* unmanaged<IntPtr, Header*>)NativeLibrary.GetExport(lib, "dovi_rpu_get_header");
                    _freeHeader = (delegate* unmanaged<Header*, void>)NativeLibrary.GetExport(lib, "dovi_rpu_free_header");
                    _mapping = (delegate* unmanaged<IntPtr, Mapping*>)NativeLibrary.GetExport(lib, "dovi_rpu_get_data_mapping");
                    _freeMapping = (delegate* unmanaged<Mapping*, void>)NativeLibrary.GetExport(lib, "dovi_rpu_free_data_mapping");
                    _dm = (delegate* unmanaged<IntPtr, VdrDm*>)NativeLibrary.GetExport(lib, "dovi_rpu_get_vdr_dm_data");
                    _freeDm = (delegate* unmanaged<VdrDm*, void>)NativeLibrary.GetExport(lib, "dovi_rpu_free_vdr_dm_data");
                    if (NativeLibrary.TryGetExport(lib, "dovi_parse_itu_t35_dovi_metadata_obu", out var obu))
                        _parseObu = (delegate* unmanaged<byte*, nuint, IntPtr>)obu;
                    _loaded = true;
                }
                catch (Exception ex)
                {
                    AppLog.Write($"libdovi not available for the composer: {ex.Message}");
                }
                return _loaded;
            }
        }
    }

    /// <summary>
    /// Parses an RPU NAL unit (type 62, from its NAL header on). Returns false (with the reason) if it can't be read.
    /// <paramref name="composer"/> is null if the RPU reuses an earlier one's mapping (use_prev_vdr_rpu_flag), and
    /// <paramref name="display"/> if it has no display management metadata.
    /// </summary>
    public static bool Parse(ReadOnlySpan<byte> nal, out ComposerMetadata? composer, out DisplayMetadata? display, out string? elType, out string error) =>
        Parse(nal, av1: false, out composer, out display, out elType, out error);

    /// <summary>True if this libdovi reads the RPUs of AV1 (Dolby Vision profile 10).</summary>
    public static bool ReadsAv1 => Available && _parseObu != null;

    /// <summary>
    /// Parses the RPU of an AV1 frame: the payload of an ITU-T T.35 metadata OBU, from its country code (0xB5) on.
    /// Otherwise as <see cref="Parse(ReadOnlySpan{byte}, out ComposerMetadata?, out DisplayMetadata?, out string?, out string)"/>.
    /// </summary>
    public static bool ParseAv1(ReadOnlySpan<byte> t35, out ComposerMetadata? composer, out DisplayMetadata? display, out string error) =>
        Parse(t35, av1: true, out composer, out display, out _, out error);

    private static bool Parse(ReadOnlySpan<byte> data, bool av1, out ComposerMetadata? composer, out DisplayMetadata? display, out string? elType, out string error)
    {
        composer = null;
        display = null;
        elType = null;
        error = "";
        if (!Available) { error = "libdovi is not available"; return false; }
        if (av1 && _parseObu == null) { error = "this libdovi does not read AV1 RPUs"; return false; }
        IntPtr rpu;
        fixed (byte* b = data) rpu = av1 ? _parseObu(b, (nuint)data.Length) : _parse(b, (nuint)data.Length);
        if (rpu == IntPtr.Zero) { error = "libdovi returned nothing"; return false; }
        try
        {
            if (_error(rpu) is var e && e != IntPtr.Zero) { error = Marshal.PtrToStringUTF8(e) ?? "unknown error"; return false; }
            Header* h = _header(rpu);
            if (h == null) { error = "no RPU header"; return false; }
            bool usePrevious;
            try
            {
                if (h->ElType != IntPtr.Zero) elType = Marshal.PtrToStringAnsi(h->ElType);
                if (h->CoefficientDataType != 0) { error = "floating-point composing coefficients"; return false; }
                usePrevious = h->UsePrevVdrRpu;
                if (!usePrevious)
                {
                    composer = new ComposerMetadata
                    {
                        BlBits = (int)h->BlBitDepthMinus8 + 8,
                        ElBits = (int)h->ElBitDepthMinus8 + 8,
                        HdrBits = (int)h->VdrBitDepthMinus8 + 8,
                        Denom = (int)h->CoefficientLog2Denom,
                        DisableResidual = h->DisableResidual,
                    };
                }
            }
            finally { _freeHeader(h); }

            if (composer != null)
            {
                Mapping* m = _mapping(rpu);
                if (m == null) { error = "no mapping"; return false; }
                try
                {
                    if (m->NumXPartitionsMinus1 != 0 || m->NumYPartitionsMinus1 != 0) { error = "partitioned mapping"; return false; }
                    if (!ReadCurve(&m->Curve0, composer.Denom, out composer.Curves[0], out error)
                        || !ReadCurve(&m->Curve1, composer.Denom, out composer.Curves[1], out error)
                        || !ReadCurve(&m->Curve2, composer.Denom, out composer.Curves[2], out error)) return false;
                    composer.NlqMethod = m->NlqMethodIdc;
                    if (m->Nlq != null)
                    {
                        Nlq* q = m->Nlq;
                        int d = composer.Denom;
                        for (int c = 0; c < 3; c++)
                            composer.Nlq[c] = new NlqParams(q->Offset[c],
                                Fixed((long)q->VdrInMaxInt[c], q->VdrInMax[c], d),
                                Fixed((long)q->SlopeInt[c], q->Slope[c], d),
                                Fixed((long)q->ThresholdInt[c], q->Threshold[c], d));
                    }
                    else if (!composer.DisableResidual)
                    {
                        // No NLQ (a single-layer RPU): nothing to add.
                        composer.DisableResidual = true;
                    }
                }
                finally { _freeMapping(m); }
            }

            VdrDm* dm = _dm(rpu);
            if (dm != null)
            {
                try
                {
                    var dmd = new DisplayMetadata
                    {
                        SignalColorSpace = dm->SignalColorSpace,
                        SourceMinPq = dm->SourceMinPq,
                        SourceMaxPq = dm->SourceMaxPq,
                    };
                    for (int i = 0; i < 9; i++) dmd.YccToRgb[i] = dm->YccToRgb[i] / 8192.0;
                    for (int i = 0; i < 3; i++) dmd.YccOffsets[i] = dm->YccOffset[i] / (double)(1 << 28);
                    if (dm->Dm.Level1 != null) { dmd.L1Min = dm->Dm.Level1[0]; dmd.L1Max = dm->Dm.Level1[1]; dmd.L1Avg = dm->Dm.Level1[2]; }
                    if (dm->Dm.Level6 != null) { dmd.MasteringMaxNits = dm->Dm.Level6[0]; dmd.MaxCll = dm->Dm.Level6[2]; dmd.MaxFall = dm->Dm.Level6[3]; }
                    display = dmd;
                }
                finally { _freeDm(dm); }
            }
            return true;
        }
        finally { _free(rpu); }
    }

    /// <summary>
    /// Reads only the brightness metadata of an RPU (an HEVC NAL unit of type 62, or with <paramref name="av1"/> the
    /// T.35 payload of an AV1 metadata OBU): level 1 and the scene refresh flag, without the composing metadata.
    /// False if the RPU can't be read or has no level 1.
    /// </summary>
    public static bool ReadLevel1(ReadOnlySpan<byte> data, bool av1, out RpuLevel1 level1)
    {
        level1 = default;
        if (!Available || (av1 && _parseObu == null)) return false;
        IntPtr rpu;
        fixed (byte* b = data) rpu = av1 ? _parseObu(b, (nuint)data.Length) : _parse(b, (nuint)data.Length);
        if (rpu == IntPtr.Zero) return false;
        try
        {
            if (_error(rpu) != IntPtr.Zero) return false;
            VdrDm* dm = _dm(rpu);
            if (dm == null) return false;
            try
            {
                if (dm->Dm.Level1 == null) return false;
                level1 = new RpuLevel1(dm->Dm.Level1[0], dm->Dm.Level1[2], dm->Dm.Level1[1], dm->SceneRefreshFlag != 0, dm->SourceMaxPq);
                return true;
            }
            finally { _freeDm(dm); }
        }
        finally { _free(rpu); }
    }

    /// <summary>(integer &lt;&lt; denom) + fraction, as clause 5.3.3 builds every fixed-point coefficient.</summary>
    private static long Fixed(long integer, ulong fraction, int denom) => (integer << denom) + (long)fraction;

    private static bool ReadCurve(ReshapingCurve* c, int denom, out Curve curve, out string error)
    {
        curve = new Curve();
        error = "";
        int n = (int)c->NumPivotsMinus2 + 2;
        if ((int)c->Pivots.Len != n) { error = "pivot count mismatch"; return false; }
        // libdovi keeps the coded values (pred_pivot_value); clause 5.3.2 accumulates them.
        curve.Pivots = new int[n];
        int acc = 0;
        for (int i = 0; i < n; i++) curve.Pivots[i] = acc += c->Pivots.Data[i];
        curve.Pieces = new CurvePiece[n - 1];
        // libdovi keeps one mapping_idc per component (the last piece's) and the polynomial and MMR pieces in lists
        // of their own: with both kinds in one component, which piece is which is lost.
        if (c->Polynomial != null && c->Mmr != null) { error = "a component mixes polynomial and MMR pieces"; return false; }
        int idc = c->Mmr != null ? 1 : 0;
        for (int i = 0; i < n - 1; i++)
        {
            var piece = new CurvePiece { MappingIdc = idc };
            if (idc == 0)
            {
                Polynomial* p = c->Polynomial;
                if (p == null || (int)p->PolyOrderMinus1.Len <= i) { error = "missing polynomial"; return false; }
                if (p->LinearInterpFlag.Len > (nuint)i && p->LinearInterpFlag.Data[i] != 0) { error = "linear interpolation"; return false; }
                piece.PolyOrder = (int)p->PolyOrderMinus1.Data[i] + 1;
                I64Data* ints = p->PolyCoefInt.List[i];
                U64Data* fracs = p->PolyCoef.List[i];
                for (int k = 0; k <= piece.PolyOrder && k < 3 && k < (int)ints->Len; k++)
                    piece.Poly[k] = Fixed(ints->Data[k], fracs->Data[k], denom);
            }
            else
            {
                Mmr* m = c->Mmr;
                if (m == null || (int)m->MmrOrderMinus1.Len <= i) { error = "missing MMR"; return false; }
                piece.MmrOrder = m->MmrOrderMinus1.Data[i] + 1;
                piece.MmrConstant = Fixed(m->MmrConstantInt.Data[i], m->MmrConstant.Data[i], denom);
                I64Data2D* ints = m->MmrCoefInt.List[i];
                U64Data2D* fracs = m->MmrCoef.List[i];
                for (int o = 0; o < piece.MmrOrder && o < (int)ints->Len; o++)
                    for (int j = 0; j < 7 && j < (int)ints->List[o]->Len; j++)
                        piece.Mmr[o, j] = Fixed(ints->List[o]->Data[j], fracs->List[o]->Data[j], denom);
            }
            curve.Pieces[i] = piece;
        }
        return true;
    }
}
