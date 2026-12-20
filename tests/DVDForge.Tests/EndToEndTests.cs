using System.Diagnostics;
using DVDForge.Core;

namespace DVDForge.Tests;

/// <summary>
/// Builds a real DVD from generated videos with the real tools (ffmpeg, ffprobe, dvdauthor, spumux). Skipped where
/// they aren't installed. On CI's Windows runner it runs with our own Windows builds of dvdauthor and spumux.
/// </summary>
public class EndToEndTests
{
    static readonly Tools Tools = Tools.Find();
    static bool HaveTools => Tools.Missing().Count == 0;

    /// <summary>Skips without the tools, except on CI (DVDFORGE_REQUIRE_TOOLS=1), where missing tools are a failure.</summary>
    static void NeedTools()
    {
        if (Environment.GetEnvironmentVariable("DVDFORGE_REQUIRE_TOOLS") == "1")
            Assert.True(HaveTools, "Missing tools: " + string.Join(", ", Tools.Missing()));
        Skip.IfNot(HaveTools, "ffmpeg, ffprobe, dvdauthor or spumux isn't installed");
    }

    static async Task<string> Clip(string dir, string name, string size, double seconds, bool audio, int channels = 2)
    {
        string path = Path.Combine(dir, name);
        var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-f", "lavfi", "-i", $"testsrc2=size={size}:rate=25:duration={seconds}" };
        if (audio) args.AddRange(["-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}", "-ac", channels.ToString()]);
        args.AddRange(["-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p"]);
        if (audio) args.AddRange(["-c:a", "aac", "-shortest"]);
        args.Add(path);
        var r = await Runner.RunAsync(Tools.Ffmpeg, args, CancellationToken.None);
        Assert.True(r.ExitCode == 0, r.Error);
        return path;
    }

    [SkippableFact]
    public async Task Seven_videos_of_every_shape_become_a_two_page_DVD()
    {
        NeedTools();
        string dir = Path.Combine(Path.GetTempPath(), "dvdforge-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var clips = new (string File, string Size, bool Audio)[]
            {
                ("film.mp4", "1920x800", true),     // 2.4:1
                ("tv.mkv", "640x480", true),        // 4:3
                ("phone.mp4", "540x960", true),     // upright
                ("silent.mp4", "1280x720", false),  // no sound
                ("hd.mp4", "1280x720", true),
                ("square.mp4", "720x720", true),
                ("last one.mp4", "1280x720", true), // page 2, with a space in its name
            };
            var items = new List<DiscItem>();
            foreach (var c in clips)
            {
                string path = await Clip(dir, c.File, c.Size, 4, c.Audio);
                var m = await Probe.RunAsync(Tools, path);
                items.Add(new DiscItem(m, Path.GetFileNameWithoutExtension(c.File)));
            }

            var steps = new List<BuildProgress>();
            var progress = new SyncProgress<BuildProgress>(steps.Add);
            string disc = await new DiscBuilder(Tools).BuildAsync("Road Trip Movies", items, DiscSize.SingleLayer,
                Path.Combine(dir, "out"), progress);

            string videoTs = Path.Combine(disc, "VIDEO_TS");
            Assert.True(File.Exists(Path.Combine(videoTs, "VIDEO_TS.IFO")));
            Assert.True(File.Exists(Path.Combine(videoTs, "VIDEO_TS.VOB")), "the menus");
            Assert.True(File.Exists(Path.Combine(videoTs, "VTS_01_0.IFO")));
            Assert.True(File.Exists(Path.Combine(videoTs, "VTS_01_1.VOB")), "the titles");
            Assert.True(Directory.Exists(Path.Combine(disc, "AUDIO_TS")));
            Assert.False(Directory.Exists(Path.Combine(dir, "out", "work")), "the work files are cleaned up");

            Assert.Contains(steps, s => s.Step == "Converting 7 of 7");
            Assert.Equal(1.0, steps[^1].Overall);
            Assert.True(steps.Zip(steps.Skip(1)).All(p => p.Second.Overall >= p.First.Overall - 1e-9), "progress only goes forward");

            // The disc image: DVD order, title sets where VIDEO_TS.IFO says, every file intact
            string iso = Path.Combine(dir, "disc.iso");
            DvdImage.Write(disc, iso, "Road Trip Movies");
            ImageTests.TitleSetsWhereTheMenuSays(iso);
            var onImage = ImageTests.IsoFiles(iso);
            using (var img = File.OpenRead(iso))
                foreach (var f in Directory.GetFiles(videoTs))
                {
                    var (sector, size) = onImage[Path.GetFileName(f)];
                    Assert.Equal(new FileInfo(f).Length, size);
                    var a = File.ReadAllBytes(f);
                    var b = new byte[a.Length];
                    img.Position = sector * 2048;
                    img.ReadExactly(b);
                    Assert.True(a.AsSpan().SequenceEqual(b), Path.GetFileName(f) + " differs in the image");
                }

            // lsdvd and udfinfo (where installed) read the image the way a player and a UDF checker do
            if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/lsdvd"))
            {
                var fromImage = await Runner.RunAsync("lsdvd", ["-x", iso], CancellationToken.None);
                Assert.Contains("Title: 07", fromImage.Output);
                Assert.Contains("Disc Title: ROAD_TRIP_MOVIES", fromImage.Output);
            }
            if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/udfinfo"))
            {
                var udf = await Runner.RunAsync("udfinfo", [iso], CancellationToken.None);
                Assert.Equal(0, udf.ExitCode);
                Assert.Contains("udfrev=1.02", udf.Output);
                Assert.Contains("integrity=closed", udf.Output);
            }
            if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/lsdvd"))
            {
                var r = await Runner.RunAsync("lsdvd", ["-x", disc], CancellationToken.None);
                Assert.Contains("Title: 07", r.Output);
                Assert.DoesNotContain("Title: 08", r.Output);
                Assert.Contains("Aspect ratio: 16/9", r.Output);
                Assert.Contains("Format: NTSC", r.Output);
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [SkippableFact]
    public async Task Cancelling_stops_the_conversion_and_cleans_up()
    {
        NeedTools();
        string dir = Path.Combine(Path.GetTempPath(), "dvdforge-cancel-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string path = await Clip(dir, "long.mp4", "1280x720", 120, true);
            var m = await Probe.RunAsync(Tools, path);
            using var cts = new CancellationTokenSource();
            var sw = Stopwatch.StartNew();
            var progress = new SyncProgress<BuildProgress>(p => { if (p.Step.StartsWith("Converting") && p.Overall > 0.05) cts.Cancel(); });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new DiscBuilder(Tools).BuildAsync("x", [new DiscItem(m, "long")], DiscSize.SingleLayer, Path.Combine(dir, "out"), progress, cts.Token));
            Assert.False(Directory.Exists(Path.Combine(dir, "out", "work")));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>IProgress that calls straight back (Progress&lt;T&gt; would post to the thread pool).</summary>
    sealed class SyncProgress<T>(Action<T> act) : IProgress<T>
    {
        public void Report(T value)
        {
            lock (this) act(value);
        }
    }
}
