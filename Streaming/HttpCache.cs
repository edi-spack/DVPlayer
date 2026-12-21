using System.Net;
using System.Net.Http.Headers;

namespace DVPlayer.Streaming;

/// <summary>
/// A file streamed over HTTP, read in blocks of 1 MB with range requests and kept in memory. Every reader of the same
/// URL (the remuxer, DV Player's own video renderer, the Dolby Vision probe, the brightness scan) shares one cache.
/// <para>
/// A background download keeps the part after the playback position filled (<see cref="SetPlayhead"/>), up to
/// <see cref="AheadBytes"/> ahead, whether the video plays or is paused; it reads that part with one long request, the
/// fastest way over the internet. A read of a part nobody is downloading (the index at the end of the file, a seek)
/// fetches it with a request of its own. Blocks far from the playback position are dropped first when the cache is
/// full; a little is kept before it, for going back a few seconds.
/// </para>
/// </summary>
internal sealed class HttpCache
{
    public const int BlockSize = 1 << 20;
    private const int RequestBlocks = 128;          // blocks per read-ahead request (then it looks again)
    private const int ReaderPrefetch = 4;            // blocks a reader fetches itself when nobody is getting them
    private const long BehindBytes = 256L << 20;     // kept before the playback position
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private static readonly HttpClient Client = CreateClient();
    private static readonly Dictionary<string, HttpCache> OpenCaches = new();
    private static readonly object OpenLock = new();

    private sealed class Block
    {
        public required byte[] Data;
        public required int Length;
        public long Touched; // Environment.TickCount64 of the last use
    }

    private readonly object _lock = new();
    private readonly Dictionary<long, Block> _blocks = new();
    private readonly Stack<byte[]> _free = new();
    private readonly HashSet<long> _fetching = new();      // blocks a reader is downloading
    private readonly CancellationTokenSource _stop = new();
    private readonly long _blockCount;
    private readonly int _aheadBlocks, _behindBlocks, _maxBlocks;
    private readonly Queue<(long Tick, int Bytes)> _arrivals = new();
    private Uri _address;                                    // the URL after redirects
    private long _workerBlock = -1, _workerEnd = -1;         // the read-ahead's next block, and where its request ends
    private long _anchor;                                    // where playback is, in bytes
    private int _refs;
    private bool _disposed, _readingAhead;

    public string Url { get; }
    public long Length { get; }
    /// <summary>The name the server gives the file (Content-Disposition), if any.</summary>
    public string? FileName { get; }
    /// <summary>What the file starts with: ".mkv", ".webm", ".mp4", ".mov", or null.</summary>
    public string? Container { get; }
    /// <summary>How far ahead of the playback position the download goes.</summary>
    public long AheadBytes { get; }

    private HttpCache(string url)
    {
        Url = url;
        _address = new Uri(url);
        AheadBytes = (long)Math.Clamp(int.TryParse(Environment.GetEnvironmentVariable("DVPLAYER_STREAM_BUFFER_MB"), out int mb) ? mb : 1024, 64, 16384) << 20;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        cancel.CancelAfter(ReadTimeout);
        using var response = Send(0, BlockSize - 1, cancel.Token);
        if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange is not { Length: { } length })
            throw new NotSupportedException(response.IsSuccessStatusCode
                ? "the server can only send the whole file, not parts of it (no HTTP range requests), so DV Player can't stream it"
                : $"the server answered {(int)response.StatusCode} {response.ReasonPhrase}");
        Length = length;
        _address = response.RequestMessage?.RequestUri ?? _address;
        var disposition = response.Content.Headers.ContentDisposition;
        FileName = (disposition?.FileNameStar ?? disposition?.FileName)?.Trim('"');
        _blockCount = (Length + BlockSize - 1) / BlockSize;
        _aheadBlocks = (int)(AheadBytes / BlockSize);
        _behindBlocks = (int)(BehindBytes / BlockSize);
        _maxBlocks = _aheadBlocks + _behindBlocks + 64;

        using var body = response.Content.ReadAsStream(cancel.Token);
        var first = Rent();
        int n = ReadFully(body, first, (int)Math.Min(BlockSize, Length), cancel);
        lock (_lock) Add(0, first, n);
        Container = Sniff(first.AsSpan(0, n));
        AppLog.Write($"stream: {MediaPath.ForLog(url)}: {MediaInfo.Bytes(Length)}, {Container ?? "unknown container"}" +
                     $"{(FileName != null ? $", served as \"{FileName}\"" : "")}, reading ahead up to {MediaInfo.Bytes(AheadBytes)}");
    }

    // ------------------------------------------------------------------ sharing

    /// <summary>
    /// The cache of <paramref name="url"/>, opened (one request) if no one has it open; the caller holds a reference
    /// until <see cref="Release"/>. Throws if the server can't stream the file.
    /// </summary>
    public static HttpCache Acquire(string url)
    {
        lock (OpenLock)
            if (OpenCaches.TryGetValue(url, out var open)) { open._refs++; return open; }
        var created = new HttpCache(url);
        lock (OpenLock)
        {
            if (OpenCaches.TryGetValue(url, out var open)) { open._refs++; created.Shutdown(); return open; }
            created._refs = 1;
            OpenCaches[url] = created;
        }
        new Thread(created.ReadAhead) { IsBackground = true, Name = "stream read-ahead" }.Start();
        return created;
    }

    /// <summary>The open cache of <paramref name="url"/>, or null.</summary>
    public static HttpCache? Find(string url)
    {
        lock (OpenLock) return OpenCaches.GetValueOrDefault(url);
    }

    public void Release()
    {
        lock (OpenLock)
        {
            if (--_refs > 0) return;
            OpenCaches.Remove(Url);
        }
        Shutdown();
    }

    /// <summary>A reader that holds this reference (from <see cref="Acquire"/>) and releases it when disposed.</summary>
    public ByteSource Reader() => new CacheReader(this);

    private void Shutdown()
    {
        _stop.Cancel();
        lock (_lock)
        {
            _disposed = true;
            _blocks.Clear();
            _free.Clear();
            Monitor.PulseAll(_lock);
        }
    }

    private sealed class CacheReader(HttpCache cache) : ByteSource
    {
        private int _disposed;
        private readonly CancellationTokenSource _abort = new();
        public override long Length => cache.Length;
        public override bool IsStreamed => true;
        public override int Read(Span<byte> destination, long offset) => cache.Read(destination, offset, _abort.Token);
        public override bool IsCached(long start, long end) => cache.IsCached(start, end);

        public override void Abort()
        {
            if (_abort.IsCancellationRequested) return;
            _abort.Cancel();
            cache.Wake();
        }

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Abort();
            cache.Release();
        }
    }

    /// <summary>Wakes the readers waiting for a block (one of them was aborted).</summary>
    private void Wake()
    {
        lock (_lock) Monitor.PulseAll(_lock);
    }

    // ------------------------------------------------------------------ state for the player

    /// <summary>
    /// Whether the background download runs. Off until the player knows it reads the file itself (when Windows streams
    /// a file directly, a second download would only compete with it).
    /// </summary>
    public bool ReadingAhead
    {
        get { lock (_lock) return _readingAhead; }
        set { lock (_lock) { _readingAhead = value; Monitor.PulseAll(_lock); } }
    }

    /// <summary>Where playback is (a byte offset in the file): the download fills the part after it.</summary>
    public void SetPlayhead(long offset)
    {
        lock (_lock)
        {
            offset = Math.Clamp(offset, 0, Math.Max(0, Length - 1));
            if (offset / BlockSize == _anchor / BlockSize) { _anchor = offset; return; }
            _anchor = offset;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>True if bytes [start, end) are in memory.</summary>
    public bool IsCached(long start, long end)
    {
        if (end <= start) return true;
        lock (_lock)
        {
            for (long b = start / BlockSize, last = (Math.Min(end, Length) - 1) / BlockSize; b <= last; b++)
                if (!_blocks.ContainsKey(b)) return false;
            return true;
        }
    }

    /// <summary>How many of bytes [start, end) are in memory.</summary>
    public long CachedBytes(long start, long end)
    {
        end = Math.Min(end, Length);
        long total = 0;
        lock (_lock)
            for (long b = start / BlockSize; b * BlockSize < end; b++)
                if (_blocks.ContainsKey(b))
                    total += Math.Min(end, (b + 1) * BlockSize) - Math.Max(start, b * BlockSize);
        return total;
    }

    /// <summary>Download speed over the last few seconds, in bytes per second.</summary>
    public double BytesPerSecond
    {
        get
        {
            lock (_lock)
            {
                long now = Environment.TickCount64;
                while (_arrivals.Count > 0 && now - _arrivals.Peek().Tick > 5000) _arrivals.Dequeue();
                if (_arrivals.Count == 0) return 0;
                long span = Math.Max(1000, now - _arrivals.Peek().Tick);
                return _arrivals.Sum(a => (double)a.Bytes) * 1000 / span;
            }
        }
    }

    // ------------------------------------------------------------------ reading

    private int Read(Span<byte> destination, long offset, CancellationToken abort)
    {
        long end = Math.Min(Length, offset + destination.Length);
        int total = 0;
        while (offset + total < end)
        {
            long position = offset + total;
            int within = (int)(position % BlockSize);
            int n = (int)Math.Min(end - position, BlockSize - within);
            CopyBlock(position / BlockSize, within, destination.Slice(total, n), abort);
            total += n;
        }
        return total;
    }

    /// <summary>Copies from one block, waiting for the download or fetching the block if nobody is getting it.</summary>
    private void CopyBlock(long block, int within, Span<byte> destination, CancellationToken abort)
    {
        while (true)
        {
            long from, to;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                abort.ThrowIfCancellationRequested();
                if (_blocks.TryGetValue(block, out var cached))
                {
                    cached.Touched = Environment.TickCount64;
                    cached.Data.AsSpan(within, destination.Length).CopyTo(destination);
                    return;
                }
                // The read-ahead is about to bring it, or another reader is fetching it: wait.
                if (_fetching.Contains(block) || WorkerBringsSoon(block))
                {
                    Monitor.Wait(_lock, 1000);
                    continue;
                }
                from = block;
                to = block + 1;
                while (to < block + ReaderPrefetch && to < _blockCount && !_blocks.ContainsKey(to) && !_fetching.Contains(to) && !WorkerBringsSoon(to)) to++;
                for (long b = from; b < to; b++) _fetching.Add(b);
            }
            try { Fetch(from, to, abort); }
            finally
            {
                lock (_lock)
                {
                    for (long b = from; b < to; b++) _fetching.Remove(b);
                    Monitor.PulseAll(_lock);
                }
            }
        }
    }

    private bool WorkerBringsSoon(long block) =>
        _workerBlock >= 0 && block >= _workerBlock && block < Math.Min(_workerEnd, _workerBlock + 8);

    /// <summary>Downloads blocks [from, to) for a reader, trying again a few times.</summary>
    private void Fetch(long from, long to, CancellationToken abort)
    {
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, abort);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);
                cancel.CancelAfter(ReadTimeout);
                using var response = Send(from * BlockSize, Math.Min(to * BlockSize, Length) - 1, cancel.Token);
                if (response.StatusCode != HttpStatusCode.PartialContent)
                    throw new IOException($"the server answered {(int)response.StatusCode} {response.ReasonPhrase}");
                using var body = response.Content.ReadAsStream(cancel.Token);
                for (long b = from; b < to; b++)
                {
                    var buf = Rent();
                    int n = ReadFully(body, buf, BlockLength(b), cancel);
                    lock (_lock) Add(b, buf, n);
                }
                return;
            }
            catch (Exception ex) when (!stopped.IsCancellationRequested && attempt < 6)
            {
                AppLog.Write($"stream: reading {from * BlockSize:N0} failed ({ex.Message}), trying again");
                stopped.Token.WaitHandle.WaitOne(Math.Min(8000, 500 << attempt));
            }
        }
    }

    // ------------------------------------------------------------------ read-ahead

    /// <summary>The background download: keeps the part after the playback position filled.</summary>
    private void ReadAhead()
    {
        int failures = 0;
        while (!_stop.IsCancellationRequested)
        {
            long from, to;
            lock (_lock)
            {
                if (_disposed) return;
                (from, to) = Plan();
                _workerBlock = from;
                _workerEnd = to;
                if (from < 0)
                {
                    Monitor.Wait(_lock, 1000); // nothing to do until playback moves or blocks are dropped
                    continue;
                }
            }
            try
            {
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                cancel.CancelAfter(ReadTimeout);
                using var response = Send(from * BlockSize, Math.Min(to * BlockSize, Length) - 1, cancel.Token);
                if (response.StatusCode != HttpStatusCode.PartialContent)
                    throw new IOException($"the server answered {(int)response.StatusCode} {response.ReasonPhrase}");
                using var body = response.Content.ReadAsStream(cancel.Token);
                for (long b = from; b < to; b++)
                {
                    var buf = Rent();
                    int n = ReadFully(body, buf, BlockLength(b), cancel);
                    lock (_lock)
                    {
                        Add(b, buf, n);
                        _workerBlock = b + 1;
                        Monitor.PulseAll(_lock);
                        if (MustReplan(b + 1)) break; // playback moved, or the next block is already there
                    }
                }
                failures = 0;
            }
            catch (Exception ex) when (!_stop.IsCancellationRequested)
            {
                lock (_lock) _workerBlock = _workerEnd = -1;
                failures++;
                AppLog.Write($"stream: read-ahead failed ({ex.Message}), trying again");
                Thread.Sleep(Math.Min(10000, 250 << Math.Min(failures, 6)));
            }
            catch (Exception) { return; } // stopped
        }
    }

    /// <summary>The next blocks to read ahead: the first run of missing blocks after the playback position.</summary>
    private (long From, long To) Plan()
    {
        if (!_readingAhead) return (-1, -1);
        long anchor = _anchor / BlockSize, windowEnd = Math.Min(_blockCount, anchor + _aheadBlocks);
        for (long b = anchor; b < windowEnd; b++)
        {
            if (_blocks.ContainsKey(b) || _fetching.Contains(b)) continue;
            long to = b + 1;
            while (to < windowEnd && to < b + RequestBlocks && !_blocks.ContainsKey(to) && !_fetching.Contains(to)) to++;
            return (b, to);
        }
        return (-1, -1);
    }

    private bool MustReplan(long next)
    {
        long anchor = _anchor / BlockSize;
        return !_readingAhead || next >= _workerEnd || next < anchor || next >= anchor + _aheadBlocks || _blocks.ContainsKey(next) || _fetching.Contains(next);
    }

    // ------------------------------------------------------------------ blocks

    private int BlockLength(long block) => (int)Math.Min(BlockSize, Length - block * BlockSize);

    private byte[] Rent()
    {
        lock (_lock) if (_free.Count > 0) return _free.Pop();
        return new byte[BlockSize];
    }

    /// <summary>Stores a block (under the lock), dropping the blocks furthest from the playback position if full.</summary>
    private void Add(long block, byte[] data, int length)
    {
        if (_disposed) return;
        long now = Environment.TickCount64;
        _arrivals.Enqueue((now, length));
        if (_blocks.ContainsKey(block)) { Recycle(data); return; }
        _blocks[block] = new Block { Data = data, Length = length, Touched = now };
        while (_blocks.Count > _maxBlocks)
        {
            long anchor = _anchor / BlockSize, worst = -1, worstScore = -1;
            foreach (var (b, cached) in _blocks)
            {
                if (now - cached.Touched < 5000) continue; // just fetched or read: a reader may be about to copy it
                // Blocks before the playback position count more distant, so less of them is kept.
                long score = b >= anchor ? b - anchor : (anchor - b) * _aheadBlocks / Math.Max(1, _behindBlocks);
                if (score > worstScore) { worstScore = score; worst = b; }
            }
            if (worst < 0) break;
            Recycle(_blocks[worst].Data);
            _blocks.Remove(worst);
        }
    }

    private void Recycle(byte[] data)
    {
        if (_free.Count < 16) _free.Push(data);
    }

    // ------------------------------------------------------------------ HTTP

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = 8,
        })
        { Timeout = Timeout.InfiniteTimeSpan };
        var version = typeof(HttpCache).Assembly.GetName().Version;
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DVPlayer", version == null ? "2" : $"{version.Major}.{version.Minor}.{version.Build}"));
        return client;
    }

    private HttpResponseMessage Send(long first, long last, CancellationToken cancel)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, _address);
        request.Headers.Range = new RangeHeaderValue(first, last);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        return Client.Send(request, HttpCompletionOption.ResponseHeadersRead, cancel);
    }

    /// <summary>Reads <paramref name="count"/> bytes; each read may take up to <see cref="ReadTimeout"/>.</summary>
    private static int ReadFully(Stream body, byte[] buf, int count, CancellationTokenSource cancel)
    {
        int read = 0;
        while (read < count)
        {
            cancel.CancelAfter(ReadTimeout);
            int n = body.ReadAsync(buf.AsMemory(read, count - read), cancel.Token).AsTask().GetAwaiter().GetResult();
            if (n <= 0) throw new EndOfStreamException("the connection ended early");
            read += n;
        }
        return read;
    }

    private static string? Sniff(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 4 && head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3)
            return head[..Math.Min(64, head.Length)].IndexOf("webm"u8) >= 0 ? ".webm" : ".mkv";
        if (head.Length >= 12 && head.Slice(4, 4).SequenceEqual("ftyp"u8))
            return head.Slice(8, 4).SequenceEqual("qt  "u8) ? ".mov" : ".mp4";
        return null;
    }
}
