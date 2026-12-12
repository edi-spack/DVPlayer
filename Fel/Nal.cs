namespace DVPlayer.Fel;

/// <summary>HEVC NAL unit helpers for Dolby Vision profile 7.</summary>
internal static class Nal
{
    public const int Rpu = 62;             // UNSPEC62: the Dolby Vision RPU
    public const int EnhancementLayer = 63; // UNSPEC63: wraps one NAL unit of the enhancement layer
    public const int PrefixSei = 39;

    public static int Type(byte header0) => (header0 >> 1) & 63;

    /// <summary>The NAL units (header included) of a length-prefixed access unit.</summary>
    public static IEnumerable<(int Offset, int Length)> Units(byte[] buf, int offset, int length, int lengthSize)
    {
        int p = offset, end = offset + length;
        while (p + lengthSize <= end)
        {
            int n = 0;
            for (int k = 0; k < lengthSize; k++) n = (n << 8) | buf[p + k];
            int nal = p + lengthSize;
            if (n <= 0 || nal + n > end) yield break;
            yield return (nal, n);
            p = nal + n;
        }
    }

    /// <summary>The parameter sets (VPS, SPS, PPS and any SEI) of an HEVC decoder configuration record (hvcC).</summary>
    public static List<byte[]> ParameterSets(byte[]? hvcc)
    {
        var list = new List<byte[]>();
        if (hvcc == null || hvcc.Length < 23) return list;
        int p = 22, arrays = hvcc[p++];
        for (int a = 0; a < arrays && p + 3 <= hvcc.Length; a++)
        {
            p++; // array_completeness, NAL_unit_type
            int count = (hvcc[p] << 8) | hvcc[p + 1];
            p += 2;
            for (int i = 0; i < count && p + 2 <= hvcc.Length; i++)
            {
                int n = (hvcc[p] << 8) | hvcc[p + 1];
                p += 2;
                if (p + n > hvcc.Length) return list;
                list.Add(hvcc[p..(p + n)]);
                p += n;
            }
        }
        return list;
    }

    /// <summary>An enhancement layer NAL unit wrapped as UNSPEC63, the way single-track profile 7 carries it.</summary>
    public static void WriteWrapped(Stream output, int lengthSize, byte[] buf, int offset, int length)
    {
        int n = length + 2;
        for (int k = lengthSize - 1; k >= 0; k--) output.WriteByte((byte)(n >> (8 * k)));
        output.WriteByte(EnhancementLayer << 1);
        output.WriteByte(1);
        output.Write(buf, offset, length);
    }

    /// <summary>
    /// chroma_sample_loc_type_top_field of an HEVC SPS (H.265 7.3.2.2 and annex E): where the 4:2:0 chroma samples
    /// sit (H.273: 0 left / centre, 1 centre / centre, 2 top-left, 3 top / centre, 4 bottom-left, 5 bottom / centre).
    /// 0, what a stream that doesn't say means, when the SPS doesn't say or can't be read.
    /// </summary>
    public static int ChromaLocation(byte[] sps)
    {
        try
        {
            var r = new ExpGolomb(Unescape(sps));
            r.Bits(16);                          // NAL unit header
            r.Bits(4);                           // sps_video_parameter_set_id
            int maxSubLayersMinus1 = r.Bits(3);
            r.Bits(1);
            // profile_tier_level(1, maxSubLayersMinus1)
            r.Bits(88);
            r.Bits(8);
            var profilePresent = new bool[8];
            var levelPresent = new bool[8];
            for (int i = 0; i < maxSubLayersMinus1; i++) { profilePresent[i] = r.Bits(1) == 1; levelPresent[i] = r.Bits(1) == 1; }
            if (maxSubLayersMinus1 > 0) for (int i = maxSubLayersMinus1; i < 8; i++) r.Bits(2);
            for (int i = 0; i < maxSubLayersMinus1; i++)
            {
                if (profilePresent[i]) r.Bits(88);
                if (levelPresent[i]) r.Bits(8);
            }
            r.Ue();                              // sps_seq_parameter_set_id
            if (r.Ue() == 3) r.Bits(1);          // chroma_format_idc, separate_colour_plane_flag
            r.Ue(); r.Ue();                      // pic_width / height_in_luma_samples
            if (r.Bits(1) == 1) { r.Ue(); r.Ue(); r.Ue(); r.Ue(); } // conformance window
            r.Ue(); r.Ue();                      // bit depths
            int log2MaxPocLsb = r.Ue() + 4;
            bool orderingAll = r.Bits(1) == 1;
            for (int i = orderingAll ? 0 : maxSubLayersMinus1; i <= maxSubLayersMinus1; i++) { r.Ue(); r.Ue(); r.Ue(); }
            for (int i = 0; i < 6; i++) r.Ue();  // coding / transform block sizes and depths
            if (r.Bits(1) == 1 && r.Bits(1) == 1) // scaling_list_enabled_flag, sps_scaling_list_data_present_flag
                for (int sizeId = 0; sizeId < 4; sizeId++)
                    for (int matrixId = 0; matrixId < 6; matrixId += sizeId == 3 ? 3 : 1)
                    {
                        if (r.Bits(1) == 0) { r.Ue(); continue; }
                        int coefs = Math.Min(64, 1 << (4 + (sizeId << 1)));
                        if (sizeId > 1) r.Ue();
                        for (int i = 0; i < coefs; i++) r.Ue();
                    }
            r.Bits(2);                           // amp_enabled_flag, sample_adaptive_offset_enabled_flag
            if (r.Bits(1) == 1) { r.Bits(8); r.Ue(); r.Ue(); r.Bits(1); } // PCM
            int sets = r.Ue();                   // num_short_term_ref_pic_sets
            var deltaPocs = new int[sets];
            for (int idx = 0; idx < sets; idx++)
            {
                if (idx != 0 && r.Bits(1) == 1) // inter_ref_pic_set_prediction_flag (delta_idx is 1 in an SPS)
                {
                    r.Bits(1); r.Ue();           // delta_rps_sign, abs_delta_rps_minus1
                    int n = 0;
                    for (int j = 0; j <= deltaPocs[idx - 1]; j++)
                        if (r.Bits(1) == 1 || r.Bits(1) == 1) n++; // used_by_curr_pic_flag, else use_delta_flag
                    deltaPocs[idx] = n;
                }
                else
                {
                    int neg = r.Ue(), pos = r.Ue();
                    for (int i = 0; i < neg + pos; i++) { r.Ue(); r.Bits(1); }
                    deltaPocs[idx] = neg + pos;
                }
            }
            if (r.Bits(1) == 1)                  // long_term_ref_pics_present_flag
            {
                int n = r.Ue();
                for (int i = 0; i < n; i++) { r.Bits(log2MaxPocLsb); r.Bits(1); }
            }
            r.Bits(2);                           // sps_temporal_mvp_enabled_flag, strong_intra_smoothing_enabled_flag
            if (r.Bits(1) == 0) return 0;        // vui_parameters_present_flag
            if (r.Bits(1) == 1 && r.Bits(8) == 255) r.Bits(32); // aspect ratio
            if (r.Bits(1) == 1) r.Bits(1);       // overscan
            if (r.Bits(1) == 1) { r.Bits(4); if (r.Bits(1) == 1) r.Bits(24); } // video signal type, colour description
            if (r.Bits(1) == 0) return 0;        // chroma_loc_info_present_flag
            int type = r.Ue();
            return type is >= 0 and <= 5 ? type : 0;
        }
        catch { return 0; }
    }

    /// <summary>A NAL unit without its emulation prevention bytes (00 00 03 → 00 00).</summary>
    public static byte[] Unescape(byte[] nal)
    {
        var o = new List<byte>(nal.Length);
        int zeros = 0;
        foreach (var b in nal)
        {
            if (zeros >= 2 && b == 3) { zeros = 0; continue; }
            o.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return o.ToArray();
    }

    private sealed class ExpGolomb(byte[] data)
    {
        private int _bit;

        public int Bits(int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++, _bit++)
            {
                if (_bit >> 3 >= data.Length) throw new EndOfStreamException();
                v = (v << 1) | ((data[_bit >> 3] >> (7 - (_bit & 7))) & 1);
            }
            return v;
        }

        public int Ue()
        {
            int zeros = 0;
            while (Bits(1) == 0) if (++zeros > 31) throw new InvalidDataException();
            return zeros == 0 ? 0 : (int)((1L << zeros) - 1 + Bits(zeros));
        }
    }
}
