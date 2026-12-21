using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Globalization.NumberFormatting;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;
using DVPlayer.Remux;
using DVPlayer.Streaming;

namespace DVPlayer;

public sealed partial class MainWindow : Window
{
    internal static readonly string[] VideoExtensions = { ".mkv", ".mp4", ".m4v", ".mov", ".ts", ".m2ts" };
    private static readonly TimeSpan SkipStep = TimeSpan.FromSeconds(10);
    // "DV Player (v2.0.5)": the version is <Version> in DVPlayer.csproj.
    private static readonly string AppTitle = AppTitleWithVersion();

    private readonly MediaPlayer _player;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private readonly IntPtr _hwnd;
    private readonly OverlappedPresenter _windowedPresenter;

    private MediaPlaybackItem? _item;
    private string? _path;

    // A streamed video (Streaming\HttpCache): its download, held while it is open, and the buffering state.
    private HttpCache? _stream;
    private bool _bufferWait;                 // paused by DV Player until enough has arrived to play on
    private TimeSpan _resumeAhead = InitialResumeAhead;
    private long _lastStall;
    private int _streamTick;
    private bool _connecting;                 // a streamed video's first request is under way
    private bool _opening;                    // DV Player is reading the start of a file (to remux it) before Windows can

    // Waiting shown in the middle of the window (any video): Windows opening it or waiting for data.
    private string? _windowsWaiting;          // "Opening…" or "Buffering…" while it waits, else null
    private int _videoNumber;                 // counts the videos opened (a failure reported for an earlier one is ignored)
    private bool _closingVideo;               // the open video is being closed (its stopped reads make it fail)
    private bool _playIntent;                 // the video is meant to play (played, not paused, not ended), whatever Windows' state
    private string? _loadingWord;            // the panel's first word as last shown (for the log), null when hidden
    private bool _started;                  // the video has played (its position has moved) since it was opened
    private long _waitingSince, _lastPosMoved;
    private TimeSpan _lastPos;
    private CancellationTokenSource? _streamScan;  // the brightness scan of what has been downloaded
    private string? _streamScanPath;
    private Task<BrightnessScan?>? _streamScanOpen;
    private static readonly TimeSpan InitialResumeAhead = TimeSpan.FromSeconds(4), MaxResumeAhead = TimeSpan.FromSeconds(30);
    private string _videoInfo = "";
    private string _fileInfo = "";
    private DolbyVisionProbe.Result? _fileDv;

    private readonly CueStore _cues = new();
    private readonly ConcurrentQueue<SubCue> _incomingCues = new();
    private TimedMetadataTrack? _activeTrack;
    private int _activeTrackCueCount;
    private readonly ImageCueStore _images = new();
    private readonly ConcurrentQueue<ImageSub> _incomingImages = new();
    private readonly ConcurrentQueue<(TimeSpan Start, TimeSpan End)> _exitedImages = new();
    private ImageSub? _shownImage;
    private readonly List<ExternalSubtitle> _externalSubs = new();

    private bool _updatingUi;
    private bool _settingSeek;
    private bool _seekDragging;
    private bool _windowActive = true;
    private bool _fullscreen;
    private DateTime _lastActivity = DateTime.UtcNow;
    private NativeMethods.POINT _lastCursorPos;
    private bool _cursorHidden;
    private bool _video10Bit;      // HEVC Main10: almost always HDR10 / HLG / Dolby Vision
    private bool _dialogOpen;
    private string? _hdrKind;       // "HDR10 / HDR10+" or "HLG", from the video's transfer function
    private bool _hdrOffered;
    private string _directReason = ""; // why the file is played directly (not remuxed), for the info dialog       // the "HDR is off" dialog was considered for the current file

    // MKV files are remuxed to MP4 on the fly (see MkvToMp4Stream): Windows applies Dolby Vision only to MP4.
    private MkvToMp4Stream? _remux;
    private Fel.FelSession? _fel;          // Dolby Vision profile 7 / 10 or HDR10+ shown by DV Player (the MP4 then has no video)
    private string? _felError;             // why composing didn't start or stopped
    // The brightness graph's scan of the current file (null if it has no Dolby Vision metadata to graph): kept, with
    // what it has read, until another file is opened, so that it goes on where it stopped when the dialog opens again.
    private BrightnessScan? _brightness;
    private string? _brightnessPath;
    private Task _brightnessRun = Task.CompletedTask;
    private Profile7Mode _p7Mode;
    private bool _renderHdr10Plus;         // HDR10+ videos shown by DV Player with their per-scene metadata
    private bool _matchRefresh;            // full screen: the display's refresh rate matched to the video
    private AudioTarget _audioTarget = AudioTarget.Flac;
    private readonly ConcurrentQueue<(ulong Track, SubCue Cue)> _incomingRemuxCues = new();
    private readonly Dictionary<ulong, List<SubCue>> _remuxCues = new();
    private readonly ConcurrentQueue<(ulong Track, RemuxImageCue Cue)> _incomingRemuxImages = new();
    private readonly Dictionary<ulong, List<RemuxImageCue>> _remuxImages = new();
    private ulong _activeRemuxTrack;

    /// <summary>What a reopen (after changing the audio conversion format) restores.</summary>
    private sealed record ReopenState(TimeSpan Position, int Audio, Choice? Subtitles, double Offset, bool Playing);

    private ReopenState? _restore;

    private sealed record Choice(string Text, int Embedded = -1, int External = -1, ulong Remuxed = 0)
    {
        public override string ToString() => Text;
    }

    public MainWindow(string? initialFile)
    {
        InitializeComponent();
        Title = AppTitle;
        _audioTarget = LoadAudioTarget();
        _p7Mode = LoadProfile7Mode();
        _renderHdr10Plus = LoadHdr10PlusMode();
        _matchRefresh = LoadSetting("refresh=") != "desktop";
        SelectConvertItem();
        SelectProfile7Item();
        SelectHdr10PlusItem();
        _updatingUi = true;
        RefreshSwitch.IsOn = _matchRefresh;
        _updatingUi = false;
        _hwnd = WindowNative.GetWindowHandle(this);

        // ---- window ----
        double scale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
        _windowedPresenter = OverlappedPresenter.Create();
        // Narrow enough to shrink the window a lot, wide enough for the control bar's three groups (about 560 DIPs).
        _windowedPresenter.PreferredMinimumWidth = (int)(600 * scale);
        _windowedPresenter.PreferredMinimumHeight = (int)(400 * scale);
        AppWindow.SetPresenter(_windowedPresenter);
        AppWindow.TitleBar.PreferredTheme = TitleBarTheme.Dark; // match the app's dark theme
        string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "DVPlayer.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon); // title bar and taskbar
        string iconPng = Path.Combine(AppContext.BaseDirectory, "Assets", "DVPlayer.png");
        if (File.Exists(iconPng)) TopBarIcon.Source = new BitmapImage(new Uri(iconPng)); // fullscreen title bar
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        int w = Math.Min((int)(1280 * scale), work.Width), h = Math.Min((int)(800 * scale), work.Height);
        AppWindow.MoveAndResize(new RectInt32(work.X + (work.Width - w) / 2, work.Y + (work.Height - h) / 2, w, h));

        // ---- player ----
        _player = new MediaPlayer { AutoPlay = false, RealTimePlayback = false, Volume = 1.0 };
        try { _player.CommandManager.IsEnabled = false; } catch { }
        _player.MediaOpened += (_, _) => Ui(OnMediaOpened);
        _player.MediaEnded += (_, _) => Ui(() => { _playIntent = false; UpdatePlayButton(); });
        _player.MediaFailed += (_, e) =>
        {
            // Only the open video's failure: the one being closed fails too when its reads are stopped.
            int video = Volatile.Read(ref _videoNumber);
            bool closing = Volatile.Read(ref _closingVideo);
            Ui(() => { if (!closing && video == _videoNumber) ShowMediaError(e); });
        };
        _player.PlaybackSession.PlaybackStateChanged += (s, _) =>
        {
            AppLog.Write($"state {s.PlaybackState} pos {s.Position}");
            Ui(UpdatePlayButton);
        };
        _player.PlaybackSession.NaturalVideoSizeChanged += (_, _) => Ui(LayoutSubtitles);
        _player.PlaybackSession.SeekCompleted += (s, _) => _fel?.Seek(s.Position);
        Video.SetMediaPlayer(_player);

        SetSlideAnimations(TopBar, fromTop: true);
        SetSlideAnimations(Bar, fromTop: false);

        // ---- controls ----
        OffsetBox.NumberFormatter = new DecimalFormatter
        {
            IntegerDigits = 1,
            FractionDigits = 1,
            NumberRounder = new IncrementNumberRounder { Increment = 0.1, RoundingAlgorithm = RoundingAlgorithm.RoundHalfAwayFromZero },
        };
        SeekSlider.ThumbToolTipValueConverter = new TimeConverter();
        SeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _seekDragging = true), true);
        SeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => _seekDragging = false), true);
        UpdateVolumeIcons();
        SeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => _seekDragging = false), true);
        UpdateStatusToolTip();

        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(40);
        _timer.Tick += (_, _) => OnTick();

        Activated += (_, e) =>
        {
            _windowActive = e.WindowActivationState != WindowActivationState.Deactivated;
        };
        Closed += OnClosed;
        Root.Loaded += (_, _) =>
        {
            ResetTrackLists();
            _timer.Start();
            Video.Focus(FocusState.Programmatic);
            if (!string.IsNullOrEmpty(initialFile)) OpenMedia(initialFile);
        };
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _timer.Stop();
        SetCursorVisible(true);
        ScreenAwake.Set(false);
        _remux?.Abort(); // nothing may wait on the network while closing
        _player.Pause();
        _player.Source = null;
        Video.SetMediaPlayer(null);
        StopFel();
        DisplayRefresh.Restore();
        _player.Dispose();
        _remux?.Dispose();
        _brightness?.Dispose();
        StopStreamScan();
        _stream?.Release();
        _stream = null;
        Updates.InstallDownloadedOnExit();
    }

    // ------------------------------------------------------------------ helpers

    private void Ui(Action a) => DispatcherQueue.TryEnqueue(() => a());

    private async Task ShowMessageAsync(string title, string message)
    {
        if (_dialogOpen || Root.XamlRoot == null) return;
        _dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                CloseButtonText = "OK",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Root.XamlRoot,
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write($"dialog failed: {ex.Message}");
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private async Task<string?> PickFileAsync(IEnumerable<string> extensions)
    {
        var picker = new FileOpenPicker { ViewMode = PickerViewMode.List, SuggestedStartLocation = PickerLocationId.VideosLibrary };
        foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
        InitializeWithWindow.Initialize(picker, _hwnd);
        var file = await picker.PickSingleFileAsync();
        FocusVideo(); // the keyboard focus doesn't come back by itself, and the shortcut keys need it
        return file?.Path;
    }

    /// <summary>Gives the keyboard back to the video after a button click, so shortcuts keep working.</summary>
    private void FocusVideo() => Video.Focus(FocusState.Programmatic);

    // ------------------------------------------------------------------ opening media

    private async void BrowseForMedia()
    {
        try
        {
            var path = await PickFileAsync(VideoExtensions);
            if (path != null) OpenMedia(path);
        }
        catch (Exception ex)
        {
            AppLog.Write($"picker failed: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ streaming

    private void OnStreamClick(object sender, RoutedEventArgs e) => _ = AskForStreamAsync();

    /// <summary>Asks for the address of a video to stream (an address on the clipboard is filled in), then opens it.</summary>
    private async Task AskForStreamAsync()
    {
        if (_dialogOpen || Root.XamlRoot == null) return;
        string suggestion = "";
        try
        {
            var clip = Clipboard.GetContent();
            if (clip.Contains(StandardDataFormats.Text) && (await clip.GetTextAsync()).Trim() is var text && MediaPath.IsUrl(text) && !text.Contains(' '))
                suggestion = text;
        }
        catch { } // the clipboard may be busy
        var box = new TextBox
        {
            Header = "Address of an MKV or MP4 file (http or https)",
            PlaceholderText = "https://example.com/film.mkv",
            Text = suggestion,
            IsSpellCheckEnabled = false,
            InputScope = new Microsoft.UI.Xaml.Input.InputScope { Names = { new InputScopeName(InputScopeNameValue.Url) } },
        };
        var note = new TextBlock
        {
            Text = "The video plays while it downloads, with Dolby Vision and everything else as for a local file. The server must "
                 + "be able to send parts of the file (HTTP range requests), as web servers and NAS devices do.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };
        var dialog = new ContentDialog
        {
            Title = "Stream from URL",
            Content = new StackPanel { Spacing = 12, Width = 460, Children = { box, note } },
            PrimaryButtonText = "Stream",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = IsStreamAddress(suggestion),
            XamlRoot = Root.XamlRoot,
        };
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = IsStreamAddress(box.Text);
        box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        _dialogOpen = true;
        ContentDialogResult result;
        try { result = await dialog.ShowAsync(); }
        finally { _dialogOpen = false; FocusVideo(); }
        if (result == ContentDialogResult.Primary) OpenMedia(box.Text.Trim());
    }

    private static bool IsStreamAddress(string text) =>
        MediaPath.IsUrl(text.Trim()) && Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) && uri.Host.Length > 0;

    /// <summary>
    /// A streamed video, about 4 times a second: tells the download where playback is, shows how far it has been
    /// downloaded on the seek bar, and pauses playback when it is about to run out of data, until enough has arrived
    /// (longer each time it runs out again soon after).
    /// </summary>
    private void UpdateStreaming()
    {
        var stream = _stream;
        if (stream == null) return;
        if (_item == null)
        {
            // Opening: the remuxer reads the start of the file (its first key frame's piece) before Windows can begin.
            ShowLoading("Opening…", double.NaN, Mbit(stream));
            return;
        }
        var session = _player.PlaybackSession;
        var pos = session.Position;
        if (_remux is not { } remux)
        {
            // Windows streams it directly: show its own buffering.
            double progress = session.PlaybackState == MediaPlaybackState.Buffering && session.BufferingProgress > 0 ? session.BufferingProgress : double.NaN;
            ShowLoading(_windowsWaiting, progress, Mbit(stream));
            ShowBuffered(session.DownloadProgress);
            return;
        }
        stream.SetPlayhead(remux.FileOffsetAt(pos));
        var length = remux.VideoLength;
        var until = remux.BufferedUntil(pos);
        if (until < pos) until = pos;
        ShowBuffered(length > TimeSpan.Zero ? until / length : 0);
        var ahead = until - pos;
        bool atEnd = until >= length - TimeSpan.FromSeconds(0.5);
        if (!_bufferWait)
        {
            // Windows opening the video, or waiting although the data is here (it reads ahead of the playback position).
            ShowLoading(_windowsWaiting, double.NaN, Mbit(stream));
            // Not by Windows' state: paused while stuck, it can go on saying Playing.
            if (_playIntent && !atEnd && ahead < TimeSpan.FromSeconds(0.75))
            {
                long now = Environment.TickCount64;
                if (_lastStall != 0 && now - _lastStall < 60_000)
                    _resumeAhead = TimeSpan.FromTicks(Math.Min(MaxResumeAhead.Ticks, _resumeAhead.Ticks * 2));
                _lastStall = now;
                AppLog.Write($"stream: waiting for data at {pos:hh\\:mm\\:ss} ({ahead.TotalSeconds:F1} s downloaded ahead), until {_resumeAhead.TotalSeconds:F0} s are");
                SetBuffering(true);
                _player.Pause();
            }
            return;
        }
        // Progress: the bytes playback needs for the next seconds (a streamed MKV is downloaded in pieces from one key
        // frame to the next, often 10 s, so counting seconds would jump from 0 to 100 %).
        var (start, end) = remux.FileRange(pos, pos + _resumeAhead);
        long have = stream.CachedBytes(start, end), need = Math.Max(1, end - start);
        bool ready = atEnd || ahead >= _resumeAhead || have >= need;
        double share = ready ? 1 : (double)have / need;
        ShowLoading($"Buffering… {share:P0}", share, string.Join(" · ", new[] { Mbit(stream), $"{have / 1e6:0} of {need / 1e6:0} MB" }.Where(s => s.Length > 0)));
        if (ready)
        {
            SetBuffering(false);
            _player.Play();
            UpdatePlayButton();
            ShowLoading(_windowsWaiting, double.NaN, Mbit(stream)); // until Windows has started again
        }
    }

    /// <summary>The download speed, or "" before anything has been measured.</summary>
    private static string Mbit(HttpCache stream)
    {
        double mbit = stream.BytesPerSecond * 8 / 1e6;
        if (mbit <= 0) return "";
        return $"{mbit.ToString(mbit < 10 ? "0.0" : "0", System.Globalization.CultureInfo.CurrentCulture)} Mbit/s";
    }

    /// <summary>Enters or leaves the paused-for-buffering state.</summary>
    private void SetBuffering(bool waiting)
    {
        _bufferWait = waiting;
        if (!waiting) ShowLoading(null);
        UpdatePlayButton();
    }

    /// <summary>
    /// The one place connecting, opening and buffering are shown: the panel in the middle of the window, with
    /// <paramref name="title"/> (null hides it), a progress bar (moving, without a share, for a progress of NaN: how
    /// much is needed isn't known) and an optional line under it.
    /// </summary>
    private void ShowLoading(string? title, double progress = double.NaN, string detail = "")
    {
        string? word = title?.Split(' ')[0];
        if (word != _loadingWord) AppLog.Write($"panel: {word ?? "hidden"} at {_player.PlaybackSession.Position:hh\\:mm\\:ss\\.f}");
        _loadingWord = word;
        BufferingPanel.Visibility = title != null ? Visibility.Visible : Visibility.Collapsed;
        if (title == null) return;
        BufferingBar.IsIndeterminate = double.IsNaN(progress);
        BufferingBar.Value = double.IsNaN(progress) ? 0 : Math.Clamp(progress, 0, 1);
        BufferingText.Text = title;
        BufferingDetail.Text = detail;
        BufferingDetail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Every tick, for any video: whether Windows is opening it or waiting for data: its Opening or Buffering state,
    /// or playing with the position standing still (reading a streamed video, Windows can stall without saying it
    /// buffers). Gives "Opening…" until the video has started, "Buffering…" after, once the wait has lasted a moment
    /// (a seek waits briefly, which needs no message); null if it isn't waiting.
    /// </summary>
    private string? WindowsWaiting()
    {
        var session = _player.PlaybackSession;
        var state = session.PlaybackState;
        var pos = session.Position;
        long now = Environment.TickCount64;
        if (!_playIntent || pos != _lastPos)
        {
            if (_playIntent && state == MediaPlaybackState.Playing && _lastPosMoved != 0) _started = true;
            _lastPos = pos;
            _lastPosMoved = now;
        }
        // Meant to play, but the picture stands still (also while Windows says Paused for a moment between buffering
        // and playing, or after DV Player resumed, before Windows has started again).
        bool stalled = _playIntent && now - _lastPosMoved >= 400;
        bool waiting = _item == null ? _opening : stalled || state is MediaPlaybackState.Opening or MediaPlaybackState.Buffering;
        if (!waiting)
        {
            _waitingSince = 0;
            return null;
        }
        if (_waitingSince == 0) _waitingSince = now;
        if (now - _waitingSince < 300) return null;
        return _started ? "Buffering…" : "Opening…";
    }

    /// <summary>The downloaded part of a streamed video, under the seek bar's track (0 to 1).</summary>
    private void ShowBuffered(double fraction)
    {
        const double Thumb = 18; // the track runs under the thumb's centre, from half a thumb in at either end
        double w = SeekSlider.ActualWidth;
        fraction = Math.Clamp(double.IsFinite(fraction) ? fraction : 0, 0, 1);
        BufferedBar.Visibility = w > Thumb && fraction > 0 ? Visibility.Visible : Visibility.Collapsed;
        BufferedBar.Width = fraction >= 1 ? w : Math.Max(0, fraction * (w - Thumb) + Thumb / 2);
    }

    /// <summary>
    /// The brightness graph of a streamed video: read during playback from the clusters playback has reached (never
    /// downloading for it), so it is ready, as far as the video has played, whenever the info dialog opens.
    /// </summary>
    private void StartStreamScan(string path)
    {
        StopStreamScan();
        var cancel = new CancellationTokenSource();
        _streamScan = cancel;
        _streamScanPath = path;
        _streamScanOpen = Task.Run(() =>
        {
            var scan = BrightnessScan.Open(path);
            if (scan != null && !cancel.IsCancellationRequested)
                _ = Task.Run(() => { scan.Run(cancel.Token, () => _player.PlaybackSession.Position); scan.Dispose(); }); // until the video is closed
            else scan?.Dispose();
            return cancel.IsCancellationRequested ? null : scan;
        });
    }

    private void StopStreamScan()
    {
        _streamScan?.Cancel();
        _streamScan = null;
        _streamScanPath = null;
        _streamScanOpen = null;
    }

    private async void OpenMedia(string path, ReopenState? restore = null)
    {
        try
        {
            _restore = restore;
            if (restore == null) { _hdrOffered = false; _hdrKind = null; } // a reopen keeps what the user decided
            _playIntent = false;
            // Stop the old video's reads first: Windows (and the remuxer's lock) would otherwise wait for a read stuck on
            // a slow or dead connection, freezing the window.
            Volatile.Write(ref _closingVideo, true);
            _remux?.Abort();
            _item = null;
            _player.Pause();
            _player.Source = null;
            Interlocked.Increment(ref _videoNumber);
            Volatile.Write(ref _closingVideo, false);
            StopFel();
            _felError = null;
            _remux?.Dispose();
            _remux = null;
            _remuxCues.Clear();
            _remuxImages.Clear();
            while (_incomingRemuxCues.TryDequeue(out _)) { }
            while (_incomingRemuxImages.TryDequeue(out _)) { }
            if (!MediaPath.IsUrl(path)) path = Path.GetFullPath(path); // StorageFile rejects forward slashes
            _path = path;
            if (_brightnessPath != path)
            {
                _brightness?.Dispose();
                _brightness = null;
                _brightnessPath = null;
            }
            if (_streamScanPath != path) StopStreamScan();
            SetBuffering(false);
            _started = false;
            _waitingSince = _lastPosMoved = 0;
            _windowsWaiting = null;
            BufferedBar.Visibility = Visibility.Collapsed;
            _resumeAhead = InitialResumeAhead;
            if (_stream != null && _stream.Url != path)
            {
                _stream.Release();
                _stream = null;
            }
            if (restore == null) _externalSubs.Clear();
            ClearActiveSubtitles();
            _videoInfo = "";
            _fileInfo = "";
            _fileDv = null;
            _video10Bit = false;
            OffsetBox.Value = restore?.Offset ?? 0;
            ResetTrackLists();

            if (MediaPath.IsUrl(path) && _stream == null)
            {
                // Streamed: the first request tells whether the server can send parts of the file.
                StatusText.Text = "";
                EmptyHint.Visibility = Visibility.Collapsed;
                ShowLoading("Connecting…");
                HttpCache stream;
                _connecting = true;
                try { stream = await Task.Run(() => HttpCache.Acquire(path)); }
                finally { _connecting = false; }
                if (_path != path) { stream.Release(); return; }
                _stream = stream;
            }
            // Read ahead if DV Player will read the file itself (MKV and MP4), not if Windows streams it directly.
            if (_stream != null) _stream.ReadingAhead = MediaPath.Extension(path) is ".mkv" or ".mk3d" or ".webm" || MkvToMp4Stream.IsMp4(path);

            MediaSource source;
            _opening = true;
            try { source = await CreateSourceAsync(path); }
            finally { _opening = false; }
            if (_path != path) { StopFel(); _remux?.Dispose(); _remux = null; return; } // another file was opened meanwhile
            var item = new MediaPlaybackItem(source);
            item.AudioTracksChanged += (_, _) => Ui(RefreshAudioTracks);
            item.TimedMetadataTracksChanged += (_, _) => Ui(RefreshSubtitleTracks);
            item.VideoTracksChanged += (_, _) => Ui(RefreshVideoInfo);
            _item = item;

            // Subtitle files next to a streamed video's address can't be listed (and local ones wouldn't belong to it).
            if (restore == null && !MediaPath.IsUrl(path)) FindSidecarSubtitles(path);
            if (MediaPath.IsUrl(path) && _remux != null && _streamScanPath != path) StartStreamScan(path);
            Title = $"{MediaPath.DisplayName(path)} — {AppTitle}";
            StatusText.Text = ""; // filled in when the video's details are known; opening shows in the middle
            EmptyHint.Visibility = Visibility.Collapsed;
            SeekSlider.IsEnabled = BackButton.IsEnabled = ForwardButton.IsEnabled = true;

            // Probe the file for a Dolby Vision configuration record in the background.
            _ = Task.Run(() => DolbyVisionProbe.Probe(path)).ContinueWith(t => Ui(() =>
            {
                if (_path != path) return;
                _fileDv = t.IsCompletedSuccessfully ? t.Result : null;
                _fileInfo = _fileDv?.Describe() ?? "no Dolby Vision metadata";
                UpdateStatus();
                OfferHdr();
            }));

            _player.Source = item;
            if (restore?.Playing != false) { _playIntent = true; _player.Play(); }
            UpdatePlayButton();
            if (restore == null) UpdateFolderButtons();
        }
        catch (Exception ex)
        {
            if (MediaPath.IsUrl(path) && _path == path)
            {
                ShowLoading(null);
                _path = null;
                StatusText.Text = "";
                EmptyHint.Visibility = _item == null ? Visibility.Visible : Visibility.Collapsed;
                AppLog.Write($"stream: could not open {MediaPath.ForLog(path)}: {ex.Message}");
                _stream?.Release();
                _stream = null;
                string reason = ex.Message.Length > 0 ? char.ToUpperInvariant(ex.Message[0]) + ex.Message[1..] : ex.Message;
                await ShowMessageAsync("Could not stream the video", reason.EndsWith('.') ? reason : reason + ".");
            }
            else await ShowMessageAsync("Could not open the file", ex.Message);
        }
    }

    /// <summary>
    /// MKV: remux to MP4 in memory (set DVPLAYER_REMUX=0 to turn this off). Anything else, or an MKV the remuxer
    /// can't handle: let Windows read the file directly.
    /// </summary>
    private async Task<MediaSource> CreateSourceAsync(string path)
    {
        string ext = MediaPath.Extension(path);
        _directReason = "";
        if ((ext is ".mkv" or ".mk3d" || MkvToMp4Stream.IsMp4(path)) && Environment.GetEnvironmentVariable("DVPLAYER_REMUX") != "0")
        {
            string reason = "";
            var remux = await Task.Run(() => MkvToMp4Stream.TryOpen(path, _audioTarget, _p7Mode, _renderHdr10Plus, true, out reason));
            if (remux is { ExternalVideo: true })
            {
                // Dolby Vision profile 7 composed (or profile 10 or HDR10+ rendered) by DV Player: its decoders and
                // composer must start, or the file is opened again the usual way (profile 7 converted to 8.1; HDR10+
                // and profile 10 to Windows, which shows profile 10's base layer).
                var opened = remux;
                try
                {
                    var fel = await Task.Run(() => new Fel.FelSession(path, opened, () => _player.PlaybackSession.Position));
                    StartFel(fel);
                }
                catch (Exception ex)
                {
                    bool hdr10Plus = remux.RendersHdr10Plus, profile10 = remux.RendersProfile10;
                    AppLog.Write($"fel: can't {(hdr10Plus ? "render HDR10+, Windows plays it" : profile10 ? "render profile 10, Windows plays its base layer" : "compose, converting to 8.1")} instead: {ex}");
                    _felError = hdr10Plus ? $"DV Player can't render HDR10+ here ({ex.Message}); Windows plays it as HDR10"
                              : profile10 ? $"DV Player can't render Dolby Vision profile 10 here ({ex.Message}); Windows shows the base layer"
                                          : $"DV Player can't compose profile 7 here ({ex.Message}); converted to 8.1 instead";
                    remux.Dispose();
                    remux = await Task.Run(() => MkvToMp4Stream.TryOpen(path, _audioTarget, Profile7Mode.Convert, false, false, out reason));
                }
            }
            if (remux != null)
            {
                remux.SubtitleCue += (track, cue) => _incomingRemuxCues.Enqueue((track, cue));
                remux.ImageSubtitleCue += (track, cue) => _incomingRemuxImages.Enqueue((track, cue));
                _remux = remux;
                if (_stream != null) _stream.ReadingAhead = true; // DV Player reads the file: keep ahead of playback
                return MediaSource.CreateFromStream(new RemuxRandomAccessStream(remux), "video/mp4");
            }
            AppLog.Write($"not remuxed, Windows plays the file directly: {reason}");
            _directReason = reason;
        }
        if (_directReason.Length == 0)
            _directReason = Environment.GetEnvironmentVariable("DVPLAYER_REMUX") == "0" ? "remuxing is turned off (DVPLAYER_REMUX=0)"
                          : MediaPath.IsUrl(path) ? "not an MKV or MP4 file: Windows streams it directly"
                          : "not an MKV or MP4 file: Windows reads it directly";
        if (MediaPath.IsUrl(path))
        {
            if (_stream != null) _stream.ReadingAhead = false; // Windows downloads it itself
            return MediaSource.CreateFromUri(new Uri(path));
        }
        var file = await StorageFile.GetFileFromPathAsync(path);
        return MediaSource.CreateFromStorageFile(file);
    }

    private void FindSidecarSubtitles(string mediaPath)
    {
        try
        {
            string dir = Path.GetDirectoryName(mediaPath)!;
            string stem = Path.GetFileNameWithoutExtension(mediaPath);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in Directory.EnumerateFiles(dir, stem + "*"))
            {
                // .idx + .sub is one VobSub subtitle: read it once.
                if (ExternalSubtitles.Extensions.Contains(Path.GetExtension(f).ToLowerInvariant()) && seen.Add(ExternalSubtitles.Canonical(f)))
                    AddExternalSubtitle(f, select: false);
            }
        }
        catch { /* folder not readable: ignore */ }
    }

    // ------------------------------------------------------------------ Dolby Vision profile 7 composed by DV Player

    private void StartFel(Fel.FelSession fel)
    {
        _fel = fel;
        fel.Failed += message => Ui(() =>
        {
            if (_fel != fel) return;
            _felError = message;
            UpdateStatus();
        });
        FelPanel.Visibility = Visibility.Visible;
        fel.Start(FelPanel, _hwnd);
        _videoInfo = $"{(fel.DolbyVision ? "composed" : "rendered")} by DV Player {fel.Width}×{fel.Height}";
        LayoutSubtitles();
    }

    private void StopFel()
    {
        if (_fel == null) return;
        var fel = _fel;
        _fel = null;
        FelPanel.Visibility = Visibility.Collapsed;
        fel.Dispose();
    }

    private void OnFelPanelSizeChanged(object sender, SizeChangedEventArgs e) =>
        _fel?.Resize(FelPanel.ActualWidth, FelPanel.ActualHeight, FelPanel.CompositionScaleX, FelPanel.CompositionScaleY);

    private void OnFelPanelScaleChanged(SwapChainPanel sender, object args) =>
        _fel?.Resize(FelPanel.ActualWidth, FelPanel.ActualHeight, FelPanel.CompositionScaleX, FelPanel.CompositionScaleY);

    private static Profile7Mode LoadProfile7Mode()
    {
        // DVPLAYER_DV_P7=auto / convert / compose overrides the setting (=keep, which leaves profile 7 alone, is read by the remuxer).
        if (Enum.TryParse<Profile7Mode>(Environment.GetEnvironmentVariable("DVPLAYER_DV_P7"), true, out var forced)) return forced;
        try
        {
            foreach (var line in File.ReadAllLines(SettingsPath))
                if (line.StartsWith("dvp7=", StringComparison.Ordinal) && Enum.TryParse<Profile7Mode>(line[5..], true, out var mode)) return mode;
        }
        catch { }
        return Profile7Mode.Auto;
    }

    // ------------------------------------------------------------------ refresh rate

    /// <summary>In full screen, with a video open: the display's refresh rate set to fit the video (off the UI thread).</summary>
    private void MatchRefreshRate()
    {
        if (!_fullscreen || !_matchRefresh || _path == null || KnownFrameRate() is not { } fps) return;
        var hwnd = _hwnd;
        Task.Run(() => AppLog.Write($"refresh rate: {DisplayRefresh.Match(hwnd, fps)}"));
    }

    private void OnRefreshToggled(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || RefreshSwitch.IsOn == _matchRefresh) return;
        _matchRefresh = RefreshSwitch.IsOn;
        SaveSettings();
        if (_matchRefresh) MatchRefreshRate();
        else Task.Run(DisplayRefresh.Restore);
    }

    private static string? LoadSetting(string prefix)
    {
        try
        {
            foreach (var line in File.ReadAllLines(SettingsPath))
                if (line.StartsWith(prefix, StringComparison.Ordinal)) return line[prefix.Length..];
        }
        catch { }
        return null;
    }

    private static bool LoadHdr10PlusMode()
    {
        // DVPLAYER_HDR10PLUS=dvplayer / windows overrides the setting.
        string? forced = Environment.GetEnvironmentVariable("DVPLAYER_HDR10PLUS");
        if (forced is "dvplayer" or "windows") return forced == "dvplayer";
        try
        {
            foreach (var line in File.ReadAllLines(SettingsPath))
                if (line.StartsWith("hdr10plus=", StringComparison.Ordinal)) return line[10..] != "windows";
        }
        catch { }
        return true;
    }

    private void SelectHdr10PlusItem()
    {
        _updatingUi = true;
        string tag = _renderHdr10Plus ? "dvplayer" : "windows";
        foreach (var o in Hdr10PlusBox.Items)
            if (o is ComboBoxItem { Tag: string t } item && t == tag) Hdr10PlusBox.SelectedItem = item;
        _updatingUi = false;
    }

    private void OnHdr10PlusSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || Hdr10PlusBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        bool render = tag == "dvplayer";
        if (render == _renderHdr10Plus) return;
        _renderHdr10Plus = render;
        SaveSettings();
        // An HDR10+ file, or an MP4 Windows plays directly (which may be HDR10+: only read when this is on).
        bool maybe = _remux?.Hdr10Plus == true || (_remux == null && MkvToMp4Stream.IsMp4(_path ?? ""));
        if (_path != null && maybe && _fileDv == null && _item != null)
        {
            var session = _player.PlaybackSession;
            var state = new ReopenState(session.Position, _item.AudioTracks.SelectedIndex, SubsList.SelectedItem as Choice, Offset,
                                        _playIntent);
            AppLog.Write($"HDR10+ {(render ? "rendered by DV Player" : "left to Windows")}; reopening at {state.Position}");
            OpenMedia(_path, state);
        }
    }

    private void SelectProfile7Item()
    {
        _updatingUi = true;
        string tag = _p7Mode.ToString().ToLowerInvariant();
        foreach (var o in Profile7Box.Items)
            if (o is ComboBoxItem { Tag: string t } item && t == tag) Profile7Box.SelectedItem = item;
        _updatingUi = false;
    }

    private void OnProfile7SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || Profile7Box.SelectedItem is not ComboBoxItem { Tag: string tag } || !Enum.TryParse<Profile7Mode>(tag, true, out var mode)) return;
        if (mode == _p7Mode) return;
        _p7Mode = mode;
        SaveSettings();
        if (_path != null && _fileDv?.Profile == 7 && _item != null)
        {
            var session = _player.PlaybackSession;
            var state = new ReopenState(session.Position, _item.AudioTracks.SelectedIndex, SubsList.SelectedItem as Choice, Offset,
                                        _playIntent);
            AppLog.Write($"profile 7 mode -> {mode}; reopening at {state.Position}");
            OpenMedia(_path, state);
        }
    }

    private void OnMediaOpened()
    {
        if (_restore is { } r && _item != null)
        {
            // Reopened for another audio conversion format: back to where the user was.
            if (r.Audio >= 0 && r.Audio < _item.AudioTracks.Count) _item.AudioTracks.SelectedIndex = r.Audio;
            _player.PlaybackSession.Position = r.Position;
        }
        RefreshAudioTracks();
        RefreshSubtitleTracks();
        if (_restore?.Subtitles is { } subs)
            foreach (var item in SubsList.Items)
                if (item is Choice c && c == subs) { SubsList.SelectedItem = c; break; }
        _restore = null;
        RefreshVideoInfo();
        MatchRefreshRate();
        LayoutSubtitles();
        UpdatePlayButton();
    }

    // ------------------------------------------------------------------ audio conversion format

    // In %AppData%, not %LocalAppData%\DVPlayer: that is the install folder, which uninstalling deletes.
    private static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DVPlayer", "settings.txt");

    private static AudioTarget LoadAudioTarget()
    {
        try
        {
            foreach (var line in File.ReadAllLines(SettingsPath))
                if (line.StartsWith("convert=", StringComparison.Ordinal)) return AudioTargets.Parse(line[8..]);
        }
        catch { }
        return AudioTarget.Flac;
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, $"convert={_audioTarget.ToString().ToLowerInvariant()}{Environment.NewLine}" +
                                            $"dvp7={_p7Mode.ToString().ToLowerInvariant()}{Environment.NewLine}" +
                                            $"hdr10plus={(_renderHdr10Plus ? "dvplayer" : "windows")}{Environment.NewLine}" +
                                            $"refresh={(_matchRefresh ? "match" : "desktop")}{Environment.NewLine}");
        }
        catch (Exception ex) { AppLog.Write($"settings not saved: {ex.Message}"); }
    }

    private void SelectConvertItem()
    {
        _updatingUi = true;
        string tag = _audioTarget.ToString().ToLowerInvariant();
        foreach (var o in ConvertBox.Items)
            if (o is ComboBoxItem { Tag: string t } item && t == tag) ConvertBox.SelectedItem = item;
        _updatingUi = false;
    }

    private void OnConvertSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || ConvertBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        var target = AudioTargets.Parse(tag);
        if (target == _audioTarget) return;
        _audioTarget = target;
        SaveSettings();
        if (_path != null && _remux is { ConvertedTracks.Count: > 0 } && _item != null)
        {
            var session = _player.PlaybackSession;
            var state = new ReopenState(session.Position, _item.AudioTracks.SelectedIndex, SubsList.SelectedItem as Choice, Offset,
                                        _playIntent);
            AppLog.Write($"audio conversion format -> {target}; reopening at {state.Position}");
            OpenMedia(_path, state);
        }
    }

    private void ShowMediaError(MediaPlayerFailedEventArgs e)
    {
        string hr = $"0x{e.ExtendedErrorCode?.HResult:X8}";
        AppLog.Write($"MediaFailed {e.Error} {hr} {e.ErrorMessage}");
        string hint = e.Error == MediaPlayerError.SourceNotSupported || e.Error == MediaPlayerError.DecodingError
            ? "\n\nMake sure \"HEVC Video Extensions\" and \"Dolby Vision Extensions\" are installed from the Microsoft Store."
            : "";
        StatusText.Text = "Playback failed";
        _playIntent = false;
        ShowLoading(null);
        UpdatePlayButton();
        _ = ShowMessageAsync("Playback failed", $"{e.Error}\n{e.ErrorMessage}\nCode: {hr}{hint}");
    }

    // ------------------------------------------------------------------ video info

    private void RefreshVideoInfo()
    {
        if (_item == null || _item.VideoTracks.Count == 0) return;
        var track = _item.VideoTracks[0];
        string info;
        try
        {
            var props = track.GetEncodingProperties();
            string fourcc = SubtypeName(props.Subtype);
            bool dv = fourcc.ToUpperInvariant() is "DVHE" or "DVH1" or "DVAV" or "DVA1" or "DAV1";
            info = $"{(dv ? "Dolby Vision" : fourcc)} {props.Width}×{props.Height}";
            var status = track.SupportInfo.DecoderStatus;
            _video10Bit = fourcc == "HEVC" && props.ProfileId == 2;
            AppLog.Write($"video subtype={props.Subtype} ({fourcc}) {props.Width}x{props.Height} profile={props.ProfileId} decoder={status} " +
                $"natural={_player.PlaybackSession.NaturalVideoWidth}x{_player.PlaybackSession.NaturalVideoHeight}");
            foreach (var kv in props.Properties) AppLog.Write($"  video attr {kv.Key} = {FormatValue(kv.Value)}");
            if (props.Properties.TryGetValue(TransferFunctionAttribute, out var transfer) && transfer is uint tf)
                _hdrKind = tf switch { 15 => "HDR10 / HDR10+", 16 => "HLG", _ => null }; // MFVideoTransFunc_2084, _HLG
            if (status != MediaDecoderStatus.FullySupported)
                info += $", decoder: {status}";
        }
        catch
        {
            info = "video";
        }
        _videoInfo = info;
        UpdateStatus();
        OfferHdr();
    }

    private void UpdateStatus()
    {
        var parts = new List<string>();
        if (_fileInfo.Length > 0) parts.Add("File: " + _fileInfo);
        if (_videoInfo.Length > 0) parts.Add("Windows: " + DescribeWindowsVideo());
        if (_remux != null) parts.Add(_remux.Container == "MP4" ? "MP4 remuxed by DV Player" : "MKV remuxed to MP4 by DV Player");
        if (_remux?.DolbyVisionConversion is { } dvc) parts.Add($"Dolby Vision {dvc}");
        if (_fel is { Profile: 10 }) parts.Add("Dolby Vision profile 10 (AV1) rendered by DV Player, shown as HDR10");
        else if (_fel is { DolbyVision: true }) parts.Add($"Dolby Vision profile 7 ({_remux?.EnhancementLayer ?? "two layers"}) composed by DV Player, shown as HDR10");
        else if (_fel != null) parts.Add("HDR10+ rendered by DV Player, tone mapped scene by scene");
        if (_felError != null) parts.Add(_felError);
        if (_remux is { ConvertedTracks.Count: > 0 } && _item != null)
        {
            int a = _item.AudioTracks.SelectedIndex;
            if (a >= 0 && a < _remux.AudioTrackNumbers.Count && _remux.ConversionLabels.TryGetValue(_remux.AudioTrackNumbers[a], out var label))
                parts.Add($"Audio: {label}");
        }
        StatusText.Text = string.Join("   ·   ", parts);
    }

    private void UpdateStatusToolTip() =>
        ToolTipService.SetToolTip(StatusText,
            "File: what the file itself declares (read by DV Player).\n" +
            "Windows: what Windows' media pipeline is doing with the video stream.\n" +
            "Windows applies Dolby Vision (via its Dolby Vision plugin) only to MP4 files; DV in MKV plays as its base layer, " +
            "exactly as in Media Player / Movies & TV. Remux the file to MP4 to get Dolby Vision.");

    /// <summary>
    /// Windows' playback API does not say whether Dolby Vision is applied, so this combines the facts available:
    /// the container (Windows applies DV only to MP4), the file's DV record, and whether Windows loaded its
    /// Dolby Vision plugin into this process (it does so when it opens a DV MP4).
    /// </summary>
    private string DescribeWindowsVideo()
    {
        if (_fileDv == null) return _videoInfo;
        string ext = MediaPath.Extension(_path);
        bool mp4 = ext is ".mp4" or ".m4v" or ".mov" || _remux != null;
        if (!mp4)
            return $"{_videoInfo}, {_fileDv.BaseLayer} (no Dolby Vision: Windows applies it only to MP4)";
        if (_fel != null) return _videoInfo + " (Windows plays only the audio)";
        if (_fileDv.Profile == 7 && _remux?.DolbyVisionConversion == null)
            return $"{_videoInfo}, {_fileDv.BaseLayer} (Windows can't show Dolby Vision profile 7; DV Player converts it to 8.1 when libdovi is installed)";
        if (_fileDv.Profile == 10)
            return $"{_videoInfo}, {_fileDv.BaseLayer} (Windows' Dolby Vision plugin doesn't take profile 10)";
        return DolbyVisionPluginLoaded()
            ? $"Dolby Vision active · {_videoInfo}"
            : $"{_videoInfo}, {_fileDv.BaseLayer} (Dolby Vision plugin not loaded: install Dolby Vision Extensions)";
    }

    private static bool DolbyVisionPluginLoaded()
    {
        try
        {
            foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
                if (m.ModuleName.Contains("DolbyVision", StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch { }
        return false;
    }

    private static string SafeStatus(Func<MediaDecoderStatus> f)
    {
        try { return f().ToString(); } catch (Exception ex) { return ex.GetType().Name; }
    }

    private static string FormatValue(object? v) => v switch
    {
        null => "null",
        byte[] b => Convert.ToHexString(b.Take(64).ToArray()),
        Array a => string.Join(",", a.Cast<object>()),
        _ => v.ToString() ?? "",
    };

    private static string AppTitleWithVersion()
    {
        var v = typeof(MainWindow).Assembly.GetName().Version;
        return v == null ? "DV Player" : $"DV Player (v{v.Major}.{v.Minor}.{v.Build})";
    }

    private static readonly Dictionary<Guid, string> KnownSubtypes = new()
    {
        [new Guid("A2E58EB7-0FA9-48BB-A40C-FA0E156D0645")] = "DTS-HD",
        [new Guid("00002001-0000-0010-8000-00AA00389B71")] = "DTS",
    };

    private static bool IsDts(string codec) => codec.StartsWith("DTS", StringComparison.Ordinal);

    /// <summary>Turns "{64766865-0000-0010-8000-00AA00389B71}" style subtypes into their FourCC.</summary>
    private static string SubtypeName(string subtype)
    {
        if (Guid.TryParse(subtype, out var g))
        {
            if (KnownSubtypes.TryGetValue(g, out var known)) return known;
            var bytes = g.ToByteArray();
            if (bytes.Skip(4).SequenceEqual(new byte[] { 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 }))
            {
                var chars = bytes.Take(4).Select(b => b is >= 32 and < 127 ? (char)b : '?').ToArray();
                return new string(chars);
            }
        }
        return subtype;
    }

    // ------------------------------------------------------------------ audio tracks

    private void ResetTrackLists()
    {
        _updatingUi = true;
        AudioList.Items.Clear();
        AudioList.Items.Add(new Choice("(none)"));
        AudioList.SelectedIndex = 0;
        SubsList.Items.Clear();
        SubsList.Items.Add(new Choice("Off"));
        SubsList.SelectedIndex = 0;
        _updatingUi = false;
    }

    private void RefreshAudioTracks()
    {
        if (_item == null) return;
        _updatingUi = true;
        AudioList.Items.Clear();
        for (int i = 0; i < _item.AudioTracks.Count; i++)
        {
            var t = _item.AudioTracks[i];
            string codec = "";
            try { codec = SubtypeName(t.GetEncodingProperties().Subtype); } catch { }
            string? converted = null;
            if (_remux != null && i < _remux.AudioTrackNumbers.Count)
                _remux.ConversionLabels.TryGetValue(_remux.AudioTrackNumbers[i], out converted);
            string name = Describe(i, t.Label, t.Language, t.Name, converted ?? codec);
            try
            {
                // Windows reports FLAC in MP4 as unsupported, yet decodes it.
                if (converted == null && t.SupportInfo.DecoderStatus is MediaDecoderStatus.UnsupportedSubtype or MediaDecoderStatus.UnsupportedEncoderProperties)
                    name += " (unsupported)";
                else if (IsDts(codec))
                    name += " (no sound: Windows can't decode DTS)"; // reported as supported, but plays silent
            }
            catch { }
            AudioList.Items.Add(new Choice(name, Embedded: i));
            AppLog.Write($"audio {name} decoder={SafeStatus(() => t.SupportInfo.DecoderStatus)}");
        }
        if (AudioList.Items.Count == 0) AudioList.Items.Add(new Choice("(none)"));
        ConvertPanel.Visibility = _remux is { ConvertedTracks.Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        int sel = _item.AudioTracks.SelectedIndex;
        AudioList.SelectedIndex = sel >= 0 && sel < AudioList.Items.Count ? sel : 0;
        _updatingUi = false;
    }

    private void OnAudioSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || _item == null) return;
        if (AudioList.SelectedItem is Choice { Embedded: >= 0 } c)
        {
            AppLog.Write($"audio switch to #{c.Embedded + 1} at {_player.PlaybackSession.Position}");
            _item.AudioTracks.SelectedIndex = c.Embedded;
            UpdateStatus();
        }
    }

    private static string Describe(int index, string? label, string? lang, string? name, string codec)
    {
        var bits = new List<string> { $"#{index + 1}" };
        if (!string.IsNullOrWhiteSpace(name)) bits.Add(name!);
        else if (!string.IsNullOrWhiteSpace(label)) bits.Add(label!);
        if (!string.IsNullOrWhiteSpace(lang)) bits.Add($"[{lang}]");
        if (!string.IsNullOrWhiteSpace(codec) && codec.Length <= 20) bits.Add(codec);
        return string.Join(" ", bits);
    }

    // ------------------------------------------------------------------ subtitle tracks

    private void RefreshSubtitleTracks()
    {
        var current = SubsList.SelectedItem as Choice;
        _updatingUi = true;
        SubsList.Items.Clear();
        SubsList.Items.Add(new Choice("Off"));
        if (_item != null)
        {
            for (int i = 0; i < _item.TimedMetadataTracks.Count; i++)
            {
                var t = _item.TimedMetadataTracks[i];
                AppLog.Write($"timed track #{i} kind={t.TimedMetadataKind} lang={t.Language} label={t.Label} name={t.Name}");
                if (t.TimedMetadataKind is not (TimedMetadataKind.Subtitle or TimedMetadataKind.Caption or TimedMetadataKind.ImageSubtitle))
                    continue;
                string name = Describe(i, t.Label, t.Language, t.Name, "");
                if (t.TimedMetadataKind == TimedMetadataKind.ImageSubtitle) name += " (image)";
                SubsList.Items.Add(new Choice(name, Embedded: i));
            }
        }
        if (_remux != null)
            foreach (var t in _remux.SubtitleTracks)
                SubsList.Items.Add(new Choice(Describe((int)t.Number - 1, null, t.Language, t.Name, "") + (t.IsImage ? " (image)" : ""), Remuxed: t.Number));
        for (int i = 0; i < _externalSubs.Count; i++)
            SubsList.Items.Add(new Choice($"File: {_externalSubs[i].Name}{(_externalSubs[i].IsImage ? " (image)" : "")}", External: i));

        int restore = 0;
        if (current != null)
            for (int i = 0; i < SubsList.Items.Count; i++)
                if (SubsList.Items[i] is Choice c && c.Embedded == current.Embedded && c.External == current.External && c.Remuxed == current.Remuxed) restore = i;
        SubsList.SelectedIndex = restore;
        _updatingUi = false;
    }

    private void OnSubtitleSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi) return;
        ApplySubtitleChoice(SubsList.SelectedItem as Choice);
    }

    private void ClearActiveSubtitles()
    {
        if (_activeTrack != null)
        {
            _activeTrack.CueEntered -= OnCueEntered;
            _activeTrack.CueExited -= OnCueExited;
            _activeTrack = null;
        }
        _activeTrackCueCount = 0;
        _activeRemuxTrack = 0;
        ShowImageSubtitle(null);
        _cues.Clear();
        _images.Clear();
        while (_incomingCues.TryDequeue(out _)) { }
        while (_incomingImages.TryDequeue(out var img)) img.Image?.Dispose();
        while (_exitedImages.TryDequeue(out _)) { }
        TextSubtitle.Text = "";
        TextSubtitleBox.Visibility = Visibility.Collapsed;
    }

    private void ApplySubtitleChoice(Choice? choice)
    {
        ClearActiveSubtitles();
        if (_item != null)
        {
            for (int i = 0; i < _item.TimedMetadataTracks.Count; i++)
            {
                try { _item.TimedMetadataTracks.SetPresentationMode((uint)i, TimedMetadataTrackPresentationMode.Disabled); } catch { }
            }
        }
        if (choice == null) return;

        if (choice.Embedded >= 0 && _item != null && choice.Embedded < _item.TimedMetadataTracks.Count)
        {
            var track = _item.TimedMetadataTracks[choice.Embedded];
            // ApplicationPresented: Windows parses the cues, this app draws them (so the offset can be applied).
            _item.TimedMetadataTracks.SetPresentationMode((uint)choice.Embedded, TimedMetadataTrackPresentationMode.ApplicationPresented);
            track.CueEntered += OnCueEntered;
            track.CueExited += OnCueExited;
            _activeTrack = track;
            HarvestTrackCues();
        }
        else if (choice.External >= 0 && choice.External < _externalSubs.Count)
        {
            var sub = _externalSubs[choice.External];
            foreach (var c in sub.Cues) _cues.Add(c);
            if (sub.Images != null)
                foreach (var c in sub.Images) _images.Add(ToImageSub(c));
        }
        else if (choice.Remuxed > 0)
        {
            // Lines arrive as the remuxer reads the file (a little ahead of playback); show what has been read so far.
            _activeRemuxTrack = choice.Remuxed;
            DrainRemuxCues();
            if (_remuxCues.TryGetValue(choice.Remuxed, out var list))
                foreach (var c in list) _cues.Add(c);
            if (_remuxImages.TryGetValue(choice.Remuxed, out var images))
                foreach (var c in images) _images.Add(ToImageSub(c));
        }
        RenderSubtitles();
    }

    // These run on a media thread: copy what is needed and hand it to the UI thread through queues.
    private void OnCueEntered(TimedMetadataTrack sender, MediaCueEventArgs args)
    {
        if (args.Cue is ImageCue image)
        {
            var sub = ToImageSub(image);
            if (sub != null) _incomingImages.Enqueue(sub);
            return;
        }
        var cue = ToSubCue(args.Cue);
        if (cue != null) _incomingCues.Enqueue(cue);
    }

    private void OnCueExited(TimedMetadataTrack sender, MediaCueEventArgs args)
    {
        if (args.Cue is ImageCue)
            _exitedImages.Enqueue((args.Cue.StartTime, _player.PlaybackSession.Position));
    }

    /// <summary>Copies the visible part of a decoded PGS/VobSub bitmap into a small bitmap of its own.</summary>
    private static ImageSub? ToImageSub(ImageCue cue)
    {
        try
        {
            var src = cue.SoftwareBitmap;
            if (src == null) return null;
            if (src.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || src.BitmapAlphaMode != BitmapAlphaMode.Premultiplied)
                src = SoftwareBitmap.Convert(src, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            int w = src.PixelWidth, h = src.PixelHeight;
            var px = new byte[w * h * 4];
            src.CopyToBuffer(px.AsBuffer());

            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (int y = 0; y < h; y++)
            {
                int row = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    if (px[row + x * 4 + 3] == 0) continue;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    maxY = y;
                }
            }
            var canvas = new SizeInt32(w, h);
            if (maxX < 0) return new ImageSub { Start = cue.StartTime, Canvas = canvas }; // "clear screen"

            var rect = new RectInt32(minX, minY, maxX + 1 - minX, maxY + 1 - minY);
            var crop = new byte[rect.Width * rect.Height * 4];
            for (int y = 0; y < rect.Height; y++)
                Buffer.BlockCopy(px, ((rect.Y + y) * w + rect.X) * 4, crop, y * rect.Width * 4, rect.Width * 4);
            var bmp = SoftwareBitmap.CreateCopyFromBuffer(crop.AsBuffer(), BitmapPixelFormat.Bgra8, rect.Width, rect.Height, BitmapAlphaMode.Premultiplied);
            TimeSpan? end = cue.Duration > TimeSpan.Zero && cue.Duration < TimeSpan.FromHours(1) ? cue.StartTime + cue.Duration : null;
            return new ImageSub { Start = cue.StartTime, End = end, Image = bmp, Source = rect, Canvas = canvas };
        }
        catch (Exception ex)
        {
            AppLog.Write($"image cue failed: {ex.Message}");
            return null;
        }
    }

    private static SubCue? ToSubCue(IMediaCue cue)
    {
        if (cue is not TimedTextCue text) return null;
        var raw = string.Join("\n", text.Lines.Select(l => l.Text));
        var clean = SubtitleParser.CleanTags(raw);
        return clean.Length == 0 ? null : new SubCue(text.StartTime, text.StartTime + text.Duration, clean);
    }

    /// <summary>Pulls cues Windows has already read ahead, so negative offsets work as far as the read-ahead allows.</summary>
    private void HarvestTrackCues()
    {
        if (_activeTrack == null) return;
        try
        {
            var cues = _activeTrack.Cues;
            int count = cues.Count;
            if (count == _activeTrackCueCount) return;
            int start = count > _activeTrackCueCount ? _activeTrackCueCount : 0;
            for (int i = start; i < count; i++)
            {
                var c = ToSubCue(cues[i]);
                if (c != null) _cues.Add(c);
            }
            _activeTrackCueCount = count;
        }
        catch { }
    }

    private static ImageSub ToImageSub(RemuxImageCue c) =>
        new() { Start = c.Start, End = c.End, Canvas = c.Canvas, Source = c.Bounds, Decoder = c.Render };

    private void DrainRemuxCues()
    {
        while (_incomingRemuxImages.TryDequeue(out var item))
        {
            if (!_remuxImages.TryGetValue(item.Track, out var list)) _remuxImages[item.Track] = list = new List<RemuxImageCue>();
            list.Add(item.Cue);
            if (item.Track == _activeRemuxTrack) _images.Add(ToImageSub(item.Cue));
        }
        while (_incomingRemuxCues.TryDequeue(out var item))
        {
            if (!_remuxCues.TryGetValue(item.Track, out var list)) _remuxCues[item.Track] = list = new List<SubCue>();
            list.Add(item.Cue);
            if (item.Track == _activeRemuxTrack) _cues.Add(item.Cue);
        }
    }

    private async void BrowseForSubtitles()
    {
        try
        {
            var path = await PickFileAsync(ExternalSubtitles.Extensions);
            if (path != null) AddExternalSubtitle(path, select: true);
        }
        catch (Exception ex)
        {
            AppLog.Write($"picker failed: {ex.Message}");
        }
    }

    private void AddExternalSubtitle(string path, bool select)
    {
        List<ExternalSubtitle> loaded;
        try
        {
            loaded = ExternalSubtitles.Load(path, VideoFrameRate());
        }
        catch (Exception ex)
        {
            AppLog.Write($"subtitles {path}: {ex.Message}");
            if (select) _ = ShowMessageAsync("Could not read subtitles", ex.Message.Length > 0 ? char.ToUpper(ex.Message[0]) + ex.Message[1..] : ex.Message);
            return;
        }
        loaded.RemoveAll(s => s.Count == 0);
        if (loaded.Count == 0)
        {
            if (select) _ = ShowMessageAsync("No subtitles found", "No subtitle lines were found in that file.");
            return;
        }
        int first = -1;
        foreach (var sub in loaded)
        {
            AppLog.Write($"subtitles {sub.Name}: {sub.Format}, {sub.Count} entries");
            int index = _externalSubs.FindIndex(s => s.Name == sub.Name);
            if (index >= 0) _externalSubs[index] = sub;
            else { _externalSubs.Add(sub); index = _externalSubs.Count - 1; }
            if (first < 0) first = index;
        }

        RefreshSubtitleTracks();
        if (select)
        {
            _updatingUi = true;
            for (int i = 0; i < SubsList.Items.Count; i++)
                if (SubsList.Items[i] is Choice c && c.External == first) { SubsList.SelectedIndex = i; break; }
            _updatingUi = false;
            ApplySubtitleChoice(SubsList.SelectedItem as Choice);
        }
    }

    /// <summary>The video's frame rate (MicroDVD subtitles count frames); 23.976 if not known.</summary>
    private double VideoFrameRate() => KnownFrameRate() ?? 24000 / 1001.0;

    /// <summary>The video's frame rate: from the file (Matroska / MP4 track), else as Windows reports it; null if unknown.</summary>
    private double? KnownFrameRate()
    {
        if (_remux?.Source.Tracks.FirstOrDefault(t => t.Type == Remux.MkvTrack.Video) is { DefaultDurationNs: > 0 } v) return 1e9 / v.DefaultDurationNs;
        try
        {
            if (_item is { VideoTracks.Count: > 0 } && _item.VideoTracks[0].GetEncodingProperties().FrameRate is { Denominator: > 0 } r && r.Numerator > 0)
                return r.Numerator / (double)r.Denominator;
        }
        catch { }
        return null;
    }

    private double Offset => double.IsNaN(OffsetBox.Value) ? 0 : OffsetBox.Value;

    private void NudgeOffset(double delta) =>
        OffsetBox.Value = Math.Round(Math.Clamp(Offset + delta, OffsetBox.Minimum, OffsetBox.Maximum), 1);

    private void RenderSubtitles()
    {
        var t = _player.PlaybackSession.Position - TimeSpan.FromSeconds(Offset);

        string text = _cues.TextAt(t);
        if (TextSubtitle.Text != text) TextSubtitle.Text = text;
        TextSubtitleBox.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var image = _images.At(t);
        ShowImageSubtitle(image is { HasPicture: true } ? image : null);
    }

    private void ShowImageSubtitle(ImageSub? sub)
    {
        if (sub != _shownImage)
        {
            // Pictures drawn on demand are only kept while shown.
            // Not disposed: SetBitmapAsync may still be copying it.
            if (_shownImage is { Decoder: not null } old) old.Image = null;
            _shownImage = sub;
            if (sub is { Image: null, Decoder: not null })
            {
                try { sub.Image = sub.Decoder(); }
                catch (Exception ex) { AppLog.Write($"image subtitle at {sub.Start} failed: {ex.Message}"); }
            }
            if (sub?.Image == null)
            {
                ImageSubtitle.Source = null;
                ImageSubtitle.Visibility = Visibility.Collapsed;
                return;
            }
            var source = new SoftwareBitmapSource();
            _ = source.SetBitmapAsync(sub.Image);
            ImageSubtitle.Source = source;
            ImageSubtitle.Visibility = Visibility.Visible;
        }
        if (sub != null) PlaceImage(sub);
    }

    /// <summary>Height of the control bar where it floats over the video (fullscreen), in DIPs.</summary>
    private double BarOverlap => Bar.Visibility == Visibility.Visible ? Bar.ActualHeight : 0;

    /// <summary>
    /// Maps an image subtitle from its canvas (e.g. 1920×1080) onto the video as shown on screen.
    /// The canvas is scaled to the video's width and centred on it, so it also fits encodes whose black bars
    /// were cropped; the result is then kept inside the visible video area.
    /// </summary>
    private void PlaceImage(ImageSub sub)
    {
        double aw = VideoArea.ActualWidth, ah = VideoArea.ActualHeight;
        if (aw <= 0 || ah <= 0) return;
        var s = _player.PlaybackSession;
        double vw = s.NaturalVideoWidth, vh = s.NaturalVideoHeight;
        if (_fel != null) { vw = _fel.Height * _fel.Aspect; vh = _fel.Height; }
        if (vw <= 0 || vh <= 0) { vw = sub.Canvas.Width; vh = sub.Canvas.Height; }
        double fit = Math.Min(aw / vw, ah / vh);
        double shownW = vw * fit;
        double left = (aw - shownW) / 2, centreY = ah / 2;

        double scale = shownW / sub.Canvas.Width;
        double canvasTop = centreY - sub.Canvas.Height * scale / 2;
        double x = left + sub.Source.X * scale, y = canvasTop + sub.Source.Y * scale;
        double w = sub.Source.Width * scale, h = sub.Source.Height * scale;
        double bottom = ah - BarOverlap, margin = ah * 0.02;
        if (y + h > bottom - margin) y = bottom - margin - h;
        if (y < 0) y = 0;

        Canvas.SetLeft(ImageSubtitle, x);
        Canvas.SetTop(ImageSubtitle, y);
        ImageSubtitle.Width = w;
        ImageSubtitle.Height = h;
    }

    /// <summary>Sizes the text subtitles to the video and keeps them clear of a floating control bar.</summary>
    private void LayoutSubtitles()
    {
        double aw = VideoArea.ActualWidth, ah = VideoArea.ActualHeight;
        if (aw <= 0 || ah <= 0) return;
        TextSubtitle.FontSize = Math.Clamp(ah * 0.042, 16, 72);
        TextSubtitleBox.MaxWidth = aw * 0.9;
        TextSubtitleBox.Margin = new Thickness(0, 0, 0, BarOverlap + ah * 0.04);
        RenderSubtitles();
    }

    private void OnVideoAreaSizeChanged(object sender, SizeChangedEventArgs e) => LayoutSubtitles();

    // ------------------------------------------------------------------ transport

    private void TogglePlay()
    {
        if (_connecting || _opening) return; // a video is on its way (a stream can take a while): not "open a video"
        if (_item == null) { BrowseForMedia(); return; }
        // By what was asked last, not Windows' state: while it opens or buffers, this pauses too.
        _playIntent = !_playIntent;
        if (_bufferWait) SetBuffering(false); // pausing while it buffers: stay paused (the download goes on)
        else if (_playIntent) _player.Play();
        else _player.Pause();
        UpdatePlayButton();
    }

    private void Skip(TimeSpan delta)
    {
        if (_item == null) return;
        var s = _player.PlaybackSession;
        var target = s.Position + delta;
        if (target < TimeSpan.Zero) target = TimeSpan.Zero;
        if (s.NaturalDuration > TimeSpan.Zero && target > s.NaturalDuration) target = s.NaturalDuration - TimeSpan.FromSeconds(1);
        s.Position = target;
        OnUserActivity();
    }

    private void UpdatePlayButton()
    {
        bool playing = _playIntent; // also while it opens or buffers (it goes on by itself)
        ScreenAwake.Set(playing && _player.Source != null);
        string glyph = playing ? "\uF8AE" : "\uF5B0"; // Segoe Fluent Icons: Pause / Play (filled)
        if (PlayIcon.Glyph != glyph)
        {
            PlayIcon.Glyph = glyph;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PlayButton, playing ? "Pause" : "Play");
        }
    }

    // ------------------------------------------------------------------ previous / next video in the folder

    /// <summary>Previous restarts the current video when it has played longer than this, as in most players.</summary>
    private static readonly TimeSpan RestartThreshold = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Previous: back to the start of the video; within the first 3 seconds, the previous video in the folder (or the
    /// start again, at the first one).
    /// </summary>
    private async void PlayPrevious()
    {
        if (_item == null || _path == null) return;
        OnUserActivity();
        var session = _player.PlaybackSession;
        if (session.Position > RestartThreshold) { session.Position = TimeSpan.Zero; RenderSubtitles(); return; }
        string? previous = await NeighbourVideoAsync(-1);
        if (previous != null) OpenMedia(previous);
        else { session.Position = TimeSpan.Zero; RenderSubtitles(); }
    }

    /// <summary>Next: the next video in the folder; nothing after the last one.</summary>
    private async void PlayNext()
    {
        if (_item == null || _path == null) return;
        OnUserActivity();
        string? next = await NeighbourVideoAsync(1);
        if (next != null) OpenMedia(next);
        else NextButton.IsEnabled = false;
    }

    /// <summary>Previous works whenever a video is open; Next only when the folder has a video after this one.</summary>
    private async void UpdateFolderButtons()
    {
        string? path = _path;
        PreviousButton.IsEnabled = path != null;
        NextButton.IsEnabled = false;
        if (path == null) return;
        string? next = await NeighbourVideoAsync(1);
        if (_path == path) NextButton.IsEnabled = next != null;
    }

    /// <summary>
    /// The video before (step −1) or after (step 1) the open one in its folder, in File Explorer's order (numbers in
    /// names sorted by value, so "Episode 2" comes before "Episode 10"). The folder is read again each time, so
    /// files added or removed meanwhile count; reading it runs in the background (it may be a network folder).
    /// </summary>
    private async Task<string?> NeighbourVideoAsync(int step)
    {
        string? path = _path;
        if (path == null || MediaPath.IsUrl(path)) return null; // a streamed video has no folder
        try
        {
            return await Task.Run(() =>
            {
                var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
                var names = dir.EnumerateFiles()
                    .Where(f => (f.Attributes & (System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System)) == 0
                                && VideoExtensions.Contains(f.Extension.ToLowerInvariant()))
                    .Select(f => f.Name)
                    .ToList();
                names.Sort(NativeMethods.StrCmpLogicalW);
                string current = Path.GetFileName(path);
                // Where the open file is, or would be if it was renamed or deleted meanwhile.
                int at = names.FindIndex(n => string.Equals(n, current, StringComparison.OrdinalIgnoreCase));
                int index = at >= 0 ? at + step
                          : step > 0 ? names.FindIndex(n => NativeMethods.StrCmpLogicalW(n, current) > 0)
                          : names.FindLastIndex(n => NativeMethods.StrCmpLogicalW(n, current) < 0);
                return index >= 0 && index < names.Count ? Path.Combine(dir.FullName, names[index]) : null;
            });
        }
        catch (Exception ex)
        {
            AppLog.Write($"folder not readable: {ex.Message}");
            return null;
        }
    }

    private void OnTick()
    {
        var s = _player.PlaybackSession;
        var pos = s.Position;
        var dur = s.NaturalDuration;
        if (!_seekDragging && dur > TimeSpan.Zero)
        {
            _settingSeek = true;
            if (SeekSlider.Maximum != dur.TotalSeconds) SeekSlider.Maximum = dur.TotalSeconds;
            SeekSlider.Value = Math.Min(pos.TotalSeconds, dur.TotalSeconds);
            _settingSeek = false;
        }
        PositionText.Text = Fmt(pos);
        DurationText.Text = Fmt(dur);
        _windowsWaiting = WindowsWaiting();
        if (_stream != null) { if (++_streamTick % 6 == 0) UpdateStreaming(); } // about 4 times a second
        else if (!_connecting) ShowLoading(_windowsWaiting); // a file on this computer (or a network drive)

        while (_incomingCues.TryDequeue(out var cue)) _cues.Add(cue);
        while (_incomingImages.TryDequeue(out var img)) _images.Add(img);
        while (_exitedImages.TryDequeue(out var ex)) _images.SetEnd(ex.Start, ex.End);
        DrainRemuxCues();
        HarvestTrackCues();
        RenderSubtitles();

        // Poll the real cursor position: pointer-move events also arrive when nothing moved (hiding the cursor or
        // the bar makes Windows send one), which would bring the bar straight back.
        if (NativeMethods.GetCursorPos(out var cursor) && (cursor.X != _lastCursorPos.X || cursor.Y != _lastCursorPos.Y))
        {
            _lastCursorPos = cursor;
            if (_windowActive && PointerOverContent(cursor)) OnUserActivity();
        }

        if (_fullscreen && _windowActive) UpdateTopBar(cursor);

        if (Bar.Visibility == Visibility.Visible && (DateTime.UtcNow - _lastActivity).TotalSeconds > 3
            && TopBar.Visibility != Visibility.Visible && !PointerOverBar(cursor)
            && !_seekDragging && _openFlyouts == 0 && !_dialogOpen
            && s.PlaybackState == MediaPlaybackState.Playing)
        {
            Bar.Visibility = Visibility.Collapsed;
            FocusVideo();
            LayoutSubtitles();
            // Hide the pointer once the bar has slid out, if it is still over the window and nothing moved.
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
            {
                await Task.Delay(220);
                if (Bar.Visibility != Visibility.Visible && _windowActive && NativeMethods.GetCursorPos(out var c) && PointerOverContent(c))
                    SetCursorVisible(false);
            });
        }
    }

    private static string Fmt(TimeSpan t) => $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";

    private void OnUserActivity()
    {
        _lastActivity = DateTime.UtcNow;
        SetCursorVisible(true);
        if (Bar.Visibility != Visibility.Visible)
        {
            Bar.Visibility = Visibility.Visible;
            LayoutSubtitles();
        }
    }

    private void ToggleFullscreen()
    {
        // Windows animates the window leaving the maximized state (a zoom out) on the way to fullscreen; switch
        // without window animations, and turn them back on afterwards (for minimize / maximize).
        SetWindowTransitions(false);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () => { await Task.Delay(500); SetWindowTransitions(true); });
        _fullscreen = !_fullscreen;
        if (_fullscreen)
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            FullscreenIcon.Glyph = "\uE73F"; // BackToWindow
            _lastActivity = DateTime.UtcNow;
            MatchRefreshRate();
        }
        else
        {
            AppWindow.SetPresenter(_windowedPresenter);
            FullscreenIcon.Glyph = "\uE740"; // FullScreen
            Task.Run(DisplayRefresh.Restore);
            Bar.Visibility = Visibility.Visible;
            TopBar.Visibility = Visibility.Collapsed;
            SetCursorVisible(true);
        }
        AppLog.Write($"fullscreen={_fullscreen} size={AppWindow.Size.Width}x{AppWindow.Size.Height} dpi={NativeMethods.GetDpiForWindow(_hwnd)}");
        LayoutSubtitles();
    }

    /// <summary>
    /// WinUI sets the pointer over its content itself (classic ShowCursor / SetCursor calls are overridden), so the
    /// pointer is hidden the WinUI way: the content's cursor becomes a fully transparent one. The system title bar is
    /// not WinUI content, so the pointer stays visible there.
    /// </summary>
    private void SetCursorVisible(bool visible)
    {
        if (visible == !_cursorHidden) return;
        _cursorHidden = !visible;
        try
        {
            ProtectedCursorProperty.SetValue(Root, visible ? null : (_blankCursor ??= CreateBlankCursor()));
            AppLog.Write($"pointer {(visible ? "shown" : "hidden")}");
        }
        catch (Exception ex)
        {
            AppLog.Write($"pointer could not be {(visible ? "shown" : "hidden")}: {ex.Message}");
        }
    }

    private Microsoft.UI.Input.InputCursor? _blankCursor;

    private static readonly System.Reflection.PropertyInfo ProtectedCursorProperty =
        typeof(UIElement).GetProperty("ProtectedCursor", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

    private delegate int CreateFromHCursorFn(IntPtr self, IntPtr cursor, out IntPtr result);

    /// <summary>A 32×32 cursor with every pixel transparent, wrapped for WinUI (IInputCursorStaticsInterop).</summary>
    private static Microsoft.UI.Input.InputCursor CreateBlankCursor()
    {
        var and = Enumerable.Repeat((byte)0xFF, 32 * 32 / 8).ToArray(); // keep the screen
        var xor = new byte[32 * 32 / 8];                                 // change nothing
        IntPtr hcursor = NativeMethods.CreateCursor(NativeMethods.GetModuleHandle(null), 0, 0, 32, 32, and, xor);
        if (hcursor == IntPtr.Zero) throw new InvalidOperationException("CreateCursor failed");
        var statics = WinRT.ActivationFactory.Get("Microsoft.UI.Input.InputCursor", new Guid("ac6f5065-90c4-46ce-beb7-05e138e54117"));
        IntPtr self = statics.ThisPtr;
        IntPtr method = Marshal.ReadIntPtr(Marshal.ReadIntPtr(self), 6 * IntPtr.Size); // after IUnknown and IInspectable
        var create = Marshal.GetDelegateForFunctionPointer<CreateFromHCursorFn>(method);
        Marshal.ThrowExceptionForHR(create(self, hcursor, out IntPtr result));
        try { return Microsoft.UI.Input.InputCursor.FromAbi(result); }
        finally { Marshal.Release(result); }
    }

    /// <summary>
    /// True if the pointer is over the window's content (the video and the control bar), not over the system title bar
    /// or the fullscreen title bar.
    /// </summary>
    private bool PointerOverContent(NativeMethods.POINT p)
    {
        var client = p;
        NativeMethods.ScreenToClient(_hwnd, ref client);
        NativeMethods.GetClientRect(_hwnd, out var rect);
        if (client.X < 0 || client.Y < 0 || client.X >= rect.Right || client.Y >= rect.Bottom) return false;
        if (TopBar.Visibility == Visibility.Visible && Root.XamlRoot != null && client.Y < TopBar.ActualHeight * Root.XamlRoot.RasterizationScale) return false;
        return true;
    }

    /// <summary>True if the pointer rests on the visible control bar (it stays while the pointer is on it).</summary>
    private bool PointerOverBar(NativeMethods.POINT p)
    {
        if (Bar.Visibility != Visibility.Visible || Root.XamlRoot == null || !PointerOverContent(p)) return false;
        double scale = Root.XamlRoot.RasterizationScale;
        var client = p;
        NativeMethods.ScreenToClient(_hwnd, ref client);
        var top = Bar.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point(0, 0));
        return client.Y / scale >= top.Y;
    }

    private void SetWindowTransitions(bool on)
    {
        int disabled = on ? 0 : 1;
        NativeMethods.DwmSetWindowAttribute(_hwnd, 3 /* DWMWA_TRANSITIONS_FORCEDISABLED */, ref disabled, sizeof(int));
    }

    /// <summary>
    /// Bars slide in and out when they are shown and hidden: the title bar from the top edge, the control bar from
    /// the bottom edge. The distance follows the bar's height.
    /// </summary>
    private static void SetSlideAnimations(FrameworkElement bar, bool fromTop)
    {
        void Apply()
        {
            var compositor = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(bar).Compositor;
            float h = (float)Math.Max(bar.ActualHeight, 40) + 2;
            var offscreen = new System.Numerics.Vector3(0, fromTop ? -h : h, 0);
            var show = compositor.CreateVector3KeyFrameAnimation();
            show.Target = "Translation";
            show.InsertKeyFrame(0, offscreen);
            show.InsertKeyFrame(1, System.Numerics.Vector3.Zero, compositor.CreateCubicBezierEasingFunction(new(0.1f, 0.9f), new(0.2f, 1f)));
            show.Duration = TimeSpan.FromMilliseconds(250);
            var hide = compositor.CreateVector3KeyFrameAnimation();
            hide.Target = "Translation";
            hide.InsertKeyFrame(0, System.Numerics.Vector3.Zero);
            hide.InsertKeyFrame(1, offscreen, compositor.CreateCubicBezierEasingFunction(new(0.7f, 0f), new(1f, 0.5f)));
            hide.Duration = TimeSpan.FromMilliseconds(200);
            Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetImplicitShowAnimation(bar, show);
            Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetImplicitHideAnimation(bar, hide);
        }
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(bar, true);
        Apply();
        bar.SizeChanged += (_, e) => { if (e.NewSize.Height > 0 && e.NewSize.Height != e.PreviousSize.Height) Apply(); };
    }

    /// <summary>
    /// Fullscreen title bar: shown when the pointer touches the top edge of the window, hidden when it moves below the
    /// bar (like Windows Media Player).
    /// </summary>
    private void UpdateTopBar(NativeMethods.POINT cursor)
    {
        double scale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
        var pos = AppWindow.Position;
        var size = AppWindow.Size;
        bool inside = cursor.X >= pos.X && cursor.X < pos.X + size.Width && cursor.Y >= pos.Y && cursor.Y < pos.Y + size.Height;
        int y = cursor.Y - pos.Y;
        if (TopBar.Visibility != Visibility.Visible)
        {
            if (inside && y <= 1)
            {
                TopBarTitle.Text = Title;
                TopBar.Visibility = Visibility.Visible;
                SetCursorVisible(true);
            }
        }
        else if (!inside || y > (TopBar.ActualHeight + 8) * scale)
        {
            TopBar.Visibility = Visibility.Collapsed;
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        TopBar.Visibility = Visibility.Collapsed;
        NativeMethods.ShowWindow(_hwnd, 6); // SW_MINIMIZE; restoring it from the taskbar returns to fullscreen
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    // ------------------------------------------------------------------ HDR display

    private static readonly Guid TransferFunctionAttribute = new("5fb0fce9-be5c-4935-a811-ec838f8eed93"); // MF_MT_TRANSFER_FUNCTION

    /// <summary>
    /// Once per opened file: if the video is HDR (Dolby Vision, HDR10, HDR10+, HLG) and the display it is on supports
    /// HDR but has it off, say so and offer to turn it on. Called when the video format and the Dolby Vision probe are
    /// known (whichever comes later decides).
    /// </summary>
    private async void OfferHdr()
    {
        if (_fileInfo.Length == 0 || _videoInfo.Length == 0) return; // wait for both the probe and the video format
        string? kind = _fileDv != null ? "Dolby Vision" : _hdrKind;
        if (_hdrOffered || kind == null || _dialogOpen || Root.XamlRoot == null) return;
        var state = HdrDisplay.StateForWindow(_hwnd);
        AppLog.Write($"HDR content: {kind}; display: {(state is { } st ? $"HDR supported={st.Supported} on={st.Enabled}" : "unknown")}");
        if (state is not { Supported: true, Enabled: false }) return;
        _hdrOffered = true;
        _dialogOpen = true;
        ContentDialogResult result;
        try
        {
            var dialog = new ContentDialog
            {
                Title = "HDR is turned off",
                Content = new TextBlock
                {
                    Text = $"This video is {kind}, but HDR is turned off for this display, so Windows shows it converted to SDR: " +
                           "highlights and colours are muted.\n\nTurn HDR on to see it as intended. The screen goes black for a " +
                           "moment while the display switches; playback pauses meanwhile. You can turn HDR off again in " +
                           "Settings > System > Display.",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "Enable HDR",
                CloseButtonText = "Dismiss",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Root.XamlRoot,
            };
            result = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write($"HDR dialog failed: {ex.Message}");
            return;
        }
        finally
        {
            _dialogOpen = false;
        }
        AppLog.Write($"HDR dialog: {result}");
        if (result == ContentDialogResult.Primary) await EnableHdrAsync();
        FocusVideo();
    }

    /// <summary>Turns HDR on with playback paused (the display mode change is less of a strain on a still picture).</summary>
    private async Task EnableHdrAsync()
    {
        bool playing = _playIntent;
        _playIntent = false;
        _player.Pause();
        UpdatePlayButton();
        await Task.Delay(300);
        bool ok = await Task.Run(() => HdrDisplay.EnableForWindow(_hwnd));
        await Task.Delay(1500); // let the display settle before the video moves again
        if (playing && !_playIntent) { _playIntent = true; _player.Play(); }
        UpdatePlayButton();
        if (!ok)
            await ShowMessageAsync("Could not turn HDR on", "Windows did not switch this display to HDR. You can turn it on in Settings > System > Display > Use HDR.");
    }

    // ------------------------------------------------------------------ info dialog

    /// <summary>Three columns: what the file contains, what DV Player changes, and what is playing now.</summary>
    private async Task ShowInfoAsync()
    {
        if (_dialogOpen || Root.XamlRoot == null) return;
        if (_path == null) { await ShowMessageAsync("No file open", "Open a video to see its details."); return; }
        _dialogOpen = true;
        using var scanCancel = new CancellationTokenSource(); // the brightness scan reads only while the dialog is open
        BrightnessGraph? graph = null;
        try
        {
            string path = _path;
            var playback = PlaybackInfo();      // now, before anything changes
            var transformations = TransformationInfo();
            var detailsTask = Task.Run(() => FileInfoSections(path));
            var scan = await BrightnessScanAsync(path);
            var details = await detailsTask;
            details.AddRange(ExternalSubtitleInfo());
            if (_item != null && details.Count == 1) details.AddRange(WindowsStreamInfo());

            // Three columns side by side; in a narrow window, one under the other. Above them, for a Dolby Vision
            // file, the graph of its brightness, across the whole width.
            double width = Math.Min(1500, Math.Max(360, Root.ActualWidth - 80));
            bool stacked = width < 760;
            var grid = new Grid { ColumnSpacing = 28, RowSpacing = 24, Width = width - 64 };
            var columns = new[] { ("File Details", details), ("Transformations", transformations), ("Playback", playback) };
            int firstRow = 0;
            if (scan != null)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                double? displayNits = _fel is { Hdr: true } fel ? fel.DisplayNits : HdrDisplay.HdrPeakNits(_hwnd);
                graph = new BrightnessGraph(scan, () => _player.PlaybackSession.Position, displayNits);
                Grid.SetColumnSpan(graph, stacked ? 1 : columns.Length);
                grid.Children.Add(graph);
                firstRow = 1;
                if (!scan.Done && !scan.Streamed) _brightnessRun = Task.Run(() => scan.Run(scanCancel.Token));
            }
            if (!stacked) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < columns.Length; i++)
            {
                if (stacked) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                else grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var column = InfoColumn(columns[i].Item1, columns[i].Item2);
                if (stacked) Grid.SetRow(column, firstRow + i); else { Grid.SetColumn(column, i); Grid.SetRow(column, firstRow); }
                grid.Children.Add(column);
            }
            var dialog = new ContentDialog
            {
                Title = Path.GetFileName(path),
                Content = new ScrollViewer { Content = grid, MaxHeight = Math.Max(300, Root.ActualHeight - 220), Padding = new Thickness(0, 0, 16, 0) },
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Root.XamlRoot,
            };
            dialog.Resources["ContentDialogMaxWidth"] = width;
            dialog.Resources["ContentDialogMaxHeight"] = Root.ActualHeight;
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write($"info dialog failed: {ex}");
        }
        finally
        {
            scanCancel.Cancel();
            graph?.Stop();
            _dialogOpen = false;
            FocusVideo();
        }
    }

    /// <summary>
    /// The brightness scan of the file, opened the first time the dialog shows it (null if it has no Dolby Vision
    /// metadata to graph). A run stopped by the dialog closing is waited for, so that the next one goes on from it.
    /// </summary>
    private async Task<BrightnessScan?> BrightnessScanAsync(string path)
    {
        // A streamed video's scan runs during playback, from what has been downloaded (StartStreamScan).
        if (MediaPath.IsUrl(path)) return _streamScanPath == path && _streamScanOpen != null ? await _streamScanOpen : null;
        if (_brightnessPath != path)
        {
            _brightness?.Dispose();
            _brightness = await Task.Run(() => BrightnessScan.Open(path));
            _brightnessPath = path;
            if (_path != path) { _brightness?.Dispose(); _brightness = null; _brightnessPath = null; return null; }
        }
        await _brightnessRun;
        return _brightness;
    }

    private static StackPanel InfoColumn(string title, List<InfoSection> sections)
    {
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"], Margin = new Thickness(0, 0, 0, 4) });
        if (sections.Count == 0)
            panel.Children.Add(new TextBlock { Text = "Nothing", Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
        foreach (var section in sections)
        {
            panel.Children.Add(new TextBlock
            {
                Text = section.Title, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                Margin = new Thickness(0, 12, 0, 2), TextWrapping = TextWrapping.Wrap,
            });
            foreach (var (key, value) in section.Rows)
            {
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
                var k = new TextBlock { Text = key, TextWrapping = TextWrapping.Wrap, Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"], IsTextSelectionEnabled = true };
                var v = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
                Grid.SetColumn(v, 1);
                row.Children.Add(k);
                row.Children.Add(v);
                panel.Children.Add(row);
            }
        }
        return panel;
    }

    /// <summary>
    /// The file's container and streams: from the remuxer if it is reading the file, otherwise read now (MKV / MP4
    /// headers and the first cluster; other containers only get the general facts).
    /// </summary>
    private List<InfoSection> FileInfoSections(string path)
    {
        if (_remux is { } remux) return MediaInfo.FileDetails(path, remux.Source, remux.Hdr10Plus);
        IRemuxSource? source = null;
        try
        {
            string ext = MediaPath.Extension(path);
            if (ext is ".mkv" or ".mk3d" or ".webm") source = MkvFile.Open(path);
            else if (MkvToMp4Stream.IsMp4(path)) source = Mp4File.Open(path);
            bool hdr10Plus = false;
            if (source?.Tracks.FirstOrDefault(t => t.Type == Remux.MkvTrack.Video) is { CodecId: "V_MPEGH/ISO/HEVC" } video && source.Clusters.Count > 0)
            {
                int lengthSize = video.CodecPrivate is { Length: > 21 } c ? (c[21] & 3) + 1 : 4;
                hdr10Plus = source.ReadFrames(0).Where(f => f.Track == video.Number).Take(48).Any(f => MediaInfo.HasHdr10Plus(f.Data, lengthSize));
            }
            return MediaInfo.FileDetails(path, source, hdr10Plus);
        }
        catch (Exception ex)
        {
            AppLog.Write($"info: could not read the file's structure: {ex.Message}");
            var sections = MediaInfo.FileDetails(path, null, false);
            sections[0].Add("Streams", $"could not be read by DV Player ({ex.Message})");
            return sections;
        }
        finally
        {
            if (source != _remux?.Source) source?.Dispose();
        }
    }

    private List<InfoSection> ExternalSubtitleInfo()
    {
        var list = new List<InfoSection>();
        for (int i = 0; i < _externalSubs.Count; i++)
            list.Add(new InfoSection($"External subtitles {i + 1}")
                .Add("File", _externalSubs[i].Name)
                .Add("Format", _externalSubs[i].Format)
                .Add(_externalSubs[i].IsImage ? "Pictures" : "Lines", _externalSubs[i].Count.ToString("N0")));
        return list;
    }

    /// <summary>For containers DV Player doesn't read: the streams as Windows lists them.</summary>
    private List<InfoSection> WindowsStreamInfo()
    {
        var list = new List<InfoSection>();
        if (_item == null) return list;
        for (int i = 0; i < _item.VideoTracks.Count; i++)
        {
            var s = new InfoSection($"Video {i + 1} (as Windows reports it)");
            try
            {
                var p = _item.VideoTracks[i].GetEncodingProperties();
                s.Add("Format", SubtypeName(p.Subtype)).Add("Resolution", $"{p.Width} × {p.Height}");
                if (p.FrameRate.Denominator > 0) s.Add("Frame rate", $"{p.FrameRate.Numerator / (double)p.FrameRate.Denominator:0.###} fps");
                if (p.Bitrate > 0) s.Add("Bitrate", MediaInfo.Rate(p.Bitrate));
            }
            catch { }
            list.Add(s);
        }
        for (int i = 0; i < _item.AudioTracks.Count; i++)
        {
            var t = _item.AudioTracks[i];
            var s = new InfoSection($"Audio {i + 1} (as Windows reports it)").Add("Title", t.Name).Add("Language", MediaInfo.Language(t.Language));
            try
            {
                var p = t.GetEncodingProperties();
                s.Add("Format", SubtypeName(p.Subtype)).Add("Channels", $"{p.ChannelCount} ({MediaInfo.ChannelLayout((int)p.ChannelCount)})")
                 .Add("Sample rate", $"{p.SampleRate / 1000.0:0.###} kHz");
                if (p.Bitrate > 0) s.Add("Bitrate", MediaInfo.Rate(p.Bitrate));
            }
            catch { }
            list.Add(s);
        }
        for (int i = 0; i < _item.TimedMetadataTracks.Count; i++)
        {
            var t = _item.TimedMetadataTracks[i];
            list.Add(new InfoSection($"Subtitles {i + 1} (as Windows reports it)").Add("Title", t.Label).Add("Language", MediaInfo.Language(t.Language)).Add("Kind", t.TimedMetadataKind.ToString()));
        }
        return list;
    }

    private List<InfoSection> TransformationInfo()
    {
        var list = _remux?.Transformations() ?? new List<InfoSection>
        {
            new InfoSection("Container").Add("Conversion", "none: Windows reads the file directly").Add("Why", _directReason),
            new InfoSection("Video").Add("Frames", "decoded by Windows as stored in the file"),
            new InfoSection("Audio").Add("Tracks", "decoded by Windows as stored in the file"),
        };
        var subs = new InfoSection("Subtitle display (DV Player)");
        if (_remux == null && _item?.TimedMetadataTracks.Count > 0)
            subs.Add("Embedded subtitles", "Windows parses them; DV Player draws them over the video");
        if (_externalSubs.Count > 0) subs.Add("External files", $"{_externalSubs.Count} parsed by DV Player");
        subs.Add("Drawing", "by DV Player over the video (not by Windows), so an offset can be applied; text on a translucent box");
        subs.Add("Offset", Offset == 0 ? "none" : $"{Offset:+0.0;-0.0} s");
        list.Add(subs);
        return list;
    }

    /// <summary>What is playing right now: the video, its HDR / Dolby Vision handling, the audio and the subtitles.</summary>
    private List<InfoSection> PlaybackInfo()
    {
        var list = new List<InfoSection>();
        var session = _player.PlaybackSession;
        if (_stream is { } stream)
        {
            var st = new InfoSection("Streaming");
            st.Add("From", MediaPath.ForLog(stream.Url));
            if (_remux is { } remux)
            {
                var ahead = remux.BufferedUntil(session.Position) - session.Position;
                st.Add("Downloaded ahead", ahead > TimeSpan.Zero ? MediaInfo.Time(ahead.TotalSeconds) : "nothing yet");
                st.Add("Download speed", $"{stream.BytesPerSecond * 8 / 1e6:0.0} Mbit/s now");
                st.Add("Reading ahead", $"up to {MediaInfo.Bytes(stream.AheadBytes)} after the playback position, also while paused (DVPLAYER_STREAM_BUFFER_MB)");
            }
            else st.Add("Read by", "Windows, directly (not an MKV or MP4 file DV Player can read)");
            list.Add(st);
        }
        var v = new InfoSection("Video");
        v.Add("State", $"{session.PlaybackState}, {MediaInfo.Time(session.Position.TotalSeconds)} of {MediaInfo.Time(session.NaturalDuration.TotalSeconds)}");
        v.Add("Read from", _fel != null ? $"the {_remux?.Container} file, by DV Player (the in-memory MP4 Windows plays has only the audio)"
                         : _remux != null ? $"the in-memory MP4 DV Player builds from the {_remux.Container} file" : "the file, by Windows directly");
        if (_fel is { DolbyVision: false } h10)
        {
            v.Add("Resolution", $"{h10.Width} × {h10.Height}");
            v.Add("Decoder", $"{h10.Decoder}, Direct3D 11");
            v.Add("Output", (h10.Hdr ? $"HDR10 swap chain (PQ, BT.2020), display peak {h10.DisplayNits:0} nits" : "SDR swap chain (Windows HDR is off)") +
                            $"; tone mapping now: {h10.ToneMapping}");
            if (h10.CurrentHdr10Plus is { } scene) v.Add("HDR10+ scene", scene.ToString());
            v.Add("Pictures", h10.Statistics);
        }
        else if (_fel is { } fel)
        {
            v.Add("Resolution", $"{fel.Width} × {fel.Height}");
            if (fel.Profile == 10)
            {
                v.Add("Decoder", $"{fel.Decoder}, Direct3D 11");
                v.Add("Composer", "DV Player, on the GPU: polynomial and MMR mapping of the base layer, as ETSI GS CCM 001 defines, into 12-bit PQ BT.2020");
            }
            else
            {
                v.Add("Decoders", $"{fel.Decoder}, one for the base layer and one for the enhancement layer, on one Direct3D 11 device");
                v.Add("Composer", "DV Player, on the GPU: polynomial and MMR mapping of the base layer, enhancement layer up-sampled and " +
                                  "inverse-quantized (NLQ), as ETSI GS CCM 001 defines, into 12-bit PQ BT.2020");
            }
            v.Add("Output", fel.Hdr ? $"HDR10 swap chain (PQ, BT.2020); tone mapped (BT.2390) above the display's {fel.DisplayNits:0} nits"
                                    : "SDR swap chain (Windows HDR is off): tone mapped by DV Player");
            v.Add("Pictures", fel.Statistics);
        }
        if (_item is { VideoTracks.Count: > 0 })
        {
            var t = _item.VideoTracks[0];
            try
            {
                var p = t.GetEncodingProperties();
                v.Add("Format", $"{SubtypeName(p.Subtype)}{(p.ProfileId == 2 ? " Main 10" : p.ProfileId == 1 ? " Main" : "")}");
                v.Add("Resolution", $"{p.Width} × {p.Height} (shown as {session.NaturalVideoWidth} × {session.NaturalVideoHeight})");
                if (p.FrameRate.Denominator > 0) v.Add("Frame rate", $"{p.FrameRate.Numerator / (double)p.FrameRate.Denominator:0.###} fps");
                if (p.Bitrate > 0) v.Add("Bitrate", MediaInfo.Rate(p.Bitrate));
                v.Add("Transfer", _hdrKind != null ? $"PQ / HLG ({_hdrKind})" : "SDR or not reported");
            }
            catch { }
            v.Add("Decoder", SafeStatus(() => t.SupportInfo.DecoderStatus) + " (Windows' HEVC / AVC / AV1 decoder, hardware-accelerated when available)");
        }
        v.Add("Refresh rate", !_matchRefresh ? "the desktop's (matching is off)"
                            : _fullscreen ? DisplayRefresh.State : "the desktop's (matched to the video in full screen)");
        list.Add(v);

        var hdr = new InfoSection("HDR and Dolby Vision");
        if (_fileDv != null)
        {
            bool mp4 = MkvToMp4Stream.IsMp4(_path ?? "") || _remux != null;
            bool plugin = DolbyVisionPluginLoaded();
            byte[]? used = _remux?.OutputDvConfig;
            int profile = used is { Length: >= 5 } u ? u[2] >> 1 : _fileDv.Profile;
            int compat = used is { Length: >= 5 } u2 ? u2[4] >> 4 : _fileDv.Compatibility;
            int level = used is { Length: >= 5 } u3 ? ((u3[2] & 1) << 5) | (u3[3] >> 3) : _fileDv.Level;
            bool active = mp4 && plugin && !(profile == 7 && _remux == null) && profile != 10;
            hdr.Add("Dolby Vision", _fel != null ? "composed by DV Player" : active ? "active" : "not applied");
            if (_fel != null)
                hdr.Add("Profile", $"{MediaInfo.DvProfileName(profile, compat)}{(profile == 7 ? $" ({_remux?.EnhancementLayer ?? "enhancement layer"})" : "")}, level {level}")
                   .Add("Display management", "DV Player's own: the composed picture is shown as HDR10, tone mapped with the RPU's brightness metadata (level 1, level 6); Windows' Dolby Vision plugin is not used");
            else if (active)
            {
                hdr.Add("Applied by", "Windows' Dolby Vision plugin (Dolby Vision Extensions), which reads the RPU in every frame");
                hdr.Add("Profile used", $"{MediaInfo.DvProfileName(profile, compat)}, level {level}" + (_remux?.DolbyVisionConversion is { } c ? $" (converted from {c})" : ""));
                hdr.Add("Base layer", compat == 0 ? "none (Dolby Vision only)" : $"{_fileDv.BaseLayer}, shaped by the Dolby Vision metadata");
            }
            else
                hdr.Add("Why not", profile == 10 ? (_felError ?? "Windows' Dolby Vision plugin takes only profiles 5, 8 and 9, and DV Player can't render this profile 10 file " +
                                                    (compat == 0 ? "(no compatible base layer: its IPT signal is not supported)" : "(it needs an audio track and libdovi)"))
                                 : !mp4 ? "Windows applies Dolby Vision only to MP4; this file is played directly"
                                 : !plugin ? "Windows' Dolby Vision plugin is not loaded (install Dolby Vision Extensions)"
                                 : "profile 7 can't be shown by Windows and was not converted")
                   .Add("Shown instead", _fileDv.BaseLayer);
        }
        else hdr.Add("Dolby Vision", "none in this file");
        if (_fel is { DolbyVision: false })
            hdr.Add("HDR video", "HDR10+: DV Player tone maps each scene with its own HDR10+ metadata (SMPTE ST 2094-40) when the scene is brighter than the display")
               .Add("Tone mapping now", _fel.ToneMapping);
        else if (_hdrKind != null) hdr.Add("HDR video", _hdrKind + (_remux?.Hdr10Plus == true ? " (the file also carries HDR10+ metadata; Windows uses the static HDR10 metadata)" : ""));
        var display = HdrDisplay.StateForWindow(_hwnd);
        hdr.Add("Display", display switch
        {
            { Supported: true, Enabled: true } => "HDR on: the video is shown in HDR",
            { Supported: true, Enabled: false } => "HDR off: Windows tone-maps HDR video to SDR (turn on Use HDR in Settings > Display)",
            { Supported: false } => "not HDR-capable: Windows tone-maps HDR video to SDR",
            _ => "unknown",
        });
        list.Add(hdr);

        var a = new InfoSection("Audio");
        int sel = _item?.AudioTracks.SelectedIndex ?? -1;
        if (_item != null && sel >= 0 && sel < _item.AudioTracks.Count)
        {
            var t = _item.AudioTracks[sel];
            a.Add("Track", (AudioList.SelectedItem as Choice)?.Text);
            a.Add("Language", MediaInfo.Language(t.Language));
            try
            {
                var p = t.GetEncodingProperties();
                a.Add("Format decoded", SubtypeName(p.Subtype));
                a.Add("Channels", $"{p.ChannelCount} ({MediaInfo.ChannelLayout((int)p.ChannelCount)})");
                a.Add("Sample rate", $"{p.SampleRate / 1000.0:0.###} kHz" + (p.BitsPerSample > 0 ? $", {p.BitsPerSample} bit" : ""));
                if (p.Bitrate > 0) a.Add("Bitrate", MediaInfo.Rate(p.Bitrate));
            }
            catch { }
            if (_remux != null && sel < _remux.AudioTrackNumbers.Count && _remux.ConversionLabels.TryGetValue(_remux.AudioTrackNumbers[sel], out var label))
                a.Add("Source", $"{label}: converted by DV Player while playing");
            else a.Add("Source", "as stored in the file");
            a.Add("Decoder", SafeStatus(() => t.SupportInfo.DecoderStatus));
            a.Add("Volume", _player.IsMuted ? "muted" : $"{_player.Volume * 100:0} %");
        }
        else a.Add("Track", "none");
        list.Add(a);

        var s = new InfoSection("Subtitles");
        var choice = SubsList.SelectedItem as Choice;
        if (choice == null || (choice.Embedded < 0 && choice.External < 0 && choice.Remuxed == 0)) s.Add("Track", "off");
        else
        {
            s.Add("Track", choice.Text);
            if (choice.Remuxed > 0 && _remux?.SubtitleTracks.FirstOrDefault(t => t.Number == choice.Remuxed) is { } rt)
            {
                s.Add("Format", MediaInfo.CodecName(rt.CodecId)).Add("Language", MediaInfo.Language(rt.Language)).Add("Title", rt.Name);
                s.Add("Read by", rt.IsImage ? "DV Player (pictures decoded when shown)" : "DV Player, from the remuxed file");
                s.Add(rt.IsImage ? "Pictures read so far" : "Lines read so far", (rt.IsImage ? _images.Count : _cues.Count).ToString("N0") + " (they arrive as the file is read, a little ahead of playback)");
            }
            else if (choice.Embedded >= 0 && _activeTrack != null)
            {
                s.Add("Kind", _activeTrack.TimedMetadataKind == TimedMetadataKind.ImageSubtitle ? "image subtitles" : "text subtitles");
                s.Add("Language", MediaInfo.Language(_activeTrack.Language)).Add("Read by", "Windows (cues handed to DV Player as playback reaches them)");
            }
            else if (choice.External >= 0 && choice.External < _externalSubs.Count)
            {
                var ext = _externalSubs[choice.External];
                s.Add("File", ext.Name).Add("Format", ext.Format).Add("Read by", ext.IsImage ? "DV Player (pictures decoded when shown)" : "DV Player");
                s.Add(ext.IsImage ? "Pictures" : "Lines", ext.Count.ToString("N0"));
            }
            s.Add("Drawn by", "DV Player, over the video").Add("Offset", Offset == 0 ? "none" : $"{Offset:+0.0;-0.0} s");
        }
        list.Add(s);
        return list;
    }

    // ------------------------------------------------------------------ control events

    private void OnOpenClick(object sender, RoutedEventArgs e) => BrowseForMedia();
    private void OnBackClick(object sender, RoutedEventArgs e) { Skip(-SkipStep); FocusVideo(); }
    private void OnForwardClick(object sender, RoutedEventArgs e) { Skip(SkipStep); FocusVideo(); }
    private void OnPlayClick(object sender, RoutedEventArgs e) { TogglePlay(); FocusVideo(); }
    private void OnFullscreenClick(object sender, RoutedEventArgs e) { ToggleFullscreen(); FocusVideo(); }
    private void OnInfoClick(object sender, RoutedEventArgs e) => _ = ShowInfoAsync();
    private void OnPreviousClick(object sender, RoutedEventArgs e) { PlayPrevious(); FocusVideo(); }
    private void OnNextClick(object sender, RoutedEventArgs e) { PlayNext(); FocusVideo(); }
    private void OnLoadSubsClick(object sender, RoutedEventArgs e) { SubsFlyout.Hide(); BrowseForSubtitles(); }

    /// <summary>Audio, subtitle and volume flyouts open: the bar stays, and the shortcut keys leave the flyout alone.</summary>
    private int _openFlyouts;

    private void OnBarFlyoutOpened(object? sender, object e) => _openFlyouts++;

    private void OnBarFlyoutClosed(object? sender, object e)
    {
        _openFlyouts = Math.Max(0, _openFlyouts - 1);
        OnUserActivity(); // the bar stays its usual 3 s after a choice
        // The button that opened the flyout takes the focus back; give it to the video, so the shortcut keys work.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FocusVideo);
    }
    /// <summary>
    /// A click on the picture plays / pauses at once. A double-click (fullscreen) starts with a click, so its toggle is
    /// undone when the second click arrives.
    /// </summary>
    private DateTime _lastVideoTap;

    private void OnVideoTapped(object sender, TappedRoutedEventArgs e)
    {
        if (_item == null || e.OriginalSource is Button || IsInside<Button>(e.OriginalSource as DependencyObject)) return;
        TogglePlay();
        _lastVideoTap = DateTime.UtcNow;
        FocusVideo();
    }

    private void OnVideoDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_item != null && (DateTime.UtcNow - _lastVideoTap).TotalMilliseconds < NativeMethods.GetDoubleClickTime() + 100) TogglePlay();
        ToggleFullscreen();
    }

    private static bool IsInside<T>(DependencyObject? d) where T : DependencyObject
    {
        for (; d != null; d = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(d))
            if (d is T) return true;
        return false;
    }
    private void OnOffsetChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_player != null) RenderSubtitles(); // also fires during InitializeComponent
    }

    private void OnVolumeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_player == null) return; // also fires during InitializeComponent
        _player.Volume = e.NewValue / 100.0;
        if (e.NewValue > 0) _player.IsMuted = false; // moving the slider unmutes, as in other players
        UpdateVolumeIcons();
    }

    private void OnMuteClick(object sender, RoutedEventArgs e) => ToggleMute();

    private void ToggleMute()
    {
        _player.IsMuted = !_player.IsMuted;
        if (!_player.IsMuted && VolumeSlider.Value == 0) VolumeSlider.Value = 20;
        UpdateVolumeIcons();
    }

    private void ChangeVolume(double delta) => VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + delta, 0, 100);

    /// <summary>The mouse wheel over the volume button changes the volume, 5 % a notch.</summary>
    private void OnVolumeWheel(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(VolumeButton).Properties.MouseWheelDelta;
        if (delta != 0) ChangeVolume(Math.Sign(delta) * 5 * Math.Max(1, Math.Abs(delta) / 120)); // 120 = one notch
        e.Handled = true;
    }

    private void UpdateVolumeIcons()
    {
        double v = VolumeSlider.Value;
        // Segoe Fluent Icons: Mute, Volume1, Volume2, Volume3 (more waves = louder).
        string glyph = _player.IsMuted || v == 0 ? "\uE74F" : v < 34 ? "\uE993" : v < 67 ? "\uE994" : "\uE995";
        VolumeIcon.Glyph = glyph;
        MuteIcon.Glyph = glyph;
        VolumeText.Text = $"{v:0}";
        string name = _player.IsMuted ? "Volume (muted)" : $"Volume {v:0} %";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(VolumeButton, name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MuteButton, _player.IsMuted ? "Unmute" : "Mute");
        ToolTipService.SetToolTip(MuteButton, _player.IsMuted ? "Unmute (M)" : "Mute (M)");
    }

    private void OnSeekValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_settingSeek || _item == null) return;
        _player.PlaybackSession.Position = TimeSpan.FromSeconds(e.NewValue);
        RenderSubtitles();
    }

    // ------------------------------------------------------------------ keyboard

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        OnUserActivity();
        var focused = FocusManager.GetFocusedElement(Root.XamlRoot);
        // Typing in the offset box, or a flyout open: leave keys alone. A focused, closed ComboBox keeps only
        // its arrow keys; the other shortcuts still work. Space plays / pauses unless a flyout is open.
        bool dropDownOpen = _openFlyouts > 0 || ConvertBox.IsDropDownOpen;
        bool typing = focused is TextBox || dropDownOpen;
        bool comboFocused = focused is ComboBox or ComboBoxItem;
        bool navKey = e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down;
        bool editing = typing || (comboFocused && navKey);
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);

        bool handled = true;
        switch (e.Key)
        {
            case VirtualKey.Space when !dropDownOpen: TogglePlay(); break;
            case VirtualKey.Left when !editing: Skip(-SkipStep); break;
            case VirtualKey.Right when !editing: Skip(SkipStep); break;
            case VirtualKey.Up when !editing: ChangeVolume(5); break;
            case VirtualKey.Down when !editing: ChangeVolume(-5); break;
            case VirtualKey.M when !editing && !ctrl: ToggleMute(); break;
            case VirtualKey.B when ctrl && !typing: PlayPrevious(); break; // as in Windows Media Player
            case VirtualKey.F when ctrl && !typing: PlayNext(); break;
            case (VirtualKey)177: PlayPrevious(); break;                   // media keys: previous track,
            case (VirtualKey)176: PlayNext(); break;                       // next track,
            case (VirtualKey)179: TogglePlay(); break;                     // play / pause
            case VirtualKey.F when !editing && !ctrl:
            case VirtualKey.F11: ToggleFullscreen(); break;
            case VirtualKey.Escape when _fullscreen: ToggleFullscreen(); break;
            case VirtualKey.O when ctrl: BrowseForMedia(); break;
            case VirtualKey.U when ctrl: _ = AskForStreamAsync(); break;
            case VirtualKey.I when !editing && !ctrl: _ = ShowInfoAsync(); break;
            case (VirtualKey)219 when !editing: NudgeOffset(-0.1); break; // [
            case (VirtualKey)221 when !editing: NudgeOffset(0.1); break;  // ]
            default: handled = false; break;
        }
        e.Handled = handled;
    }

    /// <summary>Space was taken on key down; keep its key up from a focused button (which would click it).</summary>
    private void OnPreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space && !(_openFlyouts > 0 || ConvertBox.IsDropDownOpen)) e.Handled = true;
    }

    // ------------------------------------------------------------------ drag and drop

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Open";
        }
        else if (e.DataView.Contains(StandardDataFormats.WebLink) || e.DataView.Contains(StandardDataFormats.Text))
        {
            e.AcceptedOperation = DataPackageOperation.Link;
            e.DragUIOverride.Caption = "Stream";
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            // A link dragged from a browser: stream it.
            string? link = e.DataView.Contains(StandardDataFormats.WebLink) ? (await e.DataView.GetWebLinkAsync()).AbsoluteUri
                         : e.DataView.Contains(StandardDataFormats.Text) ? (await e.DataView.GetTextAsync()).Trim() : null;
            if (MediaPath.IsUrl(link) && Uri.IsWellFormedUriString(link, UriKind.Absolute)) OpenMedia(link!);
            return;
        }
        var deferral = e.GetDeferral();
        try
        {
            var files = (await e.DataView.GetStorageItemsAsync()).OfType<StorageFile>().Select(f => f.Path).ToList();
            bool IsSub(string f) => ExternalSubtitles.Extensions.Contains(Path.GetExtension(f).ToLowerInvariant());
            var media = files.FirstOrDefault(f => !IsSub(f));
            if (media != null) OpenMedia(media);
            foreach (var sub in files.Where(IsSub).Select(ExternalSubtitles.Canonical).Distinct(StringComparer.OrdinalIgnoreCase))
                AddExternalSubtitle(sub, select: true);
        }
        catch (Exception ex)
        {
            AppLog.Write($"drop failed: {ex.Message}");
        }
        finally
        {
            deferral.Complete();
        }
    }
}

/// <summary>Shows the seek slider's thumb tooltip as a time.</summary>
internal sealed partial class TimeConverter : Microsoft.UI.Xaml.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var t = TimeSpan.FromSeconds(value is double d ? d : 0);
        return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>Shows a list item as its text (the track lists hold <c>Choice</c> records).</summary>
public sealed partial class ToTextConverter : Microsoft.UI.Xaml.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) => value?.ToString() ?? "";

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

internal static partial class NativeMethods
{
    /// <summary>File Explorer's name order: digits compare as numbers.</summary>
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] public static extern int StrCmpLogicalW(string a, string b);
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] public static extern uint GetDoubleClickTime();
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] public static extern bool ScreenToClient(IntPtr hwnd, ref POINT point);
    public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] public static extern IntPtr CreateCursor(IntPtr instance, int hotX, int hotY, int width, int height, byte[] andMask, byte[] xorMask);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string? name);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")] public static extern int ShowCursor(bool show);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
}
