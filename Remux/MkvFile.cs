using System.IO.Compression;
using DVPlayer.Streaming;

namespace DVPlayer.Remux;

internal sealed class MkvTrack
{
    public const int Video = 1, Audio = 2, Subtitle = 17;

    public ulong Number;
    public int Type;
    public string CodecId = "";
    public byte[]? CodecPrivate;
    public string? Name;
    public string Language = "eng";
    public bool Enabled = true;
    public bool Default = true;
    public bool Forced;
    public ulong DefaultDurationNs;
    public ulong Uid;
    public long? Bitrate;       // bits per second, if the file says (Matroska statistics tags) or it was counted (MP4)
    public long? FrameCount;

    // video
    public int PixelWidth, PixelHeight, DisplayWidth, DisplayHeight;
    public int? Matrix, Range, Transfer, Primaries, MaxCll, MaxFall;
    public double[]? Mastering; // Rx Ry Gx Gy Bx By Wx Wy Lmax Lmin
    public uint DvConfigType;   // 'dvcC' / 'dvvC' / 'dvwC' as a big-endian FourCC, 0 if none
    public byte[]? DvConfig;    // the Dolby Vision decoder configuration record

    // audio
    public double SampleRate = 8000;
    public int Channels = 1;
    public int BitDepth;

    // content encodings
    public byte[]? StripHeader; // header stripping: these bytes were removed from the start of every frame
    public bool Zlib;
    public bool Encrypted;
}

internal readonly record struct MkvCluster(long Offset, long Size, long Timestamp);

/// <summary>One frame from a block (a laced block yields several, with LaceIndex counting up).</summary>
internal readonly record struct MkvFrame(ulong Track, long Timestamp, bool Key, byte[] Buffer, int Offset, int Length, long Duration, int LaceIndex)
{
    public ReadOnlySpan<byte> Data => Buffer.AsSpan(Offset, Length);
}

/// <summary>What the remuxer reads: a Matroska file, or an MP4 file presented the same way (Mp4File).</summary>
internal interface IRemuxSource : IDisposable
{
    string Container { get; }                     // "MKV" / "MP4"
    /// <summary>Container-level facts for the info dialog (title, writing application, brands, ...).</summary>
    List<(string Key, string Value)> General { get; }
    ulong TimestampScale { get; }                 // ns per timestamp unit
    double Duration { get; }                      // in timestamp units
    List<MkvTrack> Tracks { get; }
    /// <summary>Consecutive pieces of the file, each with its frames' earliest timestamp.</summary>
    List<MkvCluster> Clusters { get; }
    /// <summary>Video key frames: (time in units, offset of the cluster that starts with one).</summary>
    List<(long Time, long ClusterOffset)> Cues { get; }
    /// <summary>A cluster's frames; each track's in decode order.</summary>
    List<MkvFrame> ReadFrames(int clusterIndex);
    /// <summary>
    /// Where one track's frames in a cluster are in the file, found without reading them: (timestamp, offset, length),
    /// in decode order. Null if they can't be read in place (laced or compressed frames, or frames put together from
    /// two tracks): read the cluster with <see cref="ReadFrames"/> then.
    /// </summary>
    List<(long Time, long Offset, int Length)>? Locate(int clusterIndex, ulong track);
    /// <summary>Reads part of the file (less at its end).</summary>
    byte[] ReadAt(long offset, int count);
    /// <summary>The file's bytes (a local file, or a streamed one).</summary>
    ByteSource Bytes { get; }
    /// <summary>Where a cluster's data starts in the file (for a streamed file: where to read ahead from).</summary>
    long FileOffset(int clusterIndex);
    /// <summary>True if a cluster's frames can be read without waiting for the network (always, for a local file).</summary>
    bool IsCached(int clusterIndex);
}

/// <summary>
/// Reads the structure of a Matroska file without reading its media data: header, tracks, cues and the position
/// and timestamp of every cluster (one small read per cluster). Cluster contents are read on demand.
/// </summary>
internal sealed class MkvFile : IRemuxSource
{
    public string Container => "MKV";
    public List<(string Key, string Value)> General { get; } = new();
    private const uint IdEbml = 0x1A45DFA3, IdSegment = 0x18538067, IdInfo = 0x1549A966, IdTracks = 0x1654AE6B,
        IdCues = 0x1C53BB6B, IdCluster = 0x1F43B675, IdTimestamp = 0xE7, IdSeekHead = 0x114D9B74, IdTags = 0x1254C367;

    private readonly ByteSource _bytes;

    public ByteSource Bytes => _bytes;
    public long FileLength { get; }
    public long SegmentDataStart { get; private set; }
    public ulong TimestampScale { get; private set; } = 1_000_000; // ns per timestamp unit
    public double Duration { get; private set; }                    // in timestamp units
    public List<MkvTrack> Tracks { get; } = new();
    public List<MkvCluster> Clusters { get; } = new();
    /// <summary>Video key frames listed in Cues: (time in units, absolute cluster offset).</summary>
    public List<(long Time, long ClusterOffset)> Cues { get; } = new();

    private MkvFile(ByteSource bytes)
    {
        _bytes = bytes;
        FileLength = bytes.Length;
    }

    public void Dispose() => _bytes.Dispose();

    public byte[] ReadAt(long offset, int count)
    {
        count = (int)Math.Max(0, Math.Min(count, FileLength - offset));
        var buf = new byte[count];
        int read = _bytes.Read(buf, offset);
        return read == count ? buf : buf[..read];
    }

    public long FileOffset(int clusterIndex) => Clusters[clusterIndex].Offset;

    public bool IsCached(int clusterIndex) =>
        _bytes.IsCached(Clusters[clusterIndex].Offset, Clusters[clusterIndex].Offset + Clusters[clusterIndex].Size);

    private (uint Id, long Size, int HeaderLength) ReadHeaderAt(long offset)
    {
        var b = ReadAt(offset, 12);
        int idLen = Ebml.ReadId(b, out uint id);
        if (idLen == 0) return (0, 0, 0);
        int sizeLen = Ebml.ReadSize(b.AsSpan(idLen), out long size);
        if (sizeLen == 0) return (0, 0, 0);
        return (id, size, idLen + sizeLen);
    }

    public static MkvFile Open(string path)
    {
        var mkv = new MkvFile(ByteSource.Open(path));
        try
        {
            mkv.ReadStructure();
            return mkv;
        }
        catch
        {
            mkv.Dispose();
            throw;
        }
    }

    private void ReadStructure()
    {
        var (id, size, hl) = ReadHeaderAt(0);
        if (id != IdEbml) throw new InvalidDataException("not a Matroska file");
        long pos = hl + size;

        (id, size, hl) = ReadHeaderAt(pos);
        if (id != IdSegment) throw new InvalidDataException("no Matroska segment");
        SegmentDataStart = pos + hl;
        long segEnd = size == Ebml.UnknownSize ? FileLength : Math.Min(FileLength, SegmentDataStart + size);

        // Walk the top-level elements. Clusters are only indexed (one small read each). A streamed file is indexed
        // from its cues instead (one read for all of them), since a read per cluster would take minutes.
        var seekHead = new Dictionary<uint, long>();
        pos = SegmentDataStart;
        bool streamed = _bytes.IsStreamed;
        while (pos < segEnd)
        {
            (id, size, hl) = ReadHeaderAt(pos);
            if (hl == 0) break;
            if (size == Ebml.UnknownSize)
            {
                if (id == IdCluster) throw new NotSupportedException("clusters of unknown size (live-recorded files)");
                size = segEnd - pos - hl;
            }
            long dataStart = pos + hl;
            if (id == IdCluster && streamed)
            {
                streamed = false;
                if (IndexFromCues(pos, segEnd, seekHead)) break;
                AppLog.Write("mkv: the streamed file has no usable cue index; reading the header of every cluster (slow over the internet)");
            }
            switch (id)
            {
                case IdSeekHead when size < 1024 * 1024: ParseSeekHead(ReadAt(dataStart, (int)size), seekHead); break;
                case IdInfo: ParseInfo(ReadAt(dataStart, (int)size)); break;
                case IdTracks: ParseTracks(ReadAt(dataStart, (int)size)); break;
                case IdCues when size < 64 * 1024 * 1024: ParseCues(ReadAt(dataStart, (int)size)); break;
                case IdTags when size < 16 * 1024 * 1024: ParseTags(ReadAt(dataStart, (int)size)); break;
                case IdCluster: Clusters.Add(new MkvCluster(pos, hl + size, ReadClusterTimestamp(dataStart, size))); break;
            }
            pos = dataStart + size;
        }
        if (Clusters.Count == 0) throw new InvalidDataException("no clusters");
        // A cluster lasts seconds, so a duration far past the last one is wrong (seen in files with broken
        // subtitle durations); then the end of the last cluster's last audio or video frame is used.
        double slack = 30e9 / TimestampScale;
        if (Duration <= 0 || Duration > Clusters[^1].Timestamp + slack)
        {
            Duration = Clusters[^1].Timestamp;
            try
            {
                foreach (var f in ReadFrames(Clusters.Count - 1))
                    if (Tracks.Find(t => t.Number == f.Track) is { Type: MkvTrack.Video or MkvTrack.Audio } track)
                    {
                        double frame = f.Duration > 0 ? f.Duration : track.DefaultDurationNs / (double)TimestampScale;
                        Duration = Math.Max(Duration, f.Timestamp + frame);
                    }
            }
            catch (Exception) { } // keep the cluster start
        }
    }

    /// <summary>
    /// Builds the cluster index from the cues: each cluster a cue points to starts a piece that runs to the next one
    /// (a cluster without a key frame, which no cue points to, joins the piece before it; <see cref="ReadFrames"/> reads
    /// every cluster in a piece). A piece's time is its cue's, the time of its first key frame. False if the file has
    /// no cues to build it from.
    /// </summary>
    private bool IndexFromCues(long firstCluster, long segEnd, Dictionary<uint, long> seekHead)
    {
        // The cues and tags are usually after the clusters, found through the seek head (or a second one it lists).
        if (!seekHead.ContainsKey(IdCues) && seekHead.TryGetValue(IdSeekHead, out long second) && second > firstCluster
            && ReadHeaderAt(second) is { Id: IdSeekHead, Size: > 0 and < 1024 * 1024 } sh)
            ParseSeekHead(ReadAt(second + sh.HeaderLength, (int)sh.Size), seekHead);
        if (Cues.Count == 0 && seekHead.TryGetValue(IdCues, out long cues) && ReadHeaderAt(cues) is { Id: IdCues, Size: > 0 and < 64 * 1024 * 1024 } c)
            ParseCues(ReadAt(cues + c.HeaderLength, (int)c.Size));
        if (seekHead.TryGetValue(IdTags, out long tags) && tags > firstCluster && ReadHeaderAt(tags) is { Id: IdTags, Size: > 0 and < 16 * 1024 * 1024 } t)
            ParseTags(ReadAt(tags + t.HeaderLength, (int)t.Size));
        var starts = Cues.Where(q => q.ClusterOffset >= firstCluster && q.ClusterOffset < segEnd)
            .GroupBy(q => q.ClusterOffset).Select(g => (Offset: g.Key, Time: g.Min(q => q.Time))).OrderBy(x => x.Offset).ToList();
        if (starts.Count == 0 || ReadHeaderAt(starts[^1].Offset).Id != IdCluster) return false;
        if (starts[0].Offset != firstCluster)
        {
            var (_, size, hl) = ReadHeaderAt(firstCluster);
            starts.Insert(0, (firstCluster, Math.Min(starts[0].Time, ReadClusterTimestamp(firstCluster + hl, size))));
        }
        // The clusters end where the first element after them starts (cues, tags, ...), or with the segment.
        long end = segEnd;
        foreach (var p in seekHead.Values)
            if (p > starts[^1].Offset && p < end) end = p;
        long time = 0;
        for (int i = 0; i < starts.Count; i++)
        {
            long next = i + 1 < starts.Count ? starts[i + 1].Offset : end;
            time = Math.Max(time, starts[i].Time);
            Clusters.Add(new MkvCluster(starts[i].Offset, next - starts[i].Offset, time));
        }
        AppLog.Write($"mkv: streamed file indexed from its cues: {Clusters.Count:N0} pieces");
        return true;
    }

    /// <summary>The seek head's entries: element ID → position in the file (clusters left out).</summary>
    private void ParseSeekHead(byte[] b, Dictionary<uint, long> into)
    {
        foreach (var seek in Ebml.Children(b, 0, b.Length))
        {
            if (seek.Id != 0x4DBB) continue;
            uint id = 0;
            long position = -1;
            foreach (var e in Ebml.Children(b, seek.DataStart, seek.End))
            {
                if (e.Id == 0x53AB) foreach (byte x in Ebml.Data(b, e)) id = id << 8 | x;
                else if (e.Id == 0x53AC) position = (long)Ebml.UInt(Ebml.Data(b, e));
            }
            if (id != 0 && id != IdCluster && position >= 0) into.TryAdd(id, SegmentDataStart + position);
        }
    }

    private long ReadClusterTimestamp(long dataStart, long size)
    {
        var b = ReadAt(dataStart, (int)Math.Min(size, 64));
        foreach (var e in Ebml.Children(b, 0, b.Length))
            if (e.Id == IdTimestamp) return (long)Ebml.UInt(Ebml.Data(b, e));
        // Timestamp is required to come first; fall back to reading the whole cluster.
        b = ReadAt(dataStart, (int)size);
        foreach (var e in Ebml.Children(b, 0, b.Length))
            if (e.Id == IdTimestamp) return (long)Ebml.UInt(Ebml.Data(b, e));
        return 0;
    }

    private void ParseInfo(byte[] b)
    {
        foreach (var e in Ebml.Children(b, 0, b.Length))
        {
            var d = Ebml.Data(b, e);
            switch (e.Id)
            {
                case 0x2AD7B1: TimestampScale = Math.Max(1, Ebml.UInt(d)); break;
                case 0x4489: Duration = Ebml.Float(d); break;
                case 0x7BA9: General.Add(("Title", Ebml.String(d))); break;
                case 0x4D80: General.Add(("Muxing application", Ebml.String(d))); break;
                case 0x5741: General.Add(("Writing application", Ebml.String(d))); break;
                case 0x4461 when d.Length == 8: // nanoseconds since 2001-01-01
                    var date = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(d) / 100);
                    General.Add(("Encoded", date.ToString("yyyy-MM-dd HH:mm:ss 'UTC'")));
                    break;
            }
        }
    }

    private void ParseCues(byte[] b)
    {
        var videoTracks = Tracks.Where(t => t.Type == MkvTrack.Video).Select(t => t.Number).ToHashSet();
        foreach (var point in Ebml.Children(b, 0, b.Length))
        {
            if (point.Id != 0xBB) continue;
            long time = -1;
            foreach (var e in Ebml.Children(b, point.DataStart, point.End))
            {
                if (e.Id == 0xB3) time = (long)Ebml.UInt(Ebml.Data(b, e));
                else if (e.Id == 0xB7)
                {
                    ulong track = 0;
                    long cluster = -1;
                    foreach (var p in Ebml.Children(b, e.DataStart, e.End))
                    {
                        if (p.Id == 0xF7) track = Ebml.UInt(Ebml.Data(b, p));
                        else if (p.Id == 0xF1) cluster = (long)Ebml.UInt(Ebml.Data(b, p));
                    }
                    if (time >= 0 && cluster >= 0 && (videoTracks.Count == 0 || videoTracks.Contains(track)))
                        Cues.Add((time, SegmentDataStart + cluster));
                }
            }
        }
    }

    private void ParseTracks(byte[] b)
    {
        foreach (var entry in Ebml.Children(b, 0, b.Length))
        {
            if (entry.Id != 0xAE) continue;
            var t = new MkvTrack();
            foreach (var e in Ebml.Children(b, entry.DataStart, entry.End))
            {
                var d = Ebml.Data(b, e);
                switch (e.Id)
                {
                    case 0xD7: t.Number = Ebml.UInt(d); break;
                    case 0x83: t.Type = (int)Ebml.UInt(d); break;
                    case 0x86: t.CodecId = Ebml.String(d); break;
                    case 0x63A2: t.CodecPrivate = d.ToArray(); break;
                    case 0x536E: t.Name = Ebml.String(d); break;
                    case 0x22B59C: t.Language = Ebml.String(d); break;
                    case 0xB9: t.Enabled = Ebml.UInt(d) != 0; break;
                    case 0x88: t.Default = Ebml.UInt(d) != 0; break;
                    case 0x55AA: t.Forced = Ebml.UInt(d) != 0; break;
                    case 0x73C5: t.Uid = Ebml.UInt(d); break;
                    case 0x23E383: t.DefaultDurationNs = Ebml.UInt(d); break;
                    case 0xE0: ParseVideo(b, e, t); break;
                    case 0xE1: ParseAudio(b, e, t); break;
                    case 0x6D80: ParseEncodings(b, e, t); break;
                    case 0x41E4: ParseBlockAdditionMapping(b, e, t); break;
                }
            }
            Tracks.Add(t);
        }
    }

    private static void ParseVideo(byte[] b, Ebml.Element video, MkvTrack t)
    {
        foreach (var e in Ebml.Children(b, video.DataStart, video.End))
        {
            var d = Ebml.Data(b, e);
            switch (e.Id)
            {
                case 0xB0: t.PixelWidth = (int)Ebml.UInt(d); break;
                case 0xBA: t.PixelHeight = (int)Ebml.UInt(d); break;
                case 0x54B0: t.DisplayWidth = (int)Ebml.UInt(d); break;
                case 0x54BA: t.DisplayHeight = (int)Ebml.UInt(d); break;
                case 0x55B0: ParseColour(b, e, t); break;
            }
        }
    }

    private static void ParseColour(byte[] b, Ebml.Element colour, MkvTrack t)
    {
        foreach (var e in Ebml.Children(b, colour.DataStart, colour.End))
        {
            var d = Ebml.Data(b, e);
            switch (e.Id)
            {
                case 0x55B1: t.Matrix = (int)Ebml.UInt(d); break;
                case 0x55B9: t.Range = (int)Ebml.UInt(d); break;
                case 0x55BA: t.Transfer = (int)Ebml.UInt(d); break;
                case 0x55BB: t.Primaries = (int)Ebml.UInt(d); break;
                case 0x55BC: t.MaxCll = (int)Ebml.UInt(d); break;
                case 0x55BD: t.MaxFall = (int)Ebml.UInt(d); break;
                case 0x55D0:
                    var m = new double[10];
                    bool any = false;
                    foreach (var x in Ebml.Children(b, e.DataStart, e.End))
                    {
                        int i = x.Id switch
                        {
                            0x55D1 => 0, 0x55D2 => 1, 0x55D3 => 2, 0x55D4 => 3, 0x55D5 => 4,
                            0x55D6 => 5, 0x55D7 => 6, 0x55D8 => 7, 0x55D9 => 8, 0x55DA => 9, _ => -1,
                        };
                        if (i < 0) continue;
                        m[i] = Ebml.Float(Ebml.Data(b, x));
                        any = true;
                    }
                    if (any) t.Mastering = m;
                    break;
            }
        }
    }

    /// <summary>Statistics tags (mkvmerge writes BPS and NUMBER_OF_FRAMES for every track).</summary>
    private void ParseTags(byte[] b)
    {
        foreach (var tag in Ebml.Children(b, 0, b.Length).Where(e => e.Id == 0x7373))
        {
            ulong uid = 0;
            var simple = new List<(string Name, string Value)>();
            foreach (var e in Ebml.Children(b, tag.DataStart, tag.End))
            {
                if (e.Id == 0x63C0)
                    foreach (var x in Ebml.Children(b, e.DataStart, e.End))
                        if (x.Id == 0x63C5) uid = Ebml.UInt(Ebml.Data(b, x));
                if (e.Id == 0x67C8)
                {
                    string? name = null, value = null;
                    foreach (var x in Ebml.Children(b, e.DataStart, e.End))
                        if (x.Id == 0x45A3) name = Ebml.String(Ebml.Data(b, x));
                        else if (x.Id == 0x4487) value = Ebml.String(Ebml.Data(b, x));
                    if (name != null && value != null) simple.Add((name, value));
                }
            }
            if (uid == 0 || Tracks.Find(t => t.Uid == uid) is not { } track) continue;
            foreach (var (name, value) in simple)
            {
                if (name == "BPS" && long.TryParse(value, out long bps)) track.Bitrate = bps;
                else if (name == "NUMBER_OF_FRAMES" && long.TryParse(value, out long n)) track.FrameCount = n;
            }
        }
    }

    private static void ParseAudio(byte[] b, Ebml.Element audio, MkvTrack t)
    {
        foreach (var e in Ebml.Children(b, audio.DataStart, audio.End))
        {
            var d = Ebml.Data(b, e);
            if (e.Id == 0xB5) t.SampleRate = Ebml.Float(d);
            else if (e.Id == 0x9F) t.Channels = (int)Ebml.UInt(d);
            else if (e.Id == 0x6264) t.BitDepth = (int)Ebml.UInt(d);
        }
    }

    private static void ParseEncodings(byte[] b, Ebml.Element encodings, MkvTrack t)
    {
        foreach (var enc in Ebml.Children(b, encodings.DataStart, encodings.End))
        {
            if (enc.Id != 0x6240) continue;
            ulong type = 0;
            foreach (var e in Ebml.Children(b, enc.DataStart, enc.End))
            {
                if (e.Id == 0x5033) type = Ebml.UInt(Ebml.Data(b, e));
                else if (e.Id == 0x5035) t.Encrypted = true; // ContentEncryption
                else if (e.Id == 0x5034)
                {
                    ulong algo = 0;
                    byte[]? settings = null;
                    foreach (var c in Ebml.Children(b, e.DataStart, e.End))
                    {
                        if (c.Id == 0x4254) algo = Ebml.UInt(Ebml.Data(b, c));
                        else if (c.Id == 0x4255) settings = Ebml.Data(b, c).ToArray();
                    }
                    if (algo == 3) t.StripHeader = settings ?? Array.Empty<byte>();
                    else if (algo == 0) t.Zlib = true;
                    else t.Encrypted = true; // bzlib / lzo1x: not supported, treat like an unreadable track
                }
            }
            if (type == 1) t.Encrypted = true;
        }
    }

    private static void ParseBlockAdditionMapping(byte[] b, Ebml.Element mapping, MkvTrack t)
    {
        uint type = 0;
        byte[]? extra = null;
        foreach (var e in Ebml.Children(b, mapping.DataStart, mapping.End))
        {
            if (e.Id == 0x41E7) type = (uint)Ebml.UInt(Ebml.Data(b, e));
            else if (e.Id == 0x41ED) extra = Ebml.Data(b, e).ToArray();
        }
        // 'dvcC', 'dvvC', 'dvwC': Dolby Vision configuration record, stored exactly as in the MP4 box.
        if (extra != null && (type == 0x64766343 || type == 0x64767643 || type == 0x64767743))
        {
            t.DvConfigType = type;
            t.DvConfig = extra;
        }
    }

    // ---------------------------------------------------------------- cluster contents

    public List<(long Time, long Offset, int Length)>? Locate(int clusterIndex, ulong trackNumber)
    {
        var track = Tracks.FirstOrDefault(t => t.Number == trackNumber);
        if (track == null || track.StripHeader != null || track.Zlib || track.Encrypted) return null;
        var c = Clusters[clusterIndex];
        var frames = new List<(long, long, int)>();
        long clusterTs = c.Timestamp;
        // Walk the clusters' elements by their headers, and a block group's too, skipping their data. (A streamed
        // file's piece may hold more than one cluster; see IndexFromCues.)
        var pending = new Stack<(long Start, long End)>();
        pending.Push((c.Offset, c.Offset + c.Size));
        while (pending.Count > 0)
        {
            var (p, end) = pending.Pop();
            while (p < end)
            {
                // The element header (up to 12 bytes) and, for a block, its own header (track, timecode, flags).
                var b = ReadAt(p, 24);
                int idLen = Ebml.ReadId(b, out uint id);
                if (idLen == 0) return null;
                int sizeLen = Ebml.ReadSize(b.AsSpan(idLen), out long size);
                if (sizeLen == 0 || size < 0 || p + idLen + sizeLen + size > end) return null;
                long data = p + idLen + sizeLen;
                int h = idLen + sizeLen;
                if (id == IdTimestamp) clusterTs = (long)Ebml.UInt(ReadAt(data, (int)size));
                else if (id is 0xA0 or IdCluster) { pending.Push((data + size, end)); end = data + size; p = data; continue; }
                else if (id is 0xA3 or 0xA1)
                {
                    int n = Ebml.ReadSize(b.AsSpan(h), out long number);
                    if (n == 0 || h + n + 3 > b.Length) return null;
                    if ((ulong)number == trackNumber)
                    {
                        if (((b[h + n + 2] >> 1) & 3) != 0) return null; // laced
                        short rel = (short)((b[h + n] << 8) | b[h + n + 1]);
                        frames.Add((clusterTs + rel, data + n + 3, (int)(size - n - 3)));
                    }
                }
                p = data + size;
            }
        }
        return frames;
    }

    /// <summary>Reads a whole cluster and splits it into frames, in file order.</summary>
    public List<MkvFrame> ReadFrames(int clusterIndex)
    {
        var c = Clusters[clusterIndex];
        if (c.Size > int.MaxValue) throw new NotSupportedException("cluster larger than 2 GB");
        var buf = ReadAt(c.Offset, (int)c.Size);
        var frames = new List<MkvFrame>();
        var tracks = Tracks.ToDictionary(t => t.Number);

        // A cluster (or, in a streamed file, a piece of clusters; see IndexFromCues).
        foreach (var cluster in Ebml.Children(buf, 0, buf.Length))
        {
            if (cluster.Id == IdCluster) ReadClusterFrames(buf, cluster, c.Timestamp, tracks, frames);
        }
        return frames;
    }

    private static void ReadClusterFrames(byte[] buf, Ebml.Element cluster, long clusterTs, Dictionary<ulong, MkvTrack> tracks, List<MkvFrame> frames)
    {
        foreach (var e in Ebml.Children(buf, cluster.DataStart, cluster.End))
        {
            if (e.Id == IdTimestamp) clusterTs = (long)Ebml.UInt(Ebml.Data(buf, e));
            else if (e.Id == 0xA3) ParseBlock(buf, e.DataStart, e.DataLength, clusterTs, simple: true, hasReference: false, duration: -1, tracks, frames);
            else if (e.Id == 0xA0)
            {
                Ebml.Element? block = null;
                bool hasRef = false;
                long duration = -1;
                foreach (var g in Ebml.Children(buf, e.DataStart, e.End))
                {
                    if (g.Id == 0xA1) block = g;
                    else if (g.Id == 0xFB) hasRef = true;
                    else if (g.Id == 0x9B) duration = (long)Ebml.UInt(Ebml.Data(buf, g));
                }
                if (block is { } bl) ParseBlock(buf, bl.DataStart, bl.DataLength, clusterTs, simple: false, hasRef, duration, tracks, frames);
            }
        }
    }

    private static void ParseBlock(byte[] buf, int start, int length, long clusterTs, bool simple, bool hasReference, long duration,
        Dictionary<ulong, MkvTrack> tracks, List<MkvFrame> frames)
    {
        int end = start + length;
        int n = Ebml.ReadSize(buf.AsSpan(start, length), out long trackNumber);
        if (n == 0 || start + n + 3 > end) return;
        int p = start + n;
        short rel = (short)((buf[p] << 8) | buf[p + 1]);
        byte flags = buf[p + 2];
        p += 3;
        bool key = simple ? (flags & 0x80) != 0 : !hasReference;
        long ts = clusterTs + rel;
        tracks.TryGetValue((ulong)trackNumber, out var track);

        int lacing = (flags >> 1) & 3;
        if (lacing == 0)
        {
            AddFrame(track, (ulong)trackNumber, ts, key, buf, p, end - p, duration, 0, frames);
            return;
        }

        int count = buf[p++] + 1;
        var sizes = new int[count];
        int known = 0;
        switch (lacing)
        {
            case 1: // Xiph
                for (int i = 0; i < count - 1; i++)
                {
                    int s = 0, v;
                    do { v = buf[p++]; s += v; } while (v == 255);
                    sizes[i] = s;
                    known += s;
                }
                break;
            case 3: // EBML
            {
                int len = Ebml.ReadSize(buf.AsSpan(p, end - p), out long first);
                p += len;
                sizes[0] = (int)first;
                known = sizes[0];
                for (int i = 1; i < count - 1; i++)
                {
                    len = Ebml.ReadSize(buf.AsSpan(p, end - p), out long raw);
                    p += len;
                    long delta = raw - ((1L << (7 * len - 1)) - 1);
                    sizes[i] = (int)(sizes[i - 1] + delta);
                    known += sizes[i];
                }
                break;
            }
            case 2: // fixed
                for (int i = 0; i < count - 1; i++) { sizes[i] = (end - p) / count; known += sizes[i]; }
                break;
        }
        sizes[count - 1] = end - p - known;

        for (int i = 0; i < count; i++)
        {
            if (sizes[i] < 0 || p + sizes[i] > end) return;
            AddFrame(track, (ulong)trackNumber, ts, key, buf, p, sizes[i], i == 0 ? duration : -1, i, frames);
            p += sizes[i];
        }
    }

    private static void AddFrame(MkvTrack? track, ulong number, long ts, bool key, byte[] buf, int offset, int length, long duration,
        int laceIndex, List<MkvFrame> frames)
    {
        if (track?.StripHeader is { } strip)
        {
            var data = new byte[strip.Length + length];
            strip.CopyTo(data, 0);
            Buffer.BlockCopy(buf, offset, data, strip.Length, length);
            frames.Add(new MkvFrame(number, ts, key, data, 0, data.Length, duration, laceIndex));
        }
        else if (track?.Zlib == true)
        {
            using var input = new MemoryStream(buf, offset, length);
            using var z = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            z.CopyTo(output);
            var data = output.ToArray();
            frames.Add(new MkvFrame(number, ts, key, data, 0, data.Length, duration, laceIndex));
        }
        else frames.Add(new MkvFrame(number, ts, key, buf, offset, length, duration, laceIndex));
    }
}
