using System.Globalization;
using DVPlayer.Remux;

namespace DVPlayer;

/// <summary>One titled block of key/value lines in the info dialog.</summary>
internal sealed record InfoSection(string Title, List<(string Key, string Value)> Rows)
{
    public InfoSection(string title) : this(title, new List<(string, string)>()) { }
    public InfoSection Add(string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) Rows.Add((key, value));
        return this;
    }
}

/// <summary>Readable descriptions of a file's container and streams, for the info dialog.</summary>
internal static class MediaInfo
{
    /// <summary>The "File Details" column: general facts, then every stream.</summary>
    public static List<InfoSection> FileDetails(string path, IRemuxSource? source, bool hdr10Plus)
    {
        var sections = new List<InfoSection>();
        var general = new InfoSection("General");
        long size;
        if (Streaming.MediaPath.IsUrl(path))
        {
            general.Add("File", Streaming.MediaPath.DisplayName(path)).Add("Streamed from", Streaming.MediaPath.ForLog(path));
            size = source?.Bytes.Length ?? Streaming.HttpCache.Find(path)?.Length ?? 0;
        }
        else
        {
            var file = new FileInfo(path);
            general.Add("File", file.Name).Add("Folder", file.DirectoryName);
            size = file.Exists ? file.Length : 0;
        }
        general.Add("Size", Bytes(size));
        string ext = Streaming.MediaPath.Extension(path);
        general.Add("Container", source?.Container switch
        {
            "MKV" => ext == ".webm" ? "WebM (Matroska)" : "Matroska (MKV)",
            "MP4" => ext == ".mov" ? "QuickTime / MP4 (ISO base media)" : "MP4 (ISO base media)",
            _ => ext.TrimStart('.').ToUpperInvariant(),
        });
        if (source != null)
        {
            double seconds = source.Duration * source.TimestampScale / 1e9;
            general.Add("Duration", Time(seconds));
            if (seconds > 0) general.Add("Overall bitrate", Rate((long)(size * 8 / seconds)));
            foreach (var (k, v) in source.General) general.Add(k, v);
        }
        sections.Add(general);
        if (source == null) return sections;

        int video = 0, audio = 0, subs = 0;
        foreach (var t in source.Tracks)
        {
            var s = t.Type switch
            {
                MkvTrack.Video => new InfoSection($"Video {++video} (track #{t.Number})"),
                MkvTrack.Audio => new InfoSection($"Audio {++audio} (track #{t.Number})"),
                MkvTrack.Subtitle => new InfoSection($"Subtitles {++subs} (track #{t.Number})"),
                _ => new InfoSection($"Track #{t.Number}"),
            };
            s.Add("Title", t.Name).Add("Language", Language(t.Language));
            if (t.Type == MkvTrack.Video) AddVideo(s, t, hdr10Plus && video == 1);
            else if (t.Type == MkvTrack.Audio) AddAudio(s, t);
            else if (source.Container == "MP4" && t.CodecId == "S_TEXT/UTF8") s.Add("Format", "MP4 timed text (tx3g)").Add("Entries", t.FrameCount?.ToString("N0"));
            else s.Add("Format", CodecName(t.CodecId)).Add("Codec ID", t.CodecId).Add("Entries", t.FrameCount?.ToString("N0"));
            var flags = new List<string>();
            if (t.Default) flags.Add("default");
            if (t.Forced) flags.Add("forced");
            if (!t.Enabled) flags.Add("disabled");
            s.Add("Flags", string.Join(", ", flags));
            sections.Add(s);
        }
        return sections;
    }

    private static void AddVideo(InfoSection s, MkvTrack t, bool hdr10Plus)
    {
        s.Add("Format", VideoCodec(t)).Add("Codec ID", t.CodecId);
        s.Add("Resolution", $"{t.PixelWidth} × {t.PixelHeight}");
        if (t.DisplayWidth > 0 && t.DisplayHeight > 0 && (t.DisplayWidth != t.PixelWidth || t.DisplayHeight != t.PixelHeight))
            s.Add("Display size", $"{t.DisplayWidth} × {t.DisplayHeight}");
        if (t.DefaultDurationNs > 0) s.Add("Frame rate", $"{1e9 / t.DefaultDurationNs:0.###} fps");
        if (BitDepthAndChroma(t) is { } depth) s.Add("Bit depth / chroma", depth);
        s.Add("Bitrate", t.Bitrate is long b ? Rate(b) : null).Add("Frames", t.FrameCount?.ToString("N0"));
        s.Add("HDR format", HdrFormat(t, hdr10Plus));
        s.Add("Colour primaries", Primaries(t.Primaries)).Add("Transfer", Transfer(t.Transfer)).Add("Matrix", Matrix(t.Matrix));
        if (t.Range is int r) s.Add("Range", r == 2 ? "full" : "limited (TV)");
        if (t.Mastering is { } m && m[8] > 0)
            s.Add("Mastering display", $"{MasteringPrimaries(m)}, {m[9]:0.####}–{m[8]:0.##} nits");
        if (t.MaxCll is int cll) s.Add("Max content light (MaxCLL)", $"{cll} nits");
        if (t.MaxFall is int fall) s.Add("Max frame-average light (MaxFALL)", $"{fall} nits");
        if (t.DvConfig is { Length: >= 5 } dv)
        {
            int profile = dv[2] >> 1, level = ((dv[2] & 1) << 5) | (dv[3] >> 3), compat = dv[4] >> 4;
            s.Add("Dolby Vision", $"version {dv[0]}.{dv[1]}, profile {DvProfileName(profile, compat)}, level {level} ({DvLevel(level)})");
            s.Add("Dolby Vision layers", string.Join(", ", new[]
            {
                (dv[3] & 1) != 0 ? "base layer" : null, (dv[3] & 2) != 0 ? "enhancement layer" : null, (dv[3] & 4) != 0 ? "RPU metadata" : null,
            }.Where(x => x != null)));
            s.Add("Base layer compatibility", $"{compat} ({DvCompatibility(compat)})");
            s.Add("Dolby Vision record", FourCC(t.DvConfigType));
        }
    }

    private static void AddAudio(InfoSection s, MkvTrack t)
    {
        s.Add("Format", CodecName(t.CodecId)).Add("Codec ID", t.CodecId);
        s.Add("Channels", $"{t.Channels} ({ChannelLayout(t.Channels)})");
        if (t.SampleRate > 0) s.Add("Sample rate", $"{t.SampleRate / 1000:0.###} kHz");
        if (t.BitDepth > 0) s.Add("Bit depth", $"{t.BitDepth} bit");
        s.Add("Bitrate", t.Bitrate is long b ? Rate(b) : null);
    }

    // ---------------------------------------------------------------- HDR10+

    /// <summary>
    /// True if a frame (HEVC, NAL units with length prefixes) carries HDR10+ dynamic metadata: a prefix SEI with an
    /// ITU-T T.35 message from Samsung (country 0xB5, provider 0x003C, oriented code 0x0001, application 4).
    /// </summary>
    public static bool HasHdr10Plus(ReadOnlySpan<byte> frame, int lengthSize)
    {
        ReadOnlySpan<byte> marker = stackalloc byte[] { 0xB5, 0x00, 0x3C, 0x00, 0x01, 0x04 };
        int p = 0;
        while (p + lengthSize <= frame.Length)
        {
            int n = 0;
            for (int i = 0; i < lengthSize; i++) n = (n << 8) | frame[p + i];
            int nal = p + lengthSize;
            if (n <= 0 || nal + n > frame.Length) break;
            if (((frame[nal] >> 1) & 63) == 39 && frame.Slice(nal, n).IndexOf(marker) >= 0) return true;
            p = nal + n;
        }
        return false;
    }

    // ---------------------------------------------------------------- names

    public static string CodecName(string id) => id switch
    {
        "V_MPEGH/ISO/HEVC" => "HEVC (H.265)",
        "V_MPEG4/ISO/AVC" => "AVC (H.264)",
        "V_AV1" => "AV1",
        "V_VP9" => "VP9",
        "A_AAC" or "A_AAC/MPEG4/LC" or "A_AAC/MPEG2/LC" => "AAC",
        "A_AC3" => "Dolby Digital (AC-3)",
        "A_EAC3" => "Dolby Digital Plus (E-AC-3)",
        "A_TRUEHD" => "Dolby TrueHD",
        "A_MLP" => "MLP",
        "A_DTS" => "DTS",
        "A_DTS/LOSSLESS" => "DTS-HD Master Audio",
        "A_DTS/EXPRESS" => "DTS Express",
        "A_FLAC" => "FLAC",
        "A_OPUS" => "Opus",
        "A_VORBIS" => "Vorbis",
        "A_MPEG/L3" => "MP3",
        "A_MPEG/L2" => "MP2",
        "A_PCM/INT/LIT" or "A_PCM/INT/BIG" or "A_PCM/FLOAT/IEEE" => "PCM",
        "S_TEXT/UTF8" => "SubRip / plain text",
        "S_TEXT/ASS" => "Advanced SubStation Alpha (ASS)",
        "S_TEXT/SSA" => "SubStation Alpha (SSA)",
        "S_TEXT/WEBVTT" => "WebVTT",
        "S_HDMV/PGS" => "PGS (Blu-ray image subtitles)",
        "S_VOBSUB" => "VobSub (DVD image subtitles)",
        _ when id.StartsWith("A_AAC", StringComparison.Ordinal) => "AAC",
        _ => id,
    };

    private static string VideoCodec(MkvTrack t)
    {
        string name = CodecName(t.CodecId);
        var c = t.CodecPrivate;
        if (t.CodecId == "V_MPEGH/ISO/HEVC" && c is { Length: > 12 })
        {
            int profile = c[1] & 31, level = c[12];
            bool high = (c[1] & 0x20) != 0;
            string p = profile switch { 1 => "Main", 2 => "Main 10", 3 => "Main Still Picture", 4 => "Range extensions", _ => $"profile {profile}" };
            return $"{name} {p} @ level {level / 30.0:0.#}, {(high ? "High" : "Main")} tier";
        }
        if (t.CodecId == "V_MPEG4/ISO/AVC" && c is { Length: > 3 })
        {
            string p = c[1] switch { 66 => "Baseline", 77 => "Main", 100 => "High", 110 => "High 10", 122 => "High 4:2:2", _ => $"profile {c[1]}" };
            return $"{name} {p} @ level {c[3] / 10.0:0.#}";
        }
        if (t.CodecId == "V_AV1" && c is { Length: >= 4 } && c[0] == 0x81)
        {
            // av1C: seq_profile (3 bits), seq_level_idx_0 (5 bits), then seq_tier_0
            int profile = c[1] >> 5, level = c[1] & 31;
            string p = profile switch { 0 => "Main", 1 => "High", 2 => "Professional", _ => $"profile {profile}" };
            return $"{name} {p} @ level {(level == 31 ? "unconstrained" : $"{2 + (level >> 2)}.{level & 3}")}, {((c[2] & 0x80) != 0 ? "High" : "Main")} tier";
        }
        return name;
    }

    private static string? BitDepthAndChroma(MkvTrack t)
    {
        if (t.CodecId == "V_AV1" && t.CodecPrivate is { Length: >= 4 } a && a[0] == 0x81)
        {
            // av1C byte 2: tier, high_bitdepth, twelve_bit, monochrome, chroma_subsampling_x, chroma_subsampling_y
            int bits = (a[2] & 0x40) == 0 ? 8 : (a[2] & 0x20) != 0 ? 12 : 10;
            string sampling = (a[2] & 0x10) != 0 ? "4:0:0" : (a[2] & 0x0C) switch { 0x0C => "4:2:0", 0x08 => "4:2:2", _ => "4:4:4" };
            return $"{bits} bit, {sampling}";
        }
        if (t.CodecId != "V_MPEGH/ISO/HEVC" || t.CodecPrivate is not { Length: > 18 } c) return null;
        string chroma = (c[16] & 3) switch { 0 => "4:0:0", 1 => "4:2:0", 2 => "4:2:2", _ => "4:4:4" };
        return $"{(c[17] & 7) + 8} bit, {chroma}";
    }

    private static string HdrFormat(MkvTrack t, bool hdr10Plus)
    {
        var parts = new List<string>();
        if (t.DvConfig is { Length: >= 5 } dv) parts.Add($"Dolby Vision profile {DvProfileName(dv[2] >> 1, dv[4] >> 4)}");
        if (hdr10Plus) parts.Add("HDR10+");
        if (t.Transfer == null && t.DvConfig is { Length: >= 5 } d && (d[4] >> 4) is 1 or 6) parts.Add("HDR10 (Dolby Vision base layer)");
        if (t.Transfer == 16) parts.Add("HDR10");
        else if (t.Transfer == 18) parts.Add("HLG");
        if (parts.Count == 0) return t.DvConfig == null && t.Transfer is null or 1 or 6 or 14 or 15 ? "SDR" : "unknown";
        return string.Join(" + ", parts);
    }

    public static string DvProfileName(int profile, int compat) => profile switch
    {
        8 or 10 => $"{profile}.{compat}",
        _ => profile.ToString(CultureInfo.InvariantCulture),
    };

    private static string DvCompatibility(int compat) => compat switch
    {
        0 => "none: Dolby Vision only",
        1 => "HDR10",
        2 => "SDR",
        4 => "HLG",
        6 => "HDR10 (Blu-ray)",
        _ => "other",
    };

    private static string DvLevel(int level) => level switch
    {
        1 => "up to 1280×720 at 24 fps",
        2 => "up to 1280×720 at 30 fps",
        3 => "up to 1920×1080 at 24 fps",
        4 => "up to 2560×1440 at 30 fps",
        5 => "up to 3840×2160 at 30 fps",
        6 => "up to 3840×2160 at 24 fps",
        7 => "up to 3840×2160 at 30 fps",
        8 => "up to 3840×2160 at 48 fps",
        9 => "up to 3840×2160 at 60 fps",
        10 => "up to 3840×2160 at 120 fps",
        11 => "up to 3840×2160 at 120 fps",
        12 => "up to 7680×4320 at 60 fps",
        13 => "up to 7680×4320 at 120 fps",
        _ => "unknown",
    };

    private static string? Primaries(int? p) => p switch
    {
        null => null,
        1 => "BT.709",
        9 => "BT.2020",
        12 => "Display P3 (SMPTE EG 432)",
        11 => "DCI-P3 (SMPTE RP 431)",
        5 or 6 => "BT.601",
        _ => $"code {p}",
    };

    private static string? Transfer(int? t) => t switch
    {
        null => null,
        1 or 6 or 14 or 15 => "SDR (BT.709 / BT.2020 gamma)",
        16 => "PQ (SMPTE ST 2084)",
        18 => "HLG (ARIB STD-B67)",
        _ => $"code {t}",
    };

    private static string? Matrix(int? m) => m switch
    {
        null => null,
        1 => "BT.709",
        9 => "BT.2020 non-constant luminance",
        10 => "BT.2020 constant luminance",
        5 or 6 => "BT.601",
        _ => $"code {m}",
    };

    private static string MasteringPrimaries(double[] m)
    {
        static bool Near(double a, double b) => Math.Abs(a - b) < 0.005;
        if (Near(m[0], 0.708) && Near(m[1], 0.292) && Near(m[2], 0.170)) return "BT.2020 primaries";
        if (Near(m[0], 0.680) && Near(m[1], 0.320) && Near(m[2], 0.265)) return "Display P3 primaries";
        if (Near(m[0], 0.640) && Near(m[1], 0.330) && Near(m[2], 0.300)) return "BT.709 primaries";
        return $"R {m[0]:0.###},{m[1]:0.###} G {m[2]:0.###},{m[3]:0.###} B {m[4]:0.###},{m[5]:0.###}";
    }

    public static string ChannelLayout(int channels) => channels switch
    {
        1 => "mono",
        2 => "stereo",
        3 => "2.1",
        6 => "5.1",
        7 => "6.1",
        8 => "7.1",
        _ => $"{channels} channels",
    };

    public static string? Language(string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || code is "und") return code == "und" ? "undetermined" : null;
        // Matroska uses ISO 639-2/B; .NET knows the /T codes.
        string lookup = code switch
        {
            "ger" => "deu", "fre" => "fra", "dut" => "nld", "chi" => "zho", "cze" => "ces", "gre" => "ell", "per" => "fas",
            "rum" => "ron", "slo" => "slk", "alb" => "sqi", "arm" => "hye", "baq" => "eus", "bur" => "mya", "geo" => "kat",
            "ice" => "isl", "mac" => "mkd", "mao" => "mri", "may" => "msa", "tib" => "bod", "wel" => "cym", _ => code,
        };
        try
        {
            var culture = CultureInfo.GetCultures(CultureTypes.NeutralCultures)
                .FirstOrDefault(c => c.ThreeLetterISOLanguageName == lookup || c.TwoLetterISOLanguageName == lookup || c.Name == lookup);
            return culture != null && !string.IsNullOrEmpty(culture.EnglishName) ? $"{culture.EnglishName} ({code})" : code;
        }
        catch { return code; }
    }

    public static string FourCC(uint v) => new(new[] { (char)(v >> 24), (char)((v >> 16) & 0xFF), (char)((v >> 8) & 0xFF), (char)(v & 0xFF) });

    public static string Bytes(long n) => n switch
    {
        >= 1L << 30 => $"{n / (double)(1L << 30):0.##} GB ({n:N0} bytes)",
        >= 1L << 20 => $"{n / (double)(1L << 20):0.#} MB",
        _ => $"{n / 1024.0:0.#} KB",
    };

    public static string Rate(long bps) => bps >= 1_000_000 ? $"{bps / 1e6:0.##} Mb/s" : $"{bps / 1e3:0} kb/s";

    public static string Time(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
}
