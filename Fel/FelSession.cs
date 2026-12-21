using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using DVPlayer.Remux;
using Microsoft.UI.Xaml.Controls;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.MediaFoundation;

namespace DVPlayer.Fel;

/// <summary>A decoded picture waiting to be shown: both layers and the RPU's metadata.</summary>
internal sealed class FelFrame
{
    public required LayerTexture Bl;
    public LayerTexture? El;
    public required ComposerMetadata Composer;
    public DisplayMetadata? Display;
    public Hdr10PlusMetadata? Hdr10Plus;
    public long Time; // 100 ns, playback time
}

/// <summary>
/// Plays the video of a Dolby Vision profile 7 file the way the Dolby Vision specification composes it, while
/// Windows plays the audio (the remuxed MP4 has no video track) and its clock says which picture is due:
///   a reader thread takes the video frames from the file, splits each into base layer, enhancement layer and RPU,
///   and feeds the layers to two hardware HEVC decoders on one Direct3D 11 device; the pictures that come out are
///   paired by time and queued;
///   a render thread takes the picture due at MediaPlayer's position, composes it on the GPU (GpuComposer), and
///   draws it into a swap chain shown by a SwapChainPanel, as HDR10 (or SDR when Windows HDR is off).
/// Dolby Vision profile 10 (AV1; Windows' Dolby Vision plugin does not take it) goes the same way with one AV1
/// decoder: its RPU, in a metadata OBU of each frame, maps the base layer as profile 8's does.
/// An HDR10+ video (one layer, no RPU) goes the same way with one decoder: its picture is the base layer as it is,
/// tone mapped with the HDR10+ metadata of each scene (SMPTE ST 2094-40) instead of the static HDR10 metadata.
/// </summary>
internal sealed class FelSession : IDisposable
{
    private const int MaxQueued = 6;

    private readonly IRemuxSource _source;
    private readonly MkvTrack _track;
    private readonly int _lengthSize;
    private readonly List<byte[]> _parameterSets;
    private readonly long _shift;
    private readonly double _ticksPerUnit;
    private readonly long _frameTicks;
    private readonly int _chromaLocation;
    private readonly Func<TimeSpan> _clock;

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _ctx;
    private readonly object _ctxLock = new();
    private readonly IMFDXGIDeviceManager _manager;
    private readonly HevcDecoder _blDecoder;
    private readonly HevcDecoder? _elDecoder; // Dolby Vision profile 7 only
    private readonly bool _dolbyVision;
    private readonly bool _av1;                // Dolby Vision profile 10: AV1, one layer, the RPU in a metadata OBU
    private readonly byte[] _av1ConfigObus;    // the sequence header from av1C, for key frames that lack one
    private readonly DisplayMetadata _staticDisplay; // the track's HDR10 metadata, for pictures without an RPU
    private readonly GpuComposer _composer;

    // Reader thread state.
    private readonly Dictionary<long, LayerTexture> _pendingBl = new(), _pendingEl = new();
    private readonly Dictionary<long, (ComposerMetadata Composer, DisplayMetadata? Display, Hdr10PlusMetadata? Hdr10Plus, bool HasEl)> _meta = new();
    private Hdr10PlusMetadata? _lastHdr10Plus;
    private ComposerMetadata? _lastComposer;
    private static readonly ComposerMetadata BaseLayerOnly = ComposerMetadata.Identity();
    private DisplayMetadata? _lastDisplay;
    private long _dropBefore = long.MinValue;
    private readonly List<LayerTexture> _pool = new();

    // Shared between the threads (lock _queue).
    private readonly List<FelFrame> _queue = new();
    private long? _seekTo;
    private bool _showNext = true;
    private volatile bool _stop;
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _reader, _renderer;

    // Render thread state.
    private ID3D11Texture2D? _rgb;
    private ID3D11UnorderedAccessView? _rgbUav;
    private ID3D11ShaderResourceView? _rgbSrv;
    private DisplayMetadata? _shownDisplay;
    private Hdr10PlusMetadata? _shownHdr10Plus;
    private bool _haveFrame;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11Buffer _presentParams;
    private const int PresentFloats = 32; // Present.hlsl's Params
    private IDXGIFactory2 _factory;
    private IDXGISwapChain1? _swapChain;
    private ID3D11RenderTargetView? _rtv;
    private IntPtr _waitable;
    private int _scWidth, _scHeight;
    private (int W, int H, float ScaleX, float ScaleY)? _pendingSize;
    private IntPtr _hwnd;
    private bool _hdr = true;
    private float _displayNits = 1000;
    private ColorSpaceType _colorSpace = ColorSpaceType.RgbFullG2084NoneP2020;

    // Statistics.
    private long _shown, _dropped, _composeRefused, _hdr10PlusFrames;
    private string _toneMapping = "none";
    private string? _lastRefusal;

    /// <summary>Something went wrong that stops the picture (shown in the status line).</summary>
    public event Action<string>? Failed;

    public int Width { get; }
    public int Height { get; }
    /// <summary>The picture's display aspect ratio (width / height).</summary>
    public double Aspect { get; }
    public string Decoder => $"{_blDecoder.Name} ({(_blDecoder.OutputFormat == HevcDecoder.FormatP010 ? "P010" : "NV12")})";
    public bool Hdr => _hdr;
    /// <summary>False for an HDR10+ video (one layer, no RPU).</summary>
    public bool DolbyVision => _dolbyVision;
    /// <summary>The Dolby Vision profile shown: 7 (two HEVC layers) or 10 (AV1), or 0 for HDR10+.</summary>
    public int Profile => !_dolbyVision ? 0 : _av1 ? 10 : 7;
    /// <summary>The tone mapping of the picture shown last (for the info dialog).</summary>
    public string ToneMapping => _toneMapping;
    /// <summary>The HDR10+ metadata of the picture shown last, or null.</summary>
    public Hdr10PlusMetadata? CurrentHdr10Plus => _shownHdr10Plus;
    public float DisplayNits => _displayNits;

    public string Statistics
    {
        get
        {
            string s = $"{_shown:N0} pictures shown, {_dropped:N0} dropped (late)";
            if (_composeRefused > 0) s += $"; {_composeRefused:N0} shown as base layer only ({_lastRefusal})";
            if (!_dolbyVision) s += $"; {_hdr10PlusFrames:N0} with HDR10+ metadata";
            return s;
        }
    }

    public FelSession(string path, MkvToMp4Stream remux, Func<TimeSpan> clock)
    {
        _clock = clock;
        _track = remux.VideoTrack;
        _dolbyVision = !remux.RendersHdr10Plus;
        _av1 = _track.CodecId == "V_AV1";
        _staticDisplay = StaticDisplay(_track);
        _shift = remux.Shift;
        if (_av1)
        {
            _parameterSets = new();
            _av1ConfigObus = _track.CodecPrivate is { Length: > 4 } cp ? cp[4..] : Array.Empty<byte>();
            _chromaLocation = Obu.ChromaLocation(_track.CodecPrivate);
        }
        else
        {
            _parameterSets = Nal.ParameterSets(_track.CodecPrivate);
            _av1ConfigObus = Array.Empty<byte>();
            _chromaLocation = _parameterSets.Where(ps => ps.Length > 2 && Nal.Type(ps[0]) == 33).Select(Nal.ChromaLocation).FirstOrDefault();
        }
        _lengthSize = !_av1 && _track.CodecPrivate is { Length: > 21 } c ? (c[21] & 3) + 1 : 4;
        Width = _track.PixelWidth;
        Height = _track.PixelHeight;
        Aspect = _track.DisplayWidth > 0 && _track.DisplayHeight > 0 ? _track.DisplayWidth / (double)_track.DisplayHeight
               : Height > 0 ? Width / (double)Height : 16 / 9.0;

        // A reader of its own: the remuxer reads the same file on Windows' threads.
        if (MkvToMp4Stream.IsMp4(path))
        {
            var mp4 = Mp4File.Open(path);
            mp4.EmbedEnhancementLayer = true;
            _source = mp4;
        }
        else _source = MkvFile.Open(path);
        _ticksPerUnit = _source.TimestampScale / 100.0;
        _frameTicks = _track.DefaultDurationNs > 0 ? (long)(_track.DefaultDurationNs / 100) : 417083;

        try
        {
            D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.VideoSupport | DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 }, out ID3D11Device? device).CheckError();
            _device = device!;
            using (var mt = _device.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
            _ctx = _device.ImmediateContext;
            _manager = MediaFactory.MFCreateDXGIDeviceManager();
            _manager.ResetDevice(_device);
            _blDecoder = new HevcDecoder(_manager, Width, Height, "base layer", _av1 ? HevcDecoder.FormatAv1 : HevcDecoder.FormatHevc);
            if (_dolbyVision && !_av1) _elDecoder = new HevcDecoder(_manager, Math.Max(2, Width / 2), Math.Max(2, Height / 2), "enhancement layer");
            _composer = new GpuComposer(_device);

            string source = GpuComposer.Shader("Present.hlsl");
            _vs = _device.CreateVertexShader(Compiler.Compile(source, "Vs", "Present.hlsl", "vs_5_0", ShaderFlags.OptimizationLevel3).Span);
            _ps = _device.CreatePixelShader(Compiler.Compile(source, "Ps", "Present.hlsl", "ps_5_0", ShaderFlags.OptimizationLevel3).Span);
            _sampler = _device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp));
            _presentParams = _device.CreateBuffer(new BufferDescription(PresentFloats * 4, BindFlags.ConstantBuffer, ResourceUsage.Default));
            _factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
        }
        catch
        {
            _source.Dispose();
            throw;
        }
        AppLog.Write($"fel: {(!_dolbyVision ? "HDR10+" : _av1 ? "Dolby Vision profile 10 (AV1)" : "Dolby Vision profile 7")},{Width}x{Height}, chroma location {_chromaLocation}, decoder {_blDecoder.Name}, frame {_frameTicks / 1e4:F3} ms, shift {_shift}");
    }

    // ---------------------------------------------------------------- UI thread

    [ComImport, Guid("63aad0b8-7c24-40ff-85a8-640d944cc325"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISwapChainPanelNative
    {
        [PreserveSig] int SetSwapChain(IntPtr swapChain);
    }

    /// <summary>Creates the swap chain and gives it to the panel (UI thread), then starts the threads.</summary>
    public void Start(SwapChainPanel panel, IntPtr hwnd)
    {
        _hwnd = hwnd;
        int w = Math.Max(16, (int)(panel.ActualWidth * panel.CompositionScaleX));
        int h = Math.Max(16, (int)(panel.ActualHeight * panel.CompositionScaleY));
        var desc = new SwapChainDescription1
        {
            Width = (uint)w, Height = (uint)h, Format = Format.R10G10B10A2_UNorm,
            SampleDescription = new SampleDescription(1, 0), BufferUsage = Usage.RenderTargetOutput, BufferCount = 2,
            Scaling = Scaling.Stretch, SwapEffect = SwapEffect.FlipSequential, AlphaMode = AlphaMode.Ignore,
            Flags = SwapChainFlags.FrameLatencyWaitableObject,
        };
        _swapChain = _factory.CreateSwapChainForComposition(_device, desc);
        using (var sc2 = _swapChain.QueryInterface<IDXGISwapChain2>())
        {
            sc2.MaximumFrameLatency = 1;
            _waitable = sc2.FrameLatencyWaitableObject;
            sc2.MatrixTransform = new Matrix3x2(1 / panel.CompositionScaleX, 0, 0, 1 / panel.CompositionScaleY, 0, 0);
        }
        _scWidth = w;
        _scHeight = h;
        using (var sc3 = _swapChain.QueryInterface<IDXGISwapChain3>()) sc3.SetColorSpace1(_colorSpace);

        var native = (ISwapChainPanelNative)((WinRT.IWinRTObject)panel).NativeObject.AsInterface<ISwapChainPanelNative>();
        Marshal.ThrowExceptionForHR(native.SetSwapChain(_swapChain.NativePointer));

        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "FEL reader" };
        _renderer = new Thread(RenderLoop) { IsBackground = true, Name = "FEL renderer", Priority = ThreadPriority.AboveNormal };
        _reader.Start();
        _renderer.Start();
    }

    /// <summary>The panel's size or scale changed (UI thread).</summary>
    public void Resize(double width, double height, float scaleX, float scaleY)
    {
        lock (_queue) _pendingSize = (Math.Max(16, (int)(width * scaleX)), Math.Max(16, (int)(height * scaleY)), scaleX, scaleY);
    }

    /// <summary>Playback jumped to <paramref name="position"/>: decode from the key frame before it.</summary>
    public void Seek(TimeSpan position)
    {
        lock (_queue)
        {
            _seekTo = position.Ticks;
            _showNext = true;
        }
        _wake.Set();
    }

    // ---------------------------------------------------------------- reader thread

    private long ToTicks(long units) => (long)Math.Round((units + _shift) * _ticksPerUnit);
    private long ToUnits(long ticks) => (long)Math.Floor(ticks / _ticksPerUnit) - _shift;

    private void ReadLoop()
    {
        try
        {
            int cluster = 0;
            while (!_stop)
            {
                long? seek;
                lock (_queue) { seek = _seekTo; _seekTo = null; }
                if (seek is { } target) cluster = Restart(target);
                if (cluster >= _source.Clusters.Count)
                {
                    if (cluster == _source.Clusters.Count)
                    {
                        _blDecoder.EndOfStream(OnBl);
                        _elDecoder?.EndOfStream(OnEl);
                        FlushUnpaired(long.MaxValue);
                        cluster++;
                    }
                    _wake.WaitOne(100);
                    continue;
                }
                foreach (var f in _source.ReadFrames(cluster))
                {
                    if (f.Track != _track.Number) continue;
                    if (!WaitForRoom()) break;
                    Feed(f);
                }
                lock (_queue) if (_seekTo != null) continue;
                cluster++;
            }
        }
        catch (Exception) when (_stop) { } // stopping (a streamed file's read was aborted)
        catch (Exception ex)
        {
            AppLog.Write($"fel reader failed: {ex}");
            Failed?.Invoke($"decoding stopped: {ex.Message}");
        }
    }

    /// <summary>Waits until the queue has room. False if a seek (or the end) came instead.</summary>
    private bool WaitForRoom()
    {
        while (!_stop)
        {
            lock (_queue)
            {
                if (_seekTo != null) return false;
                if (_queue.Count < MaxQueued) return true;
            }
            _wake.WaitOne(20);
        }
        return false;
    }

    /// <summary>After a seek: empties the decoders and the queue, returns the cluster to start reading from.</summary>
    private int Restart(long target)
    {
        _blDecoder.Flush();
        _elDecoder?.Flush();
        foreach (var t in _pendingBl.Values) Release(t);
        foreach (var t in _pendingEl.Values) Release(t);
        _pendingBl.Clear();
        _pendingEl.Clear();
        _meta.Clear();
        _lastHdr10Plus = null;
        lock (_queue)
        {
            foreach (var f in _queue) { Release(f.Bl); if (f.El != null) Release(f.El); }
            _queue.Clear();
        }
        _dropBefore = target - _frameTicks / 2;

        // The last cluster at or before the target that starts with a key frame of the video.
        var clusters = _source.Clusters;
        long units = ToUnits(target);
        int c = clusters.FindLastIndex(x => x.Timestamp <= units);
        if (c < 0) c = 0;
        var cueClusters = _source.Cues.Select(q => q.ClusterOffset).ToHashSet();
        for (; c > 0; c--)
        {
            if (cueClusters.Count > 0 && !cueClusters.Contains(clusters[c].Offset)) continue;
            var first = _source.ReadFrames(c).FirstOrDefault(f => f.Track == _track.Number);
            if (first.Buffer != null && first.Key) break;
        }
        AppLog.Write($"fel: seek to {TimeSpan.FromTicks(target)}, reading from cluster {c}");
        return c;
    }

    private readonly MemoryStream _blBytes = new(), _elBytes = new();
    private static readonly byte[] StartCode = { 0, 0, 0, 1 };

    /// <summary>One access unit: base layer and enhancement layer to their decoders, the RPU parsed.</summary>
    private void Feed(MkvFrame f)
    {
        if (_av1) { FeedAv1(f); return; }
        _blBytes.SetLength(0);
        _elBytes.SetLength(0);
        long time = ToTicks(f.Timestamp);
        ComposerMetadata? composer = null;
        DisplayMetadata? display = null;
        Hdr10PlusMetadata? hdr10Plus = null;
        bool rpu = false, rpuSeen = false;
        if (f.Key)
            foreach (var ps in _parameterSets) { _blBytes.Write(StartCode); _blBytes.Write(ps); }
        foreach (var (off, len) in Nal.Units(f.Buffer, f.Offset, f.Length, _lengthSize))
        {
            int type = Nal.Type(f.Buffer[off]);
            if (type == Nal.Rpu)
            {
                rpuSeen = true;
                rpu = DoviRpu.Parse(f.Buffer.AsSpan(off, len), out composer, out display, out _, out string error);
                if (!rpu) Refused($"RPU: {error}");
            }
            else if (type == Nal.EnhancementLayer && _dolbyVision)
            {
                if (len <= 2) continue;
                _elBytes.Write(StartCode);
                _elBytes.Write(f.Buffer, off + 2, len - 2);
            }
            else
            {
                if (type == Nal.PrefixSei && !_dolbyVision) hdr10Plus ??= Hdr10PlusMetadata.FromSei(f.Buffer, off, len);
                _blBytes.Write(StartCode);
                _blBytes.Write(f.Buffer, off, len);
            }
        }
        Submit(time, rpu, rpuSeen, composer, display, hdr10Plus);
    }

    /// <summary>
    /// One AV1 temporal unit (Dolby Vision profile 10): a temporal delimiter in front, as the decoder expects (Matroska
    /// and MP4 leave it out), the sequence header from the configuration record on a key frame that has none, and the
    /// RPU read from its metadata OBU. The frame goes to the decoder unchanged (the decoder ignores the metadata).
    /// </summary>
    private void FeedAv1(MkvFrame f)
    {
        _blBytes.SetLength(0);
        _elBytes.SetLength(0);
        long time = ToTicks(f.Timestamp);
        ComposerMetadata? composer = null;
        DisplayMetadata? display = null;
        bool rpu = false, rpuSeen = false;
        _blBytes.Write(Obu.TemporalDelimiterObu);
        if (f.Key && _av1ConfigObus.Length > 0 && !Obu.StartsWithSequenceHeader(f.Buffer, f.Offset, f.Length))
            _blBytes.Write(_av1ConfigObus);
        _blBytes.Write(f.Buffer, f.Offset, f.Length);
        foreach (var (off, len) in Obu.DolbyVisionRpus(f.Buffer, f.Offset, f.Length))
        {
            if (rpuSeen) break; // one per picture
            rpuSeen = true;
            rpu = DoviRpu.ParseAv1(f.Buffer.AsSpan(off, len), out composer, out display, out string error);
            if (!rpu) Refused($"RPU: {error}");
        }
        Submit(time, rpu, rpuSeen, composer, display, null);
    }

    /// <summary>The access unit's layers to the decoders, with its metadata kept for when its pictures come out.</summary>
    private void Submit(long time, bool rpu, bool rpuSeen, ComposerMetadata? composer, DisplayMetadata? display, Hdr10PlusMetadata? hdr10Plus)
    {
        // A picture without HDR10+ metadata keeps that of the scene before it.
        if (hdr10Plus != null) _lastHdr10Plus = hdr10Plus;
        if (rpu)
        {
            // use_prev_vdr_rpu_flag: the previous picture's composing metadata.
            composer ??= _lastComposer;
            _lastComposer = composer;
            if (display != null) _lastDisplay = display;
        }
        bool hasEl = _elBytes.Length > 0;
        // An RPU that can't be used: this picture is the base layer alone (not composed with another picture's mapping).
        var used = rpu ? composer : rpuSeen ? null : _lastComposer;
        _meta[time] = (used ?? BaseLayerOnly, display ?? _lastDisplay, hdr10Plus ?? _lastHdr10Plus, hasEl);
        _blDecoder.Decode(_blBytes.GetBuffer(), (int)_blBytes.Length, time, OnBl);
        if (hasEl) _elDecoder!.Decode(_elBytes.GetBuffer(), (int)_elBytes.Length, time, OnEl);
    }

    private void OnBl(DecodedPicture p) => Arrived(p, _pendingBl);
    private void OnEl(DecodedPicture p) => Arrived(p, _pendingEl);

    private void Arrived(DecodedPicture p, Dictionary<long, LayerTexture> pending)
    {
        int w = p.Width & ~1, h = p.Height & ~1;
        var copy = Rent(w, h);
        copy.Width = w;
        copy.Height = h;
        copy.Time = p.Time;
        lock (_ctxLock)
            _ctx.CopySubresourceRegion(copy.Texture, 0, 0, 0, 0, p.Texture, (uint)p.Subresource, new Box(0, 0, 0, w, h, 1));
        if (pending.Remove(p.Time, out var old)) Release(old);
        pending[p.Time] = copy;
        TryPair(p.Time);
    }

    private void TryPair(long time)
    {
        if (!_pendingBl.TryGetValue(time, out var bl) || !_meta.TryGetValue(time, out var meta)) return;
        _pendingEl.TryGetValue(time, out var el);
        if (meta.HasEl && el == null) return;
        _pendingBl.Remove(time);
        if (el != null) _pendingEl.Remove(time);
        _meta.Remove(time);
        Queue(new FelFrame { Bl = bl, El = el, Composer = meta.Composer, Display = meta.Display, Hdr10Plus = meta.Hdr10Plus, Time = time });
        // Pictures before this one that never got their enhancement layer: shown without it.
        FlushUnpaired(time);
    }

    private void FlushUnpaired(long before)
    {
        foreach (var t in _pendingBl.Keys.Where(t => t < before).ToList())
        {
            var bl = _pendingBl[t];
            _pendingBl.Remove(t);
            _pendingEl.Remove(t, out var el);
            _meta.Remove(t, out var meta);
            Queue(new FelFrame { Bl = bl, El = el, Composer = meta.Composer ?? _lastComposer ?? BaseLayerOnly, Display = meta.Display, Hdr10Plus = meta.Hdr10Plus, Time = t });
        }
        foreach (var t in _pendingEl.Keys.Where(t => t < before && !_pendingBl.ContainsKey(t)).ToList())
        {
            Release(_pendingEl[t]);
            _pendingEl.Remove(t);
        }
    }

    private void Queue(FelFrame frame)
    {
        if (frame.Time < _dropBefore)
        {
            Release(frame.Bl);
            if (frame.El != null) Release(frame.El);
            return;
        }
        lock (_queue)
        {
            int i = _queue.Count;
            while (i > 0 && _queue[i - 1].Time > frame.Time) i--;
            _queue.Insert(i, frame);
        }
    }

    private LayerTexture Rent(int w, int h)
    {
        lock (_pool)
        {
            int i = _pool.FindIndex(t => t.TextureWidth == w && t.TextureHeight == h);
            if (i >= 0)
            {
                var t = _pool[i];
                _pool.RemoveAt(i);
                return t;
            }
        }
        return new LayerTexture(_device, w, h);
    }

    private void Release(LayerTexture t)
    {
        lock (_pool)
        {
            if (_pool.Count < 24) { _pool.Add(t); return; }
        }
        t.Dispose();
    }

    private void Refused(string reason)
    {
        if (_lastRefusal != reason) AppLog.Write($"fel: {reason}");
        _lastRefusal = reason;
    }

    // ---------------------------------------------------------------- render thread

    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObjectEx(IntPtr handle, uint milliseconds, bool alertable);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    private void RenderLoop()
    {
        try
        {
            var watch = Stopwatch.StartNew();
            long nextDisplayCheck = 0;
            int checks = 0;
            while (!_stop)
            {
                if (_waitable != IntPtr.Zero) WaitForSingleObjectEx(_waitable, 100, true);
                if (_stop) break;
                if (watch.ElapsedMilliseconds >= nextDisplayCheck)
                {
                    if (++checks % 10 == 0) AppLog.Write($"fel: {Statistics}; queue {_queue.Count}; clock {_clock()}");
                    CheckDisplay();
                    nextDisplayCheck = watch.ElapsedMilliseconds + 1000;
                }
                ApplyResize();

                long now = _clock().Ticks;
                FelFrame? next = null;
                lock (_queue)
                {
                    long due = now + _frameTicks / 2;
                    while (_queue.Count >= 2 && _queue[1].Time <= due)
                    {
                        var late = _queue[0];
                        _queue.RemoveAt(0);
                        Release(late.Bl);
                        if (late.El != null) Release(late.El);
                        if (_haveFrame) _dropped++;
                    }
                    if (_queue.Count > 0 && (_queue[0].Time <= due || _showNext))
                    {
                        next = _queue[0];
                        _queue.RemoveAt(0);
                        _showNext = false;
                    }
                }
                if (next != null)
                {
                    _wake.Set(); // room in the queue
                    Show(next);
                }
                Draw();
            }
        }
        catch (Exception) when (_stop) { }
        catch (Exception ex)
        {
            AppLog.Write($"fel renderer failed: {ex}");
            Failed?.Invoke($"rendering stopped: {ex.Message}");
        }
    }

    /// <summary>Composes a picture into the RGB texture the presenter draws from.</summary>
    private void Show(FelFrame f)
    {
        lock (_ctxLock)
        {
            if (_rgb == null || _rgb.Description.Width != f.Bl.Width || _rgb.Description.Height != f.Bl.Height)
            {
                _rgbSrv?.Dispose(); _rgbUav?.Dispose(); _rgb?.Dispose();
                _rgb = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)f.Bl.Width, Height = (uint)f.Bl.Height, MipLevels = 1, ArraySize = 1,
                    Format = Format.R16G16B16A16_UNorm, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess,
                });
                _rgbUav = _device.CreateUnorderedAccessView(_rgb);
                _rgbSrv = _device.CreateShaderResourceView(_rgb);
            }
            if (f.Composer == BaseLayerOnly && _dolbyVision) _composeRefused++;
            if (!_composer.Compose(_ctx, f.Bl, f.El, f.Composer, out var reason))
            {
                _composeRefused++;
                Refused($"composer: {reason}");
                _composer.Compose(_ctx, f.Bl, null, ComposerMetadata.Identity(f.Composer.BlBits is 8 or 10 ? f.Composer.BlBits : 10), out _);
            }
            if (DumpFolder != null && _dumped < 3) Dump(f.Time);
            _shownDisplay = f.Display ?? _shownDisplay;
            if (f.Hdr10Plus != null) _hdr10PlusFrames++;
            _shownHdr10Plus = f.Hdr10Plus ?? _shownHdr10Plus;
            _composer.ToRgb(_ctx, _shownDisplay ?? _staticDisplay, _rgbUav!, _chromaLocation);
        }
        Release(f.Bl);
        if (f.El != null) Release(f.El);
        _haveFrame = true;
        _shown++;
    }

    // DVPLAYER_FEL_DUMP=<folder>: the composed planes of the first pictures shown, for checking the composer.
    private static readonly string? DumpFolder = Environment.GetEnvironmentVariable("DVPLAYER_FEL_DUMP");
    private int _dumped;

    private void Dump(long time)
    {
        try
        {
            using var output = File.Create(Path.Combine(DumpFolder!, $"fel_{time}.planes"));
            foreach (var plane in new[] { _composer.OutY, _composer.OutC })
            {
                var d = plane.Description;
                d.Usage = ResourceUsage.Staging; d.BindFlags = BindFlags.None; d.CPUAccessFlags = CpuAccessFlags.Read;
                using var staging = _device.CreateTexture2D(d);
                _ctx.CopyResource(staging, plane);
                var map = _ctx.Map(staging, 0, MapMode.Read);
                int rowBytes = (int)d.Width * (d.Format == Format.R16_UInt ? 2 : 4);
                var row = new byte[rowBytes];
                for (int y = 0; y < d.Height; y++)
                {
                    Marshal.Copy(map.DataPointer + y * (nint)map.RowPitch, row, 0, rowBytes);
                    output.Write(row);
                }
                _ctx.Unmap(staging, 0);
            }
            _dumped++;
        }
        catch (Exception ex) { AppLog.Write($"fel: dump failed: {ex.Message}"); }
    }

    /// <summary>BT.2020 limited range, for pictures whose RPU has no display management metadata.</summary>
    private static readonly DisplayMetadata DefaultDisplay = new()
    {
        YccToRgb = new[] { 1.16895, 0, 1.68358, 1.16895, -0.18788, -0.65233, 1.16895, 2.14799, 0 },
        YccOffsets = new[] { 0.0625, 0.5, 0.5 },
        SourceMinPq = 62, SourceMaxPq = 3079,
    };

    /// <summary>The track's own HDR10 metadata (mastering display, MaxCLL) on BT.2020 limited range.</summary>
    private static DisplayMetadata StaticDisplay(MkvTrack t)
    {
        var d = new DisplayMetadata
        {
            YccToRgb = DefaultDisplay.YccToRgb, YccOffsets = DefaultDisplay.YccOffsets,
            SourceMinPq = DefaultDisplay.SourceMinPq, SourceMaxPq = DefaultDisplay.SourceMaxPq,
            MaxCll = t.MaxCll is > 0 ? t.MaxCll : null,
        };
        if (t.Mastering is { } m && m[8] > 0)
        {
            d.MasteringMaxNits = (int)Math.Round(m[8]);
            d.SourceMaxPq = (int)Math.Round(NitsToPq(m[8]) * 4095);
            d.SourceMinPq = (int)Math.Round(NitsToPq(m[9]) * 4095);
        }
        return d;
    }

    private void ApplyResize()
    {
        (int W, int H, float ScaleX, float ScaleY)? size;
        lock (_queue) { size = _pendingSize; _pendingSize = null; }
        if (size is not { } s || _swapChain == null) return;
        if (s.W != _scWidth || s.H != _scHeight)
        {
            lock (_ctxLock)
            {
                _ctx.OMSetRenderTargets((ID3D11RenderTargetView?)null);
                _rtv?.Dispose();
                _rtv = null;
                _ctx.Flush();
                _swapChain.ResizeBuffers(2, (uint)s.W, (uint)s.H, Format.R10G10B10A2_UNorm, SwapChainFlags.FrameLatencyWaitableObject).CheckError();
            }
            _scWidth = s.W;
            _scHeight = s.H;
        }
        using var sc2 = _swapChain.QueryInterface<IDXGISwapChain2>();
        sc2.MatrixTransform = new Matrix3x2(1 / s.ScaleX, 0, 0, 1 / s.ScaleY, 0, 0);
    }

    /// <summary>Whether Windows HDR is on for the display the window is on, and that display's peak brightness.</summary>
    private void CheckDisplay()
    {
        try
        {
            if (!_factory.IsCurrent)
            {
                _factory.Dispose();
                _factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
            }
            IntPtr monitor = MonitorFromWindow(_hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
            for (uint a = 0; _factory.EnumAdapters1(a, out var adapter).Success; a++)
            {
                using (adapter)
                    for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                    {
                        using (output)
                        {
                            using var output6 = output.QueryInterfaceOrNull<IDXGIOutput6>();
                            if (output6 == null) continue;
                            var d = output6.Description1;
                            if (d.Monitor != monitor) continue;
                            bool hdr = d.ColorSpace == ColorSpaceType.RgbFullG2084NoneP2020;
                            float nits = d.MaxLuminance > 50 ? d.MaxLuminance : 1000;
                            if (hdr != _hdr || Math.Abs(nits - _displayNits) > 1)
                                AppLog.Write($"fel: display {(hdr ? "HDR" : "SDR")}, peak {nits} nits");
                            _hdr = hdr;
                            _displayNits = nits;
                            return;
                        }
                    }
            }
        }
        catch (Exception ex) { AppLog.Write($"fel: display check failed: {ex.Message}"); }
    }

    private static float NitsToPq(double nits)
    {
        double y = Math.Pow(Math.Clamp(nits, 0, 10000) / 10000, 0.1593017578125);
        return (float)Math.Pow((0.8359375 + 18.8515625 * y) / (1 + 18.6875 * y), 78.84375);
    }

    private readonly float[] _presentData = new float[PresentFloats];

    /// <summary>
    /// The tone mapping of the picture shown: its peak and the display's, and for HDR10+ the scene's curve.
    /// HDR10+ (SMPTE ST 2094-40): the scene's peak (MaxSCL) replaces the static one. Where the metadata has a
    /// tone mapping curve (knee point and Bézier anchors, made for a display of TargetedSystemDisplayMaximumLuminance)
    /// and this display is no more than half again as bright as that one, the curve maps the scene onto the targeted
    /// display, and BT.2390 then brings what is left above this display's peak down (the standard leaves fitting the
    /// curve to another display to the player). Otherwise BT.2390 maps the scene's peak to the display's.
    /// </summary>
    private void SetToneMapping(DisplayMetadata dm, Hdr10PlusMetadata? h)
    {
        float displayPq = _hdr ? NitsToPq(_displayNits) : NitsToPq(203);
        float displayNits = _hdr ? _displayNits : 203;
        // Source peak: the shot's (level 1), else the content's (level 6), else the mastering display's.
        float srcMax = dm.L1Max is int l1 && l1 > 0 ? l1 / 4095f
                     : dm.MaxCll is int cll && cll > 0 ? NitsToPq(cll)
                     : dm.MasteringMaxNits is int mm && mm > 0 ? NitsToPq(mm)
                     : dm.SourceMaxPq > 0 ? dm.SourceMaxPq / 4095f : NitsToPq(1000);
        Array.Clear(_presentData, 8, PresentFloats - 8);
        string mapping = srcMax > displayPq ? "BT.2390" : "none";
        double scene = h?.ScenePeakNits ?? 0;
        if (scene > 0)
        {
            srcMax = NitsToPq(scene);
            mapping = srcMax > displayPq ? "BT.2390 from the HDR10+ scene peak" : "none (the scene fits the display)";
            if (srcMax > displayPq && h!.HasCurve && h.TargetedDisplayNits < scene && displayNits <= 1.5 * h.TargetedDisplayNits)
            {
                _presentData[8] = 1;
                _presentData[9] = (float)scene;
                _presentData[10] = h.TargetedDisplayNits;
                _presentData[11] = (float)h.KneeX;
                _presentData[12] = (float)h.KneeY;
                _presentData[13] = h.Anchors.Length + 1; // order of the Bézier curve
                // P1 .. P(N-1); P0 = 0 and PN = 1 are implied.
                for (int i = 0; i < h.Anchors.Length && i < 15; i++) _presentData[17 + i] = (float)h.Anchors[i];
                srcMax = NitsToPq(h.TargetedDisplayNits);
                mapping = $"HDR10+ curve to {h.TargetedDisplayNits} nits" + (srcMax > displayPq ? ", then BT.2390" : "");
            }
        }
        float srcMin = dm.SourceMinPq / 4095f;
        _presentData[0] = _rgb!.Description.Width;
        _presentData[1] = _rgb.Description.Height;
        _presentData[4] = Math.Min(srcMin, srcMax * 0.5f);
        _presentData[5] = srcMax;
        _presentData[6] = displayPq;
        _presentData[7] = _hdr ? 0 : 1;
        if (mapping != _toneMapping) AppLog.Write($"fel: tone mapping: {mapping}" + (h != null ? $" ({h})" : ""));
        _toneMapping = mapping;
    }

    private void Draw()
    {
        if (_swapChain == null) return;
        var space = _hdr ? ColorSpaceType.RgbFullG2084NoneP2020 : ColorSpaceType.RgbFullG22NoneP709;
        lock (_ctxLock)
        {
            if (space != _colorSpace)
            {
                using var sc3 = _swapChain.QueryInterface<IDXGISwapChain3>();
                sc3.SetColorSpace1(space);
                _colorSpace = space;
            }
            if (_rtv == null)
            {
                using var back = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                _rtv = _device.CreateRenderTargetView(back);
            }
            _ctx.ClearRenderTargetView(_rtv, new Color4(0, 0, 0, 1));
            if (_haveFrame && _rgbSrv != null)
            {
                SetToneMapping(_shownDisplay ?? _staticDisplay, _shownHdr10Plus);
                _ctx.UpdateSubresource(_presentData, _presentParams);

                // Letterboxed into the swap chain at the picture's aspect ratio.
                double scale = Math.Min(_scWidth / Aspect, _scHeight);
                float vw = (float)(scale * Aspect), vh = (float)scale;
                _ctx.RSSetViewport(new Viewport((_scWidth - vw) / 2, (_scHeight - vh) / 2, vw, vh));
                _ctx.OMSetRenderTargets(_rtv);
                _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                _ctx.VSSetShader(_vs);
                _ctx.PSSetShader(_ps);
                _ctx.PSSetConstantBuffer(0, _presentParams);
                _ctx.PSSetShaderResource(0, _rgbSrv);
                _ctx.PSSetSampler(0, _sampler);
                _ctx.Draw(3, 0);
                _ctx.PSSetShaderResource(0, null!);
                _ctx.OMSetRenderTargets((ID3D11RenderTargetView?)null);
            }
        }
        _swapChain.Present(1, PresentFlags.None);
    }

    public void Dispose()
    {
        var watch = Stopwatch.StartNew();
        _stop = true;
        _wake.Set();
        _source.Bytes.Abort(); // a streamed file: the reader may be waiting for the network
        bool stopped = (_reader?.Join(3000) ?? true) & (_renderer?.Join(3000) ?? true);
        AppLog.Write($"fel: threads {(stopped ? "stopped" : "DID NOT STOP")} in {watch.ElapsedMilliseconds} ms");
        if (!stopped) return; // leave the resources to the threads rather than pull them away
        lock (_queue)
        {
            foreach (var f in _queue) { f.Bl.Dispose(); f.El?.Dispose(); }
            _queue.Clear();
        }
        foreach (var t in _pendingBl.Values.Concat(_pendingEl.Values)) t.Dispose();
        foreach (var t in _pool) t.Dispose();
        _blDecoder.Dispose();
        _elDecoder?.Dispose();
        _composer.Dispose();
        _rgbSrv?.Dispose(); _rgbUav?.Dispose(); _rgb?.Dispose();
        _rtv?.Dispose();
        _swapChain?.Dispose();
        _vs.Dispose(); _ps.Dispose(); _sampler.Dispose(); _presentParams.Dispose();
        _factory.Dispose();
        _manager.Dispose();
        _ctx.Dispose();
        _device.Dispose();
        _source.Dispose();
        _blBytes.Dispose();
        _elBytes.Dispose();
    }
}
