using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;

namespace DVPlayer.Remux;

/// <summary>
/// Diagnostics, run from the command line (results in output.log):
///   DVPlayer.exe --remux input.mkv output.mp4      writes the virtual MP4 DV Player builds from an MKV
///   DVPlayer.exe --verify input.mkv [reads]       checks that random, concurrent reads match a sequential read
///                                                  (result in input.mkv.verify.log)
///   DVPlayer.exe --probe input result.txt          what the status line's "File:" part reads from the file
///                                                  (Dolby Vision record); only reads the file
///   DVPlayer.exe --mf-transcode input.mkv out.mp4  lets Windows' media pipeline read that MP4 and transcode it,
///                                                  to check how Windows interprets it
/// </summary>
internal static class RemuxTool
{
    public static async Task RunAsync(string mode, string input, string output)
    {
        string log;
        try
        {
            if (mode == "--probe")
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var dv = DolbyVisionProbe.Probe(input);
                File.WriteAllText(output, $"{dv?.Describe() ?? "no Dolby Vision metadata"}" +
                    (dv != null ? $" (profile {dv.Profile}, level {dv.Level}, compatibility {dv.Compatibility}, base layer: {dv.BaseLayer})" : "") +
                    $"; {watch.ElapsedMilliseconds} ms\n");
                return;
            }
            if (mode == "--subs")
            {
                // An external subtitle file as the player reads it; the first pictures of image subtitles as PNG.
                var text = new System.Text.StringBuilder();
                foreach (var sub in ExternalSubtitles.Load(input, 24000 / 1001.0))
                {
                    text.Append($"{sub.Name}: {sub.Format}, {sub.Count} entries\n");
                    foreach (var c in sub.Cues.Take(6)) text.Append($"  {c.Start:hh\\:mm\\:ss\\.fff} - {c.End:hh\\:mm\\:ss\\.fff}  {c.Text.Replace("\n", " | ")}\n");
                    if (sub.Cues.Count > 6) text.Append($"  ... last: {sub.Cues[^1].Start:hh\\:mm\\:ss\\.fff} {sub.Cues[^1].Text.Replace("\n", " | ")}\n");
                    int n = 0;
                    foreach (var c in sub.Images ?? new())
                    {
                        if (n >= 6) { text.Append("  ...\n"); break; }
                        using var bitmap = c.Render?.Invoke();
                        string png = $"{output}.{sub.Name.GetHashCode() & 0xFFFF:X4}_{(long)c.Start.TotalMilliseconds:D7}.png";
                        if (bitmap != null) await SavePngAsync(bitmap, png);
                        text.Append($"  {c.Start:hh\\:mm\\:ss\\.fff} canvas {c.Canvas.Width}x{c.Canvas.Height} at {c.Bounds.X},{c.Bounds.Y} {c.Bounds.Width}x{c.Bounds.Height}{(bitmap != null ? " -> " + Path.GetFileName(png) : " (clear)")}\n");
                        n++;
                    }
                }
                File.WriteAllText(output, text.ToString());
                return;
            }
            if (mode == "--info")
            {
                // The info dialog's first two columns, as text (the third needs playback).
                var text = new System.Text.StringBuilder();
                void Write(string title, IEnumerable<InfoSection> sections)
                {
                    text.Append($"=== {title} ===\n");
                    foreach (var s in sections)
                    {
                        text.Append($"\n[{s.Title}]\n");
                        foreach (var (k, v) in s.Rows) text.Append($"  {k}: {v}\n");
                    }
                    text.Append('\n');
                }
                using var remux = MkvToMp4Stream.TryOpen(input, AudioTargets.Parse(Environment.GetEnvironmentVariable("DVPLAYER_CONVERT")), out string why);
                if (remux != null)
                {
                    Write("File Details", MediaInfo.FileDetails(input, remux.Source, remux.Hdr10Plus));
                    Write("Transformations", remux.Transformations());
                }
                else
                {
                    using IRemuxSource src = MkvToMp4Stream.IsMp4(input) ? Mp4File.Open(input) : MkvFile.Open(input);
                    Write("File Details", MediaInfo.FileDetails(input, src, false));
                    text.Append($"=== Transformations ===\nnone, Windows plays it directly: {why}\n");
                }
                File.WriteAllText(output, text.ToString());
                return;
            }
            if (mode == "--mf-transcode" && !input.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase))
            {
                // Any other file: let Windows read it directly (to test what its readers accept).
                var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(Path.GetFullPath(input));
                using var src = await file.OpenReadAsync();
                using var dst = File.Create(output);
                var prepared = await new MediaTranscoder().PrepareStreamTranscodeAsync(src, dst.AsRandomAccessStream(),
                    MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD720p));
                if (!prepared.CanTranscode) throw new InvalidOperationException($"cannot transcode: {prepared.FailureReason}");
                await prepared.TranscodeAsync();
                File.WriteAllText(output + ".log", "OK transcoded\n");
                return;
            }
            using var stream = MkvToMp4Stream.TryOpen(input, AudioTargets.Parse(Environment.GetEnvironmentVariable("DVPLAYER_CONVERT")), out string reason) ?? throw new InvalidOperationException(reason);
            if (mode == "--verify")
            {
                log = await VerifyAsync(stream, int.TryParse(output, out int n) ? n : 4000);
                output = input + ".verify";
            }
            else if (mode == "--remux")
            {
                // Subtitles found while copying: text cues are listed, images are saved next to the output as PNG.
                var subs = new System.Text.StringBuilder();
                var images = new List<(ulong Track, RemuxImageCue Cue)>();
                stream.SubtitleCue += (track, cue) => subs.Append($"text #{track} {cue.Start}-{cue.End}: {cue.Text.Replace('\n', '|')}\n");
                stream.ImageSubtitleCue += (track, cue) => images.Add((track, cue));
                using (var file = File.Create(output)) stream.CopyTo(file, 1 << 20);
                foreach (var (track, cue) in images)
                {
                    string png = $"{output}.sub{track}_{(long)cue.Start.TotalMilliseconds:D7}.png";
                    using var bitmap = cue.Render?.Invoke();
                    if (bitmap != null) await SavePngAsync(bitmap, png);
                    subs.Append($"image #{track} {cue.Start}-{cue.End} canvas {cue.Canvas.Width}x{cue.Canvas.Height} at " +
                                $"{cue.Bounds.X},{cue.Bounds.Y} {cue.Bounds.Width}x{cue.Bounds.Height}{(bitmap != null ? " -> " + Path.GetFileName(png) : " (clear)")}\n");
                }
                log = $"OK {stream.Description}\nlength {stream.Length}\nskipped: {string.Join("; ", stream.SkippedTracks)}\n{subs}";
            }
            else
            {
                using var dest = File.Create(output);
                var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD720p);
                var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
                var prepared = await transcoder.PrepareStreamTranscodeAsync(new RemuxRandomAccessStream(stream), dest.AsRandomAccessStream(), profile);
                if (!prepared.CanTranscode) throw new InvalidOperationException($"cannot transcode: {prepared.FailureReason}");
                await prepared.TranscodeAsync();
                log = "OK transcoded\n";
            }
        }
        catch (Exception ex)
        {
            log = $"FAILED {ex}\n";
        }
        File.WriteAllText(output + ".log", log);
    }

    /// <summary>
    /// Reads the virtual MP4 in order, then reads it again in random pieces from several threads at once, through the
    /// adapter Windows uses, and checks that every byte is the same both times.
    /// </summary>
    private static async Task<string> VerifyAsync(MkvToMp4Stream stream, int reads)
    {
        var whole = new byte[stream.Length];
        for (int done = 0; done < whole.Length;)
        {
            int n = stream.ReadAt(done, whole.AsSpan(done, Math.Min(1 << 20, whole.Length - done)));
            if (n <= 0) return $"FAILED short sequential read at {done}\n";
            done += n;
        }
        var adapter = new RemuxRandomAccessStream(stream);
        int mismatches = 0, failures = 0;
        var rng = new Random(1);
        var jobs = new List<Task>();
        for (int i = 0; i < reads; i++)
        {
            long at = (long)(rng.NextDouble() * whole.Length);
            uint count = (uint)rng.Next(1, 1 << rng.Next(4, 21));
            jobs.Add(Task.Run(async () =>
            {
                try
                {
                    var input = adapter.GetInputStreamAt((ulong)at);
                    var buffer = new Windows.Storage.Streams.Buffer(count);
                    var result = await input.ReadAsync(buffer, count, Windows.Storage.Streams.InputStreamOptions.None);
                    var got = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(result);
                    long expected = Math.Min(count, whole.Length - at);
                    if (got.Length != expected || !got.AsSpan().SequenceEqual(whole.AsSpan((int)at, got.Length)))
                        Interlocked.Increment(ref mismatches);
                }
                catch { Interlocked.Increment(ref failures); }
            }));
            if (jobs.Count >= 16) { await Task.WhenAll(jobs); jobs.Clear(); }
        }
        await Task.WhenAll(jobs);
        return $"{(mismatches + failures == 0 ? "OK" : "FAILED")} {reads} random reads of {whole.Length:N0} bytes: " +
               $"{mismatches} mismatched, {failures} failed\n";
    }

    private static async Task SavePngAsync(Windows.Graphics.Imaging.SoftwareBitmap bitmap, string path)
    {
        using var mem = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, mem);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
        using var file = File.Create(path);
        await mem.AsStreamForRead().CopyToAsync(file);
    }
}
