using Microsoft.Win32.SafeHandles;

namespace DVPlayer.Streaming;

/// <summary>
/// The bytes of a video: a local file, or a file streamed over HTTP (see <see cref="HttpCache"/>). The MKV and MP4
/// readers, the Dolby Vision probe and the brightness scan read through it, so a streamed video gets every feature a
/// local one has.
/// </summary>
internal abstract class ByteSource : IDisposable
{
    public abstract long Length { get; }

    /// <summary>Reads up to <paramref name="destination"/>.Length bytes at <paramref name="offset"/>; fewer only at the end.</summary>
    public abstract int Read(Span<byte> destination, long offset);

    /// <summary>True if the bytes come over the network.</summary>
    public virtual bool IsStreamed => false;

    /// <summary>True if bytes [start, end) can be read without waiting for the network (always, for a local file).</summary>
    public virtual bool IsCached(long start, long end) => true;

    /// <summary>
    /// Makes a read that waits for the network fail at once, and every later read: called before the video is closed,
    /// so that nothing (Windows' media pipeline, a lock a read holds) waits on a slow or dead connection.
    /// </summary>
    public virtual void Abort() { }

    public abstract void Dispose();

    /// <summary>Opens a local path or an http(s) URL.</summary>
    public static ByteSource Open(string path) =>
        MediaPath.IsUrl(path) ? HttpCache.Acquire(path).Reader() : new FileByteSource(path);

    /// <summary>A read-only, seekable <see cref="Stream"/> over a path or URL.</summary>
    public static Stream OpenStream(string path) =>
        MediaPath.IsUrl(path) ? new ByteSourceStream(Open(path))
                              : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
}

internal sealed class FileByteSource : ByteSource
{
    private readonly SafeFileHandle _file;

    public FileByteSource(string path)
    {
        _file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
        Length = RandomAccess.GetLength(_file);
    }

    public override long Length { get; }

    public override int Read(Span<byte> destination, long offset)
    {
        int read = 0;
        while (read < destination.Length)
        {
            int n = RandomAccess.Read(_file, destination[read..], offset + read);
            if (n <= 0) break;
            read += n;
        }
        return read;
    }

    public override void Dispose() => _file.Dispose();
}

/// <summary>A <see cref="ByteSource"/> as a read-only, seekable stream (it owns the source).</summary>
internal sealed class ByteSourceStream : Stream
{
    private readonly ByteSource _source;
    private long _position;

    public ByteSourceStream(ByteSource source) => _source = source;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _source.Length;
    public override long Position { get => _position; set => _position = value; }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int n = _source.Read(buffer[..(int)Math.Max(0, Math.Min(buffer.Length, Length - _position))], _position);
        _position += n;
        return n;
    }

    public override long Seek(long offset, SeekOrigin origin) => _position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        _ => Length + offset,
    };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _source.Dispose();
        base.Dispose(disposing);
    }
}
