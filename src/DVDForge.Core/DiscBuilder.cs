namespace DVDForge.Core;

/// <summary>A video going on the disc, and the name its menu card shows.</summary>
public sealed record DiscItem(MediaInfo Media, string Name);

/// <summary>Where a build is: which step, what it's doing, and how far through the whole job (0..1).</summary>
public sealed record BuildProgress(string Step, string Detail, double Overall);

/// <summary>
/// Makes a DVD-Video folder (VIDEO_TS) from any videos:
///   1. plan one video bitrate that fills the disc,
///   2. convert each video (ffmpeg),
///   3. draw the menu pages and add their button highlights (SkiaSharp, ffmpeg, spumux),
///   4. put it together (dvdauthor).
/// Burning or saving an ISO is the app's part (Windows' own disc engine).
/// </summary>
public sealed class DiscBuilder(Tools tools)
{
    // How the progress bar is shared out: converting is nearly all the time.
    const double PrepShare = 0.02, ConvertShare = 0.88, MenuShare = 0.04, AuthorShare = 0.06;

    /// <summary>Builds the disc in <paramref name="workDir"/>; returns the folder holding VIDEO_TS and AUDIO_TS.</summary>
    public async Task<string> BuildAsync(string discTitle, IReadOnlyList<DiscItem> items, DiscSize size, string workDir,
        IProgress<BuildProgress>? progress = null, CancellationToken ct = default)
    {
        if (items.Count == 0) throw new InvalidOperationException("Add at least one video.");
        if (items.Count > 99) throw new InvalidOperationException("A DVD holds at most 99 videos.");
        discTitle = string.IsNullOrWhiteSpace(discTitle) ? "My DVD" : discTitle.Trim();

        var media = Planner.SameSound(items.Select(i => i.Media).ToList());
        var plan = Planner.Plan(media, size);
        if (!plan.Fits)
            throw new InvalidOperationException(
                $"{Planner.Length(plan.TotalLength)} of video is too long for a {(size == DiscSize.DualLayer ? "dual-layer" : "single-layer")} DVD. " +
                (size == DiscSize.SingleLayer ? "Use a dual-layer disc, or " : "") + "take some videos off.");

        Directory.CreateDirectory(workDir);
        string temp = Path.Combine(workDir, "work");
        string disc = Path.Combine(workDir, "disc");
        if (Directory.Exists(disc)) Directory.Delete(disc, recursive: true);
        Directory.CreateDirectory(temp);

        // Converted titles and the finished disc are both on disk for a while: about twice the disc's size.
        long need = plan.EstimatedBytes * 2 + 200_000_000;
        var free = FreeBytes(workDir);
        if (free is { } f && f < need)
            throw new IOException(
                $"Not enough free space in {Path.GetPathRoot(Path.GetFullPath(workDir))}: about {need / 1e9:0.0} GB is needed, {f / 1e9:0.0} GB is free.");

        void Report(string step, string detail, double overall) => progress?.Report(new BuildProgress(step, detail, Math.Clamp(overall, 0, 1)));

        try
        {
            // Thumbnails for the menu cards
            Report("Getting ready", "Taking pictures for the menu", 0);
            var thumbs = new List<string?>();
            for (int i = 0; i < media.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                thumbs.Add(media[i].HasVideo ? await Encoder.ThumbnailAsync(tools, media[i], Path.Combine(temp, $"thumb{i + 1:00}.png"), ct) : null);
                Report("Getting ready", "Taking pictures for the menu", PrepShare * (i + 1) / media.Count);
            }

            // Convert
            double total = media.Sum(m => Math.Max(1, m.Duration.TotalSeconds)), done = 0;
            var titleFiles = new List<string>();
            for (int i = 0; i < media.Count; i++)
            {
                var m = media[i];
                string outFile = Path.Combine(temp, $"title{i + 1:00}.mpg");
                double share = Math.Max(1, m.Duration.TotalSeconds) / total, before = done;
                string step = $"Converting {i + 1} of {media.Count}", name = items[i].Name;
                var p = new Progress<double>(x => Report(step, name, PrepShare + ConvertShare * (before + share * x)));
                Report(step, name, PrepShare + ConvertShare * before);
                await Encoder.RunAsync(tools, m, plan.VideoKbps, outFile, p, ct);
                done += share;
                titleFiles.Add(outFile);
            }

            // Menus
            Report("Making the menu", "", PrepShare + ConvertShare);
            var pages = MenuLayout.Pages(media.Count);
            var names = items.Select(i => i.Name).ToList();
            var lengths = media.Select(m => m.Duration).ToList();
            string hlWide = Path.Combine(temp, "hl-wide.png"), selWide = Path.Combine(temp, "sel-wide.png");
            string hlLetter = Path.Combine(temp, "hl-letter.png"), selLetter = Path.Combine(temp, "sel-letter.png");
            var menuFiles = new List<string>();
            foreach (var page in pages)
            {
                ct.ThrowIfCancellationRequested();
                string bg = Path.Combine(temp, $"menu{page.Number}.png");
                MenuRenderer.Background(page, discTitle, names, lengths, thumbs, bg);
                MenuRenderer.Highlight(page, MenuRenderer.HighlightColor, false, hlWide);
                MenuRenderer.Highlight(page, MenuRenderer.SelectColor, false, selWide);
                MenuRenderer.Highlight(page, MenuRenderer.HighlightColor, true, hlLetter);
                MenuRenderer.Highlight(page, MenuRenderer.SelectColor, true, selLetter);
                string plain = Path.Combine(temp, $"menu{page.Number}.mpg");
                await MakeMenuVideoAsync(bg, plain, ct);

                // two highlight streams: widescreen (0) then letterbox (1)
                string wide = Path.Combine(temp, $"menu{page.Number}-w.mpg");
                string both = Path.Combine(temp, $"menu{page.Number}-wl.mpg");
                await SpumuxAsync(page, hlWide, selWide, letterbox: false, plain, wide, temp, ct);
                await SpumuxAsync(page, hlLetter, selLetter, letterbox: true, wide, both, temp, ct);
                menuFiles.Add(both);
            }

            // Put the disc together
            Report("Building the disc", "", PrepShare + ConvertShare + MenuShare);
            string xml = Path.Combine(temp, "dvdauthor.xml");
            await File.WriteAllTextAsync(xml, Authoring.Xml(disc, pages, menuFiles, titleFiles, lengths,
                media.Select(m => m.Surround).ToArray()), ct);
            var r = await Runner.RunAsync(tools.DvdAuthor, ["-x", xml], ct, workDir: temp, env: Ntsc);
            if (r.ExitCode != 0 || !File.Exists(Path.Combine(disc, "VIDEO_TS", "VIDEO_TS.IFO")))
                throw new InvalidOperationException($"Couldn't build the disc:{Environment.NewLine}{Runner.Tail(r.Error + r.Output)}");
            Directory.CreateDirectory(Path.Combine(disc, "AUDIO_TS")); // some old players look for it

            long size2 = Directory.EnumerateFiles(disc, "*", SearchOption.AllDirectories).Sum(p => new FileInfo(p).Length);
            if (size2 > Planner.Capacity(plan.Size) + 150_000_000)
                throw new InvalidOperationException(
                    $"The disc came out at {size2 / 1e9:0.00} GB, more than a {(plan.Size == DiscSize.DualLayer ? "dual-layer" : "single-layer")} DVD holds. Take a video off and try again.");

            Report("Done", "", 1);
            return disc;
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { /* best effort */ }
        }
    }

    static readonly Dictionary<string, string> Ntsc = new() { ["VIDEO_FORMAT"] = "NTSC" };

    /// <summary>A one-second menu video of the still (with silence: some players want sound), held by dvdauthor.</summary>
    async Task MakeMenuVideoAsync(string png, string output, CancellationToken ct)
    {
        var r = await Runner.RunAsync(tools.Ffmpeg,
        [
            "-hide_banner", "-nostdin", "-y", "-loop", "1", "-i", png,
            "-f", "lavfi", "-i", "anullsrc=channel_layout=stereo:sample_rate=48000",
            "-t", "1", "-vf", "setsar=32/27,format=yuv420p", "-target", "ntsc-dvd", "-aspect", "16:9",
            "-b:v", "6000k", "-c:a", "ac3", "-b:a", "192k", "-ac", "2", output,
        ], ct);
        if (r.ExitCode != 0) throw new InvalidOperationException($"Couldn't make the menu:{Environment.NewLine}{Runner.Tail(r.Error)}");
    }

    async Task SpumuxAsync(MenuPage page, string hl, string sel, bool letterbox, string input, string output, string dir, CancellationToken ct)
    {
        string xml = Path.Combine(dir, $"spumux{page.Number}{(letterbox ? "l" : "w")}.xml");
        await File.WriteAllTextAsync(xml, MenuRenderer.SpumuxXml(page, hl, sel, letterbox), ct);
        var args = new List<string>();
        if (letterbox) args.AddRange(["-s", "1"]);
        args.Add(xml);
        var r = await Runner.RunAsync(tools.Spumux, args, ct, stdinFile: input, stdoutFile: output, workDir: dir, env: Ntsc);
        if (r.ExitCode != 0 || new FileInfo(output).Length == 0)
            throw new InvalidOperationException($"Couldn't add the menu buttons:{Environment.NewLine}{Runner.Tail(r.Error)}");
    }

    static long? FreeBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return root is null ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }
}
