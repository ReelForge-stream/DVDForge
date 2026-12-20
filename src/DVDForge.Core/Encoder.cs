using System.Globalization;

namespace DVDForge.Core;

/// <summary>
/// Turns any video into a DVD-Video title: NTSC 720×480 MPEG-2, 16:9 (wide films letterboxed, 4:3 and narrower
/// pillarboxed, so every title shares one shape and "Play all" can run them back to back), AC-3 sound.
/// </summary>
public static class Encoder
{
    public const int Width = 720, Height = 480;
    public const double Aspect = 16.0 / 9;

    /// <summary>The picture's size inside the 720×480 frame and where it sits, keeping its true shape.</summary>
    public static (int W, int H, int X, int Y) Fit(double sourceAspect)
    {
        if (double.IsNaN(sourceAspect) || sourceAspect <= 0) sourceAspect = Aspect;
        int w, h;
        if (sourceAspect >= Aspect)
        {
            w = Width;
            h = Even(Height * Aspect / sourceAspect);
        }
        else
        {
            h = Height;
            w = Even(Width * sourceAspect / Aspect);
        }
        w = Math.Clamp(w, 2, Width);
        h = Math.Clamp(h, 2, Height);
        return (w, h, Even((Width - w) / 2.0), Even((Height - h) / 2.0));
    }

    static int Even(double v) => (int)Math.Round(v / 2) * 2;

    public static string VideoFilter(MediaInfo m)
    {
        var (w, h, x, y) = Fit(m.DisplayAspect);
        // Scale to the shape, pad to the frame, mark the pixels as 16:9 NTSC (32:27), then NTSC's 29.97 frames.
        return string.Create(CultureInfo.InvariantCulture,
            $"scale={w}:{h}:flags=lanczos,pad={Width}:{Height}:{x}:{y}:black,setsar=32/27,fps=30000/1001,format=yuv420p");
    }

    /// <summary>The ffmpeg arguments for one title. A video with no sound gets a silent track (players want one).</summary>
    public static List<string> Args(MediaInfo m, int videoKbps, string output)
    {
        var a = new List<string> { "-hide_banner", "-nostdin", "-y", "-i", m.Path };
        bool silence = !m.HasAudio;
        if (silence)
            a.AddRange(["-f", "lavfi", "-t", Seconds(m.Duration), "-i", "anullsrc=channel_layout=stereo:sample_rate=48000"]);

        a.AddRange(["-map", "0:v:0", "-map", silence ? "1:a:0" : "0:a:0"]);
        a.AddRange(["-vf", VideoFilter(m)]);
        a.AddRange(["-target", "ntsc-dvd", "-aspect", "16:9"]);
        string k(int v) => v.ToString(CultureInfo.InvariantCulture) + "k";
        a.AddRange(["-b:v", k(videoKbps), "-maxrate", "9000k", "-minrate", "0", "-bufsize", "1835k"]);
        a.AddRange(["-c:a", "ac3", "-ar", "48000"]);
        if (m.Surround) a.AddRange(["-ac", "6", "-b:a", k(Planner.SurroundKbps)]);
        else a.AddRange(["-ac", "2", "-b:a", k(Planner.StereoKbps)]);
        a.AddRange(["-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1"]);
        if (silence) a.Add("-shortest");
        a.AddRange(["-progress", "pipe:1", "-nostats", output]);
        return a;
    }

    static string Seconds(TimeSpan t) => Math.Max(1, t.TotalSeconds).ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Converts one title, reporting 0..1 as ffmpeg goes.</summary>
    public static async Task RunAsync(Tools tools, MediaInfo m, int videoKbps, string output, IProgress<double>? progress, CancellationToken ct)
    {
        double total = Math.Max(1, m.Duration.TotalSeconds);
        var r = await Runner.RunAsync(tools.Ffmpeg, Args(m, videoKbps, output), ct, onOutputLine: line =>
        {
            // -progress lines: out_time_us=12345678
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                && long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us > 0)
                progress?.Report(Math.Min(1, us / 1e6 / total));
        });
        if (r.ExitCode != 0)
            throw new InvalidOperationException(
                $"Couldn't convert \"{Path.GetFileName(m.Path)}\":{Environment.NewLine}{Runner.Tail(r.Error)}");
        progress?.Report(1);
    }

    /// <summary>A still from 10% into the video (past the opening titles), for its menu card.</summary>
    public static async Task<string?> ThumbnailAsync(Tools tools, MediaInfo m, string output, CancellationToken ct)
    {
        double at = Math.Max(0, m.Duration.TotalSeconds * 0.1);
        var r = await Runner.RunAsync(tools.Ffmpeg,
        [
            "-hide_banner", "-nostdin", "-y", "-ss", at.ToString("0.###", CultureInfo.InvariantCulture), "-i", m.Path,
            "-frames:v", "1", "-vf", $"scale=480:{Even(480 / Math.Max(0.3, m.DisplayAspect))},setsar=1", output,
        ], ct);
        return r.ExitCode == 0 && File.Exists(output) ? output : null;
    }
}
