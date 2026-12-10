using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DVPlayer;

internal sealed record SubCue(TimeSpan Start, TimeSpan End, string Text);

/// <summary>Holds the cues of the active subtitle track and answers "what is on screen at time t".</summary>
internal sealed class CueStore
{
    private readonly List<SubCue> _cues = new();
    private readonly HashSet<(long, string)> _keys = new();
    private bool _sorted = true;

    public int Count => _cues.Count;

    public void Clear()
    {
        _cues.Clear();
        _keys.Clear();
        _sorted = true;
    }

    public void Add(SubCue cue)
    {
        if (string.IsNullOrWhiteSpace(cue.Text)) return;
        if (!_keys.Add((cue.Start.Ticks, cue.Text))) return;
        if (_cues.Count > 0 && cue.Start < _cues[^1].Start) _sorted = false;
        _cues.Add(cue);
    }

    public string TextAt(TimeSpan t)
    {
        if (_cues.Count == 0) return string.Empty;
        if (!_sorted)
        {
            _cues.Sort((a, b) => a.Start.CompareTo(b.Start));
            _sorted = true;
        }

        // Binary search for the last cue starting at or before t, then walk back over overlapping cues.
        int lo = 0, hi = _cues.Count - 1, idx = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_cues[mid].Start <= t) { idx = mid; lo = mid + 1; } else hi = mid - 1;
        }
        if (idx < 0) return string.Empty;

        var lines = new List<string>();
        for (int i = idx; i >= 0 && i > idx - 50; i--)
        {
            var c = _cues[i];
            if (c.Start <= t && t < c.End) lines.Insert(0, c.Text);
        }
        return string.Join("\n", lines);
    }
}

internal static class SubtitleParser
{
    static SubtitleParser()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static List<SubCue> Load(string path)
    {
        string text = ReadText(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".ass" or ".ssa" => ParseAss(text),
            _ => ParseSrtOrVtt(text), // .srt, .vtt and anything SRT-like
        };
    }

    /// <summary>UTF-8 / UTF-16 (BOM) first; if the bytes are not valid UTF-8, fall back to Windows-1250 (Central European, incl. Romanian).</summary>
    private static string ReadText(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        int offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(1250).GetString(bytes);
        }
    }

    private static readonly Regex TimeLine = new(
        @"(?<s>(\d+:)?\d{1,2}:\d{1,2}[,.]\d{1,3})\s*-->\s*(?<e>(\d+:)?\d{1,2}:\d{1,2}[,.]\d{1,3})",
        RegexOptions.Compiled);

    private static List<SubCue> ParseSrtOrVtt(string text)
    {
        var cues = new List<SubCue>();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var m = TimeLine.Match(lines[i]);
            if (!m.Success) continue;
            var start = ParseTime(m.Groups["s"].Value);
            var end = ParseTime(m.Groups["e"].Value);
            var sb = new StringBuilder();
            int j = i + 1;
            for (; j < lines.Length && lines[j].Trim().Length > 0; j++)
            {
                if (TimeLine.IsMatch(lines[j])) break;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(lines[j].TrimEnd());
            }
            i = j - 1;
            string cueText = CleanTags(sb.ToString());
            if (cueText.Length > 0 && end > start) cues.Add(new SubCue(start, end, cueText));
        }
        return cues;
    }

    private static List<SubCue> ParseAss(string text)
    {
        var cues = new List<SubCue>();
        int startIdx = 1, endIdx = 2, textIdx = 9, fieldCount = 10;
        bool inEvents = false;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                inEvents = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inEvents) continue;
            if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                var fields = line[7..].Split(',').Select(f => f.Trim().ToLowerInvariant()).ToList();
                fieldCount = fields.Count;
                startIdx = fields.IndexOf("start");
                endIdx = fields.IndexOf("end");
                textIdx = fields.IndexOf("text");
                continue;
            }
            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = line[9..].Split(',', fieldCount);
            if (parts.Length < fieldCount || startIdx < 0 || endIdx < 0 || textIdx < 0) continue;
            var start = ParseTime(parts[startIdx].Trim());
            var end = ParseTime(parts[endIdx].Trim());
            string t = parts[textIdx].Replace("\\N", "\n").Replace("\\n", "\n").Replace("\\h", " ");
            t = CleanTags(t);
            if (t.Length > 0 && end > start) cues.Add(new SubCue(start, end, t));
        }
        return cues;
    }

    private static readonly Regex AssTags = new(@"\{[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex HtmlTags = new(@"</?[a-zA-Z][^>]*>", RegexOptions.Compiled);

    public static string CleanTags(string s)
    {
        s = AssTags.Replace(s, "");
        s = HtmlTags.Replace(s, "");
        s = s.Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&nbsp;", " ");
        var lines = s.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);
        return string.Join("\n", lines);
    }

    private static TimeSpan ParseTime(string s)
    {
        s = s.Replace(',', '.');
        var parts = s.Split(':');
        double seconds = 0;
        foreach (var p in parts)
            seconds = seconds * 60 + double.Parse(p, CultureInfo.InvariantCulture);
        return TimeSpan.FromSeconds(seconds);
    }
}

/// <summary>
/// One image subtitle (PGS / VobSub) as decoded by Windows: the visible part of the canvas, cropped.
/// Image is null for an empty "clear screen" event.
/// </summary>
internal sealed class ImageSub
{
    public required TimeSpan Start { get; init; }
    public TimeSpan? End { get; set; }
    public Windows.Graphics.Imaging.SoftwareBitmap? Image { get; set; } // Bgra8, premultiplied
    /// <summary>Draws Image on demand (subtitles from a remuxed MKV); then Image is only kept while shown.</summary>
    public Func<Windows.Graphics.Imaging.SoftwareBitmap?>? Decoder { get; init; }
    public bool HasPicture => Image != null || Decoder != null;
    public Windows.Graphics.RectInt32 Source { get; init; } // where the image sits on the canvas
    public Windows.Graphics.SizeInt32 Canvas { get; init; } // e.g. 1920×1080 for Blu-ray PGS
}

/// <summary>Image subtitles of the active track, sorted by start time.</summary>
internal sealed class ImageCueStore
{
    private readonly List<ImageSub> _subs = new();

    public int Count => _subs.Count;

    public void Clear()
    {
        foreach (var s in _subs) { s.Image?.Dispose(); s.Image = null; }
        _subs.Clear();
    }

    public void Add(ImageSub sub)
    {
        int i = _subs.FindIndex(s => s.Start == sub.Start);
        if (i >= 0) { sub.Image?.Dispose(); return; } // seen before (after a seek back)
        int at = _subs.FindLastIndex(s => s.Start < sub.Start) + 1;
        _subs.Insert(at, sub);
    }

    public void SetEnd(TimeSpan start, TimeSpan end)
    {
        var s = _subs.Find(x => x.Start == start);
        if (s != null && end > start && s.End == null) s.End = end;
    }

    /// <summary>The image on screen at time t: the last one that started, until its end or the next one.</summary>
    public ImageSub? At(TimeSpan t)
    {
        int lo = 0, hi = _subs.Count - 1, idx = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_subs[mid].Start <= t) { idx = mid; lo = mid + 1; } else hi = mid - 1;
        }
        if (idx < 0) return null;
        var s = _subs[idx];
        if (s.End is { } end && t >= end) return null;
        return s;
    }
}
