namespace DVDForge.Core;

/// <summary>Single layer (4.7 GB) or dual layer (8.5 GB) blank DVDs.</summary>
public enum DiscSize
{
    SingleLayer,
    DualLayer,
}

/// <summary>How good the picture will be at a video bitrate, in words.</summary>
public enum Quality
{
    TooLong,
    Low,
    Okay,
    Good,
    VeryGood,
    Excellent,
}

/// <summary>How the videos fit on the disc: one video bitrate for everything, sized to fill it.</summary>
public sealed record DiscPlan(
    DiscSize Size,
    TimeSpan TotalLength,
    int VideoKbps,
    Quality Quality,
    long EstimatedBytes,
    long CapacityBytes,
    /// <summary>How long the disc could hold at Good quality, to show "1 h 40 min of about 2 h 50 min".</summary>
    TimeSpan GoodQualityCapacity)
{
    public bool Fits => Quality != Quality.TooLong;
    public double FillFraction => CapacityBytes == 0 ? 0 : Math.Min(1.5, (double)EstimatedBytes / CapacityBytes);
}

public static class Planner
{
    // What really fits on a blank disc (IFOs, the file system and a safety margin take the rest).
    public static long Capacity(DiscSize s) => s == DiscSize.DualLayer ? 8_100_000_000L : 4_450_000_000L;

    public const int MaxVideoKbps = 8000;   // with audio and mux overhead, well under DVD's 10.08 Mbps
    public const int MinVideoKbps = 1200;   // below this a DVD looks like mush
    public const int StereoKbps = 192;
    public const int SurroundKbps = 384;
    const double MuxOverhead = 1.025;      // MPEG program stream packing
    const long MenuBytesPerPage = 6_000_000;

    public static int AudioKbps(MediaInfo m) => m.Surround ? SurroundKbps : StereoKbps;

    /// <summary>
    /// One kind of sound for the whole disc (a title set describes its audio once): 5.1 only if every video has it,
    /// otherwise stereo for all.
    /// </summary>
    public static IReadOnlyList<MediaInfo> SameSound(IReadOnlyList<MediaInfo> titles) =>
        titles.Count > 0 && titles.All(t => t.Surround)
            ? titles
            : titles.Select(t => t.Surround ? t with { AudioChannels = 2 } : t).ToList();

    public static Quality Rate(int kbps) => kbps switch
    {
        < MinVideoKbps => Quality.TooLong,
        < 2000 => Quality.Low,
        < 3000 => Quality.Okay,
        < 4500 => Quality.Good,
        < 6000 => Quality.VeryGood,
        _ => Quality.Excellent,
    };

    public static string Describe(Quality q) => q switch
    {
        Quality.TooLong => "Too long for this disc",
        Quality.Low => "Low quality",
        Quality.Okay => "OK quality",
        Quality.Good => "Good quality",
        Quality.VeryGood => "Very good quality",
        _ => "Excellent quality",
    };

    public static int MenuPages(int titles) => titles <= 1 ? 1 : (int)Math.Ceiling(titles / (double)MenuLayout.PerPage);

    /// <summary>The single video bitrate that fills the disc with every title, capped at DVD's best.</summary>
    public static DiscPlan Plan(IReadOnlyList<MediaInfo> titles, DiscSize size)
    {
        titles = SameSound(titles);
        long capacity = Capacity(size);
        double seconds = titles.Sum(t => Math.Max(1, t.Duration.TotalSeconds));
        double audioBits = titles.Sum(t => AudioKbps(t) * 1000.0 * Math.Max(1, t.Duration.TotalSeconds));
        long menus = MenuPages(titles.Count) * MenuBytesPerPage;

        int kbps;
        if (titles.Count == 0)
            kbps = MaxVideoKbps;
        else
        {
            double videoBits = (capacity - menus) * 8.0 / MuxOverhead - audioBits;
            kbps = (int)Math.Floor(videoBits / seconds / 1000.0);
            kbps = Math.Min(MaxVideoKbps, kbps);
        }

        long estimate = titles.Count == 0 ? 0 : (long)(((Math.Max(kbps, 0) * 1000.0 * seconds + audioBits) * MuxOverhead) / 8 + menus);

        // How long the disc holds at the low end of Good (3000 kbps) with stereo sound.
        double goodSeconds = ((capacity - MenuBytesPerPage) * 8.0 / MuxOverhead) / ((3000 + StereoKbps) * 1000.0);

        return new DiscPlan(size, TimeSpan.FromSeconds(seconds == 0 && titles.Count == 0 ? 0 : seconds), Math.Max(kbps, 0),
            Rate(kbps), estimate, capacity, TimeSpan.FromSeconds(goodSeconds));
    }

    /// <summary>"1 h 42 min", "42 min", "50 s".</summary>
    public static string Length(TimeSpan t)
    {
        if (t.TotalMinutes < 1) return $"{(int)t.TotalSeconds} s";
        int h = (int)t.TotalHours, m = t.Minutes;
        return h > 0 ? $"{h} h {m} min" : $"{m} min";
    }

    /// <summary>A chapter every 5 minutes: "0,5:00,10:00" for dvdauthor.</summary>
    public static string Chapters(TimeSpan length, int everyMinutes = 5)
    {
        var marks = new List<string> { "0" };
        for (int m = everyMinutes; m * 60 < length.TotalSeconds - 30; m += everyMinutes)
            marks.Add($"{m / 60}:{m % 60:00}:00");
        return string.Join(',', marks);
    }
}
