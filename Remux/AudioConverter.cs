using FFmpeg.AutoGen;

namespace DVPlayer.Remux;

/// <summary>What audio Windows can't decode is converted to.</summary>
internal enum AudioTarget { Flac, Aac, Ac3 }

internal static class AudioTargets
{
    public static AudioTarget Parse(string? name, AudioTarget fallback = AudioTarget.Flac) => name?.Trim().ToLowerInvariant() switch
    {
        "flac" => AudioTarget.Flac,
        "aac" => AudioTarget.Aac,
        "ac3" or "ac-3" => AudioTarget.Ac3,
        _ => fallback,
    };

    public static string Name(AudioTarget t) => t switch { AudioTarget.Flac => "FLAC", AudioTarget.Aac => "AAC", _ => "AC-3" };
}

/// <summary>
/// Converts one audio track Windows can't decode (DTS, DTS-HD, TrueHD, MLP) to FLAC, AAC or AC-3, one cluster at a
/// time, with FFmpeg's decoders and encoders.
///
/// Output packets lie on a fixed grid: packet k holds samples [k*N, (k+1)*N) of the track (N = the encoder's frame
/// size), counted from the track's first timestamp. A cluster's fragment carries the packets that start inside the
/// cluster, so fragments built independently (after a seek, say) join up exactly. To build them, the decoder starts
/// a little before the cluster (TrueHD can only start at a restart point, and the encoders need some audio before
/// the first packet they keep) and the decoded audio is placed on the grid by its timestamps.
/// </summary>
internal sealed unsafe class AudioConverter : IDisposable
{
    private const double PrerollSeconds = 0.25;
    private const int WarmupPackets = 3; // AAC / AC-3: packets encoded and dropped before the first one kept

    private readonly MkvTrack _track;
    private readonly AVCodecID _decoderId;
    private readonly double _secondsPerUnit;      // Matroska timestamp unit, in seconds
    private AVCodecContext* _decoder;
    private AVPacket* _packet;
    private AVFrame* _frame;
    private SwrContext* _swr;
    private AVSampleFormat _swrInFormat = AVSampleFormat.AV_SAMPLE_FMT_NONE;
    private int _swrInChannels;

    private long _origin;                         // the track's first timestamp (units, before the shift)
    private double _offset;                       // where decoded blocks fall relative to their timestamps (samples)
    private int _unit = 1;                        // every block holds a multiple of this many samples

    public AudioTarget Target { get; }
    public int SampleRate { get; private set; }
    public int Channels { get; private set; }     // after conversion
    public int SourceChannels { get; private set; }
    public int Bits { get; private set; }         // FLAC: 16 or 24
    public int FrameSize { get; private set; }    // N: samples per output packet
    public int Delay { get; private set; }        // encoder delay (samples)
    public string Entry { get; private set; } = "";
    public byte[]? Config { get; private set; }   // dfLa STREAMINFO / AudioSpecificConfig / dac3
    public long BitRate { get; private set; }
    public string SourceName { get; }

    private AVSampleFormat _outFormat;
    private AVChannelLayout _outLayout;

    public static bool CanConvert(string codecId) => DecoderFor(codecId) != AVCodecID.AV_CODEC_ID_NONE;

    private static AVCodecID DecoderFor(string codecId) => codecId switch
    {
        "A_DTS" or "A_DTS/EXPRESS" or "A_DTS/LOSSLESS" => AVCodecID.AV_CODEC_ID_DTS,
        "A_TRUEHD" => AVCodecID.AV_CODEC_ID_TRUEHD,
        "A_MLP" => AVCodecID.AV_CODEC_ID_MLP,
        _ => AVCodecID.AV_CODEC_ID_NONE,
    };

    public AudioConverter(MkvTrack track, AudioTarget target, ulong timestampScale)
    {
        FFmpegLoader.Load();
        _track = track;
        Target = target;
        _decoderId = DecoderFor(track.CodecId);
        _secondsPerUnit = timestampScale / 1e9;
        SourceName = track.CodecId switch { "A_TRUEHD" => "TrueHD", "A_MLP" => "MLP", "A_DTS/LOSSLESS" => "DTS-HD MA", "A_DTS/EXPRESS" => "DTS Express", _ => "DTS" };
        var codec = ffmpeg.avcodec_find_decoder(_decoderId);
        if (codec == null) throw new NotSupportedException($"FFmpeg has no {SourceName} decoder");
        _decoder = ffmpeg.avcodec_alloc_context3(codec);
        Check(ffmpeg.avcodec_open2(_decoder, codec, null), "open decoder");
        _packet = ffmpeg.av_packet_alloc();
        _frame = ffmpeg.av_frame_alloc();
    }

    /// <summary>
    /// Learns the stream's format and timing from its first frames (in order, from the start of the track), then
    /// sets up the encoder. Throws if the track can't be converted.
    /// </summary>
    public void Initialize(IReadOnlyList<MkvFrame> firstFrames)
    {
        if (firstFrames.Count == 0) throw new InvalidDataException("no frames");
        _origin = firstFrames[0].Timestamp;
        var blocks = Decode(firstFrames, null);
        if (blocks.Count == 0 || SampleRate == 0) throw new InvalidDataException($"could not decode {SourceName}");
        _unit = 0;
        foreach (var b in blocks) _unit = Gcd(_unit, b.Samples);
        if (_unit < 8) _unit = 1;
        _offset = EstimateOffset(blocks);

        int sourceBits = _decoder->bits_per_raw_sample;
        SourceChannels = Channels;
        switch (Target)
        {
            case AudioTarget.Flac:
                Bits = sourceBits is > 0 and <= 16 ? 16 : 24;
                _outFormat = Bits == 16 ? AVSampleFormat.AV_SAMPLE_FMT_S16 : AVSampleFormat.AV_SAMPLE_FMT_S32;
                break;
            case AudioTarget.Aac:
            case AudioTarget.Ac3:
                if (SampleRate is not (48000 or 44100 or 32000))
                    throw new NotSupportedException($"{SampleRate} Hz audio can only be converted to FLAC");
                Channels = Math.Min(Channels, 6);
                Bits = 16;
                _outFormat = AVSampleFormat.AV_SAMPLE_FMT_FLTP;
                BitRate = Target == AudioTarget.Ac3 ? (Channels > 2 ? 640_000 : 256_000) : 64_000L * Channels;
                break;
        }
        AVChannelLayout layout;
        ffmpeg.av_channel_layout_default(&layout, Channels);
        _outLayout = layout;

        // Open the encoder once to learn its frame size, delay and configuration record.
        var enc = OpenEncoder();
        try
        {
            FrameSize = enc->frame_size > 0 ? enc->frame_size : 4608;
            Delay = Target == AudioTarget.Flac ? 0 : enc->initial_padding;
            switch (Target)
            {
                case AudioTarget.Flac:
                    Entry = "fLaC";
                    if (enc->extradata_size < 34) throw new InvalidDataException("no FLAC STREAMINFO");
                    Config = new ReadOnlySpan<byte>(enc->extradata, 34).ToArray();
                    break;
                case AudioTarget.Aac:
                    Entry = "mp4a";
                    Config = new ReadOnlySpan<byte>(enc->extradata, enc->extradata_size).ToArray();
                    break;
                case AudioTarget.Ac3:
                    Entry = "ac-3";
                    var first = Encode(enc, new Window(0, FrameSize, _outFormat, Channels), 1); // silence
                    if (first.Count == 0) throw new InvalidDataException("the AC-3 encoder produced nothing");
                    Config = AudioConfig.Dac3(first[0]);
                    break;
            }
        }
        finally { ffmpeg.avcodec_free_context(&enc); }
        AppLog.Write($"convert: {SourceName} {SourceChannels} ch {SampleRate} Hz {sourceBits} bit -> {Entry} {Channels} ch" +
                     $"{(BitRate > 0 ? $" {BitRate / 1000} kb/s" : $" {Bits} bit")}; frame {FrameSize}, delay {Delay}, block unit {_unit}, offset {_offset:F1}");
    }

    /// <summary>Position on the track's sample grid of a Matroska timestamp (units, before the shift).</summary>
    public double SampleAt(double units) => (units - _origin) * _secondsPerUnit * SampleRate;

    /// <summary>Matroska timestamp (units, before the shift) of a sample position.</summary>
    public double UnitsAt(long sample) => _origin + sample / (double)SampleRate / _secondsPerUnit;

    /// <summary>The packets k0 &lt;= k &lt; k1 whose start falls in [from, to) (Matroska units).</summary>
    public (long First, long End) PacketRange(double from, double to)
    {
        long k0 = Math.Max(0, (long)Math.Ceiling(SampleAt(from) / FrameSize));
        long k1 = Math.Max(k0, (long)Math.Ceiling(SampleAt(to) / FrameSize));
        return (k0, k1);
    }

    /// <summary>The most bytes a packet can take (to reserve room in the virtual file).</summary>
    public int MaxPacketBytes => Target switch
    {
        AudioTarget.Flac => FrameSize * Channels * (Bits / 8) + 64 + Channels * 8,
        AudioTarget.Aac => 768 * Channels + 64,
        _ => (int)(BitRate * FrameSize / SampleRate / 8) + 64,
    };

    /// <summary>
    /// Encodes packets k0..k1-1. The frames given must cover their samples plus the pre-roll (see FramesWanted).
    /// </summary>
    public List<byte[]> Convert(long k0, long k1, IReadOnlyList<MkvFrame> frames)
    {
        var result = new List<byte[]>();
        if (k1 <= k0) return result;
        int warm = Target == AudioTarget.Flac ? 0 : WarmupPackets;
        long start = (k0 - warm) * FrameSize + Delay;               // first input sample fed to the encoder
        long end = k1 * FrameSize + Delay + 2L * FrameSize;          // enough input for packet k1-1 to come out
        var window = new Window(start, end, _outFormat, Channels);
        Decode(frames, window);

        var enc = OpenEncoder();
        try
        {
            var packets = Encode(enc, window, (int)((end - start) / FrameSize));
            for (int i = warm; i < packets.Count && result.Count < k1 - k0; i++)
                result.Add(Target == AudioTarget.Flac ? FlacFrame.Renumber(packets[i], k0 + (i - warm)) : packets[i]);
        }
        finally { ffmpeg.avcodec_free_context(&enc); }
        while (result.Count < k1 - k0) result.Add(result.Count > 0 ? result[^1] : Array.Empty<byte>());
        return result;
    }

    /// <summary>Matroska time range (units, before the shift) whose frames Convert(k0, k1) needs.</summary>
    public (double From, double To) FramesWanted(long k0, long k1)
    {
        int warm = Target == AudioTarget.Flac ? 0 : WarmupPackets;
        long start = (k0 - warm) * FrameSize + Delay, end = k1 * FrameSize + Delay + 2L * FrameSize;
        return (UnitsAt(start) - PrerollSeconds / _secondsPerUnit, UnitsAt(end) + 0.05 / _secondsPerUnit);
    }

    // ---------------------------------------------------------------- decoding

    private readonly record struct Block(long Timestamp, int Samples, long Chain);

    /// <summary>Decoded audio of a sample range, in the encoder's sample format and channel layout.</summary>
    private sealed class Window
    {
        public readonly long Start, End;
        public readonly byte[][] Planes;
        public readonly int BytesPerSample; // per plane, per sample
        public readonly int SampleSize;     // one channel's sample
        public readonly bool Planar;

        public Window(long start, long end, AVSampleFormat format, int channels)
        {
            Start = start; End = end;
            Planar = ffmpeg.av_sample_fmt_is_planar(format) != 0;
            int size = ffmpeg.av_get_bytes_per_sample(format);
            BytesPerSample = Planar ? size : size * channels;
            SampleSize = size;
            Planes = new byte[Planar ? channels : 1][];
            for (int p = 0; p < Planes.Length; p++) Planes[p] = new byte[(end - start) * BytesPerSample];
        }
    }

    /// <summary>
    /// Decodes the frames. Each decoded block's samples follow the previous one's; the whole chain is then placed on
    /// the grid by its timestamps (rounded to whole blocks, so every run places the same block at the same sample).
    /// </summary>
    private List<Block> Decode(IReadOnlyList<MkvFrame> frames, Window? window)
    {
        ffmpeg.avcodec_flush_buffers(_decoder);
        var blocks = new List<Block>();
        var chain = window == null ? null : new List<byte[][]>();
        long total = 0;
        foreach (var f in frames)
        {
            ffmpeg.av_packet_unref(_packet);
            if (ffmpeg.av_new_packet(_packet, f.Length) < 0) continue;
            f.Data.CopyTo(new Span<byte>(_packet->data, f.Length));
            if (ffmpeg.avcodec_send_packet(_decoder, _packet) < 0) continue;
            int samples = 0;
            while (ffmpeg.avcodec_receive_frame(_decoder, _frame) == 0)
            {
                if (SampleRate == 0)
                {
                    SampleRate = _frame->sample_rate;
                    Channels = _frame->ch_layout.nb_channels;
                }
                if (chain != null) chain.Add(ConvertFrame(_frame));
                samples += _frame->nb_samples;
                ffmpeg.av_frame_unref(_frame);
            }
            if (samples > 0)
            {
                if (f.LaceIndex == 0) blocks.Add(new Block(f.Timestamp, samples, total));
                total += samples;
            }
        }
        if (window == null || chain == null || blocks.Count == 0) return blocks;

        // Where each run of the chain goes on the grid: its blocks' timestamps say roughly where (they are rounded to
        // whole timestamp units, and wobble: by about a TrueHD frame on Blu-ray rips), the block size and the track's
        // own offset say where exactly, give or take whole blocks. Those blocks are settled by matching the chain
        // against the audio decoded for the neighbouring fragment, which overlaps it, so fragments built one after
        // the other join seamlessly. Where the timestamps jump (a gap in the audio), a new run starts and the gap
        // stays silent.
        var runs = Runs(blocks);
        if (!_shifts.TryGetValue(window.Start, out long shift))
        {
            shift = MatchNeighbour(chain, Snap(runs[0].Offset), window);
            _shifts[window.Start] = shift; // a fragment built again must come out the same
        }
        var placed = new List<(long Position, byte[][] Piece)>(chain.Count);
        int run = 0;
        long chainPosition = 0;
        foreach (var piece in chain)
        {
            while (run + 1 < runs.Count && chainPosition >= runs[run + 1].Chain) run++;
            long position = chainPosition + Snap(runs[run].Offset) + shift;
            placed.Add((position, piece));
            int n = piece[0].Length / window.BytesPerSample;
            long from = Math.Max(position, window.Start), to = Math.Min(position + n, window.End);
            if (to > from)
                for (int p = 0; p < window.Planes.Length; p++)
                    Array.Copy(piece[p], (from - position) * window.BytesPerSample, window.Planes[p],
                               (from - window.Start) * window.BytesPerSample, (to - from) * window.BytesPerSample);
            chainPosition += n;
        }
        Remember(placed, window);
        return blocks;
    }

    /// <summary>
    /// Splits the chain where the blocks' timestamps jump: each run has the chain position of its first block and
    /// the average of (block position from its timestamp) - (block position in the chain) over its blocks.
    /// </summary>
    private List<(long Chain, double Offset, int Count)> Runs(List<Block> blocks)
    {
        double threshold = GapThreshold;
        var runs = new List<(long Chain, double Offset, int Count)>();
        double sum = 0;
        int count = 0;
        long start = 0;
        foreach (var b in blocks)
        {
            double d = SampleAt(b.Timestamp) - b.Chain;
            if (count > 0 && Math.Abs(d - sum / count) > threshold)
            {
                runs.Add((start, sum / count, count));
                sum = 0; count = 0;
            }
            if (count == 0) start = b.Chain;
            sum += d; count++;
        }
        runs.Add((start, sum / count, count));
        runs[0] = (0, runs[0].Offset, runs[0].Count); // samples decoded before the first block belong to the first run
        return runs;
    }

    /// <summary>Timestamp rounding and jitter move blocks by about a millisecond; a gap is well beyond that.</summary>
    private double GapThreshold => Math.Max(2 * _unit, 0.004 * SampleRate);

    private long Snap(double estimate) => (long)Math.Round(_offset + Math.Round((estimate - _offset) / _unit) * _unit);

    // Channel 0 of recently placed chains (sample position -> value bits), to line up the next fragment's chain.
    private readonly List<(long Start, long[] Values)> _recent = new();
    private readonly Dictionary<long, long> _shifts = new(); // window start -> blocks moved by matching (samples)
    private const int MatchSkip = 4800;                    // decoders settle within this many samples of a restart

    /// <summary>
    /// Of the positions a few blocks either side of where the timestamps put the chain, the one where it agrees with
    /// the audio placed for an overlapping fragment; 0 (the timestamps' choice) when there is none or it is silence.
    /// </summary>
    private long MatchNeighbour(List<byte[][]> chain, long position, Window window)
    {
        var values = Channel0(chain, window);
        int? best = null;
        foreach (var (start, recent) in _recent)
            for (int n = -3; n <= 3; n++)
            {
                long at = position + n * (long)_unit;
                // compare where both chains are past their decoder warm-up
                long from = Math.Max(at + MatchSkip, start + MatchSkip), to = Math.Min(at + values.Length, start + recent.Length);
                if (to - from < 256) continue;
                bool equal = true, silent = true;
                for (long x = from; x < to && equal; x++)
                {
                    long a = values[x - at];
                    equal = a == recent[x - start];
                    silent &= a == 0;
                }
                if (equal && !silent && (best == null || Math.Abs(n) < Math.Abs(best.Value))) best = n;
            }
        return (best ?? 0) * (long)_unit;
    }

    private void Remember(List<(long Position, byte[][] Piece)> placed, Window window)
    {
        if (placed.Count == 0) return;
        // the last continuous stretch: the part the next fragment overlaps
        int first = placed.Count - 1;
        while (first > 0 && placed[first - 1].Position + placed[first - 1].Piece[0].Length / window.BytesPerSample == placed[first].Position) first--;
        long start = placed[first].Position;
        var values = Channel0(placed.Skip(first).Select(p => p.Piece).ToList(), window);
        _recent.Add((start, values));
        if (_recent.Count > 4) _recent.RemoveAt(0);
    }

    /// <summary>Channel 0 of the decoded pieces, one value per sample (its bytes, so comparisons are exact).</summary>
    private static long[] Channel0(List<byte[][]> pieces, Window window)
    {
        int size = window.SampleSize;
        long total = pieces.Sum(p => (long)(p[0].Length / window.BytesPerSample));
        var values = new long[total];
        long i = 0;
        foreach (var piece in pieces)
        {
            var plane = piece[0];
            for (int at = 0; at + window.BytesPerSample <= plane.Length; at += window.BytesPerSample)
            {
                long v = 0;
                for (int b = 0; b < size; b++) v |= (long)plane[at + b] << (8 * b);
                values[i++] = v;
            }
        }
        return values;
    }

    /// <summary>The track's offset: that of the longest run in its first frames.</summary>
    private double EstimateOffset(List<Block> blocks) => Runs(blocks).MaxBy(r => r.Count).Offset;

    /// <summary>Converts a decoded frame to the encoder's format and layout (same sample rate, no delay).</summary>
    private byte[][] ConvertFrame(AVFrame* frame)
    {
        var inFormat = (AVSampleFormat)frame->format;
        if (_swr == null || inFormat != _swrInFormat || frame->ch_layout.nb_channels != _swrInChannels)
        {
            if (_swr != null) { var old = _swr; ffmpeg.swr_free(&old); _swr = null; }
            SwrContext* swr = null;
            var outLayout = _outLayout;
            AVChannelLayout inLayout = frame->ch_layout;
            if (inLayout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC) ffmpeg.av_channel_layout_default(&inLayout, inLayout.nb_channels);
            Check(ffmpeg.swr_alloc_set_opts2(&swr, &outLayout, _outFormat, frame->sample_rate, &inLayout, inFormat, frame->sample_rate, 0, null), "set up conversion");
            Check(ffmpeg.swr_init(swr), "set up conversion");
            _swr = swr;
            _swrInFormat = inFormat;
            _swrInChannels = frame->ch_layout.nb_channels;
        }
        int n = frame->nb_samples;
        bool planar = ffmpeg.av_sample_fmt_is_planar(_outFormat) != 0;
        int size = ffmpeg.av_get_bytes_per_sample(_outFormat);
        var planes = new byte[planar ? Channels : 1][];
        for (int p = 0; p < planes.Length; p++) planes[p] = new byte[n * size * (planar ? 1 : Channels)];
        var handles = new System.Runtime.InteropServices.GCHandle[planes.Length];
        var pointers = stackalloc byte*[planes.Length];
        try
        {
            for (int p = 0; p < planes.Length; p++)
            {
                handles[p] = System.Runtime.InteropServices.GCHandle.Alloc(planes[p], System.Runtime.InteropServices.GCHandleType.Pinned);
                pointers[p] = (byte*)handles[p].AddrOfPinnedObject();
            }
            int got = ffmpeg.swr_convert(_swr, pointers, n, frame->extended_data, n);
            if (got < n)
                for (int p = 0; p < planes.Length; p++)
                    planes[p] = planes[p][..(Math.Max(0, got) * size * (planar ? 1 : Channels))];
        }
        finally { foreach (var h in handles) if (h.IsAllocated) h.Free(); }
        return planes;
    }

    // ---------------------------------------------------------------- encoding

    private AVCodecContext* OpenEncoder()
    {
        var id = Target switch { AudioTarget.Flac => AVCodecID.AV_CODEC_ID_FLAC, AudioTarget.Aac => AVCodecID.AV_CODEC_ID_AAC, _ => AVCodecID.AV_CODEC_ID_AC3 };
        var codec = ffmpeg.avcodec_find_encoder(id);
        if (codec == null) throw new NotSupportedException($"FFmpeg has no {Target} encoder");
        var ctx = ffmpeg.avcodec_alloc_context3(codec);
        ctx->sample_fmt = _outFormat;
        ctx->sample_rate = SampleRate;
        var layout = _outLayout;
        ffmpeg.av_channel_layout_copy(&ctx->ch_layout, &layout);
        ctx->time_base = new AVRational { num = 1, den = SampleRate };
        ctx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
        if (Target == AudioTarget.Flac) ctx->bits_per_raw_sample = Bits;
        else ctx->bit_rate = BitRate;
        int err = ffmpeg.avcodec_open2(ctx, codec, null);
        if (err < 0) { ffmpeg.avcodec_free_context(&ctx); Check(err, $"open {Target} encoder"); }
        return ctx;
    }

    /// <summary>Feeds `frames` encoder frames from the window, flushes the encoder and returns the packets.</summary>
    private List<byte[]> Encode(AVCodecContext* enc, Window window, int frames)
    {
        var packets = new List<byte[]>();
        var frame = ffmpeg.av_frame_alloc();
        var packet = ffmpeg.av_packet_alloc();
        try
        {
            for (int i = 0; i < frames; i++)
            {
                ffmpeg.av_frame_unref(frame);
                frame->nb_samples = FrameSize;
                frame->format = (int)_outFormat;
                frame->sample_rate = SampleRate;
                var layout = _outLayout;
                ffmpeg.av_channel_layout_copy(&frame->ch_layout, &layout);
                Check(ffmpeg.av_frame_get_buffer(frame, 0), "allocate a frame");
                frame->pts = window.Start + (long)i * FrameSize;
                long offset = (long)i * FrameSize * window.BytesPerSample;
                int bytes = FrameSize * window.BytesPerSample;
                for (int p = 0; p < window.Planes.Length; p++)
                {
                    var dest = new Span<byte>(frame->extended_data[p], bytes);
                    var src = window.Planes[p];
                    int available = (int)Math.Clamp(src.Length - offset, 0, bytes);
                    src.AsSpan((int)Math.Min(offset, src.Length), available).CopyTo(dest);
                    dest[available..].Clear();
                }
                Check(ffmpeg.avcodec_send_frame(enc, frame), "encode");
                Drain(enc, packet, packets);
            }
            ffmpeg.avcodec_send_frame(enc, null);
            Drain(enc, packet, packets);
        }
        finally
        {
            ffmpeg.av_frame_free(&frame);
            ffmpeg.av_packet_free(&packet);
        }
        return packets;
    }

    private static void Drain(AVCodecContext* enc, AVPacket* packet, List<byte[]> packets)
    {
        while (ffmpeg.avcodec_receive_packet(enc, packet) == 0)
        {
            packets.Add(new ReadOnlySpan<byte>(packet->data, packet->size).ToArray());
            ffmpeg.av_packet_unref(packet);
        }
    }

    private static int Gcd(int a, int b) { while (b != 0) (a, b) = (b, a % b); return a; }

    private static void Check(int result, string what)
    {
        if (result >= 0) return;
        var buffer = stackalloc byte[256];
        ffmpeg.av_strerror(result, buffer, 256);
        throw new InvalidOperationException($"FFmpeg could not {what}: {System.Runtime.InteropServices.Marshal.PtrToStringAnsi((IntPtr)buffer)}");
    }

    public void Dispose()
    {
        var swr = _swr; if (swr != null) { ffmpeg.swr_free(&swr); _swr = null; }
        var dec = _decoder; if (dec != null) { ffmpeg.avcodec_free_context(&dec); _decoder = null; }
        var pkt = _packet; if (pkt != null) { ffmpeg.av_packet_free(&pkt); _packet = null; }
        var frm = _frame; if (frm != null) { ffmpeg.av_frame_free(&frm); _frame = null; }
    }
}

/// <summary>Loads FFmpeg's DLLs from the "ffmpeg" folder next to the program.</summary>
internal static class FFmpegLoader
{
    private static bool _loaded;
    private static readonly object Sync = new();

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "ffmpeg");
    public static bool Available => File.Exists(Path.Combine(Folder, "avcodec-62.dll"));

    public static void Load()
    {
        lock (Sync)
        {
            if (_loaded) return;
            if (!Available) throw new NotSupportedException("FFmpeg is not installed (ffmpeg folder missing)");
            ffmpeg.RootPath = Folder;
            DynamicallyLoadedBindings.Initialize();
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_QUIET);
            _loaded = true;
        }
    }
}

/// <summary>Rewrites the frame number in a FLAC frame header (fixed block size) and its checksums.</summary>
internal static class FlacFrame
{
    public static byte[] Renumber(byte[] frame, long number)
    {
        if (frame.Length < 8 || frame[0] != 0xFF || (frame[1] & 0xFE) != 0xF8 || (frame[1] & 1) != 0) return frame;
        // Header: sync (2 bytes), block size / sample rate, channels / bits, UTF-8 coded number, optional block size
        // and sample rate bytes, CRC-8. Then the subframes and a CRC-16 of everything before it.
        int p = 4;
        int lead = frame[p], len = lead < 0x80 ? 1 : lead >= 0xFC ? 6 : lead >= 0xF8 ? 5 : lead >= 0xF0 ? 4 : lead >= 0xE0 ? 3 : 2;
        int bs = frame[2] >> 4, sr = frame[2] & 0xF;
        int extra = (bs == 6 ? 1 : bs == 7 ? 2 : 0) + (sr == 12 ? 1 : sr is 13 or 14 ? 2 : 0);
        int headerEnd = p + len + extra;                  // position of the CRC-8
        if (headerEnd + 3 > frame.Length) return frame;
        var number_ = Utf8Number(number);
        var output = new byte[frame.Length - len + number_.Length];
        frame.AsSpan(0, 4).CopyTo(output);
        number_.CopyTo(output, 4);
        frame.AsSpan(p + len, extra).CopyTo(output.AsSpan(4 + number_.Length));
        int crc8At = 4 + number_.Length + extra;
        output[crc8At] = Crc8(output.AsSpan(0, crc8At));
        frame.AsSpan(headerEnd + 1, frame.Length - headerEnd - 3).CopyTo(output.AsSpan(crc8At + 1));
        ushort crc16 = Crc16(output.AsSpan(0, output.Length - 2));
        output[^2] = (byte)(crc16 >> 8);
        output[^1] = (byte)crc16;
        return output;
    }

    private static byte[] Utf8Number(long v)
    {
        if (v < 0x80) return new[] { (byte)v };
        int bytes = v < 0x800 ? 2 : v < 0x10000 ? 3 : v < 0x200000 ? 4 : v < 0x4000000 ? 5 : 6;
        var r = new byte[bytes];
        for (int i = bytes - 1; i > 0; i--) { r[i] = (byte)(0x80 | (v & 0x3F)); v >>= 6; }
        r[0] = (byte)(((0xFF << (8 - bytes)) & 0xFF) | (int)v);
        return r;
    }

    private static byte Crc8(ReadOnlySpan<byte> data)
    {
        int crc = 0;
        foreach (var b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc & 0x80) != 0 ? ((crc << 1) ^ 0x07) & 0xFF : (crc << 1) & 0xFF;
        }
        return (byte)crc;
    }

    private static ushort Crc16(ReadOnlySpan<byte> data)
    {
        int crc = 0;
        foreach (var b in data)
        {
            crc ^= b << 8;
            for (int i = 0; i < 8; i++) crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x8005) & 0xFFFF : (crc << 1) & 0xFFFF;
        }
        return (ushort)crc;
    }
}
