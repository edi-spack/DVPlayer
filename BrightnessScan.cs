using System.Buffers.Binary;
using DVPlayer.Fel;
using DVPlayer.Remux;

namespace DVPlayer;

/// <summary>
/// The brightness of every frame of a Dolby Vision film, from the level 1 metadata of its RPUs (the darkest, average
/// and brightest pixel of each shot, as 12-bit PQ codes), for the brightness graph in the info dialog.
/// <para>
/// It reads only the RPUs, not the pictures: the last few kilobytes of each HEVC frame (where the RPU NAL unit is) or
/// the first few of each AV1 one (where its metadata OBU is), so a film is read in a small part of the time its size
/// would take. It runs in the background and can be stopped: <see cref="Run"/> goes on where the last run stopped.
/// </para>
/// <para>
/// A streamed file is never downloaded for the graph: <see cref="Run"/> then reads only the clusters playback has
/// reached, from what was downloaded for it, so the graph fills in as the video plays.
/// </para>
/// </summary>
internal sealed class BrightnessScan : IDisposable
{
    /// <summary>One frame: its time and its shot's level 1 values (12-bit PQ codes).</summary>
    public readonly record struct Frame(float Seconds, ushort Min, ushort Avg, ushort Max);

    private const int Probe = 4096;         // bytes read at the end (HEVC) or start (AV1) of a frame
    private const int MissesBeforeWhole = 8; // frames whose RPU wasn't in the probe, before reading whole frames

    private readonly IRemuxSource _source;
    private readonly MkvTrack _video;
    private readonly bool _av1;
    private readonly int _lengthSize;        // HEVC: bytes of each NAL unit's length
    private readonly double _unitSeconds;
    private readonly object _lock = new();
    private readonly List<Frame> _frames = new();
    private readonly bool[] _scanned;      // clusters read
    private int _scannedCount, _nextCluster, _misses;
    private bool _wholeFrames, _running, _disposed;

    public string Path { get; }
    /// <summary>The film's length in seconds (the graph's time axis).</summary>
    public double Duration { get; }
    /// <summary>Frames that start a new scene (scene_refresh_flag).</summary>
    public int Scenes { get; private set; }
    /// <summary>The mastering display's peak, from the first RPU (12-bit PQ), or 0.</summary>
    public int MasteringPq { get; private set; }
    /// <summary>Video frames read that had no readable RPU.</summary>
    public int FramesWithout { get; private set; }
    public string? Error { get; private set; }
    public bool Done => Error != null || _scannedCount >= _source.Clusters.Count;
    public double Progress => _source.Clusters.Count == 0 ? 1 : Math.Min(1, (double)_scannedCount / _source.Clusters.Count);
    /// <summary>True for a streamed file: only what playback downloaded is read.</summary>
    public bool Streamed => _source.Bytes.IsStreamed;
    public string Codec => _av1 ? "AV1" : "HEVC";

    private BrightnessScan(string path, IRemuxSource source, MkvTrack video)
    {
        Path = path;
        _source = source;
        _video = video;
        _av1 = video.CodecId == "V_AV1";
        _lengthSize = video.CodecPrivate is { Length: > 21 } c && !_av1 ? (c[21] & 3) + 1 : 4;
        _unitSeconds = source.TimestampScale / 1e9;
        Duration = source.Duration * _unitSeconds;
        _scanned = new bool[source.Clusters.Count];
    }

    /// <summary>
    /// A scan of a Dolby Vision HEVC or AV1 video in an MKV or MP4 file, or null if the file has none (or libdovi
    /// can't read its RPUs). Reads only the file's structure; <see cref="Run"/> reads the frames.
    /// </summary>
    public static BrightnessScan? Open(string path)
    {
        string ext = Streaming.MediaPath.Extension(path);
        IRemuxSource? source = null;
        try
        {
            if (ext is ".mkv" or ".mk3d" or ".webm") source = MkvFile.Open(path);
            else if (MkvToMp4Stream.IsMp4(path)) source = Mp4File.Open(path);
            else return null;
            var video = source.Tracks.FirstOrDefault(t => t.Type == MkvTrack.Video);
            bool readable = video != null && source.Clusters.Count > 0 && video.CodecId switch
            {
                "V_MPEGH/ISO/HEVC" => DoviRpu.Available,
                "V_AV1" => DoviRpu.ReadsAv1,
                _ => false,
            };
            var scan = readable ? new BrightnessScan(path, source, video!) : null;
            // Without a Dolby Vision configuration record (ffmpeg leaves it out of MP4 unless asked), the first frames
            // tell whether the video has RPUs.
            if (scan != null && video!.DvConfig == null && !source.ReadFrames(0).Where(f => f.Track == video.Number).Take(8)
                    .Any(f => scan.Rpu(f.Buffer, f.Offset, f.Length, whole: true) != null))
                scan = null;
            if (scan == null) source.Dispose();
            return scan;
        }
        catch (Exception ex)
        {
            AppLog.Write($"brightness: could not open {path}: {ex.Message}");
            source?.Dispose();
            return null;
        }
    }

    /// <summary>A copy of the frames read so far, in file (decode) order.</summary>
    public Frame[] Snapshot()
    {
        lock (_lock) return _frames.ToArray();
    }

    /// <summary>
    /// Reads frames until the film is done, <paramref name="cancel"/> is set or the scan is disposed. A streamed file:
    /// only up to <paramref name="playhead"/> (where playback is), and only what is already downloaded.
    /// </summary>
    public void Run(CancellationToken cancel, Func<TimeSpan>? playhead = null)
    {
        lock (_lock)
        {
            if (_running || _disposed) return;
            _running = true;
        }
        var started = DateTime.UtcNow;
        int from = _scannedCount;
        try
        {
            if (Streamed)
            {
                // What playback has reached and was downloaded, then again every second.
                while (!Done && !cancel.IsCancellationRequested && !_disposed)
                {
                    double played = playhead?.Invoke().TotalSeconds ?? double.MaxValue;
                    for (int c = 0; c < _scanned.Length && !cancel.IsCancellationRequested && !_disposed; c++)
                    {
                        if (_source.Clusters[c].Timestamp * _unitSeconds > played) break;
                        if (!_scanned[c] && _source.IsCached(c)) Read(c);
                    }
                    cancel.WaitHandle.WaitOne(1000);
                }
            }
            else
                for (; _nextCluster < _scanned.Length && !cancel.IsCancellationRequested && !_disposed; _nextCluster++)
                    if (!_scanned[_nextCluster]) Read(_nextCluster);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            AppLog.Write($"brightness: stopped at cluster {_nextCluster}: {ex}");
        }
        finally
        {
            bool dispose;
            lock (_lock)
            {
                _running = false;
                dispose = _disposed;
            }
            AppLog.Write($"brightness: {_scannedCount - from} clusters ({_scannedCount} of {_source.Clusters.Count} read{(Streamed ? ", streamed" : "")}) in {(DateTime.UtcNow - started).TotalSeconds:F1} s, "
                + $"{_frames.Count} frames, {FramesWithout} without an RPU{(_wholeFrames ? ", reading whole frames" : "")}");
            if (dispose) _source.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            if (_running) return; // Run disposes the file when it stops
        }
        _source.Dispose();
    }

    private void Read(int cluster)
    {
        ReadCluster(cluster);
        _scanned[cluster] = true;
        _scannedCount++;
    }

    private void ReadCluster(int cluster)
    {
        var found = new List<Frame>();
        var located = _source.Locate(cluster, _video.Number);
        if (located == null)
        {
            foreach (var f in _source.ReadFrames(cluster))
                if (f.Track == _video.Number) Add(found, f.Timestamp, Rpu(f.Buffer, f.Offset, f.Length, whole: true));
        }
        else
        {
            foreach (var (time, offset, length) in located)
            {
                RpuLevel1? level1 = null;
                bool probed = !_wholeFrames;
                if (probed)
                {
                    int n = Math.Min(length, Probe);
                    var probe = _source.ReadAt(_av1 ? offset : offset + length - n, n);
                    level1 = Rpu(probe, 0, probe.Length, whole: n == length);
                    probed = n < length;
                }
                if (level1 == null && (_wholeFrames || probed))
                {
                    var frame = _source.ReadAt(offset, length);
                    level1 = Rpu(frame, 0, frame.Length, whole: true);
                    if (level1 != null && !_wholeFrames && ++_misses >= MissesBeforeWhole)
                    {
                        _wholeFrames = true; // this file keeps its RPUs elsewhere in the frame
                        AppLog.Write("brightness: the RPUs are not where expected; reading whole frames");
                    }
                }
                Add(found, time, level1);
            }
        }
        lock (_lock) _frames.AddRange(found);
    }

    private void Add(List<Frame> found, long time, RpuLevel1? level1)
    {
        if (level1 is not { } l) { FramesWithout++; return; }
        if (l.SceneStart) Scenes++;
        if (MasteringPq == 0) MasteringPq = l.SourceMaxPq;
        found.Add(new Frame((float)(time * _unitSeconds), l.Min, l.Avg, l.Max));
    }

    /// <summary>
    /// The level 1 metadata of a frame, or of the end (HEVC) or start (AV1) of one. HEVC: every NAL unit of a whole
    /// frame is looked at; of a frame's end, a NAL unit of type 62 that ends exactly where the frame does (the RPU is
    /// the last NAL unit of an access unit).
    /// </summary>
    private RpuLevel1? Rpu(byte[] buf, int offset, int length, bool whole)
    {
        if (_av1)
        {
            foreach (var (o, l) in Obu.DolbyVisionRpus(buf, offset, length))
                if (DoviRpu.ReadLevel1(buf.AsSpan(o, l), av1: true, out var level1)) return level1;
            return null;
        }
        int end = offset + length;
        if (whole)
        {
            for (int p = offset; p + _lengthSize < end;)
            {
                long size = NalLength(buf, p);
                int nal = p + _lengthSize;
                if (size <= 0 || nal + size > end) break;
                if (IsRpu(buf[nal]) && DoviRpu.ReadLevel1(buf.AsSpan(nal, (int)size), av1: false, out var level1)) return level1;
                p = nal + (int)size;
            }
            return null;
        }
        for (int p = offset; p + _lengthSize + 2 <= end; p++)
        {
            int nal = p + _lengthSize;
            if (IsRpu(buf[nal]) && NalLength(buf, p) == end - nal
                && DoviRpu.ReadLevel1(buf.AsSpan(nal, end - nal), av1: false, out var level1)) return level1;
        }
        return null;
    }

    private long NalLength(byte[] buf, int p) => _lengthSize switch
    {
        4 => BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(p)),
        2 => BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(p)),
        1 => buf[p],
        _ => (buf[p] << 16) | (buf[p + 1] << 8) | buf[p + 2],
    };

    /// <summary>An HEVC NAL unit header of type 62 (UNSPEC62, the Dolby Vision RPU), forbidden bit clear.</summary>
    private static bool IsRpu(byte header) => (header & 0x80) == 0 && (header >> 1) == 62;
}
