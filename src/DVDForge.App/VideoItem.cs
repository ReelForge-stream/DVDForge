using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using DVDForge.Core;

namespace DVDForge.App;

/// <summary>A video in the list: what ffprobe found, the name its menu card shows, and its picture.</summary>
public sealed class VideoItem(MediaInfo media) : INotifyPropertyChanged
{
    public MediaInfo Media { get; } = media;

    string name = CleanName(media.Path);
    public string Name
    {
        get => name;
        set { if (name != value) { name = value; Changed(); } }
    }

    ImageSource? thumb;
    public ImageSource? Thumb
    {
        get => thumb;
        set { thumb = value; Changed(); }
    }

    /// <summary>Where the thumbnail is on disk, for the menu.</summary>
    public string? ThumbPath { get; set; }

    int number;
    public int Number
    {
        get => number;
        set { if (number != value) { number = value; Changed(); } }
    }

    public string Details
    {
        get
        {
            var bits = new List<string> { Planner.Length(Media.Duration) };
            if (Media.HasVideo)
            {
                double a = Media.DisplayAspect;
                bits.Add(Math.Abs(a - 16 / 9.0) < 0.05 ? "16:9" : Math.Abs(a - 4 / 3.0) < 0.05 ? "4:3" : a > 2.1 ? "Wide" : a < 1 ? "Tall" : $"{a:0.00}:1");
            }
            else bits.Add("Sound only");
            if (!Media.HasAudio) bits.Add("No sound");
            else if (Media.Surround) bits.Add("5.1");
            bits.Add(System.IO.Path.GetFileName(Media.Path));
            return string.Join("  ·  ", bits);
        }
    }

    /// <summary>"the.lego.movie.2014.1080p.mkv" → "The Lego Movie 2014".</summary>
    internal static string CleanName(string path)
    {
        string n = System.IO.Path.GetFileNameWithoutExtension(path).Replace('.', ' ').Replace('_', ' ');
        n = System.Text.RegularExpressions.Regex.Replace(n,
            @"\b(2160p|1080p|720p|480p|4k|uhd|hdr|x264|x265|h264|h265|hevc|bluray|blu ray|brrip|bdrip|webrip|web dl|webdl|dvdrip|aac|ac3|dts|yify|rarbg)\b.*$",
            "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        n = System.Text.RegularExpressions.Regex.Replace(n, @"[\[\(]\s*[\]\)]|\s+", " ").Trim(' ', '-', '[', '(');
        if (n.Length == 0) n = System.IO.Path.GetFileNameWithoutExtension(path);
        if (n == n.ToLowerInvariant()) n = System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(n);
        return n;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}
