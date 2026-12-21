using System.Text;

namespace DVPlayer.Remux;

internal sealed record RemuxSubtitleTrack(ulong Number, string? Name, string Language, string CodecId, bool IsImage);

/// <summary>What happens to Dolby Vision profile 7 (base layer + enhancement layer).</summary>
internal enum Profile7Mode
{
    Auto,     // full enhancement layer (FEL): composed by DV Player; minimal (MEL): converted to 8.1
    Convert,  // always converted to 8.1 for Windows' Dolby Vision (the enhancement layer is dropped)
    Compose,  // always composed by DV Player
}

/// <summary>
/// Presents a Matroska file as a fragmented MP4 file, built on the fly, so Windows' MP4 reader (the only one that
/// hands Dolby Vision to the Dolby Vision plugin) can play it. Nothing is converted ahead of time and the frames are
/// copied unchanged: HEVC in Matroska is already length-prefixed exactly as MP4 wants, and the Dolby Vision
/// configuration record (dvcC / dvvC) is copied from the track's BlockAdditionMapping into the sample description.
///
/// Layout of the virtual file:
///   ftyp, moov (track descriptions, no samples), sidx (one entry per cluster)
///   one slot per Matroska cluster: moof + mdat with that cluster's frames, padded with a 'free' box
///   mfra (random-access table built from the Matroska cues)
/// A cluster's slot is placed at a position computed from its position in the Matroska file (twice its distance
/// from the first cluster, plus some padding), so every slot can be found without converting what comes before it,
/// and a slot is always big enough for the fragment built from its cluster.
/// </summary>
internal sealed class MkvToMp4Stream : Stream
{
    private const long SlotPadding = 4096;
    private const int TailRoom = 1 << 20; // a free box before the mfra (see the layout)
    private const int CacheSize = 4;

    private sealed class OutTrack
    {
        public int Id;
        public MkvTrack Mkv = null!;
        public bool IsVideo;
        public string Entry = "";        // sample entry type: hvc1, dvh1, avc1, mp4a, ac-3, ec-3
        public byte[]? Config;           // dac3 / dec3 payload, or the AAC AudioSpecificConfig
        public int ObjectType;           // esds objectTypeIndication for mp4a
        public int BitsPerSample = 16;
        public double FrameTicks;        // duration of one frame (0 = unknown)
        public AudioConverter? Converter; // audio Windows can't decode, converted by FFmpeg
        public int Channels, SampleRate;  // set for converted tracks (otherwise the Matroska values)
        public byte[]? DvConfig;         // the Dolby Vision record written to the MP4 (the Matroska one unless converted)
        public uint DvConfigType;
        public bool DvProfile7To81;      // frames are rewritten by DolbyVisionConverter
        public int NalLengthSize = 4;
        public bool WindowsDecoder;      // converted although Windows has a decoder
        public bool Omitted;             // left out of the MP4: DV Player decodes and shows the video itself (FEL)
    }

    private readonly IRemuxSource _mkv;
    private readonly List<OutTrack> _tracks = new();
    private readonly Dictionary<ulong, OutTrack> _byNumber = new();
    private readonly Dictionary<ulong, MkvTrack> _textTracks = new();
    private readonly Dictionary<ulong, object> _imageTracks = new(); // track number -> PgsDecoder or VobSubDecoder
    private readonly uint _timescale;
    private readonly bool _unitTicks;
    private static readonly bool TraceReads = Environment.GetEnvironmentVariable("DVPLAYER_TRACE_READS") == "1";
    private readonly bool _externalVideo;
    private long _shift; // added to every Matroska timestamp, so the earliest one (which may be negative) becomes 0
    private readonly byte[] _head;
    private readonly byte[] _tail;
    private readonly long[] _slotStart; // one per cluster, plus the start of the tail
    private readonly object _sync = new();
    private readonly List<(int Index, Fragment Fragment)> _cache = new();
    private readonly List<(int Index, List<MkvFrame> Frames)> _frameCache = new();
    private readonly HashSet<int> _subtitlesSent = new();
    private long _position;

    /// <summary>A text subtitle line read from the file (raised on the thread that reads the stream).</summary>
    public event Action<ulong, SubCue>? SubtitleCue;

    /// <summary>An image subtitle (PGS / VobSub) read from the file (raised on the thread that reads the stream).</summary>
    public event Action<ulong, RemuxImageCue>? ImageSubtitleCue;

    public IReadOnlyList<RemuxSubtitleTrack> SubtitleTracks { get; }
    public IReadOnlyList<string> SkippedTracks { get; }

    /// <summary>Audio tracks converted because Windows can't decode them, e.g. "#2 TrueHD 8 ch → FLAC".</summary>
    public IReadOnlyList<string> ConvertedTracks { get; private set; } = Array.Empty<string>();

    /// <summary>Track number → what it was converted from and to (for the audio track list).</summary>
    public IReadOnlyDictionary<ulong, string> ConversionLabels { get; private set; } = new Dictionary<ulong, string>();

    public AudioTarget ConversionTarget { get; }

    /// <summary>What the remuxer reads (for the info dialog).</summary>
    public IRemuxSource Source => _mkv;
    /// <summary>True if the first frames carry HDR10+ dynamic metadata.</summary>
    public bool Hdr10Plus { get; }
    /// <summary>The Dolby Vision record written to the MP4 (after any conversion), or null.</summary>
    public byte[]? OutputDvConfig => _tracks[0].DvConfig;

    /// <summary>E.g. "profile 7 (MEL) → 8.1" when the Dolby Vision metadata is converted, otherwise null.</summary>
    public string? DolbyVisionConversion { get; private set; }

    /// <summary>
    /// True when the MP4 has no video: DV Player shows the picture itself (Fel.FelSession), with Windows playing only
    /// the audio (its clock drives the picture). Either the file is Dolby Vision profile 7, whose base and
    /// enhancement layer DV Player composes, Dolby Vision profile 10 (AV1), whose RPU DV Player applies, or HDR10+,
    /// which DV Player tone maps with its per-scene metadata.
    /// </summary>
    public bool ExternalVideo => _externalVideo;

    /// <summary>True when the video is left out of the MP4 because DV Player renders it with its HDR10+ metadata.</summary>
    public bool RendersHdr10Plus { get; }

    /// <summary>True when the video, Dolby Vision profile 10 (AV1), is left out of the MP4 because DV Player renders it.</summary>
    public bool RendersProfile10 { get; }

    /// <summary>The enhancement layer type of a profile 7 file ("FEL" / "MEL"), from the first RPU, else null.</summary>
    public string? EnhancementLayer { get; }

    /// <summary>The video track (also when it is left out of the MP4).</summary>
    public MkvTrack VideoTrack => _tracks[0].Mkv;

    /// <summary>Added to a source timestamp (in its units) to get the MP4 (playback) time.</summary>
    public long Shift => _shift;

    /// <summary>The Matroska track number of each audio track, in the order Windows lists them.</summary>
    public IReadOnlyList<ulong> AudioTrackNumbers => _tracks.Where(t => !t.IsVideo).Select(t => t.Mkv.Number).ToList();
    public string Description { get; }
    public string Container => _mkv.Container;

    public static bool IsMp4(string path) => Streaming.MediaPath.Extension(path) is ".mp4" or ".m4v" or ".mov";

    /// <summary>Opens the file for remuxing, or returns null (with the reason) if it can't be remuxed.</summary>
    public static MkvToMp4Stream? TryOpen(string path, AudioTarget target, out string reason) =>
        TryOpen(path, target, Profile7Mode.Convert, false, false, out reason);

    /// <summary>
    /// Opens the file for remuxing, or returns null (with the reason) if it can't be remuxed. <paramref name="p7"/>
    /// decides what happens to Dolby Vision profile 7: converted to 8.1 for Windows, or composed by DV Player.
    /// <paramref name="hdr10Plus"/>: an HDR10+ video (not Dolby Vision) is rendered by DV Player with its per-scene
    /// metadata, instead of by Windows, which uses only the static HDR10 metadata.
    /// <paramref name="profile10"/>: Dolby Vision profile 10 (AV1), which Windows' Dolby Vision plugin does not take, is
    /// rendered by DV Player with its RPU; otherwise Windows shows its base layer.
    /// </summary>
    public static MkvToMp4Stream? TryOpen(string path, AudioTarget target, Profile7Mode p7, bool hdr10Plus, bool profile10, out string reason)
    {
        IRemuxSource? mkv = null;
        try
        {
            // A streamed MP4 is always remuxed, so that DV Player reads it (and reads ahead) itself, except a
            // fragmented one, whose index is spread over the whole file.
            bool streamed = Streaming.MediaPath.IsUrl(path);
            if (IsMp4(path))
            {
                // MP4 plays directly, except Dolby Vision profile 7, which Windows shows as HDR10: remuxed, it is
                // converted to profile 8.1 (or composed by DV Player); HDR10+, when DV Player renders it; and
                // Dolby Vision profile 10, when DV Player renders it.
                static bool Profile7(Mp4File f) =>
                    f.Tracks.FirstOrDefault(t => t.Type == MkvTrack.Video) is { DvConfig: { Length: >= 5 } dv } && dv[2] >> 1 == 7;
                static bool MaybeHdr10Plus(Mp4File f) =>
                    f.Tracks.FirstOrDefault(t => t.Type == MkvTrack.Video) is { CodecId: "V_MPEGH/ISO/HEVC", DvConfig: null };
                static bool Profile10(Mp4File f) => f.Tracks.FirstOrDefault(t => t.Type == MkvTrack.Video) is { } v && RenderableProfile10(v);
                var mp4 = Mp4File.Open(path, f => (streamed && !f.Fragmented) || Profile7(f) || (hdr10Plus && MaybeHdr10Plus(f)) || (profile10 && Profile10(f)));
                mkv = mp4;
                if (Profile7(mp4))
                {
                    if (Environment.GetEnvironmentVariable("DVPLAYER_DV_P7") == "keep" || !DolbyVisionConverter.Available)
                        throw new NotSupportedException("profile 7 conversion is off or libdovi is missing");
                }
                else if (profile10 && Profile10(mp4))
                {
                    if (!mp4.Tracks.Any(t => t.Type == MkvTrack.Audio && t.Enabled && !t.Encrypted))
                        throw new NotSupportedException("Dolby Vision profile 10 without an audio track to drive the picture, so Windows plays it directly");
                }
                else if (!(hdr10Plus && MaybeHdr10Plus(mp4) && HasHdr10Plus(mp4, mp4.Tracks.First(t => t.Type == MkvTrack.Video)))
                         && !(streamed && !mp4.Fragmented))
                    throw new NotSupportedException(streamed ? "a fragmented MP4, so Windows streams it directly"
                                                             : "not Dolby Vision profile 7 or 10 or HDR10+, so Windows plays it directly");
            }
            else mkv = MkvFile.Open(path);
            var stream = new MkvToMp4Stream(mkv, target, p7, hdr10Plus, profile10);
            reason = "";
            return stream;
        }
        catch (Exception ex)
        {
            mkv?.Dispose();
            reason = ex.Message;
            return null;
        }
    }

    /// <summary>True if the first frames of the HEVC track carry HDR10+ dynamic metadata.</summary>
    private static bool HasHdr10Plus(IRemuxSource source, MkvTrack track)
    {
        if (track is not { CodecId: "V_MPEGH/ISO/HEVC", CodecPrivate: { Length: > 21 } hvcc }) return false;
        int lengthSize = (hvcc[21] & 3) + 1, seen = 0;
        for (int c = 0; c < source.Clusters.Count && seen < 48; c++)
            foreach (var f in source.ReadFrames(c))
            {
                if (f.Track != track.Number) continue;
                if (MediaInfo.HasHdr10Plus(f.Buffer.AsSpan(f.Offset, f.Length), lengthSize)) return true;
                if (++seen >= 48) break;
            }
        return false;
    }

    /// <summary>
    /// Dolby Vision profile 10 that DV Player can render: AV1 with a base layer it converts as YCbCr (compatibility
    /// 1 HDR10, 2 SDR, 4 HLG; not 0, whose IPT signal DV Player doesn't convert), and libdovi that reads AV1 RPUs.
    /// </summary>
    private static bool RenderableProfile10(MkvTrack t) =>
        t is { CodecId: "V_AV1", DvConfig: { Length: >= 5 } dv } && dv[2] >> 1 == 10 && (dv[4] >> 4) is 1 or 2 or 4
        && Fel.DoviRpu.ReadsAv1;

    private MkvToMp4Stream(IRemuxSource mkv, AudioTarget target, Profile7Mode p7, bool renderHdr10Plus, bool renderProfile10)
    {
        _mkv = mkv;
        // Dolby Vision profile 7: which enhancement layer, and whether DV Player composes it. Composing needs an
        // audio track (Windows' audio clock drives the picture) and libdovi.
        var p7Track = mkv.Tracks.FirstOrDefault(t => t.Type == MkvTrack.Video && t.Enabled);
        if (p7Track is { CodecId: "V_MPEGH/ISO/HEVC", DvConfig: { Length: >= 5 } p7Config, CodecPrivate: { Length: > 22 } hvcc }
            && p7Config[2] >> 1 == 7 && DolbyVisionConverter.Available)
        {
            int lengthSize = (hvcc[21] & 3) + 1;
            for (int c = 0; c < mkv.Clusters.Count && c < 4 && EnhancementLayer == null; c++)
                foreach (var f in mkv.ReadFrames(c))
                    if (f.Track == p7Track.Number && (EnhancementLayer = DolbyVisionConverter.EnhancementLayerType(f.Buffer, f.Offset, f.Length, lengthSize)) != null) break;
            bool audio = mkv.Tracks.Any(t => t.Type == MkvTrack.Audio && t.Enabled && !t.Encrypted);
            _externalVideo = audio && Fel.DoviRpu.Available
                && (p7 == Profile7Mode.Compose || (p7 == Profile7Mode.Auto && EnhancementLayer == "FEL"));
            if (!audio && p7 != Profile7Mode.Convert) AppLog.Write("profile 7: no audio track to drive the picture; converted to 8.1 instead");
        }
        // HDR10+ (HEVC, not Dolby Vision): Windows uses only the static HDR10 metadata; DV Player can render it with
        // the metadata of each scene. Also needs an audio track for the clock.
        if (p7Track is { CodecId: "V_MPEGH/ISO/HEVC" })
        {
            Hdr10Plus = HasHdr10Plus(mkv, p7Track);
            if (Hdr10Plus && renderHdr10Plus && p7Track.DvConfig == null)
            {
                bool audio = mkv.Tracks.Any(t => t.Type == MkvTrack.Audio && t.Enabled && !t.Encrypted);
                if (audio) _externalVideo = RendersHdr10Plus = true;
                else AppLog.Write("HDR10+: no audio track to drive the picture; Windows plays it as HDR10");
            }
        }
        // Dolby Vision profile 10 (AV1): Windows' Dolby Vision plugin takes only profiles 5, 8 and 9 and shows the
        // base layer; DV Player renders it with its RPU. Also needs an audio track for the clock.
        if (renderProfile10 && p7Track != null && RenderableProfile10(p7Track))
        {
            bool audio = mkv.Tracks.Any(t => t.Type == MkvTrack.Audio && t.Enabled && !t.Encrypted);
            if (audio) _externalVideo = RendersProfile10 = true;
            else AppLog.Write("profile 10: no audio track to drive the picture; Windows shows the base layer");
        }
        ConversionTarget = target;
        ulong scale = mkv.TimestampScale;
        _unitTicks = 1_000_000_000UL % scale == 0 && 1_000_000_000UL / scale <= uint.MaxValue;
        _timescale = _unitTicks ? (uint)(1_000_000_000UL / scale) : 1_000_000;

        var skipped = new List<string>();
        var subtitles = new List<RemuxSubtitleTrack>();
        foreach (var t in mkv.Tracks)
        {
            string label = $"#{t.Number} {t.CodecId}";
            if (!t.Enabled) continue;
            if (t.Encrypted) { skipped.Add($"{label} (encrypted or unsupported compression)"); continue; }
            switch (t.Type)
            {
                case MkvTrack.Video when _tracks.Any(x => x.IsVideo):
                    skipped.Add($"{label} (only the first video track is used)");
                    break;
                case MkvTrack.Video:
                    var video = CreateVideoTrack(t);
                    if (video == null) skipped.Add($"{label} (video codec not supported by the remuxer)");
                    else _tracks.Insert(0, video);
                    break;
                case MkvTrack.Audio:
                    var audio = CreateAudioTrack(t) ?? CreateConvertedTrack(t, target, skipped);
                    if (audio != null) _tracks.Add(audio);
                    else if (!AudioConverter.CanConvert(t.CodecId)) skipped.Add($"{label} (audio codec not supported in MP4 by Windows)");
                    break;
                case MkvTrack.Subtitle when t.CodecId is "S_TEXT/UTF8" or "S_TEXT/ASS" or "S_TEXT/SSA" or "S_TEXT/WEBVTT":
                    _textTracks[t.Number] = t;
                    subtitles.Add(new RemuxSubtitleTrack(t.Number, t.Name, t.Language, t.CodecId, IsImage: false));
                    break;
                case MkvTrack.Subtitle when t.CodecId is "S_HDMV/PGS" or "S_VOBSUB":
                    _imageTracks[t.Number] = t.CodecId == "S_VOBSUB" ? new VobSubDecoder(t.CodecPrivate) : new PgsDecoder();
                    subtitles.Add(new RemuxSubtitleTrack(t.Number, t.Name, t.Language, t.CodecId, IsImage: true));
                    break;
                default:
                    skipped.Add($"{label} (not supported by the remuxer)");
                    break;
            }
        }
        if (!_tracks.Any(t => t.IsVideo)) throw new NotSupportedException("no HEVC, AVC or AV1 video track");
        if (_tracks[0].DvProfile7To81)
            DolbyVisionConversion = $"profile 7{(EnhancementLayer != null ? $" ({EnhancementLayer})" : "")} → 8.1";

        ReadFirstFrames(skipped);
        _tracks.RemoveAll(t => !t.IsVideo && t.Converter == null && t.Entry is "ac-3" or "ec-3" && t.Config == null);
        for (int i = 0; i < _tracks.Count; i++)
        {
            _tracks[i].Id = i + 1;
            _byNumber[_tracks[i].Mkv.Number] = _tracks[i];
        }
        SubtitleTracks = subtitles;
        SkippedTracks = skipped;

        // Layout.
        var clusters = mkv.Clusters;
        var head = new BoxWriter();
        WriteFtyp(head);
        WriteMoov(head);
        long headWithoutSidx = head.Position;
        _slotStart = new long[clusters.Count + 1];
        long first = clusters[0].Offset;
        // Slot positions don't depend on the sidx size, only on where the slots start: compute them after the sidx.
        // A slot holds twice its cluster's size (the frames copied, plus room for the boxes around them) and, for
        // each converted audio track, the most its packets for the cluster's time span can take.
        var slotSizes = new long[clusters.Count];
        for (int i = 0; i < clusters.Count; i++)
        {
            long next = i + 1 < clusters.Count ? clusters[i + 1].Offset : clusters[i].Offset + clusters[i].Size;
            slotSizes[i] = 2 * (next - clusters[i].Offset) + SlotPadding;
            foreach (var t in _tracks)
                if (t.Converter is { } conv)
                {
                    var (k0, k1) = conv.PacketRange(clusters[i].Timestamp, ClusterEnd(i));
                    slotSizes[i] += (k1 - k0) * (conv.MaxPacketBytes + 8) + 512;
                }
        }
        if (clusters.Count <= ushort.MaxValue && slotSizes.All(s => s < int.MaxValue)) WriteSidx(head, slotSizes);
        _head = head.ToArray();
        _slotStart[0] = _head.Length;
        for (int i = 0; i < clusters.Count; i++) _slotStart[i + 1] = _slotStart[i] + slotSizes[i];

        var tail = new BoxWriter();
        // Empty room before the random access table: Windows reads the end of the file when it opens it (to find the
        // table), and without this that read would fall in the last fragment, which means reading its cluster, a
        // download of tens of MB for a streamed file before playback can start.
        tail.U32(TailRoom);
        tail.FourCC("free");
        tail.Bytes(new byte[TailRoom - 8]);
        WriteMfra(tail);
        _tail = tail.ToArray();

        var video0 = _tracks[0];
        string dv = video0.DvConfig != null
            ? $", Dolby Vision profile {video0.DvConfig[2] >> 1} ({FourCC(video0.DvConfigType)})" +
              (DolbyVisionConversion != null ? $", converted from {DolbyVisionConversion}" : "")
            : "";
        if (RendersHdr10Plus) dv += ", HDR10+ rendered by DV Player, not in the MP4";
        else if (RendersProfile10) dv += ", rendered by DV Player, not in the MP4";
        else if (_externalVideo) dv += $", composed by DV Player ({EnhancementLayer ?? "enhancement layer"}), not in the MP4";
        Description = $"{video0.Entry}{dv}, {_tracks.Count - 1} audio, {subtitles.Count} text subtitle track(s)" +
                      (ConvertedTracks.Count > 0 ? $"; converted: {string.Join("; ", ConvertedTracks)}" : "");
        AppLog.Write($"remux: {Description}; timescale {_timescale}; {clusters.Count} clusters; " +
            $"virtual size {Length:N0} bytes; head {_head.Length:N0}; skipped: {string.Join("; ", skipped)}");
    }

    // ---------------------------------------------------------------- tracks

    private OutTrack? CreateVideoTrack(MkvTrack t)
    {
        if (t.CodecPrivate == null || t.CodecPrivate.Length < (t.CodecId == "V_AV1" ? 4 : 7)) return null;
        string entry;
        byte[]? dvConfig = t.DvConfig;
        uint dvType = t.DvConfigType;
        bool p7 = false;
        if (t.CodecId == "V_MPEGH/ISO/HEVC")
        {
            entry = "hvc1";
            // Profile 7 (dual layer): Windows can't compose the enhancement layer and would show only the HDR10 base
            // layer; converted to 8.1 it gets Dolby Vision. DVPLAYER_DV_P7=keep leaves it alone.
            if (t.DvConfig is { Length: >= 5 } p && p[2] >> 1 == 7 && !_externalVideo
                && Environment.GetEnvironmentVariable("DVPLAYER_DV_P7") != "keep" && DolbyVisionConverter.Available)
            {
                dvConfig = DolbyVisionConverter.Profile81Config(p);
                dvType = 0x64767643; // dvvC: profile 8
                p7 = true;
            }
            if (dvConfig is { Length: >= 5 } dv)
            {
                int profile = dv[2] >> 1, compat = dv[4] >> 4;
                // No HDR10/SDR-compatible base layer (profile 5): the track is only decodable as Dolby Vision.
                if (profile == 5 || compat == 0) entry = "dvh1";
            }
            var forced = Environment.GetEnvironmentVariable("DVPLAYER_DV_SAMPLE_ENTRY");
            if (forced is "hvc1" or "hev1" or "dvh1" or "dvhe") entry = forced;
        }
        else if (t.CodecId == "V_MPEG4/ISO/AVC") entry = "avc1";
        else if (t.CodecId == "V_AV1")
        {
            // AV1 (with Dolby Vision, profile 10): Matroska's CodecPrivate is the AV1 configuration record (av1C) and
            // its frames are temporal units of OBUs, exactly as MP4 stores them; the RPU is a metadata OBU inside them.
            // Always av01, also for profile 10.0 (no compatible base layer), whose MP4 entry would be dav1: Windows has
            // no decoder for dav1, and its Dolby Vision plugin doesn't take profile 10 either way.
            if (t.CodecPrivate[0] != 0x81) return null; // av1C marker and version 1
            entry = "av01";
            var forced = Environment.GetEnvironmentVariable("DVPLAYER_DV_SAMPLE_ENTRY");
            if (forced is "av01" or "dav1") entry = forced;
        }
        else return null;

        return new OutTrack
        {
            Mkv = t,
            IsVideo = true,
            Entry = entry,
            DvConfig = dvConfig,
            DvConfigType = dvType,
            DvProfile7To81 = p7,
            Omitted = _externalVideo,
            NalLengthSize = t.CodecId == "V_MPEGH/ISO/HEVC" && t.CodecPrivate.Length > 21 ? (t.CodecPrivate[21] & 3) + 1
                          : t.CodecPrivate.Length > 4 ? (t.CodecPrivate[4] & 3) + 1 : 4,
            FrameTicks = t.DefaultDurationNs > 0 ? t.DefaultDurationNs * (double)_timescale / 1e9 : 0,
        };
    }

    private OutTrack? CreateAudioTrack(MkvTrack t)
    {
        var o = new OutTrack { Mkv = t };
        double rate = t.SampleRate > 0 ? t.SampleRate : 48000;
        int samplesPerFrame;
        if (t.CodecId.StartsWith("A_AAC", StringComparison.Ordinal))
        {
            o.Entry = "mp4a";
            o.ObjectType = 0x40;
            o.Config = t.CodecPrivate is { Length: >= 2 } ? t.CodecPrivate : AudioConfig.AacConfig(t.CodecId, rate, t.Channels);
            samplesPerFrame = 1024;
        }
        else if (t.CodecId == "A_MPEG/L3")
        {
            o.Entry = "mp4a";
            o.ObjectType = 0x6B;
            samplesPerFrame = 1152;
        }
        else if (t.CodecId == "A_FLAC")
        {
            // CodecPrivate: "fLaC" followed by metadata blocks; the first is STREAMINFO (34 bytes).
            var cp = t.CodecPrivate;
            if (cp == null || cp.Length < 42 || cp[0] != 'f' || cp[1] != 'L' || cp[2] != 'a' || cp[3] != 'C' || (cp[4] & 0x7F) != 0) return null;
            o.Entry = "fLaC";
            o.Config = cp[8..42];
            int minBlock = (cp[8] << 8) | cp[9], maxBlock = (cp[10] << 8) | cp[11];
            int sr = (cp[18] << 12) | (cp[19] << 4) | (cp[20] >> 4);
            if (sr > 0) rate = sr;
            t.SampleRate = rate;
            t.Channels = ((cp[20] >> 1) & 7) + 1;
            o.BitsPerSample = (((cp[20] & 1) << 4) | (cp[21] >> 4)) + 1;
            samplesPerFrame = minBlock == maxBlock && maxBlock > 0 ? maxBlock : 4096;
        }
        else if (t.CodecId == "A_AC3") { o.Entry = "ac-3"; samplesPerFrame = 1536; }
        else if (t.CodecId == "A_EAC3") { o.Entry = "ec-3"; samplesPerFrame = 1536; }
        else return null;

        o.FrameTicks = t.DefaultDurationNs > 0
            ? t.DefaultDurationNs * (double)_timescale / 1e9
            : samplesPerFrame / rate * _timescale;
        return o;
    }

    /// <summary>An audio track Windows can't decode, to be converted (set up in ReadFirstFrames).</summary>
    private OutTrack? CreateConvertedTrack(MkvTrack t, AudioTarget target, List<string> skipped)
    {
        if (!AudioConverter.CanConvert(t.CodecId)) return null;
        string label = $"#{t.Number} {t.CodecId}";
        if (!FFmpegLoader.Available) { skipped.Add($"{label} (Windows can't decode it and FFmpeg is not installed)"); return null; }
        bool windows = WindowsAudioDecoders.CanDecode(t.CodecId);
        try
        {
            return new OutTrack { Mkv = t, Converter = new AudioConverter(t, target, _mkv.TimestampScale), Entry = windows ? "windows" : "" };
        }
        catch (Exception ex)
        {
            skipped.Add($"{label} ({ex.Message})");
            return null;
        }
    }

    /// <summary>Where cluster i's time span ends (Matroska units): the next cluster, or the end of the file.</summary>
    private double ClusterEnd(int i) =>
        i + 1 < _mkv.Clusters.Count ? _mkv.Clusters[i + 1].Timestamp : Math.Max(_mkv.Duration, _mkv.Clusters[i].Timestamp) + 0.5e9 / _mkv.TimestampScale;

    /// <summary>A cluster's frames, from a small cache (converted audio also needs the neighbouring clusters).</summary>
    private List<MkvFrame> FramesOf(int index)
    {
        foreach (var (i, frames) in _frameCache) if (i == index) return frames;
        var read = _mkv.ReadFrames(index);
        _frameCache.Add((index, read));
        if (_frameCache.Count > 3) _frameCache.RemoveAt(0);
        return read;
    }

    /// <summary>One track's frames with timestamps in [from, to] (Matroska units).</summary>
    private List<MkvFrame> TrackFrames(ulong track, double from, double to)
    {
        var clusters = _mkv.Clusters;
        int lo = 0, hi = clusters.Count - 1, c = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (clusters[mid].Timestamp <= from) { c = mid; lo = mid + 1; } else hi = mid - 1;
        }
        var result = new List<MkvFrame>();
        for (; c < clusters.Count && clusters[c].Timestamp <= to; c++)
            foreach (var f in FramesOf(c))
                if (f.Track == track && f.Timestamp >= from && f.Timestamp <= to) result.Add(f);
        return result;
    }

    /// <summary>
    /// Reads the first cluster(s): AC-3 and E-AC-3 need a few header fields from their first frame, converted tracks
    /// learn their format from their first frames, and the earliest timestamp (audio often starts slightly before 0
    /// because of encoder priming) sets the time shift.
    /// </summary>
    private void ReadFirstFrames(List<string> skipped)
    {
        var pending = _tracks.Where(t => t.Converter == null && t.Entry is "ac-3" or "ec-3").ToDictionary(t => t.Mkv.Number);
        var converted = _tracks.Where(t => t.Converter != null).ToDictionary(t => t.Mkv.Number, _ => new List<MkvFrame>());
        long earliest = 0;
        for (int c = 0; c < _mkv.Clusters.Count && c < 64 && (c == 0 || pending.Count > 0 || converted.Values.Any(l => l.Count < 200)); c++)
        {
            foreach (var f in _mkv.ReadFrames(c))
            {
                if (_tracks.Any(t => t.Mkv.Number == f.Track)) earliest = Math.Min(earliest, f.Timestamp);
                if (converted.TryGetValue(f.Track, out var list) && list.Count < 200) list.Add(f);
                if (!pending.TryGetValue(f.Track, out var t)) continue;
                if (t.Entry == "ac-3") t.Config = AudioConfig.Dac3(f.Data);
                else
                {
                    t.Config = AudioConfig.Dec3(f.Data);
                    if (t.Mkv.DefaultDurationNs == 0)
                        t.FrameTicks = AudioConfig.Eac3SamplesPerFrame(f.Data) / (t.Mkv.SampleRate > 0 ? t.Mkv.SampleRate : 48000) * _timescale;
                }
                pending.Remove(f.Track);
            }
        }
        _shift = -earliest;

        var labels = new Dictionary<ulong, string>();
        var described = new List<string>();
        foreach (var t in _tracks.Where(t => t.Converter != null).ToList())
        {
            var conv = t.Converter!;
            bool windows = t.Entry == "windows";
            try
            {
                conv.Initialize(converted[t.Mkv.Number]);
            }
            catch (Exception ex)
            {
                skipped.Add($"#{t.Mkv.Number} {t.Mkv.CodecId} (can't convert: {ex.Message})");
                conv.Dispose();
                _tracks.Remove(t);
                continue;
            }
            t.WindowsDecoder = windows;
            t.Entry = conv.Entry;
            t.Config = conv.Config;
            t.ObjectType = 0x40;
            t.BitsPerSample = conv.Bits;
            t.Channels = conv.Channels;
            t.SampleRate = conv.SampleRate;
            string target = conv.Target switch { AudioTarget.Flac => "FLAC", AudioTarget.Aac => "AAC", _ => "AC-3" };
            labels[t.Mkv.Number] = $"{conv.SourceName} → {target}";
            described.Add($"#{t.Mkv.Number} {conv.SourceName} {conv.SourceChannels} ch → {target} {conv.Channels} ch" +
                          (windows ? " (Windows has a decoder, converted anyway)" : " (no Windows decoder)"));
        }
        ConversionLabels = labels;
        ConvertedTracks = described;
    }

    // ---------------------------------------------------------------- info

    /// <summary>The "Transformations" column of the info dialog: everything the remuxer changes.</summary>
    public List<InfoSection> Transformations()
    {
        var list = new List<InfoSection>();
        bool mp4 = _mkv.Container == "MP4", streamed = _mkv.Bytes.IsStreamed;
        list.Add(new InfoSection("Container")
            .Add("Conversion", (mp4 ? "MP4" : "Matroska (MKV)") + " → fragmented MP4, built in memory while playing (no temporary file)")
            .Add("Why", RendersProfile10 ? "Windows plays the audio while DV Player shows the Dolby Vision profile 10 video, which Windows' Dolby Vision plugin does not take"
                      : mp4 && RendersHdr10Plus ? "Windows plays the audio while DV Player shows the HDR10+ video"
                      : mp4 && DolbyVisionConversion != null ? "Dolby Vision profile 7 must become profile 8.1, which means rewriting the frames"
                      : mp4 && streamed ? "the file is streamed: DV Player reads it itself, to download ahead of playback"
                      : _tracks[0].DvConfig != null ? "Windows applies Dolby Vision only to MP4 files"
                      : _tracks.Any(t => t.Converter != null) ? "audio Windows can't decode is converted while playing, which needs DV Player to read the file"
                      : "DV Player reads Matroska itself, for a reliable seek index and all subtitle formats")
            .Add("Fragments", $"{_mkv.Clusters.Count:N0} ({(mp4 ? "a second or more each, starting at key frames" : streamed ? "one per cluster with a key frame, from the cue index, as the file is streamed" : "one per Matroska cluster")}); " +
                              "one moof + mdat per track, each built when Windows reads that part")
            .Add("Virtual MP4 size", MediaInfo.Bytes(Length))
            .Add("Seeking", "segment index (sidx) and random access table (mfra) written for the key frames"));

        var video = _tracks[0];
        var m = video.Mkv;
        var v = new InfoSection($"Video (track #{m.Number})")
            .Add("Sample entry", video.Entry + (video.DvConfig != null ? $" with {FourCC(video.DvConfigType)}" : ""))
            .Add("Frames", RendersHdr10Plus ? "not in the MP4: DV Player decodes the video and tone maps it with its HDR10+ metadata; Windows plays the audio"
                         : RendersProfile10 ? "not in the MP4: DV Player decodes the AV1 video and applies its Dolby Vision metadata (RPU) itself; Windows plays the audio"
                         : video.Omitted ? "not in the MP4: DV Player decodes both layers and composes the picture itself; Windows plays the audio"
                         : video.DvProfile7To81 ? "enhancement layer removed and RPU rewritten in every frame; the base layer is unchanged"
                                                : "copied unchanged")
            .Add("Timing", "decode times and composition offsets computed from the presentation times");
        if (m.Primaries != null || m.Mastering != null || m.MaxCll != null)
            v.Add("HDR metadata", string.Join(", ", new[]
            {
                m.Primaries != null || m.Transfer != null ? "colour description (colr)" : null,
                m.Mastering != null ? "mastering display (mdcv)" : null,
                m.MaxCll != null || m.MaxFall != null ? "content light level (clli)" : null,
            }.Where(x => x != null)) + " written from the file's metadata");
        list.Add(v);

        if (video.DvConfig is { Length: >= 5 } dv)
        {
            var d = new InfoSection("Dolby Vision");
            string record = $"{FourCC(video.DvConfigType)}: profile {MediaInfo.DvProfileName(dv[2] >> 1, dv[4] >> 4)}, level {((dv[2] & 1) << 5) | (dv[3] >> 3)}";
            if (RendersProfile10)
            {
                d.Add("Composition", "profile 10 (AV1): base layer and RPU (from the ITU-T T.35 metadata OBU of each frame) composed by DV Player " +
                      "as the Dolby Vision specification (ETSI GS CCM 001) defines, on the GPU, into 12-bit PQ BT.2020");
                d.Add("Shown as", "HDR10 (PQ) with DV Player's own tone mapping from the RPU's brightness metadata; Windows' Dolby Vision plugin takes only profiles 5, 8 and 9");
            }
            else if (video.Omitted)
            {
                d.Add("Composition", $"profile 7 ({EnhancementLayer ?? "enhancement layer"}): base layer, enhancement layer and RPU composed by DV Player " +
                      "as the Dolby Vision specification (ETSI GS CCM 001) defines, on the GPU, into 12-bit PQ BT.2020");
                d.Add("Shown as", "HDR10 (PQ) with DV Player's own tone mapping from the RPU's brightness metadata; Windows' Dolby Vision display management is not used");
            }
            else if (video.DvProfile7To81)
            {
                d.Add("Conversion", $"{DolbyVisionConversion}, with libdovi (the same as dovi_tool -m 2)");
                bool mel = DolbyVisionConversion?.Contains("MEL") == true, fel = DolbyVisionConversion?.Contains("FEL") == true;
                d.Add("Enhancement layer", "dropped: Windows can't compose it" +
                      (mel ? "; minimal enhancement layer (MEL), so nothing visible is lost" : fel ? "; full enhancement layer (FEL): its extra detail is lost" : ""));
                if ((_mkv as Mp4File)?.DualTrackDolbyVision == true)
                    d.Add("RPU source", "moved from the enhancement layer track into the base layer frame with the same decode time (dual-track MP4)");
                d.Add("RPU", "reshaping set to no-op for an HDR10 base layer; display management metadata (brightness, trims) kept");
                d.Add("New record", record + ", HDR10-compatible base layer, no enhancement layer");
            }
            else
            {
                d.Add("Record", record + ", copied unchanged into the MP4 sample description");
                d.Add("RPU", m.CodecId == "V_AV1" ? "copied unchanged inside the video frames (an ITU-T T.35 metadata OBU in each AV1 frame)"
                                                  : "copied unchanged inside the video frames");
            }
            list.Add(d);
        }

        var a = new InfoSection("Audio");
        foreach (var t in _tracks.Skip(1))
        {
            string name = $"#{t.Mkv.Number} {MediaInfo.CodecName(t.Mkv.CodecId)}";
            if (t.Converter is { } conv)
            {
                string target = conv.Target switch { AudioTarget.Flac => $"FLAC {conv.Bits} bit", AudioTarget.Aac => "AAC", _ => "Dolby Digital (AC-3)" };
                a.Add(name, $"{conv.SourceChannels} ch → {target}, {conv.Channels} ch {conv.SampleRate / 1000.0:0.#} kHz" +
                            (conv.BitRate > 0 ? $" {conv.BitRate / 1000} kb/s" : "") +
                            $", converted with FFmpeg while playing ({(t.WindowsDecoder ? "Windows has a decoder, converted anyway" : $"Windows has no {conv.SourceName} decoder")})" +
                            (conv.SourceChannels > conv.Channels ? "; downmixed" : ""));
            }
            else a.Add(name, "copied unchanged");
        }
        if (_tracks.Any(t => t.Converter != null))
            a.Add("Conversion format", $"{(ConversionTarget == AudioTarget.Flac ? "FLAC" : ConversionTarget == AudioTarget.Aac ? "AAC" : "AC-3")} (changeable next to the audio track list); packets placed on a fixed grid so separately converted parts join seamlessly");
        if (a.Rows.Count > 0) list.Add(a);

        var subs = new InfoSection("Subtitles");
        foreach (var t in SubtitleTracks)
            subs.Add($"#{t.Number} {(_mkv.Container == "MP4" && t.CodecId == "S_TEXT/UTF8" ? "MP4 timed text" : MediaInfo.CodecName(t.CodecId))}", t.IsImage
                ? "decoded to pictures by DV Player when shown, drawn over the video"
                : "read by DV Player from the file and drawn as text over the video (styling not kept)");
        if (subs.Rows.Count > 0) list.Add(subs);

        if (SkippedTracks.Count > 0)
        {
            var skipped = new InfoSection("Left out");
            foreach (var reason in SkippedTracks) skipped.Add("Track", reason);
            list.Add(skipped);
        }
        return list;
    }

    // ---------------------------------------------------------------- header boxes

    /// <summary>A Matroska timestamp (in timestamp units, before the shift) in MP4 ticks.</summary>
    private long Ticks(double units)
    {
        units += _shift;
        return _unitTicks ? (long)Math.Round(units) : (long)Math.Round(units * _mkv.TimestampScale / 1000.0);
    }

    private long DurationTicks => Ticks(_mkv.Duration);

    private static string FourCC(uint v) =>
        Encoding.ASCII.GetString(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });

    private static void WriteFtyp(BoxWriter w) => w.Box("ftyp", () =>
    {
        w.FourCC("mp42");
        w.U32(1);
        foreach (var brand in new[] { "isom", "mp42", "mp41", "iso6", "dby1" }) w.FourCC(brand);
    });

    private static readonly uint[] UnityMatrix = { 0x00010000, 0, 0, 0, 0x00010000, 0, 0, 0, 0x40000000 };

    private void WriteMoov(BoxWriter w) => w.Box("moov", () =>
    {
        long duration = DurationTicks;
        w.FullBox("mvhd", 1, 0, () =>
        {
            w.U64(0); w.U64(0); w.U32(_timescale); w.U64(duration);
            w.U32(0x00010000); w.U16(0x0100); w.Zeros(10);
            foreach (var m in UnityMatrix) w.U32(m);
            w.Zeros(24);
            w.U32(_tracks.Count + 1);
        });
        foreach (var t in Written) WriteTrak(w, t, duration);
        w.Box("mvex", () =>
        {
            w.FullBox("mehd", 1, 0, () => w.U64(duration));
            foreach (var t in Written)
                w.FullBox("trex", 0, 0, () => { w.U32(t.Id); w.U32(1); w.U32(0); w.U32(0); w.U32(0); });
        });
    });

    /// <summary>The tracks in the MP4 (the video is left out when DV Player shows it).</summary>
    private IEnumerable<OutTrack> Written => _tracks.Where(t => !t.Omitted);

    /// <summary>The track the segment index and random access table describe: the video, or the first audio track.</summary>
    private uint IndexTrackId => (uint)Written.First().Id;

    private void WriteTrak(BoxWriter w, OutTrack t, long duration) => w.Box("trak", () =>
    {
        var m = t.Mkv;
        w.FullBox("tkhd", 1, 3, () =>
        {
            w.U64(0); w.U64(0); w.U32(t.Id); w.U32(0); w.U64(duration); w.Zeros(8);
            w.U16(0);                  // layer
            w.U16(t.IsVideo ? 0 : 1);  // alternate_group: the audio tracks are alternatives
            w.U16(t.IsVideo ? 0 : 0x0100);
            w.U16(0);
            foreach (var x in UnityMatrix) w.U32(x);
            int width = m.PixelWidth, height = m.PixelHeight;
            if (t.IsVideo && m.DisplayWidth > 0 && m.DisplayHeight > 0 && height > 0)
                width = (int)Math.Round(height * (double)m.DisplayWidth / m.DisplayHeight);
            w.U32(t.IsVideo ? (uint)width << 16 : 0);
            w.U32(t.IsVideo ? (uint)height << 16 : 0);
        });
        w.Box("mdia", () =>
        {
            w.FullBox("mdhd", 1, 0, () =>
            {
                w.U64(0); w.U64(0); w.U32(_timescale); w.U64(duration);
                w.U16(PackLanguage(m.Language)); w.U16(0);
            });
            w.FullBox("hdlr", 0, 0, () =>
            {
                w.U32(0); w.FourCC(t.IsVideo ? "vide" : "soun"); w.Zeros(12);
                w.Bytes(Encoding.UTF8.GetBytes(m.Name ?? (t.IsVideo ? "Video" : "Audio"))); w.U8(0);
            });
            w.Box("minf", () =>
            {
                if (t.IsVideo) w.FullBox("vmhd", 0, 1, () => w.Zeros(8));
                else w.FullBox("smhd", 0, 0, () => w.Zeros(4));
                w.Box("dinf", () => w.FullBox("dref", 0, 0, () => { w.U32(1); w.FullBox("url ", 0, 1, () => { }); }));
                w.Box("stbl", () =>
                {
                    w.FullBox("stsd", 0, 0, () =>
                    {
                        w.U32(1);
                        if (t.IsVideo) WriteVideoEntry(w, t); else WriteAudioEntry(w, t);
                    });
                    w.FullBox("stts", 0, 0, () => w.U32(0));
                    w.FullBox("stsc", 0, 0, () => w.U32(0));
                    w.FullBox("stsz", 0, 0, () => { w.U32(0); w.U32(0); });
                    w.FullBox("stco", 0, 0, () => w.U32(0));
                });
            });
        });
        if (!string.IsNullOrEmpty(m.Name)) // the track title, where Windows looks for it
            w.Box("udta", () => w.Box("name", () => w.Bytes(Encoding.UTF8.GetBytes(m.Name))));
    });

    private static void WriteVideoEntry(BoxWriter w, OutTrack t) => w.Box(t.Entry, () =>
    {
        var m = t.Mkv;
        w.Zeros(6); w.U16(1);           // reserved, data_reference_index
        w.Zeros(16);                    // pre_defined, reserved
        w.U16(m.PixelWidth); w.U16(m.PixelHeight);
        w.U32(0x00480000); w.U32(0x00480000); w.U32(0);
        w.U16(1);                       // frame_count
        w.Zeros(32);                    // compressorname
        w.U16(0x18); w.U16(0xFFFF);
        w.Box(m.CodecId switch { "V_MPEG4/ISO/AVC" => "avcC", "V_AV1" => "av1C", _ => "hvcC" }, () => w.Bytes(m.CodecPrivate));
        if (t.DvConfig != null) w.Box(FourCC(t.DvConfigType), () => w.Bytes(t.DvConfig));
        if (m.Primaries != null || m.Transfer != null || m.Matrix != null)
        {
            w.Box("colr", () =>
            {
                w.FourCC("nclx");
                w.U16(m.Primaries ?? 2); w.U16(m.Transfer ?? 2); w.U16(m.Matrix ?? 2);
                w.U8(m.Range == 2 ? 0x80 : 0);
            });
        }
        if (m.Mastering is { } md && md[8] > 0)
        {
            static int C(double v) => (int)Math.Round(Math.Clamp(v, 0, 1.3) * 50000);
            w.Box("mdcv", () =>
            {
                w.U16(C(md[2])); w.U16(C(md[3])); // G
                w.U16(C(md[4])); w.U16(C(md[5])); // B
                w.U16(C(md[0])); w.U16(C(md[1])); // R
                w.U16(C(md[6])); w.U16(C(md[7])); // white point
                w.U32((uint)Math.Round(md[8] * 10000)); w.U32((uint)Math.Round(md[9] * 10000));
            });
        }
        if (m.MaxCll != null || m.MaxFall != null)
            w.Box("clli", () => { w.U16(m.MaxCll ?? 0); w.U16(m.MaxFall ?? 0); });
    });

    private static void WriteAudioEntry(BoxWriter w, OutTrack t) => w.Box(t.Entry, () =>
    {
        var m = t.Mkv;
        int rate = t.SampleRate > 0 ? t.SampleRate : (int)Math.Round(m.SampleRate > 0 ? m.SampleRate : 48000);
        int channels = t.Channels > 0 ? t.Channels : m.Channels;
        w.Zeros(6); w.U16(1); w.Zeros(8);
        w.U16(Math.Max(1, channels)); w.U16(t.BitsPerSample); w.U16(0); w.U16(0);
        w.U32(rate < 65536 ? (uint)rate << 16 : 0);
        switch (t.Entry)
        {
            case "ac-3": w.Box("dac3", () => w.Bytes(t.Config)); break;
            case "ec-3": w.Box("dec3", () => w.Bytes(t.Config)); break;
            case "fLaC":
                // FLAC in ISO-BMFF: the STREAMINFO block, marked as the last metadata block.
                w.FullBox("dfLa", 0, 0, () => { w.U8(0x80); w.U24(34); w.Bytes(t.Config); });
                break;
            default: WriteEsds(w, t.ObjectType, t.Config); break;
        }
    });

    private static void WriteEsds(BoxWriter w, int objectType, byte[]? dsi) => w.FullBox("esds", 0, 0, () =>
    {
        int dsiLen = dsi == null ? 0 : 2 + dsi.Length;
        int decLen = 13 + dsiLen;
        int esLen = 3 + 2 + decLen + 3;
        w.U8(0x03); w.U8(esLen); w.U16(0); w.U8(0);
        w.U8(0x04); w.U8(decLen); w.U8(objectType); w.U8(0x15); w.U24(0); w.U32(0); w.U32(0);
        if (dsi != null) { w.U8(0x05); w.U8(dsi.Length); w.Bytes(dsi); }
        w.U8(0x06); w.U8(1); w.U8(0x02);
    });

    private static readonly Dictionary<string, string> BibliographicToTerminology = new()
    {
        ["fre"] = "fra", ["ger"] = "deu", ["rum"] = "ron", ["dut"] = "nld", ["chi"] = "zho", ["cze"] = "ces",
        ["gre"] = "ell", ["per"] = "fas", ["slo"] = "slk", ["ice"] = "isl", ["mac"] = "mkd", ["may"] = "msa",
        ["alb"] = "sqi", ["arm"] = "hye", ["baq"] = "eus", ["bur"] = "mya", ["geo"] = "kat", ["wel"] = "cym",
    };

    private static int PackLanguage(string language)
    {
        var code = (language ?? "und").ToLowerInvariant();
        if (BibliographicToTerminology.TryGetValue(code, out var t)) code = t;
        if (code.Length != 3 || code.Any(c => c < 'a' || c > 'z')) code = "und";
        return ((code[0] - 0x60) << 10) | ((code[1] - 0x60) << 5) | (code[2] - 0x60);
    }

    /// <summary>Segment index: lets the MP4 reader find any cluster's fragment without walking the file.</summary>
    private void WriteSidx(BoxWriter w, long[] slotSizes)
    {
        var clusters = _mkv.Clusters;
        var keyClusters = _mkv.Cues.Select(c => c.ClusterOffset).ToHashSet();
        w.FullBox("sidx", 1, 0, () =>
        {
            w.U32(IndexTrackId);
            w.U32(_timescale);
            w.U64(Ticks(clusters[0].Timestamp));
            w.U64(0); // first_offset: the first fragment follows directly
            w.U16(0);
            w.U16(clusters.Count);
            for (int i = 0; i < clusters.Count; i++)
            {
                long next = i + 1 < clusters.Count ? clusters[i + 1].Timestamp : (long)Math.Max(_mkv.Duration, clusters[i].Timestamp);
                long duration = Math.Max(0, Ticks(next) - Ticks(clusters[i].Timestamp));
                bool sap = keyClusters.Count == 0 || keyClusters.Contains(clusters[i].Offset);
                w.U32((uint)slotSizes[i] & 0x7FFFFFFF);
                w.U32((uint)Math.Min(duration, uint.MaxValue));
                w.U32(sap ? 0x90000000u : 0u); // starts_with_SAP, SAP_type 1
            }
        });
    }

    /// <summary>Movie fragment random access: the time of each key frame and where its fragment starts.</summary>
    private void WriteMfra(BoxWriter w)
    {
        var clusterIndex = new Dictionary<long, int>();
        for (int i = 0; i < _mkv.Clusters.Count; i++) clusterIndex[_mkv.Clusters[i].Offset] = i;
        var entries = new List<(long Time, long Offset)>();
        foreach (var (time, offset) in _mkv.Cues)
            if (clusterIndex.TryGetValue(offset, out int i)) entries.Add((Ticks(time), _slotStart[i]));
        if (entries.Count == 0)
            for (int i = 0; i < _mkv.Clusters.Count; i++) entries.Add((Ticks(_mkv.Clusters[i].Timestamp), _slotStart[i]));
        entries = entries.DistinctBy(e => e.Offset).OrderBy(e => e.Offset).ToList();

        long start = w.Position;
        w.Box("mfra", () =>
        {
            w.FullBox("tfra", 1, 0, () =>
            {
                w.U32(IndexTrackId);
                w.U32(0); // 1-byte traf/trun/sample numbers
                w.U32(entries.Count);
                foreach (var (time, offset) in entries) { w.U64(time); w.U64(offset); w.U8(1); w.U8(1); w.U8(1); }
            });
            w.FullBox("mfro", 0, 0, () => w.U32((uint)(w.Position - start + 4)));
        });
    }

    // ---------------------------------------------------------------- fragments

    private sealed class Fragment
    {
        private readonly List<(byte[] Buf, int Off, int Len)> _segments; // moof and mdat headers and frame data
        private readonly long[] _segmentStart;
        private readonly long _payload;
        private readonly byte[] _free;                   // header of the padding box
        private readonly long _slotSize;

        /// <summary>Where each track's moof + mdat lies in the slot (for DVPLAYER_TRACE_READS).</summary>
        public List<(int Track, long Start, long End)> Parts { get; } = new();

        public Fragment(List<(byte[] Buf, int Off, int Len)> segments, long slotSize)
        {
            _segments = segments;
            _segmentStart = new long[segments.Count];
            long p = 0;
            for (int i = 0; i < segments.Count; i++) { _segmentStart[i] = p; p += segments[i].Len; }
            _payload = p;
            _slotSize = slotSize;
            long rest = slotSize - p;
            if (rest < 0 || (rest > 0 && rest < 16)) throw new IOException("a remuxed fragment does not fit its slot");
            var w = new BoxWriter();
            if (rest > 0)
            {
                if (rest <= uint.MaxValue) { w.U32((uint)rest); w.FourCC("free"); }
                else { w.U32(1); w.FourCC("free"); w.U64(rest); }
            }
            _free = w.ToArray();
        }

        public int ReadAt(long offset, Span<byte> dest)
        {
            if (offset >= _slotSize) return 0;
            if (dest.Length > _slotSize - offset) dest = dest[..(int)(_slotSize - offset)];
            long p = offset;
            if (p < _payload)
            {
                int i = Array.BinarySearch(_segmentStart, p);
                if (i < 0) i = ~i - 1;
                while (p - _segmentStart[i] >= _segments[i].Len) i++; // equal starts: skip empty segments
                var s = _segments[i];
                int within = (int)(p - _segmentStart[i]);
                int n = Math.Min(dest.Length, s.Len - within);
                s.Buf.AsSpan(s.Off + within, n).CopyTo(dest);
                return n;
            }
            p -= _payload;
            if (p < _free.Length)
            {
                int n = (int)Math.Min(dest.Length, _free.Length - p);
                _free.AsSpan((int)p, n).CopyTo(dest);
                return n;
            }
            dest.Clear(); // padding
            return dest.Length;
        }
    }

    private Fragment GetFragment(int index)
    {
        for (int i = 0; i < _cache.Count; i++)
        {
            if (_cache[i].Index != index) continue;
            var hit = _cache[i];
            _cache.RemoveAt(i);
            _cache.Add(hit);
            return hit.Fragment;
        }
        var f = BuildFragment(index);
        _cache.Add((index, f));
        if (_cache.Count > CacheSize) _cache.RemoveAt(0);
        return f;
    }

    private sealed class TrackRun
    {
        public required OutTrack Track;
        public readonly List<MkvFrame> Frames = new();
        public long BaseTime;
        public long[] Durations = Array.Empty<long>();
        public int[] Offsets = Array.Empty<int>();
    }

    private Fragment BuildFragment(int index)
    {
        long slotSize = _slotStart[index + 1] - _slotStart[index];
        var frames = FramesOf(index);
        EmitSubtitles(index, frames);

        var runs = new Dictionary<ulong, TrackRun>();
        foreach (var f in frames)
        {
            if (!_byNumber.TryGetValue(f.Track, out var t) || t.Converter != null || t.Omitted) continue;
            if (!runs.TryGetValue(f.Track, out var run)) runs[f.Track] = run = new TrackRun { Track = t };
            run.Frames.Add(f);
        }
        // Converted tracks: their packets for this cluster's time span, encoded now.
        foreach (var t in _tracks)
        {
            if (t.Converter is not { } conv) continue;
            var (k0, k1) = conv.PacketRange(_mkv.Clusters[index].Timestamp, ClusterEnd(index));
            if (k1 <= k0) continue;
            var (from, to) = conv.FramesWanted(k0, k1);
            List<byte[]> packets;
            try { packets = conv.Convert(k0, k1, TrackFrames(t.Mkv.Number, from, to)); }
            catch (Exception ex)
            {
                AppLog.Write($"convert #{t.Mkv.Number} cluster {index} failed: {ex.Message}");
                continue;
            }
            var run = new TrackRun { Track = t };
            var durations = new long[packets.Count];
            long previous = Ticks(conv.UnitsAt(k0 * conv.FrameSize));
            run.BaseTime = Math.Max(0, previous);
            for (int i = 0; i < packets.Count; i++)
            {
                long next = Ticks(conv.UnitsAt((k0 + i + 1) * conv.FrameSize));
                durations[i] = Math.Max(0, next - previous);
                previous = next;
                run.Frames.Add(new MkvFrame(t.Mkv.Number, 0, true, packets[i], 0, packets[i].Length, 0, 0));
            }
            run.Durations = durations;
            runs[t.Mkv.Number] = run;
        }

        foreach (var run in runs.Values)
            if (run.Track.DvProfile7To81)
                for (int i = 0; i < run.Frames.Count; i++)
                {
                    var f = run.Frames[i];
                    if (DolbyVisionConverter.ConvertFrame(f.Buffer, f.Offset, f.Length, run.Track.NalLengthSize) is { } data)
                        run.Frames[i] = f with { Buffer = data, Offset = 0, Length = data.Length };
                }

        var ordered = runs.Values.OrderBy(r => r.Track.Id).ToList();
        if (ordered.Count == 0) return new Fragment(new(), slotSize);
        foreach (var run in ordered) if (run.Track.Converter == null) ComputeTiming(run);

        // One moof + mdat per track. With all tracks in one moof, Windows deadlocks when it seeks in a fragmented MP4
        // that has audio and Dolby Vision video (ffmpeg's fragmented files do the same; separate_moof files do not).
        var segments = new List<(byte[] Buf, int Off, int Len)>();
        var parts = new List<(int Track, long Start, long End)>();
        for (int r = 0; r < ordered.Count; r++)
        {
            var run = ordered[r];
            bool video = run.Track.IsVideo;
            var w = new BoxWriter();
            long dataOffsetAt = 0;
            w.Box("moof", () =>
            {
                w.FullBox("mfhd", 0, 0, () => w.U32((uint)(index * _tracks.Count + r + 1)));
                w.Box("traf", () =>
                {
                    // default-base-is-moof; audio samples are all sync samples
                    w.FullBox("tfhd", 0, video ? 0x020000u : 0x020020u, () =>
                    {
                        w.U32(run.Track.Id);
                        if (!video) w.U32(0x02000000);
                    });
                    w.FullBox("tfdt", 1, 0, () => w.U64(run.BaseTime));
                    // video: duration, size, flags, signed composition offset; audio: duration, size
                    w.FullBox("trun", (byte)(video ? 1 : 0), video ? 0xF01u : 0x301u, () =>
                    {
                        w.U32(run.Frames.Count);
                        dataOffsetAt = w.Position;
                        w.I32(0);
                        for (int i = 0; i < run.Frames.Count; i++)
                        {
                            w.U32((uint)Math.Clamp(run.Durations[i], 0, uint.MaxValue));
                            w.U32(run.Frames[i].Length);
                            if (video)
                            {
                                w.U32(run.Frames[i].Key ? 0x02000000u : 0x01010000u);
                                w.I32(run.Offsets[i]);
                            }
                        }
                    });
                });
            });
            long moofSize = w.Position;
            long payload = run.Frames.Sum(f => (long)f.Length);
            bool large = payload + 8 > uint.MaxValue;
            w.Patch32(dataOffsetAt, (uint)(moofSize + (large ? 16 : 8)));
            if (large) { w.U32(1); w.FourCC("mdat"); w.U64(payload + 16); }
            else { w.U32((uint)(payload + 8)); w.FourCC("mdat"); }
            var header = w.ToArray();
            long partStart = segments.Sum(x => (long)x.Len);
            segments.Add((header, 0, header.Length));
            foreach (var f in run.Frames) segments.Add((f.Buffer, f.Offset, f.Length));
            parts.Add((run.Track.Id, partStart, partStart + header.Length + payload));
        }
        var fragment = new Fragment(segments, slotSize);
        fragment.Parts.AddRange(parts);
        return fragment;
    }

    /// <summary>
    /// Matroska stores presentation times in decode order; MP4 wants decode times plus composition offsets.
    /// Within a cluster the decode times are the sorted presentation times, so composition = presentation exactly
    /// (offsets may be negative: trun version 1).
    /// </summary>
    private void ComputeTiming(TrackRun run)
    {
        var t = run.Track;
        int n = run.Frames.Count;
        var pts = new long[n];
        for (int i = 0; i < n; i++)
        {
            var f = run.Frames[i];
            pts[i] = Ticks(f.Timestamp) + (long)Math.Round(f.LaceIndex * t.FrameTicks);
        }
        long[] dts = t.IsVideo ? pts.OrderBy(x => x).ToArray() : pts;

        var durations = new long[n];
        for (int i = 0; i + 1 < n; i++) durations[i] = Math.Max(0, dts[i + 1] - dts[i]);
        long last = (long)Math.Round(t.FrameTicks);
        if (last <= 0)
        {
            var positive = durations.Take(n - 1).Where(d => d > 0).OrderBy(d => d).ToList();
            last = positive.Count > 0 ? positive[positive.Count / 2] : 1;
        }
        if (n > 0) durations[n - 1] = last;

        run.BaseTime = Math.Max(0, dts[0]);
        run.Durations = durations;
        if (t.IsVideo)
        {
            run.Offsets = new int[n];
            for (int i = 0; i < n; i++) run.Offsets[i] = (int)Math.Clamp(pts[i] - dts[i], int.MinValue, int.MaxValue);
        }
    }

    private void EmitSubtitles(int index, List<MkvFrame> frames)
    {
        if (_textTracks.Count + _imageTracks.Count == 0 || !_subtitlesSent.Add(index)) return;
        foreach (var f in frames)
        {
            if (_imageTracks.TryGetValue(f.Track, out var decoder))
            {
                var imageStart = UnitsToTime(f.Timestamp + _shift);
                TimeSpan? duration = f.Duration > 0 ? UnitsToTime(f.Duration) : null;
                List<RemuxImageCue> cues;
                try
                {
                    cues = decoder is PgsDecoder pgs ? pgs.Feed(f.Data, imageStart, duration) : ((VobSubDecoder)decoder).Feed(f.Data, imageStart);
                }
                catch (Exception ex)
                {
                    AppLog.Write($"image subtitle at {imageStart} failed: {ex.Message}");
                    continue;
                }
                foreach (var cue in cues)
                    try { ImageSubtitleCue?.Invoke(f.Track, cue); } catch { }
                continue;
            }
            if (!_textTracks.TryGetValue(f.Track, out var track) || SubtitleCue == null) continue;
            string text = DecodeText(track.CodecId, f.Data);
            if (text.Length == 0) continue;
            long durationUnits = f.Duration > 0 ? f.Duration
                : track.DefaultDurationNs > 0 ? (long)(track.DefaultDurationNs / _mkv.TimestampScale)
                : (long)(3e9 / _mkv.TimestampScale);
            var start = UnitsToTime(f.Timestamp + _shift);
            try { SubtitleCue(f.Track, new SubCue(start, start + UnitsToTime(durationUnits), text)); } catch { }
        }
    }

    private TimeSpan UnitsToTime(long units) => TimeSpan.FromTicks((long)(units * (double)_mkv.TimestampScale / 100));

    // ------------------------------------------------------------------ streaming

    /// <summary>The cluster that plays at <paramref name="position"/>.</summary>
    private int ClusterAt(TimeSpan position)
    {
        long units = (long)(position.Ticks * 100 / (double)_mkv.TimestampScale) - _shift;
        var clusters = _mkv.Clusters;
        int lo = 0, hi = clusters.Count - 1, c = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (clusters[mid].Timestamp <= units) { c = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return c;
    }

    /// <summary>Where in the file playback at <paramref name="position"/> reads (where a streamed file is read ahead from).</summary>
    public long FileOffsetAt(TimeSpan position) => _mkv.FileOffset(ClusterAt(position));

    /// <summary>
    /// How far playback can go from <paramref name="position"/> without waiting for the network: the start of the first
    /// cluster after it that isn't downloaded (the end, if everything is).
    /// </summary>
    public TimeSpan BufferedUntil(TimeSpan position)
    {
        var clusters = _mkv.Clusters;
        for (int c = ClusterAt(position); c < clusters.Count; c++)
            if (!_mkv.IsCached(c)) return c == 0 ? TimeSpan.Zero : UnitsToTime(clusters[c].Timestamp + _shift);
        return UnitsToTime((long)Math.Max(_mkv.Duration, clusters[^1].Timestamp) + _shift);
    }

    /// <summary>
    /// The part of the file playback reads from <paramref name="from"/> to <paramref name="to"/>: from the start of the
    /// cluster playing at the one to the end of the cluster playing at the other.
    /// </summary>
    public (long Start, long End) FileRange(TimeSpan from, TimeSpan to)
    {
        int a = ClusterAt(from), b = ClusterAt(to);
        long start = _mkv.FileOffset(a);
        long end = b + 1 < _mkv.Clusters.Count ? _mkv.FileOffset(b + 1) : _mkv.Bytes.Length;
        return (start, Math.Max(start, end));
    }

    /// <summary>The video's length.</summary>
    public TimeSpan VideoLength => UnitsToTime((long)Math.Max(_mkv.Duration, _mkv.Clusters[^1].Timestamp) + _shift);

    private static string DecodeText(string codec, ReadOnlySpan<byte> data)
    {
        string s = Encoding.UTF8.GetString(data);
        if (codec is "S_TEXT/ASS" or "S_TEXT/SSA")
        {
            // ReadOrder, Layer, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            var parts = s.Split(',', 9);
            s = parts.Length == 9 ? parts[8] : s;
            s = s.Replace("\\N", "\n").Replace("\\n", "\n").Replace("\\h", " ");
        }
        return SubtitleParser.CleanTags(s.Replace("\r", ""));
    }

    // ---------------------------------------------------------------- Stream

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _slotStart[^1] + _tail.Length;

    public override long Position
    {
        get { lock (_sync) return _position; }
        set { lock (_sync) _position = Math.Clamp(value, 0, Length); }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        lock (_sync)
        {
            _position = Math.Clamp(origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                _ => Length + offset,
            }, 0, Length);
            return _position;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> dest)
    {
        lock (_sync)
        {
            int n = ReadAt(_position, dest);
            _position += n;
            return n;
        }
    }

    /// <summary>Reads at a position without moving <see cref="Position"/>; safe to call from any thread.</summary>
    public int ReadAt(long position, Span<byte> dest)
    {
        lock (_sync)
        {
            int total = 0;
            while (dest.Length > 0 && position < Length)
            {
                int n = ReadPiece(position, dest);
                if (n <= 0) break;
                position += n;
                total += n;
                dest = dest[n..];
            }
            return total;
        }
    }

    private int ReadPiece(long pos, Span<byte> dest)
    {
        if (pos < _head.Length)
        {
            int n = (int)Math.Min(dest.Length, _head.Length - pos);
            _head.AsSpan((int)pos, n).CopyTo(dest);
            return n;
        }
        long tailStart = _slotStart[^1];
        if (pos >= tailStart)
        {
            long p = pos - tailStart;
            int n = (int)Math.Min(dest.Length, _tail.Length - p);
            if (n <= 0) return 0;
            _tail.AsSpan((int)p, n).CopyTo(dest);
            return n;
        }
        int i = Array.BinarySearch(_slotStart, 0, _slotStart.Length - 1, pos);
        if (i < 0) i = ~i - 1;
        var fragment = GetFragment(i);
        int read = fragment.ReadAt(pos - _slotStart[i], dest);
        if (TraceReads)
        {
            long a = pos - _slotStart[i], b = a + read;
            var tracks = fragment.Parts.Where(x => x.Start < b && x.End > a).Select(x => x.Track.ToString());
            AppLog.Write($"read cluster {i} ({UnitsToTime(_mkv.Clusters[i].Timestamp + _shift):mm\\:ss\\.f}) " +
                         $"tracks [{string.Join(",", tracks)}] {read} bytes");
        }
        return read;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>
    /// Makes reads that wait for the network fail at once (a streamed file), so that closing never waits on the
    /// connection: a read holds the lock that <see cref="Dispose"/> takes. Safe from any thread.
    /// </summary>
    public void Abort() => _mkv.Bytes.Abort();

    protected override void Dispose(bool disposing)
    {
        if (disposing) Abort();
        if (disposing)
            lock (_sync)
            {
                _cache.Clear();
                _frameCache.Clear();
                foreach (var t in _tracks) t.Converter?.Dispose();
                _mkv.Dispose();
            }
        base.Dispose(disposing);
    }
}
