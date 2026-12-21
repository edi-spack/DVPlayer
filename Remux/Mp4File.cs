using System.Buffers.Binary;
using System.Text;
using DVPlayer.Streaming;

namespace DVPlayer.Remux;

/// <summary>
/// Reads a (non-fragmented) MP4 file's sample tables and presents it like a Matroska file to the remuxer: tracks with
/// Matroska codec IDs, and "clusters" of about a second that each start at a video key frame. Timestamps are
/// presentation times in microseconds, edit list applied. Media data is read on demand, one cluster at a time.
/// </summary>
internal sealed class Mp4File : IRemuxSource
{
    private const long Unit = 1_000_000; // timestamp units per second
    private const double ClusterSeconds = 1.0;

    private sealed class Track
    {
        public MkvTrack Info = null!;
        public long Timescale;
        public long[] Offsets = Array.Empty<long>();
        public int[] Sizes = Array.Empty<int>();
        public long[] Dts = Array.Empty<long>();      // in the track's timescale
        public int[]? Cts;                            // composition offsets
        public HashSet<int>? Sync;                    // sample indexes; null: every sample is a sync sample
        public long Shift;                            // edit list: subtracted from dts + cts (track timescale)
        public long Delay;                            // edit list: empty edit before the media (units)
        public int[] ClusterStart = Array.Empty<int>(); // first sample of each cluster, plus the count
        public bool IsText;
        public uint[] DependsOn = Array.Empty<uint>(); // tref 'vdep': the base layer of this enhancement layer track
        public Track? Enhancement;                    // dual-track Dolby Vision: the enhancement layer (with the RPUs)
        public int[]? EnhancementIndex;               // its sample for each of this track's samples, or -1
        public int NalLengthSize => Info.CodecPrivate is { Length: > 21 } c ? (c[21] & 3) + 1 : 4;
        public Box Stbl;                              // the sample tables, in the moov box

        public long Pts(int i) => Delay + (Dts[i] + (Cts?[i] ?? 0) - Shift) * Unit / Timescale;
        public long DurationUnits(int i) =>
            ((i + 1 < Dts.Length ? Dts[i + 1] : Dts[i] + (i > 0 ? Dts[i] - Dts[i - 1] : 0)) - Dts[i]) * Unit / Timescale;
    }

    private readonly ByteSource _bytes;
    private readonly List<Track> _tracks = new();

    public ByteSource Bytes => _bytes;
    /// <summary>True if the file is fragmented (a header, then many moof + mdat pieces).</summary>
    public bool Fragmented { get; private set; }

    public string Container => "MP4";
    public List<(string Key, string Value)> General { get; } = new();
    public ulong TimestampScale => 1000; // ns per unit: microseconds
    public double Duration { get; private set; }
    public List<MkvTrack> Tracks { get; } = new();
    public List<MkvCluster> Clusters { get; } = new();
    public List<(long Time, long ClusterOffset)> Cues { get; } = new();
    /// <summary>
    /// True if the file's Dolby Vision enhancement layer (with the RPUs) is in a track of its own. Its RPUs are then
    /// moved into the base layer's frames, and the enhancement layer track is left out.
    /// </summary>
    public bool DualTrackDolbyVision { get; private set; }

    /// <summary>
    /// Dual-track Dolby Vision: also move the enhancement layer into the base layer frames, wrapped as NAL type 63
    /// the way single-track profile 7 carries it (with its parameter sets in front of every key frame), for DV
    /// Player's own composer. Off: only the RPU is moved.
    /// </summary>
    public bool EmbedEnhancementLayer { get; set; }

    private Mp4File(ByteSource bytes) => _bytes = bytes;

    public void Dispose() => _bytes.Dispose();

    /// <summary>Opens the file; with <paramref name="accept"/>, stops before reading the sample tables if it says no.</summary>
    public static Mp4File Open(string path, Func<Mp4File, bool>? accept = null)
    {
        var mp4 = new Mp4File(ByteSource.Open(path));
        try
        {
            mp4.Load(accept);
            return mp4;
        }
        catch
        {
            mp4.Dispose();
            throw;
        }
    }

    public byte[] ReadAt(long offset, int count)
    {
        var buf = new byte[count];
        if (_bytes.Read(buf, offset) < count) throw new EndOfStreamException("MP4 file is truncated");
        return buf;
    }

    /// <summary>Where a cluster's first sample is in the file.</summary>
    public long FileOffset(int clusterIndex)
    {
        long first = long.MaxValue;
        foreach (var t in _tracks)
            if (t.ClusterStart[clusterIndex] < t.ClusterStart[clusterIndex + 1]) first = Math.Min(first, t.Offsets[t.ClusterStart[clusterIndex]]);
        return first == long.MaxValue ? 0 : first;
    }

    public bool IsCached(int clusterIndex)
    {
        if (!_bytes.IsStreamed) return true;
        foreach (var t in _tracks)
            for (int i = t.ClusterStart[clusterIndex]; i < t.ClusterStart[clusterIndex + 1]; i++)
                if (!_bytes.IsCached(t.Offsets[i], t.Offsets[i] + t.Sizes[i])) return false;
        return true;
    }

    // ---------------------------------------------------------------- boxes

    private readonly record struct Box(string Type, int Start, int End); // Start: after the header

    private static IEnumerable<Box> Children(byte[] b, int start, int end)
    {
        int p = start;
        while (p + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(p));
            string type = Encoding.ASCII.GetString(b, p + 4, 4);
            int header = 8;
            if (size == 1 && p + 16 <= end) { size = (long)BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(p + 8)); header = 16; }
            else if (size == 0) size = end - p;
            if (size < header || p + size > end) yield break;
            yield return new Box(type, p + header, (int)(p + size));
            p += (int)size;
        }
    }

    private static Box? Find(byte[] b, Box parent, string path)
    {
        Box? current = parent;
        foreach (var type in path.Split('/'))
        {
            Box? next = null;
            foreach (var c in Children(b, current.Value.Start, current.Value.End))
                if (c.Type == type) { next = c; break; }
            if (next == null) return null;
            current = next;
        }
        return current;
    }

    private static uint U32(byte[] b, int at) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at));
    private static ushort U16(byte[] b, int at) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(at));
    private static ulong U64(byte[] b, int at) => BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(at));

    // ---------------------------------------------------------------- structure

    private void Load(Func<Mp4File, bool>? accept)
    {
        long length = _bytes.Length;
        byte[]? moov = null;
        long firstMoof = -1;
        for (long p = 0; p + 8 <= length;)
        {
            var h = ReadAt(p, (int)Math.Min(16, length - p));
            long size = U32(h, 0);
            string type = Encoding.ASCII.GetString(h, 4, 4);
            int header = 8;
            if (size == 1 && h.Length >= 16) { size = (long)U64(h, 8); header = 16; }
            else if (size == 0) size = length - p;
            if (size < header) throw new InvalidDataException("broken MP4 box structure");
            if (type == "moof" && firstMoof < 0)
            {
                firstMoof = p;
                if (moov != null) break; // fragments follow the header: read them only if the file is accepted
            }
            if (type == "ftyp" && size >= 16 && size < 4096)
            {
                var f = ReadAt(p, (int)size);
                General.Add(("Major brand", Encoding.ASCII.GetString(f, 8, 4).Trim()));
                var brands = Enumerable.Range(0, (int)(size - 16) / 4).Select(i => Encoding.ASCII.GetString(f, 16 + 4 * i, 4).Trim()).Where(x => x.Length > 0);
                General.Add(("Compatible brands", string.Join(", ", brands)));
            }
            if (type == "moov")
            {
                General.Add(("Index (moov)", $"{MediaInfo.Bytes(size)}, at the {(p < length / 2 ? "start" : "end")} of the file"));
                if (size > 512 << 20) throw new NotSupportedException("MP4 header too large");
                moov = ReadAt(p, (int)size);
            }
            p += size;
        }
        if (moov == null) throw new InvalidDataException("no moov box");
        var root = Children(moov, 0, moov.Length).First();
        long movieTimescale = 1000;
        if (Find(moov, root, "mvhd") is { } mvhd)
        {
            bool v1 = moov[mvhd.Start] == 1;
            movieTimescale = U32(moov, mvhd.Start + (v1 ? 20 : 12));
            long duration = v1 ? (long)U64(moov, mvhd.Start + 24) : U32(moov, mvhd.Start + 16);
            if (movieTimescale > 0) Duration = duration * (double)Unit / movieTimescale;
        }
        Fragmented = firstMoof >= 0;
        General.Add(("Layout", firstMoof >= 0 ? "fragmented (moof + mdat pieces)" : "regular (one index for the whole file)"));

        foreach (var trak in Children(moov, root.Start, root.End).Where(c => c.Type == "trak"))
            if (ParseTrack(moov, trak, movieTimescale) is { } t)
            {
                _tracks.Add(t);
                Tracks.Add(t.Info);
            }
        // Dual-track Dolby Vision: the enhancement layer track depends on the base layer track and carries the
        // Dolby Vision configuration and the RPUs.
        foreach (var el in _tracks.Where(t => t.Info.Type == MkvTrack.Video && t.DependsOn.Length > 0).ToList())
        {
            var bl = _tracks.FirstOrDefault(t => t != el && t.Info.Number == el.DependsOn[0] && t.Info.Type == MkvTrack.Video);
            if (bl == null) continue;
            bl.Enhancement = el;
            if (bl.Info.DvConfig == null && el.Info.DvConfig != null)
            {
                bl.Info.DvConfig = el.Info.DvConfig;
                bl.Info.DvConfigType = el.Info.DvConfigType;
            }
            _tracks.Remove(el);
            DualTrackDolbyVision = true;
        }
        // Main video first: the remuxer uses the first video track.
        _tracks.Sort((a, b) => (a.Info.Type == MkvTrack.Video ? 0 : 1).CompareTo(b.Info.Type == MkvTrack.Video ? 0 : 1));
        Tracks.Clear();
        Tracks.AddRange(_tracks.Select(t => t.Info));
        if (accept != null && !accept(this)) return;
        var all = _tracks.Concat(_tracks.Where(t => t.Enhancement != null).Select(t => t.Enhancement!)).ToList();
        foreach (var t in all) ParseSampleTables(moov, t.Stbl, t);
        if (firstMoof >= 0) ReadFragments(moov, root, firstMoof, length, all);
        foreach (var t in _tracks.Where(t => t.Sizes.Length == 0).ToList())
        {
            _tracks.Remove(t);
            Tracks.Remove(t.Info);
        }
        foreach (var t in _tracks)
            if (t.Enhancement is { } el)
            {
                t.EnhancementIndex = MatchSamples(t, el);
            }
        foreach (var t in _tracks)
            if (t.Info.Type == MkvTrack.Video && t.Dts.Length > 1)
                t.Info.DefaultDurationNs = (ulong)((t.Dts[^1] - t.Dts[0]) * 1_000_000_000.0 / t.Timescale / (t.Dts.Length - 1));
        BuildClusters();
        if (DualTrackDolbyVision) General.Add(("Dolby Vision layout", "dual-track (enhancement layer in its own track)"));
        foreach (var t in _tracks.Concat(_tracks.Where(x => x.Enhancement != null).Select(x => x.Enhancement!)))
        {
            t.Info.FrameCount = t.Sizes.Length;
            double seconds = t.Dts.Length > 1 ? (t.Dts[^1] - t.Dts[0] + (t.Dts[^1] - t.Dts[^2])) / (double)t.Timescale : 0;
            if (seconds > 0) t.Info.Bitrate = (long)(t.Sizes.Sum(x => (long)x) * 8 / seconds);
        }
    }

    private Track? ParseTrack(byte[] b, Box trak, long movieTimescale)
    {
        var tkhd = Find(b, trak, "tkhd");
        var mdhd = Find(b, trak, "mdia/mdhd");
        var hdlr = Find(b, trak, "mdia/hdlr");
        var stbl = Find(b, trak, "mdia/minf/stbl");
        if (tkhd == null || mdhd == null || hdlr == null || stbl == null) return null;
        var info = new MkvTrack();
        var t = new Track { Info = info };
        bool v1 = b[tkhd.Value.Start] == 1;
        info.Number = U32(b, tkhd.Value.Start + (v1 ? 20 : 12));
        info.Enabled = (b[tkhd.Value.Start + 3] & 1) != 0;
        bool m1 = b[mdhd.Value.Start] == 1;
        t.Timescale = U32(b, mdhd.Value.Start + (m1 ? 20 : 12));
        if (t.Timescale == 0) return null;
        int lang = U16(b, mdhd.Value.Start + (m1 ? 32 : 20));
        if (lang != 0 && lang != 0x7FFF)
            info.Language = new string(new[] { (char)(((lang >> 10) & 31) + 0x60), (char)(((lang >> 5) & 31) + 0x60), (char)((lang & 31) + 0x60) });
        if (Find(b, trak, "udta/name") is { } name) info.Name = Encoding.UTF8.GetString(b, name.Start, name.End - name.Start).TrimEnd('\0');

        string handler = Encoding.ASCII.GetString(b, hdlr.Value.Start + 8, 4);
        var stsd = Find(b, stbl.Value, "stsd");
        if (stsd == null) return null;
        var entry = Children(b, stsd.Value.Start + 8, stsd.Value.End).FirstOrDefault();
        if (entry.Type == null) return null;
        switch (handler)
        {
            case "vide": info.Type = MkvTrack.Video; ParseVideoEntry(b, entry, info); break;
            case "soun": info.Type = MkvTrack.Audio; ParseAudioEntry(b, entry, info); break;
            case "text" or "sbtl" or "subt" when entry.Type == "tx3g":
                info.Type = MkvTrack.Subtitle; info.CodecId = "S_TEXT/UTF8"; t.IsText = true; break;
            default: return null;
        }
        if (Find(b, trak, "tref/vdep") is { } vdep)
            t.DependsOn = Enumerable.Range(0, (vdep.End - vdep.Start) / 4).Select(i => U32(b, vdep.Start + 4 * i)).ToArray();

        ParseEditList(b, trak, t, movieTimescale);
        t.Stbl = stbl.Value;
        return t;
    }

    private static void ParseVideoEntry(byte[] b, Box entry, MkvTrack info)
    {
        info.PixelWidth = info.DisplayWidth = U16(b, entry.Start + 24);
        info.PixelHeight = info.DisplayHeight = U16(b, entry.Start + 26);
        info.CodecId = entry.Type switch
        {
            "hvc1" or "hev1" or "dvh1" or "dvhe" => "V_MPEGH/ISO/HEVC",
            "avc1" or "avc3" or "dva1" or "dvav" => "V_MPEG4/ISO/AVC",
            "av01" or "dav1" => "V_AV1",
            _ => "V_MP4/" + entry.Type,
        };
        foreach (var c in Children(b, entry.Start + 78, entry.End))
        {
            var d = b.AsSpan(c.Start, c.End - c.Start);
            switch (c.Type)
            {
                case "hvcC" or "avcC" or "av1C": info.CodecPrivate = d.ToArray(); break;
                case "dvcC" or "dvvC" or "dvwC":
                    info.DvConfigType = BinaryPrimitives.ReadUInt32BigEndian(Encoding.ASCII.GetBytes(c.Type));
                    info.DvConfig = d.ToArray();
                    break;
                case "colr" when d.Length >= 11 && Encoding.ASCII.GetString(d[..4]) == "nclx":
                    info.Primaries = BinaryPrimitives.ReadUInt16BigEndian(d[4..]);
                    info.Transfer = BinaryPrimitives.ReadUInt16BigEndian(d[6..]);
                    info.Matrix = BinaryPrimitives.ReadUInt16BigEndian(d[8..]);
                    info.Range = (d[10] & 0x80) != 0 ? 2 : 1;
                    break;
                case "mdcv" when d.Length >= 24:
                    var md = d.ToArray();
                    double C(int at) => BinaryPrimitives.ReadUInt16BigEndian(md.AsSpan(at)) / 50000.0;
                    // order in the box: G, B, R, white point; Matroska: R, G, B, white point
                    info.Mastering = new[]
                    {
                        C(8), C(10), C(0), C(2), C(4), C(6), C(12), C(14),
                        BinaryPrimitives.ReadUInt32BigEndian(d[16..]) / 10000.0, BinaryPrimitives.ReadUInt32BigEndian(d[20..]) / 10000.0,
                    };
                    break;
                case "clli" when d.Length >= 4:
                    info.MaxCll = BinaryPrimitives.ReadUInt16BigEndian(d);
                    info.MaxFall = BinaryPrimitives.ReadUInt16BigEndian(d[2..]);
                    break;
                case "pasp" when d.Length >= 8:
                    uint h = BinaryPrimitives.ReadUInt32BigEndian(d), v = BinaryPrimitives.ReadUInt32BigEndian(d[4..]);
                    if (h > 0 && v > 0 && h != v) info.DisplayWidth = (int)Math.Round(info.PixelWidth * (double)h / v);
                    break;
            }
        }
    }

    private static void ParseAudioEntry(byte[] b, Box entry, MkvTrack info)
    {
        int version = U16(b, entry.Start + 8);
        info.Channels = U16(b, entry.Start + 16);
        info.SampleRate = U32(b, entry.Start + 24) >> 16;
        if (info.SampleRate == 0 && entry.Type == "mlpa") info.SampleRate = U32(b, entry.Start + 24); // TrueHD: a plain 32-bit rate
        if (entry.Type is "fLaC" or "ipcm" or "lpcm" or "twos" or "sowt") info.BitDepth = U16(b, entry.Start + 18); // else a placeholder
        int children = entry.Start + 28 + (version == 1 ? 16 : version == 2 ? 36 : 0);
        info.CodecId = entry.Type switch
        {
            "ac-3" => "A_AC3",
            "ec-3" => "A_EAC3",
            "dtsc" or "dtsh" => "A_DTS",
            "dtsl" => "A_DTS/LOSSLESS",
            "dtse" => "A_DTS/EXPRESS",
            "mlpa" => "A_TRUEHD",
            "Opus" => "A_OPUS",
            "fLaC" => "A_FLAC",
            "mp4a" => "A_AAC",
            _ => "A_MP4/" + entry.Type,
        };
        foreach (var c in Children(b, children, entry.End))
        {
            if (c.Type == "esds" && EsdsConfig(b, c.Start + 4, c.End) is var (objectType, config))
            {
                if (objectType is 0x6B or 0x69) info.CodecId = "A_MPEG/L3";
                else if (objectType != 0x40 && objectType != 0x66 && objectType != 0x67) info.CodecId = $"A_MP4/esds{objectType:X2}";
                else info.CodecPrivate = config;
            }
            else if (c.Type == "dfLa" && c.End - c.Start > 4)
                info.CodecPrivate = Encoding.ASCII.GetBytes("fLaC").Concat(b[(c.Start + 4)..c.End]).ToArray();
        }
    }

    /// <summary>The objectTypeIndication and DecoderSpecificInfo of an esds box's descriptors.</summary>
    private static (int, byte[]?)? EsdsConfig(byte[] b, int p, int end)
    {
        int objectType = -1;
        byte[]? config = null;
        while (p + 2 <= end)
        {
            int tag = b[p++], len = 0;
            for (int i = 0; i < 4 && p < end; i++)
            {
                int x = b[p++];
                len = (len << 7) | (x & 0x7F);
                if ((x & 0x80) == 0) break;
            }
            switch (tag)
            {
                case 3: // ES_Descriptor: ES_ID, flags, optional fields, then nested descriptors
                    int flags = b[p + 2];
                    p += 3 + ((flags & 0x80) != 0 ? 2 : 0) + ((flags & 0x40) != 0 ? 1 + b[p + 3] : 0) + ((flags & 0x20) != 0 ? 2 : 0);
                    continue;
                case 4: // DecoderConfigDescriptor, then nested DecoderSpecificInfo
                    objectType = b[p];
                    p += 13;
                    continue;
                case 5:
                    config = b[p..Math.Min(end, p + len)];
                    break;
            }
            p += len;
        }
        return objectType < 0 ? null : (objectType, config);
    }

    private static void ParseEditList(byte[] b, Box trak, Track t, long movieTimescale)
    {
        if (Find(b, trak, "edts/elst") is not { } elst) return;
        bool v1 = b[elst.Start] == 1;
        uint count = U32(b, elst.Start + 4);
        int p = elst.Start + 8;
        for (int i = 0; i < count && p + (v1 ? 20 : 12) <= elst.End; i++, p += v1 ? 20 : 12)
        {
            long duration = v1 ? (long)U64(b, p) : U32(b, p);
            long mediaTime = v1 ? (long)U64(b, p + 8) : (int)U32(b, p + 4);
            if (mediaTime == -1) { t.Delay += duration * Unit / Math.Max(1, movieTimescale); continue; } // empty edit
            t.Shift = mediaTime;
            break; // later edits (rare) are ignored
        }
    }

    private static void ParseSampleTables(byte[] b, Box stbl, Track t)
    {
        // sizes
        if (Find(b, stbl, "stsz") is { } stsz)
        {
            uint fixedSize = U32(b, stsz.Start + 4), n = U32(b, stsz.Start + 8);
            t.Sizes = new int[n];
            for (int i = 0; i < n; i++) t.Sizes[i] = (int)(fixedSize != 0 ? fixedSize : U32(b, stsz.Start + 12 + 4 * i));
        }
        else if (Find(b, stbl, "stz2") is { } stz2)
        {
            int field = b[stz2.Start + 7];
            uint n = U32(b, stz2.Start + 8);
            t.Sizes = new int[n];
            for (int i = 0; i < n; i++)
                t.Sizes[i] = field switch
                {
                    4 => (b[stz2.Start + 12 + i / 2] >> (i % 2 == 0 ? 4 : 0)) & 15,
                    8 => b[stz2.Start + 12 + i],
                    _ => U16(b, stz2.Start + 12 + 2 * i),
                };
        }
        int count = t.Sizes.Length;

        // chunk offsets and samples per chunk
        var chunks = new List<long>();
        if (Find(b, stbl, "stco") is { } stco)
            for (uint i = 0, n = U32(b, stco.Start + 4); i < n; i++) chunks.Add(U32(b, stco.Start + 8 + 4 * (int)i));
        else if (Find(b, stbl, "co64") is { } co64)
            for (uint i = 0, n = U32(b, co64.Start + 4); i < n; i++) chunks.Add((long)U64(b, co64.Start + 8 + 8 * (int)i));
        t.Offsets = new long[count];
        if (Find(b, stbl, "stsc") is { } stsc)
        {
            uint entries = U32(b, stsc.Start + 4);
            int sample = 0;
            for (int e = 0; e < entries && sample < count; e++)
            {
                int first = (int)U32(b, stsc.Start + 8 + 12 * e) - 1;
                int perChunk = (int)U32(b, stsc.Start + 12 + 12 * e);
                int last = e + 1 < entries ? (int)U32(b, stsc.Start + 8 + 12 * (e + 1)) - 1 : chunks.Count;
                for (int c = first; c < last && c < chunks.Count && sample < count; c++)
                {
                    long offset = chunks[c];
                    for (int s = 0; s < perChunk && sample < count; s++)
                    {
                        t.Offsets[sample] = offset;
                        offset += t.Sizes[sample++];
                    }
                }
            }
        }

        // decode times
        t.Dts = new long[count];
        if (Find(b, stbl, "stts") is { } stts)
        {
            long time = 0;
            int sample = 0;
            for (uint e = 0, n = U32(b, stts.Start + 4); e < n && sample < count; e++)
            {
                uint run = U32(b, stts.Start + 8 + 8 * (int)e), delta = U32(b, stts.Start + 12 + 8 * (int)e);
                for (uint i = 0; i < run && sample < count; i++) { t.Dts[sample++] = time; time += delta; }
            }
        }
        if (Find(b, stbl, "ctts") is { } ctts)
        {
            t.Cts = new int[count];
            int sample = 0;
            for (uint e = 0, n = U32(b, ctts.Start + 4); e < n && sample < count; e++)
            {
                uint run = U32(b, ctts.Start + 8 + 8 * (int)e);
                int offset = (int)U32(b, ctts.Start + 12 + 8 * (int)e); // signed in version 1, and in practice in 0
                for (uint i = 0; i < run && sample < count; i++) t.Cts[sample++] = offset;
            }
        }
        if (Find(b, stbl, "stss") is { } stss)
        {
            t.Sync = new HashSet<int>();
            for (uint i = 0, n = U32(b, stss.Start + 4); i < n; i++) t.Sync.Add((int)U32(b, stss.Start + 8 + 4 * (int)i) - 1);
        }
    }

    /// <summary>Clusters start at a video key frame at least a second after the previous start.</summary>
    private void BuildClusters()
    {
        var video = _tracks.FirstOrDefault(t => t.Info.Type == MkvTrack.Video) ?? throw new NotSupportedException("no video track");
        var starts = new List<int> { 0 };
        long groupTime = video.Pts(0);
        for (int i = 1; i < video.Sizes.Length; i++)
            if ((video.Sync == null || video.Sync.Contains(i)) && video.Pts(i) - groupTime >= ClusterSeconds * Unit)
            {
                starts.Add(i);
                groupTime = video.Pts(i);
            }
        // Each cluster's time: the earliest presentation time of its video frames.
        var times = new long[starts.Count];
        for (int g = 0; g < starts.Count; g++)
        {
            int end = g + 1 < starts.Count ? starts[g + 1] : video.Sizes.Length;
            long min = long.MaxValue;
            for (int i = starts[g]; i < end; i++) min = Math.Min(min, video.Pts(i));
            times[g] = g > 0 ? Math.Max(min, times[g - 1]) : min;
        }
        video.ClusterStart = starts.Append(video.Sizes.Length).ToArray();
        // Other tracks: by presentation time.
        foreach (var t in _tracks)
        {
            if (t == video) continue;
            var cs = new int[starts.Count + 1];
            int i = 0;
            for (int g = 1; g < starts.Count; g++)
            {
                while (i < t.Sizes.Length && t.Pts(i) < times[g]) i++;
                cs[g] = i;
            }
            cs[starts.Count] = t.Sizes.Length;
            t.ClusterStart = cs;
        }
        long offset = 0;
        for (int g = 0; g < starts.Count; g++)
        {
            long size = 0;
            foreach (var t in _tracks)
                for (int i = t.ClusterStart[g]; i < t.ClusterStart[g + 1]; i++) size += t.Sizes[i];
            Clusters.Add(new MkvCluster(offset, size, times[g]));
            if (video.Sync == null || video.Sync.Contains(starts[g])) Cues.Add((times[g], offset));
            offset += size;
        }
        foreach (var t in _tracks)
            if (t.Sizes.Length > 0)
                Duration = Math.Max(Duration, t.Pts(t.Sizes.Length - 1) + t.DurationUnits(t.Sizes.Length - 1));
    }

    /// <summary>
    /// Fragmented MP4: appends each fragment's samples (moof: tfhd, tfdt, trun) to its track's tables, so the file
    /// looks unfragmented to the rest of the reader. One read per fragment header.
    /// </summary>
    private void ReadFragments(byte[] moov, Box root, long position, long length, List<Track> tracks)
    {
        var byId = tracks.ToDictionary(t => t.Info.Number);
        // defaults from mvex/trex: description index, duration, size, flags
        var trex = new Dictionary<uint, (uint Duration, uint Size, uint Flags)>();
        if (Find(moov, root, "mvex") is { } mvex)
            foreach (var x in Children(moov, mvex.Start, mvex.End).Where(c => c.Type == "trex"))
                trex[U32(moov, x.Start + 4)] = (U32(moov, x.Start + 12), U32(moov, x.Start + 16), U32(moov, x.Start + 20));
        var lists = tracks.ToDictionary(t => t, t => (
            Offsets: t.Offsets.ToList(), Sizes: t.Sizes.ToList(), Dts: t.Dts.ToList(),
            Cts: (t.Cts ?? new int[t.Sizes.Length]).ToList(), Sync: t.Sync ?? Enumerable.Range(0, t.Sizes.Length).ToHashSet(),
            Next: t.Dts.Length > 0 ? t.Dts[^1] + (t.Dts.Length > 1 ? t.Dts[^1] - t.Dts[^2] : 0) : 0L));
        bool anyCts = tracks.Any(t => t.Cts != null);
        int fragments = 0;

        for (long p = position; p + 8 <= length;)
        {
            var h = ReadAt(p, (int)Math.Min(16, length - p));
            long size = U32(h, 0);
            if (size == 1 && h.Length >= 16) size = (long)U64(h, 8);
            else if (size == 0) size = length - p;
            if (size < 8) break;
            if (Encoding.ASCII.GetString(h, 4, 4) == "moof" && size < 64 << 20)
            {
                fragments++;
                var b = ReadAt(p, (int)size);
                var moof = Children(b, 0, b.Length).First();
                long previousEnd = p; // without a base offset, a traf's data follows the previous traf's
                foreach (var traf in Children(b, moof.Start, moof.End).Where(c => c.Type == "traf"))
                {
                    if (Find(b, traf, "tfhd") is not { } tfhd) continue;
                    uint flags = U32(b, tfhd.Start) & 0xFFFFFF;
                    uint id = U32(b, tfhd.Start + 4);
                    int q = tfhd.Start + 8;
                    long baseOffset = (flags & 0x1) != 0 ? (long)U64(b, q) : (flags & 0x20000) != 0 ? p : previousEnd;
                    if ((flags & 0x1) != 0) q += 8;
                    if ((flags & 0x2) != 0) q += 4;
                    var defaults = trex.GetValueOrDefault(id);
                    uint defDuration = (flags & 0x8) != 0 ? U32(b, (q += 4) - 4) : defaults.Duration;
                    uint defSize = (flags & 0x10) != 0 ? U32(b, (q += 4) - 4) : defaults.Size;
                    uint defFlags = (flags & 0x20) != 0 ? U32(b, (q += 4) - 4) : defaults.Flags;
                    if (!byId.TryGetValue(id, out var t)) continue;
                    var l = lists[t];
                    long time = l.Next;
                    if (Find(b, traf, "tfdt") is { } tfdt) time = b[tfdt.Start] == 1 ? (long)U64(b, tfdt.Start + 4) : U32(b, tfdt.Start + 4);
                    long dataPos = baseOffset;
                    foreach (var trun in Children(b, traf.Start, traf.End).Where(c => c.Type == "trun"))
                    {
                        uint tf = U32(b, trun.Start) & 0xFFFFFF;
                        uint count = U32(b, trun.Start + 4);
                        int r = trun.Start + 8;
                        if ((tf & 0x1) != 0) { dataPos = baseOffset + (int)U32(b, r); r += 4; }
                        uint? firstFlags = null;
                        if ((tf & 0x4) != 0) { firstFlags = U32(b, r); r += 4; }
                        for (uint i = 0; i < count && r <= trun.End; i++)
                        {
                            uint duration = (tf & 0x100) != 0 ? U32(b, (r += 4) - 4) : defDuration;
                            uint sampleSize = (tf & 0x200) != 0 ? U32(b, (r += 4) - 4) : defSize;
                            uint sampleFlags = (tf & 0x400) != 0 ? U32(b, (r += 4) - 4) : i == 0 && firstFlags != null ? firstFlags.Value : defFlags;
                            int cts = (tf & 0x800) != 0 ? (int)U32(b, (r += 4) - 4) : 0;
                            if ((tf & 0x800) != 0) anyCts = true;
                            if ((sampleFlags & 0x10000) == 0) l.Sync.Add(l.Sizes.Count); // not sample_is_non_sync_sample
                            l.Offsets.Add(dataPos); l.Sizes.Add((int)sampleSize); l.Dts.Add(time); l.Cts.Add(cts);
                            dataPos += sampleSize;
                            time += duration;
                        }
                        previousEnd = dataPos;
                    }
                    lists[t] = l with { Next = time };
                }
            }
            p += size;
        }
        foreach (var (t, l) in lists)
        {
            t.Offsets = l.Offsets.ToArray(); t.Sizes = l.Sizes.ToArray(); t.Dts = l.Dts.ToArray();
            t.Cts = anyCts ? l.Cts.ToArray() : null;
            t.Sync = l.Sync.Count == t.Sizes.Length ? null : l.Sync;
        }
        AppLog.Write($"mp4: fragmented, {fragments} fragments; {string.Join(", ", tracks.Select(t => $"track #{t.Info.Number} {t.Sizes.Length} samples"))}");
    }

    /// <summary>
    /// For each base layer sample, the enhancement layer sample with the same decode time (both tracks' first
    /// samples taken as the same time, in case their edit lists differ), or -1.
    /// </summary>
    private static int[] MatchSamples(Track bl, Track el)
    {
        var index = new int[bl.Sizes.Length];
        double tolerance = bl.Dts.Length > 1 ? 0.25 * (bl.Dts[^1] - bl.Dts[0]) / (bl.Dts.Length - 1) / bl.Timescale : 0.001;
        double Bl(int i) => (bl.Dts[i] - bl.Dts[0]) / (double)bl.Timescale;
        double El(int j) => (el.Dts[j] - (el.Dts.Length > 0 ? el.Dts[0] : 0)) / (double)el.Timescale;
        int j = 0, matched = 0;
        for (int i = 0; i < index.Length; i++)
        {
            while (j < el.Dts.Length && El(j) < Bl(i) - tolerance) j++;
            index[i] = j < el.Dts.Length && Math.Abs(El(j) - Bl(i)) <= tolerance ? j : -1;
            if (index[i] >= 0) matched++;
        }
        AppLog.Write($"mp4: Dolby Vision enhancement layer track #{el.Info.Number}: {matched} of {index.Length} frames matched");
        return index;
    }

    /// <summary>The base layer frame with the enhancement layer sample's RPU NAL unit(s) appended.</summary>
    private byte[] WithRpu(Track bl, byte[] buf, int off, int len, byte[] elBuf, int elOff, int elLen, bool key)
    {
        var output = new MemoryStream(len + 1024 + (EmbedEnhancementLayer ? elLen + 1024 : 0));
        output.Write(buf, off, len);
        int elSize = bl.Enhancement!.NalLengthSize, size = bl.NalLengthSize;
        if (EmbedEnhancementLayer && key)
            foreach (var ps in Fel.Nal.ParameterSets(bl.Enhancement.Info.CodecPrivate))
                Fel.Nal.WriteWrapped(output, size, ps, 0, ps.Length);
        for (int p = elOff, end = elOff + elLen; p + elSize <= end;)
        {
            int n = 0;
            for (int k = 0; k < elSize; k++) n = (n << 8) | elBuf[p + k];
            int nal = p + elSize;
            if (n <= 0 || nal + n > end) break;
            if (((elBuf[nal] >> 1) & 63) == 62)
            {
                for (int k = size - 1; k >= 0; k--) output.WriteByte((byte)(n >> (8 * k)));
                output.Write(elBuf, nal, n);
            }
            else if (EmbedEnhancementLayer) Fel.Nal.WriteWrapped(output, size, elBuf, nal, n);
            p = nal + n;
        }
        return output.ToArray();
    }

    // ---------------------------------------------------------------- cluster contents

    public List<(long Time, long Offset, int Length)>? Locate(int clusterIndex, ulong track)
    {
        var t = _tracks.FirstOrDefault(x => x.Info.Number == track);
        if (t == null || t.IsText || t.Enhancement != null) return null; // dual-track Dolby Vision: the RPUs are in the other track
        var frames = new List<(long, long, int)>();
        for (int i = t.ClusterStart[clusterIndex]; i < t.ClusterStart[clusterIndex + 1]; i++) frames.Add((t.Pts(i), t.Offsets[i], t.Sizes[i]));
        return frames;
    }

    public List<MkvFrame> ReadFrames(int clusterIndex)
    {
        // Read the cluster's samples in a few large reads: samples close together in the file share one.
        var samples = new List<(Track T, int I)>();
        foreach (var t in _tracks)
            for (int i = t.ClusterStart[clusterIndex]; i < t.ClusterStart[clusterIndex + 1]; i++) samples.Add((t, i));
        var reads = new List<(Track T, int I)>(samples);
        foreach (var (t, i) in samples)
            if (t.EnhancementIndex is { } ei && ei[i] >= 0) reads.Add((t.Enhancement!, ei[i]));
        var byOffset = reads.OrderBy(s => s.T.Offsets[s.I]).ToList();
        var data = new Dictionary<(Track, int), (byte[] Buf, int Off)>();
        for (int a = 0; a < byOffset.Count;)
        {
            long start = byOffset[a].T.Offsets[byOffset[a].I], end = start + byOffset[a].T.Sizes[byOffset[a].I];
            int z = a + 1;
            while (z < byOffset.Count)
            {
                long o = byOffset[z].T.Offsets[byOffset[z].I], e = o + byOffset[z].T.Sizes[byOffset[z].I];
                if (o > end + (256 << 10) || Math.Max(end, e) - start > (64 << 20)) break;
                end = Math.Max(end, e);
                z++;
            }
            var buf = ReadAt(start, (int)(end - start));
            for (int k = a; k < z; k++) data[(byOffset[k].T, byOffset[k].I)] = (buf, (int)(byOffset[k].T.Offsets[byOffset[k].I] - start));
            a = z;
        }

        var frames = new List<MkvFrame>(samples.Count);
        foreach (var (t, i) in samples)
        {
            var (buf, off) = data[(t, i)];
            int len = t.Sizes[i];
            if (t.IsText) // tx3g: 16-bit text length, the UTF-8 text, then optional style boxes
            {
                if (len < 2) continue;
                int textLength = Math.Min((buf[off] << 8) | buf[off + 1], len - 2);
                if (textLength == 0) continue;
                off += 2;
                len = textLength;
            }
            if (t.EnhancementIndex is { } ei && ei[i] >= 0)
            {
                var (elBuf, elOff) = data[(t.Enhancement!, ei[i])];
                buf = WithRpu(t, buf, off, len, elBuf, elOff, t.Enhancement!.Sizes[ei[i]], t.Sync == null || t.Sync.Contains(i));
                off = 0;
                len = buf.Length;
            }
            frames.Add(new MkvFrame(t.Info.Number, t.Pts(i), t.Sync == null || t.Sync.Contains(i), buf, off, len, t.DurationUnits(i), 0));
        }
        return frames;
    }
}
