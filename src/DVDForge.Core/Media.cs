using System.Globalization;
using System.Text.Json;

namespace DVDForge.Core;

/// <summary>What ffprobe says about a video: enough to fit it on a DVD.</summary>
public sealed record MediaInfo(
    string Path,
    TimeSpan Duration,
    int Width,
    int Height,
    /// <summary>Display aspect ratio (width ÷ height as shown, sample aspect included).</summary>
    double DisplayAspect,
    bool HasVideo,
    bool HasAudio,
    int AudioChannels)
{
    /// <summary>5.1 sound stays 5.1 on the disc; everything else becomes stereo.</summary>
    public bool Surround => AudioChannels >= 6;
}

public static class Probe
{
    /// <summary>Reads a video's length, size, shape and sound with ffprobe.</summary>
    public static async Task<MediaInfo> RunAsync(Tools tools, string path, CancellationToken ct = default)
    {
        var r = await Runner.RunAsync(tools.Ffprobe,
            ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path], ct);
        if (r.ExitCode != 0)
            throw new InvalidDataException($"Couldn't read \"{System.IO.Path.GetFileName(path)}\": {Runner.Tail(r.Error, 2)}");
        return Parse(path, r.Output);
    }

    internal static MediaInfo Parse(string path, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        JsonElement? video = null, audio = null;
        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var s in streams.EnumerateArray())
            {
                string type = s.TryGetProperty("codec_type", out var t) ? t.GetString() ?? "" : "";
                bool picture = s.TryGetProperty("disposition", out var d) && d.TryGetProperty("attached_pic", out var ap) && ap.GetInt32() == 1;
                if (type == "video" && video is null && !picture) video = s;
                if (type == "audio" && audio is null) audio = s;
            }
        }

        double seconds = 0;
        if (root.TryGetProperty("format", out var fmt) && fmt.TryGetProperty("duration", out var dur))
            double.TryParse(dur.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out seconds);
        if (seconds <= 0 && video is { } v0 && v0.TryGetProperty("duration", out var vd))
            double.TryParse(vd.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out seconds);

        int w = 0, h = 0;
        double dar = 16.0 / 9;
        if (video is { } v)
        {
            w = v.TryGetProperty("width", out var ww) ? ww.GetInt32() : 0;
            h = v.TryGetProperty("height", out var hh) ? hh.GetInt32() : 0;
            double sar = Ratio(v, "sample_aspect_ratio") ?? 1;
            if (sar <= 0) sar = 1;
            // a rotated phone video is taller than wide once turned
            if (IsRotated(v)) (w, h) = (h, w);
            if (w > 0 && h > 0) dar = w * sar / h;
        }

        int channels = audio is { } a && a.TryGetProperty("channels", out var ch) ? ch.GetInt32() : 0;
        return new MediaInfo(path, TimeSpan.FromSeconds(seconds), w, h, dar, video is not null, audio is not null, channels);
    }

    static double? Ratio(JsonElement s, string name)
    {
        if (!s.TryGetProperty(name, out var p)) return null;
        var parts = (p.GetString() ?? "").Split(':', '/');
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var b) && a > 0 && b > 0)
            return a / b;
        return null;
    }

    static bool IsRotated(JsonElement s)
    {
        if (s.TryGetProperty("tags", out var tags) && tags.TryGetProperty("rotate", out var r)
            && int.TryParse(r.GetString(), out var deg))
            return Math.Abs(deg) % 180 == 90;
        if (s.TryGetProperty("side_data_list", out var sd))
            foreach (var item in sd.EnumerateArray())
                if (item.TryGetProperty("rotation", out var rot) && Math.Abs((int)Math.Round(rot.GetDouble())) % 180 == 90)
                    return true;
        return false;
    }
}
