using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DVPlayer.Remux;

namespace DVPlayer;

/// <summary>A subtitle file loaded next to the video: text lines or pictures (one language of a VobSub file).</summary>
internal sealed record ExternalSubtitle(string Name, string Format, List<SubCue> Cues, List<RemuxImageCue>? Images = null)
{
    public bool IsImage => Images != null;
    public int Count => Images?.Count(i => i.Render != null) ?? Cues.Count;
}

/// <summary>
/// Reads subtitle files. The format is recognised from the content (a .sub file can be MicroDVD, SubViewer or
/// VobSub; a .txt file MicroDVD, MPL2, TMPlayer or SRT):
///   text:   SubRip (.srt), WebVTT (.vtt), ASS / SSA, MicroDVD, SubViewer, MPL2, TMPlayer, SAMI (.smi),
///           TTML / DFXP (.ttml .dfxp .xml), YouTube (.sbv)
///   images: Blu-ray PGS (.sup), DVD VobSub (.idx + .sub)
/// </summary>
internal static class ExternalSubtitles
{
    public static readonly string[] Extensions =
        { ".srt", ".vtt", ".ass", ".ssa", ".sub", ".idx", ".sup", ".smi", ".sami", ".ttml", ".dfxp", ".xml", ".sbv", ".mpl", ".txt" };

    /// <summary>For a VobSub pair, the file that names it (.idx); otherwise the path itself.</summary>
    public static string Canonical(string path)
    {
        if (Path.GetExtension(path).Equals(".sub", StringComparison.OrdinalIgnoreCase) && IsMpegPs(path))
        {
            string idx = Path.ChangeExtension(path, ".idx");
            if (File.Exists(idx)) return idx;
        }
        return path;
    }

    /// <summary>Reads a file; fps is the video's frame rate (MicroDVD counts frames).</summary>
    public static List<ExternalSubtitle> Load(string path, double fps)
    {
        path = Canonical(path);
        string name = Path.GetFileName(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".idx") return LoadVobSub(path);
        if (ext == ".sub" && IsMpegPs(path)) throw new InvalidDataException("this is a DVD (VobSub) subtitle file; its .idx file is missing");
        if (ext == ".sup" || StartsWith(path, "PG"u8)) return new() { LoadPgs(path) };

        string text = SubtitleParser.ReadText(path);
        string trimmed = text.TrimStart('﻿', ' ', '\t', '\r', '\n');
        var (format, cues) = trimmed switch
        {
            _ when trimmed.StartsWith("WEBVTT", StringComparison.Ordinal) => ("WebVTT", SubtitleParser.ParseSrtOrVtt(text)),
            _ when Regex.IsMatch(trimmed, @"^\[Script Info\]", RegexOptions.IgnoreCase) || ext is ".ass" or ".ssa"
                => (ext == ".ssa" ? "SubStation Alpha (SSA)" : "Advanced SubStation Alpha (ASS)", SubtitleParser.ParseAss(text)),
            _ when Regex.IsMatch(trimmed, @"^<SAMI", RegexOptions.IgnoreCase) => ("SAMI", ParseSami(text)),
            _ when trimmed.StartsWith('<') => ("TTML", ParseTtml(text)),
            _ when Regex.IsMatch(trimmed, @"^\{\d+\}\{\d*\}") => ("MicroDVD", ParseMicroDvd(text, fps)),
            _ when Regex.IsMatch(trimmed, @"^\[\d+\]\[\d*\]") => ("MPL2", ParseMpl2(text)),
            _ when Regex.IsMatch(text, @"^\s*\[INFORMATION\]", RegexOptions.IgnoreCase | RegexOptions.Multiline) || CommaTimes.IsMatch(text)
                => (ext == ".sbv" ? "YouTube SBV" : "SubViewer", ParseCommaTimes(text)),
            _ when Regex.IsMatch(text, @"-->") => (ext == ".vtt" ? "WebVTT" : "SubRip (SRT)", SubtitleParser.ParseSrtOrVtt(text)),
            _ when TmPlayerLine.IsMatch(trimmed) => ("TMPlayer", ParseTmPlayer(text)),
            _ => throw new InvalidDataException("the subtitle format was not recognised"),
        };
        return new() { new ExternalSubtitle(name, format, cues) };
    }

    // ---------------------------------------------------------------- text formats

    private static string[] Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static void AddCue(List<SubCue> cues, TimeSpan start, TimeSpan end, string text)
    {
        text = SubtitleParser.CleanTags(text);
        if (text.Length > 0 && end > start) cues.Add(new SubCue(start, end, text));
    }

    /// <summary>MicroDVD: {start frame}{end frame}text, "|" between lines. "{1}{1}23.976" gives the frame rate.</summary>
    private static List<SubCue> ParseMicroDvd(string text, double fps)
    {
        var cues = new List<SubCue>();
        var line = new Regex(@"^\{(\d+)\}\{(\d*)\}(.*)$");
        bool first = true;
        foreach (var raw in Lines(text))
        {
            var m = line.Match(raw.Trim());
            if (!m.Success) continue;
            string body = m.Groups[3].Value;
            if (first && double.TryParse(body.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double declared)
                && declared is > 5 and < 200 && m.Groups[1].Value is "0" or "1")
            {
                fps = declared;
                first = false;
                continue;
            }
            first = false;
            long s = long.Parse(m.Groups[1].Value);
            long e = m.Groups[2].Value.Length > 0 ? long.Parse(m.Groups[2].Value) : s + (long)(fps * 3);
            body = Regex.Replace(body, @"\{[^}]*\}", "").Replace('|', '\n'); // {y:i} and other style codes
            AddCue(cues, TimeSpan.FromSeconds(s / fps), TimeSpan.FromSeconds(e / fps), body);
        }
        return cues;
    }

    /// <summary>MPL2: [start][end]text in tenths of a second, "|" between lines, "/" for italics.</summary>
    private static List<SubCue> ParseMpl2(string text)
    {
        var cues = new List<SubCue>();
        var line = new Regex(@"^\[(\d+)\]\[(\d*)\](.*)$");
        foreach (var raw in Lines(text))
        {
            var m = line.Match(raw.Trim());
            if (!m.Success) continue;
            long s = long.Parse(m.Groups[1].Value);
            long e = m.Groups[2].Value.Length > 0 ? long.Parse(m.Groups[2].Value) : s + 30;
            string body = string.Join("\n", m.Groups[3].Value.Split('|').Select(l => l.TrimStart('/')));
            AddCue(cues, TimeSpan.FromSeconds(s / 10.0), TimeSpan.FromSeconds(e / 10.0), body);
        }
        return cues;
    }

    private static readonly Regex CommaTimes = new(@"^\s*(\d+:\d{1,2}:\d{1,2}[.,]\d{1,3})\s*,\s*(\d+:\d{1,2}:\d{1,2}[.,]\d{1,3})\s*$", RegexOptions.Multiline);

    /// <summary>SubViewer 2 and YouTube SBV: a "start,end" line, then the text ([br] or line breaks) up to a blank line.</summary>
    private static List<SubCue> ParseCommaTimes(string text)
    {
        var cues = new List<SubCue>();
        var lines = Lines(text);
        for (int i = 0; i < lines.Length; i++)
        {
            var m = CommaTimes.Match(lines[i]);
            if (!m.Success) continue;
            var sb = new StringBuilder();
            int j = i + 1;
            for (; j < lines.Length && lines[j].Trim().Length > 0 && !CommaTimes.IsMatch(lines[j]); j++)
                sb.Append(sb.Length > 0 ? "\n" : "").Append(lines[j].Replace("[br]", "\n", StringComparison.OrdinalIgnoreCase));
            i = j - 1;
            AddCue(cues, ClockTime(m.Groups[1].Value), ClockTime(m.Groups[2].Value), sb.ToString());
        }
        return cues;
    }

    private static readonly Regex TmPlayerLine = new(@"^(\d{1,2}):(\d{2}):(\d{2})[:=](.*)$", RegexOptions.Multiline);

    /// <summary>TMPlayer: "h:mm:ss:text"; a line lasts until the next one (at most 5 s).</summary>
    private static List<SubCue> ParseTmPlayer(string text)
    {
        var items = new List<(TimeSpan Start, string Text)>();
        foreach (var raw in Lines(text))
        {
            var m = TmPlayerLine.Match(raw.Trim());
            if (m.Success)
                items.Add((new TimeSpan(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)), m.Groups[4].Value.Replace('|', '\n')));
        }
        return Chain(items, TimeSpan.FromSeconds(5));
    }

    /// <summary>SAMI: &lt;SYNC Start=ms&gt; blocks; a block lasts until the next (an empty one ends the line).</summary>
    private static List<SubCue> ParseSami(string text)
    {
        var items = new List<(TimeSpan Start, string Text)>();
        var syncs = Regex.Matches(text, @"<SYNC[^>]*Start\s*=\s*""?(\d+)""?[^>]*>(.*?)(?=<SYNC|</BODY|\z)", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        string? language = null; // several languages may be interleaved (<P Class=ENUSCC>): keep the first
        foreach (Match m in syncs)
        {
            string body = m.Groups[2].Value;
            var cls = Regex.Match(body, @"<P[^>]*Class\s*=\s*""?(\w+)", RegexOptions.IgnoreCase);
            if (cls.Success)
            {
                language ??= cls.Groups[1].Value;
                if (!cls.Groups[1].Value.Equals(language, StringComparison.OrdinalIgnoreCase)) continue;
            }
            body = Regex.Replace(body, @"\s*[\r\n]+\s*", " ");
            body = Regex.Replace(body, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
            items.Add((TimeSpan.FromMilliseconds(long.Parse(m.Groups[1].Value)), body.Replace("&nbsp;", " ")));
        }
        return Chain(items, TimeSpan.FromSeconds(10));
    }

    /// <summary>Lines that last until the next one starts (at most max).</summary>
    private static List<SubCue> Chain(List<(TimeSpan Start, string Text)> items, TimeSpan max)
    {
        var cues = new List<SubCue>();
        items.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (int i = 0; i < items.Count; i++)
        {
            var end = i + 1 < items.Count ? items[i + 1].Start : items[i].Start + max;
            if (end - items[i].Start > max) end = items[i].Start + max;
            AddCue(cues, items[i].Start, end, items[i].Text);
        }
        return cues;
    }

    /// <summary>TTML / DFXP: &lt;p begin=".." end=".." | dur=".."&gt; with &lt;br/&gt; and nested spans.</summary>
    private static List<SubCue> ParseTtml(string text)
    {
        var doc = XDocument.Parse(text);
        var root = doc.Root ?? throw new InvalidDataException("empty XML file");
        if (root.Name.LocalName != "tt") throw new InvalidDataException("not a TTML / DFXP subtitle file");
        XNamespace ttp = "http://www.w3.org/ns/ttml#parameter";
        double frameRate = double.TryParse((string?)root.Attribute(ttp + "frameRate"), NumberStyles.Float, CultureInfo.InvariantCulture, out double fr) ? fr : 30;
        if (((string?)root.Attribute(ttp + "frameRateMultiplier"))?.Split(' ') is [var num, var den]
            && double.TryParse(num, CultureInfo.InvariantCulture, out double n) && double.TryParse(den, CultureInfo.InvariantCulture, out double d) && d > 0)
            frameRate *= n / d;
        double tickRate = double.TryParse((string?)root.Attribute(ttp + "tickRate"), NumberStyles.Float, CultureInfo.InvariantCulture, out double tr) ? tr : 10_000_000;

        TimeSpan? Time(XElement e, string name)
        {
            var a = e.Attributes().FirstOrDefault(x => x.Name.LocalName == name);
            return a == null ? null : TtmlTime(a.Value, frameRate, tickRate);
        }
        // begin / end on a <div> or <body> shift the paragraphs inside.
        TimeSpan Offset(XElement e) => e.Ancestors().Select(x => Time(x, "begin")).Where(x => x != null).Aggregate(TimeSpan.Zero, (s, x) => s + x!.Value);

        var cues = new List<SubCue>();
        foreach (var p in root.Descendants().Where(e => e.Name.LocalName == "p"))
        {
            var begin = Time(p, "begin");
            if (begin == null) continue;
            var start = Offset(p) + begin.Value;
            var end = Time(p, "end") is { } e ? Offset(p) + e : Time(p, "dur") is { } dur ? start + dur : start + TimeSpan.FromSeconds(3);
            var sb = new StringBuilder();
            void Walk(XNode node)
            {
                if (node is XText t) sb.Append(Regex.Replace(t.Value, @"\s+", " "));
                else if (node is XElement x)
                {
                    if (x.Name.LocalName == "br") sb.Append('\n');
                    else foreach (var c in x.Nodes()) Walk(c);
                }
            }
            foreach (var c in p.Nodes()) Walk(c);
            AddCue(cues, start, end, sb.ToString());
        }
        return cues;
    }

    private static TimeSpan TtmlTime(string v, double frameRate, double tickRate)
    {
        v = v.Trim();
        var m = Regex.Match(v, @"^([\d.]+)(h|ms|m|s|f|t)$");
        if (m.Success)
        {
            double x = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            return m.Groups[2].Value switch
            {
                "h" => TimeSpan.FromHours(x),
                "m" => TimeSpan.FromMinutes(x),
                "s" => TimeSpan.FromSeconds(x),
                "ms" => TimeSpan.FromMilliseconds(x),
                "f" => TimeSpan.FromSeconds(x / frameRate),
                _ => TimeSpan.FromSeconds(x / tickRate),
            };
        }
        var parts = v.Split(':');
        if (parts.Length == 4) // hh:mm:ss:frames
            return new TimeSpan(int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2])) + TimeSpan.FromSeconds(double.Parse(parts[3], CultureInfo.InvariantCulture) / frameRate);
        return ClockTime(v);
    }

    private static TimeSpan ClockTime(string v)
    {
        double seconds = 0;
        foreach (var part in v.Replace(',', '.').Split(':')) seconds = seconds * 60 + double.Parse(part, CultureInfo.InvariantCulture);
        return TimeSpan.FromSeconds(seconds);
    }

    // ---------------------------------------------------------------- Blu-ray PGS (.sup)

    /// <summary>A .sup file: segments, each with a "PG" header and its presentation time; a display set ends with 0x80.</summary>
    private static ExternalSubtitle LoadPgs(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var decoder = new PgsDecoder();
        var images = new List<RemuxImageCue>();
        var set = new MemoryStream();
        long setPts = -1;
        int p = 0;
        while (p + 13 <= bytes.Length)
        {
            if (bytes[p] != 'P' || bytes[p + 1] != 'G') throw new InvalidDataException($"broken PGS file at byte {p}");
            long pts = (uint)(bytes[p + 2] << 24 | bytes[p + 3] << 16 | bytes[p + 4] << 8 | bytes[p + 5]);
            int type = bytes[p + 10], size = bytes[p + 11] << 8 | bytes[p + 12];
            if (p + 13 + size > bytes.Length) break;
            if (setPts < 0) setPts = pts;
            set.Write(bytes, p + 10, 3 + size);
            p += 13 + size;
            if (type == 0x80)
            {
                images.AddRange(decoder.Feed(set.ToArray(), TimeSpan.FromTicks(setPts * 10_000_000 / 90_000), null));
                set.SetLength(0);
                setPts = -1;
            }
        }
        return new ExternalSubtitle(Path.GetFileName(path), "Blu-ray PGS (image)", new(), images);
    }

    // ---------------------------------------------------------------- DVD VobSub (.idx + .sub)

    /// <summary>
    /// The .idx file holds the palette, the frame size and, per language, the time and .sub file position of every
    /// subtitle; the .sub file holds the pictures (SPU packets in MPEG program stream packs).
    /// </summary>
    private static List<ExternalSubtitle> LoadVobSub(string idxPath)
    {
        string subPath = Path.ChangeExtension(idxPath, ".sub");
        if (!File.Exists(subPath)) throw new FileNotFoundException("the .sub file that belongs to this .idx file is missing", subPath);
        var lines = Lines(SubtitleParser.ReadText(idxPath));
        var header = new StringBuilder();
        var tracks = new List<(string Language, int Index, List<(TimeSpan Time, long Pos)> Entries)>();
        TimeSpan delay = TimeSpan.Zero;
        foreach (var raw in lines)
        {
            string line = raw.Trim();
            if (line.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
            {
                var m = Regex.Match(line, @"id:\s*(\w*)\s*,\s*index:\s*(\d+)", RegexOptions.IgnoreCase);
                tracks.Add((m.Success ? m.Groups[1].Value : "", m.Success ? int.Parse(m.Groups[2].Value) : tracks.Count, new()));
                delay = TimeSpan.Zero;
            }
            else if (line.StartsWith("delay:", StringComparison.OrdinalIgnoreCase))
            {
                var m = Regex.Match(line, @"(-?)(\d+):(\d+):(\d+):(\d+)");
                if (m.Success)
                {
                    var d = new TimeSpan(0, int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value), int.Parse(m.Groups[5].Value));
                    delay = m.Groups[1].Value == "-" ? -d : d;
                }
            }
            else if (line.StartsWith("timestamp:", StringComparison.OrdinalIgnoreCase) && tracks.Count > 0)
            {
                var m = Regex.Match(line, @"timestamp:\s*(\d+):(\d+):(\d+):(\d+)\s*,\s*filepos:\s*([0-9a-fA-F]+)", RegexOptions.IgnoreCase);
                if (m.Success)
                    tracks[^1].Entries.Add((new TimeSpan(0, int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value)) + delay,
                                            long.Parse(m.Groups[5].Value, NumberStyles.HexNumber)));
            }
            else if (tracks.Count == 0) header.Append(raw).Append('\n'); // size, palette, ...
        }

        var config = Encoding.UTF8.GetBytes(header.ToString());
        var result = new List<ExternalSubtitle>();
        using var sub = File.OpenRead(subPath);
        string name = Path.GetFileName(idxPath);
        foreach (var (language, index, entries) in tracks.Where(t => t.Entries.Count > 0))
        {
            var decoder = new VobSubDecoder(config);
            var images = new List<RemuxImageCue>();
            foreach (var (time, pos) in entries)
                if (ReadSpu(sub, pos, 0x20 + index) is { } spu)
                    images.AddRange(decoder.Feed(spu, time));
            string lang = MediaInfo.Language(language) ?? language;
            result.Add(new ExternalSubtitle(tracks.Count(t => t.Entries.Count > 0) > 1 ? $"{name} ({lang})" : name, "DVD VobSub (image)", new(), images));
        }
        if (result.Count == 0) throw new InvalidDataException("the .idx file lists no subtitles");
        return result;
    }

    /// <summary>Collects one SPU packet of the given substream from the MPEG program stream packs starting at pos.</summary>
    private static byte[]? ReadSpu(FileStream sub, long pos, int substream)
    {
        var spu = new MemoryStream();
        int spuSize = -1;
        var buf = new byte[2048];
        for (int packs = 0; packs < 256 && pos < sub.Length; packs++)
        {
            sub.Position = pos;
            int n = sub.Read(buf, 0, buf.Length);
            if (n < 14 || buf[0] != 0 || buf[1] != 0 || buf[2] != 1 || buf[3] != 0xBA) return null;
            int p = 14 + (buf[13] & 7); // MPEG-2 pack header and its stuffing
            long next = pos + n;
            while (p + 6 <= n && buf[p] == 0 && buf[p + 1] == 0 && buf[p + 2] == 1)
            {
                int id = buf[p + 3], len = buf[p + 4] << 8 | buf[p + 5];
                int payload = p + 6, end = Math.Min(n, payload + len);
                if (id == 0xBD && payload + 3 <= end)
                {
                    int data = payload + 3 + buf[payload + 2]; // PES header extension
                    if (data < end && buf[data] == substream)
                    {
                        spu.Write(buf, data + 1, end - data - 1);
                        if (spuSize < 0 && spu.Length >= 2) { var s = spu.GetBuffer(); spuSize = s[0] << 8 | s[1]; }
                        if (spuSize > 0 && spu.Length >= spuSize) return spu.ToArray()[..spuSize];
                    }
                }
                p = payload + len;
                if (id == 0xBA) break;
            }
            pos = next;
        }
        return spuSize > 0 && spu.Length > 0 ? spu.ToArray() : null;
    }

    private static bool IsMpegPs(string path) => StartsWith(path, new byte[] { 0, 0, 1, 0xBA });

    private static bool StartsWith(string path, ReadOnlySpan<byte> magic)
    {
        try
        {
            using var f = File.OpenRead(path);
            Span<byte> head = stackalloc byte[magic.Length];
            return f.Read(head) == magic.Length && head.SequenceEqual(magic);
        }
        catch { return false; }
    }
}
