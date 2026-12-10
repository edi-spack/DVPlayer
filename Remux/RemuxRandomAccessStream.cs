using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace DVPlayer.Remux;

/// <summary>
/// Hands the virtual MP4 to Windows' media pipeline. Reads are done synchronously and returned as an already
/// completed operation. The stock adapter (Stream.AsRandomAccessStream) completes reads on the thread that started
/// them; Windows sometimes starts a read on the UI thread while that thread waits for the read to finish (during a
/// seek), which deadlocked the player.
/// </summary>
internal sealed partial class RemuxRandomAccessStream : IRandomAccessStream
{
    private readonly MkvToMp4Stream _source;
    private ulong _position;

    public RemuxRandomAccessStream(MkvToMp4Stream source, ulong position = 0)
    {
        _source = source;
        _position = position;
    }

    public bool CanRead => true;
    public bool CanWrite => false;
    public ulong Position => _position;

    public ulong Size
    {
        get => (ulong)_source.Length;
        set => throw new NotSupportedException();
    }

    public void Seek(ulong position) => _position = position;
    public IRandomAccessStream CloneStream() => new RemuxRandomAccessStream(_source, _position);
    public IInputStream GetInputStreamAt(ulong position) => new RemuxRandomAccessStream(_source, position);
    public IOutputStream GetOutputStreamAt(ulong position) => throw new NotSupportedException();

    public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(IBuffer buffer, uint count, InputStreamOptions options)
    {
        try
        {
            count = Math.Min(count, buffer.Capacity);
            var bytes = new byte[count];
            int n = _source.ReadAt((long)_position, bytes);
            _position += (ulong)n;
            bytes.CopyTo(0, buffer, 0, n);
            buffer.Length = (uint)n;
            return new CompletedRead(buffer, null);
        }
        catch (Exception ex)
        {
            AppLog.Write($"remux read failed at {_position}: {ex}");
            return new CompletedRead(null, ex);
        }
    }

    public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer) => throw new NotSupportedException();
    public IAsyncOperation<bool> FlushAsync() => throw new NotSupportedException();
    public void Dispose() { } // the MkvToMp4Stream is owned and disposed by the player

    /// <summary>An operation that has already finished: Completed runs as soon as it is set, on the caller's thread.</summary>
    private sealed partial class CompletedRead : IAsyncOperationWithProgress<IBuffer, uint>
    {
        private readonly IBuffer? _result;
        private readonly Exception? _error;
        private AsyncOperationWithProgressCompletedHandler<IBuffer, uint>? _completed;

        public CompletedRead(IBuffer? result, Exception? error)
        {
            _result = result;
            _error = error;
        }

        public AsyncOperationProgressHandler<IBuffer, uint>? Progress { get; set; }

        public AsyncOperationWithProgressCompletedHandler<IBuffer, uint>? Completed
        {
            get => _completed;
            set
            {
                _completed = value;
                value?.Invoke(this, Status);
            }
        }

        public IBuffer GetResults() => _error != null ? throw _error : _result!;
        public uint Id => 1;
        public AsyncStatus Status => _error != null ? AsyncStatus.Error : AsyncStatus.Completed;
        public Exception? ErrorCode => _error;
        public void Cancel() { }
        public void Close() { }
    }
}
