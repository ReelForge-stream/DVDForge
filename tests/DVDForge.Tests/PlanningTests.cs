using DVDForge.Core;

namespace DVDForge.Tests;

public class PlanningTests
{
    static MediaInfo Video(double minutes, double aspect = 16.0 / 9, int channels = 2) =>
        new($"v{minutes}.mp4", TimeSpan.FromMinutes(minutes), 1920, 1080, aspect, true, channels > 0, channels);

    [Fact]
    public void A_short_video_gets_the_best_quality_DVD_allows()
    {
        var plan = Planner.Plan([Video(20)], DiscSize.SingleLayer);
        Assert.Equal(Planner.MaxVideoKbps, plan.VideoKbps);
        Assert.Equal(Quality.Excellent, plan.Quality);
        Assert.True(plan.EstimatedBytes < plan.CapacityBytes);
    }

    [Fact]
    public void Quality_drops_to_fill_the_disc_and_never_overfills_it()
    {
        foreach (double minutes in new[] { 90.0, 120, 150, 200, 300 })
        {
            var plan = Planner.Plan([Video(minutes)], DiscSize.SingleLayer);
            if (!plan.Fits) continue;
            Assert.True(plan.EstimatedBytes <= plan.CapacityBytes, $"{minutes} min overfills: {plan.EstimatedBytes}");
            Assert.True(plan.EstimatedBytes > plan.CapacityBytes * 0.9 || plan.VideoKbps == Planner.MaxVideoKbps, $"{minutes} min wastes the disc");
        }
        Assert.Equal(Quality.VeryGood, Planner.Plan([Video(100)], DiscSize.SingleLayer).Quality);
        Assert.Equal(Quality.Good, Planner.Plan([Video(150)], DiscSize.SingleLayer).Quality);
    }

    [Fact]
    public void Too_long_says_so_and_a_dual_layer_disc_holds_twice_as_much()
    {
        Assert.False(Planner.Plan([Video(500)], DiscSize.SingleLayer).Fits);
        Assert.True(Planner.Plan([Video(500)], DiscSize.DualLayer).Fits);
        var single = Planner.Plan([], DiscSize.SingleLayer).GoodQualityCapacity;
        var dual = Planner.Plan([], DiscSize.DualLayer).GoodQualityCapacity;
        Assert.InRange(single.TotalMinutes, 170, 200);
        Assert.InRange(dual.TotalMinutes / single.TotalMinutes, 1.75, 1.9);
    }

    [Fact]
    public void Five_point_one_stays_only_if_every_video_has_it()
    {
        Assert.All(Planner.SameSound([Video(10, channels: 6), Video(10, channels: 6)]), m => Assert.True(m.Surround));
        Assert.All(Planner.SameSound([Video(10, channels: 6), Video(10, channels: 2)]), m => Assert.False(m.Surround));
    }

    [Theory]
    [InlineData(16.0 / 9, 720, 480, 0, 0)]      // already 16:9: fills the frame
    [InlineData(2.4, 720, 356, 0, 62)]          // a wide film: letterboxed
    [InlineData(4.0 / 3, 540, 480, 90, 0)]      // old 4:3 TV: pillarboxed
    [InlineData(9.0 / 16, 228, 480, 246, 0)]    // a phone held upright
    public void Every_shape_keeps_its_proportions_in_the_16x9_frame(double aspect, int w, int h, int x, int y)
    {
        Assert.Equal((w, h, x, y), Encoder.Fit(aspect));
    }

    [Fact]
    public void A_chapter_every_five_minutes_but_not_in_the_last_half_minute()
    {
        Assert.Equal("0", Planner.Chapters(TimeSpan.FromMinutes(4)));
        Assert.Equal("0,0:05:00,0:10:00", Planner.Chapters(TimeSpan.FromMinutes(12)));
        Assert.Equal("0,0:05:00", Planner.Chapters(TimeSpan.FromSeconds(10 * 60 + 20)));
        Assert.Equal("0,0:05:00,0:10:00,0:15:00,0:20:00,0:25:00,0:30:00,0:35:00,0:40:00,0:45:00,0:50:00,0:55:00,1:00:00",
            Planner.Chapters(TimeSpan.FromMinutes(62)));
    }

    [Fact]
    public void Encoder_args_make_a_DVD_title_with_the_planned_bitrate()
    {
        var a = Encoder.Args(Video(10, 2.4), 5200, "out.mpg");
        Assert.Contains("ntsc-dvd", a);
        Assert.Equal("5200k", a[a.IndexOf("-b:v") + 1]);
        Assert.Contains("scale=720:356:flags=lanczos,pad=720:480:0:62:black,setsar=32/27,fps=30000/1001,format=yuv420p", a);
        Assert.Equal("2", a[a.IndexOf("-ac") + 1]);
        Assert.Contains("-sn", a); // never subtitles

        var silent = Encoder.Args(Video(10, channels: 0), 5200, "out.mpg");
        Assert.Contains(silent, x => x.StartsWith("anullsrc", StringComparison.Ordinal));
        Assert.Equal("1:a:0", silent[silent.IndexOf("-map", silent.IndexOf("-map") + 1) + 1]);
    }

    [Fact]
    public void Probe_reads_shape_sound_and_rotation()
    {
        const string json = """
        {"streams":[
          {"codec_type":"video","width":1920,"height":1080,"sample_aspect_ratio":"1:1","side_data_list":[{"rotation":-90}]},
          {"codec_type":"audio","channels":6}],
         "format":{"duration":"125.5"}}
        """;
        var m = Probe.Parse("phone.mov", json);
        Assert.Equal(125.5, m.Duration.TotalSeconds, 3);
        Assert.Equal(1080.0 / 1920, m.DisplayAspect, 3); // turned upright
        Assert.True(m.Surround);

        var anamorphic = Probe.Parse("dvdrip.mkv", """{"streams":[{"codec_type":"video","width":720,"height":480,"sample_aspect_ratio":"32:27"}],"format":{"duration":"10"}}""");
        Assert.Equal(16.0 / 9, anamorphic.DisplayAspect, 2);
        Assert.False(anamorphic.HasAudio);
    }
}

public class MenuTests
{
    [Fact]
    public void Six_videos_a_page_with_page_buttons_between_them()
    {
        var pages = MenuLayout.Pages(14);
        Assert.Equal(3, pages.Count);
        Assert.Equal([1, 2, 3, 4, 5, 6], pages[0].Titles);
        Assert.Equal([13, 14], pages[2].Titles);
        Assert.DoesNotContain(pages[0].Buttons, b => b.Kind == ButtonKind.PreviousPage);
        Assert.Contains(pages[0].Buttons, b => b.Kind == ButtonKind.NextPage);
        Assert.Contains(pages[1].Buttons, b => b.Kind == ButtonKind.PreviousPage);
        Assert.DoesNotContain(pages[2].Buttons, b => b.Kind == ButtonKind.NextPage);
        Assert.Single(MenuLayout.Pages(1));
    }

    [Fact]
    public void Buttons_fit_the_TV_safe_area_and_never_overlap()
    {
        foreach (var page in MenuLayout.Pages(14))
        {
            var boxes = page.Buttons.Select(b => MenuLayout.ToDvd(b.Box)).ToList();
            foreach (var r in boxes)
            {
                Assert.InRange(r.Left, 34, 720 - 34); // inside the TV's action-safe area
                Assert.InRange(r.Right, 34, 720 - 34);
                Assert.InRange(r.Top, 24, 456);
                Assert.InRange(r.Bottom, 24, 456);
                Assert.True(r.Top % 2 == 0 && r.Bottom % 2 == 0);
            }
            for (int i = 0; i < boxes.Count; i++)
                for (int j = i + 1; j < boxes.Count; j++)
                    Assert.False(boxes[i].IntersectsWith(boxes[j]), $"{page.Buttons[i].Name} overlaps {page.Buttons[j].Name}");
        }
    }

    [Fact]
    public void The_remote_arrows_lead_somewhere_real()
    {
        foreach (var page in MenuLayout.Pages(10))
        {
            var names = page.Buttons.Select(b => b.Name).ToHashSet();
            foreach (var (name, n) in page.Neighbours)
            {
                Assert.Contains(name, names);
                foreach (var target in new[] { n.Up, n.Down, n.Left, n.Right })
                    if (target is not null) Assert.Contains(target, names);
            }
            // From Play all, down reaches a video
            Assert.StartsWith("t", page.Neighbours["play"].Down);
        }
    }

    [Fact]
    public void Letterboxed_highlights_sit_in_the_letterbox()
    {
        var r = MenuLayout.ToDvd(MenuLayout.PlayAll, letterbox: true);
        Assert.InRange(r.Top, 60, 420);
        Assert.InRange(r.Bottom, 60, 420);
    }

    [Fact]
    public void The_disc_starts_on_the_menu_and_play_all_runs_every_title()
    {
        var pages = MenuLayout.Pages(8);
        string xml = Authoring.Xml("out", pages, ["m1.mpg", "m2.mpg"],
            Enumerable.Range(1, 8).Select(i => $"t{i}.mpg").ToList(),
            Enumerable.Repeat(TimeSpan.FromMinutes(12), 8).ToList(), new bool[8]);
        Assert.Contains("<fpc>g0 = 0; jump vmgm menu 1;</fpc>", xml);
        Assert.Contains("<button name=\"play\">g0 = 1; jump title 1;</button>", xml);
        Assert.Contains("<button name=\"t7\">g0 = 0; jump title 7;</button>", xml);
        Assert.Contains("<button name=\"next\">jump vmgm menu 2;</button>", xml);
        Assert.Contains("<post>if (g0 == 1) jump title 2; call vmgm menu 1;</post>", xml);
        Assert.Contains("<post>if (g0 == 1) jump title 8; call vmgm menu 2;</post>", xml); // title 7 is on page 2
        Assert.Contains("<post>if (g0 == 1) { g0 = 0; call vmgm menu 1; } call vmgm menu 2;</post>", xml); // the last
        Assert.Contains("chapters=\"0,0:05:00,0:10:00\"", xml);
        Assert.Contains("<stream id=\"1\" mode=\"letterbox\"/>", xml);
    }
}

public class MenuPictureTests
{
    /// <summary>Draws a menu page and its highlights (written to DVDFORGE_PREVIEW when set, to look at).</summary>
    [Fact]
    public void A_menu_page_and_its_highlights_draw()
    {
        string dir = Environment.GetEnvironmentVariable("DVDFORGE_PREVIEW") ?? Path.Combine(Path.GetTempPath(), "dvdforge-menu");
        Directory.CreateDirectory(dir);
        var pages = MenuLayout.Pages(8);
        var names = new[] { "Dog Man", "Paddington 2", "Moana", "Bluey: The Sign", "Our Trip to Yellowstone 2026", "Toy Story", "Up", "Inside Out" };
        var lengths = new[] { 89, 104, 107, 28, 14, 81, 96, 95 }.Select(m => TimeSpan.FromMinutes(m)).ToList();
        string?[] thumbs = new string?[8];
        MenuRenderer.Background(pages[0], "Road Trip Movies", names, lengths, thumbs, Path.Combine(dir, "page1.png"));
        MenuRenderer.Background(pages[1], "Road Trip Movies", names, lengths, thumbs, Path.Combine(dir, "page2.png"));
        MenuRenderer.Highlight(pages[0], MenuRenderer.HighlightColor, false, Path.Combine(dir, "hl.png"));
        MenuRenderer.Highlight(pages[0], MenuRenderer.HighlightColor, true, Path.Combine(dir, "hl-letter.png"));
        using var bg = SkiaSharp.SKBitmap.Decode(Path.Combine(dir, "page1.png"));
        Assert.Equal(720, bg.Width);
        Assert.Equal(480, bg.Height);
        // the highlight has only transparent and one colour: what a DVD subpicture can show
        using var hl = SkiaSharp.SKBitmap.Decode(Path.Combine(dir, "hl.png"));
        var colours = new HashSet<uint>();
        for (int y = 0; y < hl.Height; y += 2)
            for (int x = 0; x < hl.Width; x++)
                colours.Add((uint)hl.GetPixel(x, y));
        Assert.InRange(colours.Count, 2, 2);
    }
}
