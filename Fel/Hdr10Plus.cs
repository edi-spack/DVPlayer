namespace DVPlayer.Fel;

/// <summary>
/// The HDR10+ dynamic metadata of a picture (SMPTE ST 2094-40, carried as in CTA-861-G annex S: an HEVC SEI
/// user_data_registered_itu_t_t35 message, country 0xB5, provider 0x003C, oriented code 0x0001, application 4).
/// Only the first (whole-picture) processing window is kept: it is the one tone mapping uses.
/// </summary>
internal sealed class Hdr10PlusMetadata
{
    public int TargetedDisplayNits;           // targeted_system_display_maximum_luminance (0: not given)
    public double[] MaxScl = new double[3];   // brightest R, G, B of the scene, in nits
    public double AverageMaxRgb;              // average of max(R, G, B) over the scene, in nits
    public List<(int Percentage, double Nits)> Percentiles = new(); // distribution of max(R, G, B)
    public bool ToneMapping;                  // tone_mapping_flag: a knee point and a Bézier curve follow
    public double KneeX, KneeY;               // 0..1
    public double[] Anchors = Array.Empty<double>(); // 0..1, the inner control points of the Bézier curve

    /// <summary>The scene's peak in nits: its brightest colour component, else its highest percentile; 0 if not given.</summary>
    public double ScenePeakNits
    {
        get
        {
            double peak = Math.Max(MaxScl[0], Math.Max(MaxScl[1], MaxScl[2]));
            if (peak <= 0 && Percentiles.Count > 0) peak = Percentiles.Max(p => p.Nits);
            return peak;
        }
    }

    public bool HasCurve => ToneMapping && TargetedDisplayNits > 0 && Anchors.Length > 0;

    public override string ToString() =>
        $"scene peak {ScenePeakNits:0} nits, average {AverageMaxRgb:0} nits" +
        (TargetedDisplayNits > 0 ? $", for a {TargetedDisplayNits} nit display" : "") +
        (HasCurve ? $", curve: knee ({KneeX:0.###}, {KneeY:0.###}), {Anchors.Length} anchors" : ", no curve");

    private static readonly byte[] Prefix = { 0xB5, 0x00, 0x3C, 0x00, 0x01, 0x04 };

    /// <summary>The HDR10+ metadata in a prefix SEI NAL unit (header included), or null if it has none.</summary>
    public static Hdr10PlusMetadata? FromSei(byte[] buf, int offset, int length)
    {
        try
        {
            var d = Nal.Unescape(buf[offset..(offset + length)]);
            int p = 2;
            while (p < d.Length && d[p] != 0x80) // up to the rbsp trailing bits
            {
                int type = 0, size = 0;
                while (d[p] == 0xFF) { type += 255; p++; }
                type += d[p++];
                while (d[p] == 0xFF) { size += 255; p++; }
                size += d[p++];
                if (p + size > d.Length) return null;
                if (type == 4 && size > Prefix.Length + 1 && d.AsSpan(p, Prefix.Length).SequenceEqual(Prefix))
                    return Parse(d.AsSpan(p + Prefix.Length, size - Prefix.Length).ToArray());
                p += size;
            }
        }
        catch { }
        return null;
    }

    /// <summary>From application_version on (ST 2094-40 / CTA-861-G annex S syntax).</summary>
    private static Hdr10PlusMetadata? Parse(byte[] b)
    {
        var r = new Bits(b);
        int version = r.U(8);
        if (version > 1) return null;
        var m = new Hdr10PlusMetadata();
        int windows = r.U(2);
        if (windows < 1) return null;
        for (int w = 1; w < windows; w++)
        {
            r.U(16); r.U(16); r.U(16); r.U(16);  // window corners
            r.U(16); r.U(16); r.U(8);            // ellipse centre, rotation
            r.U(16); r.U(16); r.U(16); r.U(1);   // ellipse axes, overlap_process_option
        }
        m.TargetedDisplayNits = r.U(27);
        if (r.U(1) == 1) // targeted_system_display_actual_peak_luminance_flag
        {
            int rows = r.U(5), cols = r.U(5);
            for (int i = 0; i < rows * cols; i++) r.U(4);
        }
        for (int w = 0; w < windows; w++)
        {
            var scl = new double[3];
            for (int c = 0; c < 3; c++) scl[c] = r.U(17) / 10.0; // units of 0.00001 of 10000 nits
            double avg = r.U(17) / 10.0;
            int n = r.U(4);
            var percentiles = new List<(int, double)>();
            for (int i = 0; i < n; i++) percentiles.Add((r.U(7), r.U(17) / 10.0));
            r.U(10); // fraction_bright_pixels
            if (w == 0) { m.MaxScl = scl; m.AverageMaxRgb = avg; m.Percentiles = percentiles; }
        }
        if (r.U(1) == 1) // mastering_display_actual_peak_luminance_flag
        {
            int rows = r.U(5), cols = r.U(5);
            for (int i = 0; i < rows * cols; i++) r.U(4);
        }
        for (int w = 0; w < windows; w++)
        {
            if (r.U(1) == 1) // tone_mapping_flag
            {
                double kx = r.U(12) / 4095.0, ky = r.U(12) / 4095.0;
                int anchors = r.U(4);
                var a = new double[anchors];
                for (int i = 0; i < anchors; i++) a[i] = r.U(10) / 1023.0;
                if (w == 0) { m.ToneMapping = true; m.KneeX = kx; m.KneeY = ky; m.Anchors = a; }
            }
            if (r.U(1) == 1) r.U(6); // color_saturation_mapping_flag, color_saturation_weight
        }
        return m;
    }

    private sealed class Bits(byte[] data)
    {
        private int _bit;

        public int U(int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++, _bit++)
            {
                if (_bit >> 3 >= data.Length) throw new EndOfStreamException();
                v = (v << 1) | ((data[_bit >> 3] >> (7 - (_bit & 7))) & 1);
            }
            return v;
        }
    }

    /// <summary>The scene's curve (CPU version of the shader's, for tests): normalized input → normalized output.</summary>
    public double Curve(double x)
    {
        x = Math.Clamp(x, 0, 1);
        if (x <= KneeX) return KneeX > 0 ? x * KneeY / KneeX : KneeY;
        double t = (x - KneeX) / (1 - KneeX);
        int n = Anchors.Length + 1;
        double sum = 0, binom = 1;
        for (int k = 0; k <= n; k++)
        {
            double pk = k == 0 ? 0 : k == n ? 1 : Anchors[k - 1];
            sum += binom * Math.Pow(t, k) * Math.Pow(1 - t, n - k) * pk;
            binom = binom * (n - k) / (k + 1);
        }
        return KneeY + (1 - KneeY) * sum;
    }
}
