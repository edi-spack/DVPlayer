using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace DVPlayer.Remux;

/// <summary>
/// Hands the virtual MP4 to Windows' media pipeline. Each read runs on the thread pool and completes there.
/// The stock adapter (Stream.AsRandomAccessStream) completes reads on the thread that started them; Windows sometimes
/// starts a read on the UI thread while that thread waits for the read to finish (during a seek), which deadlocked
/// the player. Completing synchronously, inside the call that registers the completion handler, made Windows'
/// MP4 reader hang while opening.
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
        // The position advances now, as callers expect when they issue the next read before this one completes.
        long position = (long)_position;
        count = Math.Min(count, buffer.Capacity);
        long available = Math.Max(0, _source.Length - position);
        _position += (ulong)Math.Min(count, available);

        var op = new ReadOperation();
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var bytes = new byte[count];
                int n = _source.ReadAt(position, bytes);
                bytes.CopyTo(0, buffer, 0, n);
                buffer.Length = (uint)n;
                op.Finish(buffer, null);
            }
            catch (Exception ex)
            {
                AppLog.Write($"remux read failed at {position}: {ex}");
                op.Finish(null, ex);
            }
        });
        return op;
    }

    public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer) => throw new NotSupportedException();
    public IAsyncOperation<bool> FlushAsync() => throw new NotSupportedException();
    public void Dispose() { } // the MkvToMp4Stream is owned and disposed by the player

    /// <summary>A read that finishes on the thread pool; its Completed handler always runs on the thread pool.</summary>
    private sealed partial class ReadOperation : IAsyncOperationWithProgress<IBuffer, uint>
    {
        private readonly object _sync = new();
        private IBuffer? _result;
        private Exception? _error;
        private bool _done;
        private AsyncOperationWithProgressCompletedHandler<IBuffer, uint>? _completed;

        public void Finish(IBuffer? result, Exception? error)
        {
            AsyncOperationWithProgressCompletedHandler<IBuffer, uint>? handler;
            lock (_sync)
            {
                _result = result;
                _error = error;
                _done = true;
                handler = _completed;
            }
            handler?.Invoke(this, Status);
        }

        public AsyncOperationProgressHandler<IBuffer, uint>? Progress { get; set; }

        public AsyncOperationWithProgressCompletedHandler<IBuffer, uint>? Completed
        {
            get { lock (_sync) return _completed; }
            set
            {
                bool done;
                lock (_sync)
                {
                    _completed = value;
                    done = _done;
                }
                // Already finished: still call back from the thread pool, never inside this setter.
                if (done && value != null) ThreadPool.QueueUserWorkItem(_ => value(this, Status));
            }
        }

        public IBuffer GetResults()
        {
            lock (_sync) return _error != null ? throw _error : _result!;
        }

        public uint Id => 1;

        public AsyncStatus Status
        {
            get { lock (_sync) return !_done ? AsyncStatus.Started : _error != null ? AsyncStatus.Error : AsyncStatus.Completed; }
        }

        public Exception? ErrorCode { get { lock (_sync) return _error; } }
        public void Cancel() { }
        public void Close() { }
    }
}
