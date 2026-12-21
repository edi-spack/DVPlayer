using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace DVPlayer;

/// <summary>
/// The info dialog's graph of a Dolby Vision film's brightness over its whole length: for every pixel column, the
/// brightest pixel of its frames (level 1 max, an area) and their average (level 1 avg, a line), on a PQ scale (the
/// way the eye sees brightness, and the way the metadata stores it). It grows while <see cref="BrightnessScan"/> reads
/// the film, shows where playback is, the display's peak if DV Player tone maps to it, and the values under the pointer.
/// </summary>
internal sealed class BrightnessGraph : StackPanel
{
    // Two categorical slots validated for colour vision deficiencies on the dark dialog surface.
    private static readonly Color PeakColor = Color.FromArgb(255, 0xE7, 0x66, 0x24), AverageColor = Color.FromArgb(255, 0x33, 0x8C, 0xED);
    private static readonly double[] GridNits = { 0, 1, 10, 100, 1000, 4000, 10000 };
    private static readonly double[] TopNits = { 100, 1000, 4000, 10000 };
    private static readonly int[] TimeSteps = { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600 };
    private const double PlotHeight = 190, AxisWidth = 52, Headroom = 8; // Headroom: room above the top grid line

    private readonly BrightnessScan _scan;
    private readonly Func<TimeSpan> _position;
    private readonly double? _displayNits;
    private readonly Canvas _plot = new() { Height = PlotHeight, Background = new SolidColorBrush(Colors.Transparent) };
    private readonly Canvas _yAxis = new() { Width = AxisWidth, Height = PlotHeight };
    private readonly Canvas _xAxis = new() { Height = 20 };
    private readonly Polygon _peakArea = new() { Fill = new SolidColorBrush(PeakColor) { Opacity = 0.16 } };
    private readonly Polyline _peakLine = new() { Stroke = new SolidColorBrush(PeakColor), StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round };
    private readonly Polyline _averageLine = new() { Stroke = new SolidColorBrush(AverageColor), StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
    private readonly Line _playhead = new() { Stroke = new SolidColorBrush(Colors.White), StrokeThickness = 1, Opacity = 0.85 };
    private readonly Line _crosshair = new() { Stroke = new SolidColorBrush(Colors.White), StrokeThickness = 1, Opacity = 0.5, Visibility = Visibility.Collapsed };
    private readonly Line _displayLine = new() { StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 4, 3 } };
    private readonly TextBlock _readout = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly DispatcherQueueTimer _timer;

    private BrightnessScan.Frame[] _frames = Array.Empty<BrightnessScan.Frame>();
    private (int Max, double AverageSum, int Count)[] _columns = Array.Empty<(int, double, int)>();
    private double _duration, _topPq = 4095, _drawnWidth;
    private int _drawnCount = -1;
    private bool _hovering, _complete, _drawnComplete;

    public BrightnessGraph(BrightnessScan scan, Func<TimeSpan> position, double? displayNits)
    {
        _scan = scan;
        _position = position;
        _displayNits = displayNits;
        Spacing = 6;
        var secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        _displayLine.Stroke = secondary;
        _readout.Foreground = secondary;

        var header = new Grid { RowSpacing = 4 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var title = new TextBlock { Text = "Brightness over the film", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] };
        header.Children.Add(title);
        var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 0, 4, 0) };
        // The legend beside the title if both fit, else under it: in a row, or one item per line.
        header.SizeChanged += (_, e) =>
        {
            double items = legend.Children.Sum(c => { c.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); return c.DesiredSize.Width; })
                + 16 * (legend.Children.Count - 1) + 20;
            title.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            bool beside = title.DesiredSize.Width + items <= e.NewSize.Width;
            Grid.SetRow(legend, beside ? 0 : 1);
            Grid.SetColumn(legend, beside ? 1 : 0);
            Grid.SetColumnSpan(legend, beside ? 1 : 2);
            legend.HorizontalAlignment = beside ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            legend.Margin = beside ? new Thickness(16, 0, 4, 0) : new Thickness(0);
            legend.Orientation = beside || items <= e.NewSize.Width ? Orientation.Horizontal : Orientation.Vertical;
            legend.Spacing = legend.Orientation == Orientation.Horizontal ? 16 : 2;
        };
        legend.Children.Add(LegendItem(new Rectangle { Width = 12, Height = 12, RadiusX = 2, RadiusY = 2, Fill = new SolidColorBrush(PeakColor) }, "Brightest pixel (L1 max)", secondary));
        legend.Children.Add(LegendItem(new Rectangle { Width = 14, Height = 2, Fill = new SolidColorBrush(AverageColor) }, "Average (L1 avg)", secondary));
        if (displayNits is { } d)
            legend.Children.Add(LegendItem(new Line { X2 = 14, Stroke = secondary, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 4, 3 } },
                $"Your display's peak ({Nits(d)} nits)", secondary));
        Grid.SetColumn(legend, 1);
        header.Children.Add(legend);
        Children.Add(header);

        var chart = new Grid { ColumnSpacing = 6 };
        chart.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(AxisWidth) });
        chart.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        chart.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        chart.RowDefinitions.Add(new RowDefinition { Height = new GridLength(PlotHeight) });
        chart.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var unit = new TextBlock { Text = "nits", Foreground = secondary, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 0, 2) };
        chart.Children.Add(unit);
        Grid.SetRow(_yAxis, 1);
        chart.Children.Add(_yAxis);
        Grid.SetRow(_plot, 1);
        Grid.SetColumn(_plot, 1);
        chart.Children.Add(_plot);
        Grid.SetRow(_xAxis, 2);
        Grid.SetColumn(_xAxis, 1);
        chart.Children.Add(_xAxis);
        Children.Add(chart);
        Children.Add(_readout);
        Children.Add(_summary);

        _plot.SizeChanged += (_, _) => Draw(force: true);
        _plot.PointerMoved += (_, e) => Hover(e.GetCurrentPoint(_plot).Position.X);
        _plot.PointerExited += (_, _) => { _hovering = false; _crosshair.Visibility = Visibility.Collapsed; UpdateReadout(); };
        AutomationProperties_SetName(_plot, "Graph of the film's brightness over time, from its Dolby Vision metadata");

        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(400);
        _timer.Tick += (_, _) => { Draw(force: false); UpdatePlayhead(); };
        _timer.Start(); // not on Loaded / Unloaded: a ContentDialog can raise Unloaded after Loaded as it shows its content
        UpdateReadout();
    }

    /// <summary>Stops refreshing (when the dialog closes).</summary>
    public void Stop() => _timer.Stop();

    private static void AutomationProperties_SetName(UIElement e, string name) =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(e, name);

    private static StackPanel LegendItem(FrameworkElement swatch, string text, Brush foreground)
    {
        swatch.VerticalAlignment = VerticalAlignment.Center;
        var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        item.Children.Add(swatch);
        item.Children.Add(new TextBlock { Text = text, Foreground = foreground, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        return item;
    }

    // ------------------------------------------------------------------ drawing

    private void Draw(bool force)
    {
        double w = _plot.ActualWidth, h = PlotHeight;
        if (w < 20) return;
        if (!_complete)
        {
            bool done = _scan.Done; // before the copy, so that a copy taken once it is done has every frame
            _frames = _scan.Snapshot();
            _complete = done;
        }
        if (!force && w == _drawnWidth && _frames.Length == _drawnCount && _complete == _drawnComplete) { UpdateReadout(); return; }
        _drawnWidth = w;
        _drawnCount = _frames.Length;
        _drawnComplete = _complete;

        _duration = _scan.Duration;
        int dataMax = 0;
        foreach (var f in _frames)
        {
            if (f.Seconds > _duration) _duration = f.Seconds;
            dataMax = Math.Max(dataMax, f.Max);
        }
        if (_duration <= 0) _duration = 1;
        double need = Math.Max(dataMax, _displayNits is { } d ? NitsToPq(d) : 0);
        _topPq = TopNits.Select(NitsToPq).FirstOrDefault(pq => pq >= need - 1, 4095);

        int count = Math.Max(1, (int)w);
        _columns = new (int, double, int)[count];
        foreach (var f in _frames)
        {
            int c = Math.Clamp((int)(f.Seconds / _duration * count), 0, count - 1);
            ref var col = ref _columns[c];
            col.Max = Math.Max(col.Max, f.Max);
            col.AverageSum += f.Avg;
            col.Count++;
        }

        _plot.Children.Clear();
        _yAxis.Children.Clear();
        _xAxis.Children.Clear();
        _plot.Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) };
        var grid = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
        var secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        foreach (double nits in GridNits)
        {
            double pq = NitsToPq(nits);
            if (pq > _topPq + 1) break;
            double y = Y(pq);
            _plot.Children.Add(new Line { X1 = 0, X2 = w, Y1 = y, Y2 = y, Stroke = grid, StrokeThickness = 1 });
            var label = new TextBlock { Text = Nits(nits), Foreground = secondary, FontSize = 12, Width = AxisWidth, TextAlignment = TextAlignment.Right };
            Canvas.SetTop(label, Math.Clamp(y - 9, -4, h - 14));
            _yAxis.Children.Add(label);
        }
        double seconds = TimeSteps.Select(s => (double)s).FirstOrDefault(s => _duration / s <= Math.Max(2, w / 110), 7200);
        for (double t = 0; t <= _duration; t += seconds)
        {
            double x = t / _duration * w;
            if (t > 0) _plot.Children.Add(new Line { X1 = x, X2 = x, Y1 = 0, Y2 = h, Stroke = grid, StrokeThickness = 1 });
            if (x > w - 24 && t > 0) continue;
            var label = new TextBlock { Text = MediaInfo.Time(t), Foreground = secondary, FontSize = 12, Width = 64, TextAlignment = t == 0 ? TextAlignment.Left : TextAlignment.Center };
            Canvas.SetLeft(label, t == 0 ? 0 : x - 32);
            _xAxis.Children.Add(label);
        }

        // One area and two lines per run of columns with frames: a streamed film has gaps where nothing was played.
        for (int c = 0; c < count;)
        {
            if (_columns[c].Count == 0) { c++; continue; }
            var peak = new PointCollection();
            var average = new PointCollection();
            double firstX = c + 0.5, lastX = firstX;
            for (int gap = 0; c < count && gap <= 2; c++)
            {
                if (_columns[c].Count == 0) { gap++; continue; }
                gap = 0;
                lastX = c + 0.5;
                peak.Add(new Point(lastX, Y(_columns[c].Max)));
                average.Add(new Point(lastX, Y(_columns[c].AverageSum / _columns[c].Count)));
            }
            var area = new PointCollection { new Point(firstX, h) };
            foreach (var p in peak) area.Add(p);
            area.Add(new Point(lastX, h));
            _plot.Children.Add(new Polygon { Fill = _peakArea.Fill, Points = area });
            _plot.Children.Add(new Polyline { Stroke = _peakLine.Stroke, StrokeThickness = _peakLine.StrokeThickness, StrokeLineJoin = PenLineJoin.Round, Points = peak });
            _plot.Children.Add(new Polyline { Stroke = _averageLine.Stroke, StrokeThickness = _averageLine.StrokeThickness, StrokeLineJoin = PenLineJoin.Round, Points = average });
        }
        if (_displayNits is { } display)
        {
            double y = Y(NitsToPq(display));
            _displayLine.X1 = 0; _displayLine.X2 = w; _displayLine.Y1 = _displayLine.Y2 = y;
            _plot.Children.Add(_displayLine);
        }
        _crosshair.Y1 = 0; _crosshair.Y2 = h;
        _playhead.Y1 = 0; _playhead.Y2 = h;
        _plot.Children.Add(_crosshair);
        _plot.Children.Add(_playhead);
        UpdatePlayhead();
        UpdateSummary();
        UpdateReadout();
    }

    private double Y(double pq) => PlotHeight - Math.Min(pq, _topPq) / _topPq * (PlotHeight - Headroom);

    private void UpdatePlayhead()
    {
        double w = _plot.ActualWidth;
        double x = Math.Clamp(_position().TotalSeconds / Math.Max(1e-3, _duration) * w, 0, w);
        _playhead.X1 = _playhead.X2 = Math.Round(x) + 0.5;
    }

    private void Hover(double x)
    {
        if (_columns.Length == 0) return;
        _hovering = true;
        _crosshair.X1 = _crosshair.X2 = Math.Round(x) + 0.5;
        _crosshair.Visibility = Visibility.Visible;
        // The nearest column with frames, a few pixels either way.
        int c = Math.Clamp((int)x, 0, _columns.Length - 1);
        int best = -1;
        for (int d = 0; d <= 4 && best < 0; d++)
        {
            if (c - d >= 0 && _columns[c - d].Count > 0) best = c - d;
            else if (c + d < _columns.Length && _columns[c + d].Count > 0) best = c + d;
        }
        string time = MediaInfo.Time(x / Math.Max(1, _plot.ActualWidth) * _duration);
        _readout.Text = best < 0
            ? $"{time}: {(_scan.Done ? "no Dolby Vision metadata here" : _scan.Streamed ? "not played yet" : "not read yet")}"
            : $"{time}: brightest pixel {Nits(PqToNits(_columns[best].Max))} nits, average {Nits(PqToNits(_columns[best].AverageSum / _columns[best].Count))} nits";
    }

    private void UpdateReadout()
    {
        if (_hovering) return;
        if (_scan.Error is { } error) _readout.Text = $"Stopped reading the metadata: {error}";
        else if (!_scan.Done && _scan.Streamed) _readout.Text = $"Streamed: the graph fills in as the video plays, from the Dolby Vision metadata ({_scan.Codec}) of what has been played ({_scan.Progress:P0} of the film so far). Nothing is downloaded for it.";
        else if (!_scan.Done) _readout.Text = $"Reading the Dolby Vision metadata of every frame ({_scan.Codec}): {_scan.Progress:P0}. Only the metadata is read, not the pictures.";
        else _readout.Text = _frames.Length == 0
            ? "No frame of this video has Dolby Vision brightness metadata (level 1)."
            : "Point at the graph to see the values at a time. The white line is where playback is.";
    }

    private void UpdateSummary()
    {
        if (_frames.Length == 0) { _summary.Text = ""; return; }
        int brightest = 0;
        double averageNits = 0;
        long above = 0;
        double displayPq = _displayNits is { } d ? NitsToPq(d) : double.MaxValue;
        for (int i = 0; i < _frames.Length; i++)
        {
            if (_frames[i].Max > _frames[brightest].Max) brightest = i;
            averageNits += PqToNits(_frames[i].Avg);
            if (_frames[i].Max > displayPq + 1) above++;
        }
        averageNits /= _frames.Length;
        var parts = new List<string>
        {
            $"Brightest shot: {Nits(PqToNits(_frames[brightest].Max))} nits at {MediaInfo.Time(_frames[brightest].Seconds)}",
            $"Average: {Nits(averageNits)} nits (the mean of every frame's average)",
        };
        if (_scan.Scenes > 0) parts.Add($"Scenes: {_scan.Scenes.ToString("N0", CultureInfo.CurrentCulture)}");
        if (_scan.MasteringPq > 0) parts.Add($"Mastering display: {Nits(PqToNits(_scan.MasteringPq))} nits");
        if (_displayNits is { } dn) parts.Add($"Brighter than your display ({Nits(dn)} nits), so tone mapped: {(double)above / _frames.Length:P0} of the frames");
        if (!_complete) parts.Add($"so far ({_frames.Length.ToString("N0", CultureInfo.CurrentCulture)} frames)");
        _summary.Text = string.Join(" · ", parts);
    }

    // ------------------------------------------------------------------ PQ (SMPTE ST 2084), 12-bit codes

    private const double M1 = 2610.0 / 16384, M2 = 2523.0 / 4096 * 128, C1 = 3424.0 / 4096, C2 = 2413.0 / 4096 * 32, C3 = 2392.0 / 4096 * 32;

    public static double NitsToPq(double nits)
    {
        double y = Math.Pow(Math.Clamp(nits / 10000, 0, 1), M1);
        return 4095 * Math.Pow((C1 + C2 * y) / (1 + C3 * y), M2);
    }

    public static double PqToNits(double code)
    {
        double e = Math.Pow(Math.Clamp(code / 4095, 0, 1), 1 / M2);
        return 10000 * Math.Pow(Math.Max(e - C1, 0) / (C2 - C3 * e), 1 / M1);
    }

    private static string Nits(double nits) => nits switch
    {
        0 => "0",
        < 0.1 => nits.ToString("0.###", CultureInfo.CurrentCulture),
        < 10 => nits.ToString("0.#", CultureInfo.CurrentCulture),
        _ => nits.ToString("N0", CultureInfo.CurrentCulture),
    };
}
