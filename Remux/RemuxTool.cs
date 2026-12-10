using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;

namespace DVPlayer.Remux;

/// <summary>
/// Diagnostics, run from the command line (results in output.log):
///   DVPlayer.exe --remux input.mkv output.mp4      writes the virtual MP4 DV Player builds from an MKV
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
            using var stream = MkvToMp4Stream.TryOpen(input, out string reason) ?? throw new InvalidOperationException(reason);
            if (mode == "--remux")
            {
                using var file = File.Create(output);
                stream.CopyTo(file, 1 << 20);
                log = $"OK {stream.Description}\nlength {stream.Length}\nskipped: {string.Join("; ", stream.SkippedTracks)}\n";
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
}
