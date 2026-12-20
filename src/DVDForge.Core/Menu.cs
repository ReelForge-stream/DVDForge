using System.Globalization;
using System.Reflection;
using System.Text;
using SkiaSharp;

namespace DVDForge.Core;

/// <summary>What a menu button does on the disc.</summary>
public enum ButtonKind
{
    PlayAll,
    Title,
    PreviousPage,
    NextPage,
}

/// <summary>
/// A button on a menu page, in the 854×480 design space (16:9 with square pixels). Title is the disc-wide title
/// number (1-based) for a Title button.
/// </summary>
public sealed record MenuButton(string Name, ButtonKind Kind, SKRectI Box, int Title = 0);

/// <summary>A menu page: which titles it shows and its buttons, with who's next to whom for the remote's arrows.</summary>
public sealed record MenuPage(int Number, int PageCount, IReadOnlyList<int> Titles, IReadOnlyList<MenuButton> Buttons)
{
    /// <summary>Neighbour for each arrow key, by button name (spumux falls back to its own guess where null).</summary>
    public Dictionary<string, (string? Up, string? Down, string? Left, string? Right)> Neighbours { get; } = new();
}

/// <summary>Where everything goes on a menu page.</summary>
public static class MenuLayout
{
    public const int DesignW = 854, DesignH = 480;
    public const int PerPage = 6;
    public const int Cols = 3;
    public const int CardW = 200, ThumbH = 112, CardH = 146, GapX = 26, GapY = 24;
    public const int GridX = (DesignW - (Cols * CardW + (Cols - 1) * GapX)) / 2, GridY = 128;
    public static readonly SKRectI PlayAll = new(DesignW - 60 - 176, 42, DesignW - 60, 90);
    public static readonly SKRectI Prev = new(46, 196, 84, 256);
    public static readonly SKRectI Next = new(DesignW - 84, 196, DesignW - 46, 256);

    public static SKRectI Card(int slot)
    {
        int col = slot % Cols, row = slot / Cols;
        int x = GridX + col * (CardW + GapX), y = GridY + row * (CardH + GapY);
        return new SKRectI(x, y, x + CardW, y + CardH);
    }

    public static IReadOnlyList<MenuPage> Pages(int titleCount)
    {
        int pageCount = Planner.MenuPages(titleCount);
        var pages = new List<MenuPage>();
        for (int p = 0; p < pageCount; p++)
        {
            var titles = Enumerable.Range(p * PerPage + 1, Math.Min(PerPage, titleCount - p * PerPage)).ToList();
            var buttons = new List<MenuButton> { new("play", ButtonKind.PlayAll, PlayAll) };
            for (int i = 0; i < titles.Count; i++) buttons.Add(new($"t{titles[i]}", ButtonKind.Title, Card(i), titles[i]));
            if (p > 0) buttons.Add(new("prev", ButtonKind.PreviousPage, Prev));
            if (p < pageCount - 1) buttons.Add(new("next", ButtonKind.NextPage, Next));
            var page = new MenuPage(p + 1, pageCount, titles, buttons);

            // Remote arrows: Play all sits above the grid's right column; Prev/Next at the grid's sides.
            string? Cell(int slot) => slot >= 0 && slot < titles.Count ? $"t{titles[slot]}" : null;
            string? prev = p > 0 ? "prev" : null, next = p < pageCount - 1 ? "next" : null;
            page.Neighbours["play"] = (null, Cell(Math.Min(2, titles.Count - 1)) ?? Cell(0), Cell(Math.Min(2, titles.Count - 1)) ?? prev, next);
            for (int i = 0; i < titles.Count; i++)
            {
                int col = i % Cols, row = i / Cols;
                string? up = row == 0 ? "play" : Cell(i - Cols);
                string? down = Cell(i + Cols) ?? (row == 0 && titles.Count > Cols ? Cell(titles.Count - 1) : null);
                string? left = col == 0 ? prev : Cell(i - 1);
                string? right = col < Cols - 1 && i + 1 < titles.Count ? Cell(i + 1) : next;
                page.Neighbours[$"t{titles[i]}"] = (up, down, left, right);
            }
            if (prev is not null) page.Neighbours["prev"] = ("play", null, null, Cell(0));
            if (next is not null)
            {
                int lastInFirstRow = Math.Min(Cols, titles.Count) - 1;
                page.Neighbours["next"] = ("play", null, Cell(lastInFirstRow), null);
            }
            pages.Add(page);
        }
        return pages;
    }

    /// <summary>A design-space rectangle on the DVD's 720×480 frame (16:9, so x is squeezed).</summary>
    public static SKRectI ToDvd(SKRectI r, bool letterbox = false)
    {
        double sx = 720.0 / DesignW;
        int x0 = (int)Math.Floor(r.Left * sx), x1 = (int)Math.Ceiling(r.Right * sx);
        int y0 = r.Top, y1 = r.Bottom;
        if (letterbox)
        {
            // A 4:3 TV shows a 16:9 menu as a letterbox: three quarters the height, 60 lines down.
            y0 = 60 + (int)Math.Floor(y0 * 0.75);
            y1 = 60 + (int)Math.Ceiling(y1 * 0.75);
        }
        // subpicture buttons want even lines
        y0 -= y0 % 2;
        y1 += y1 % 2;
        return new SKRectI(x0, y0, x1, y1);
    }
}

/// <summary>Draws the menu pages: the background (with thumbnails and names) and the button highlights for spumux.</summary>
public static class MenuRenderer
{
    static readonly SKColor Bg = SKColor.Parse("#14163A"), Bg2 = SKColor.Parse("#232766"), Card = SKColor.Parse("#1F2257");
    static readonly SKColor Sky = SKColor.Parse("#4CC2FF"), Sun = SKColor.Parse("#FFC83D"), Ink = SKColors.White, Muted = SKColor.Parse("#C9CCF2");

    static SKTypeface? _display, _body;
    static SKTypeface Display => _display ??= LoadFont("Fredoka-Bold.ttf");
    static SKTypeface Body => _body ??= LoadFont("Nunito-ExtraBold.ttf");

    static SKTypeface LoadFont(string name)
    {
        var asm = typeof(MenuRenderer).Assembly;
        string res = asm.GetManifestResourceNames().First(n => n.EndsWith(name, StringComparison.Ordinal));
        using var s = asm.GetManifestResourceStream(res)!;
        return SKTypeface.FromStream(s) ?? SKTypeface.Default;
    }

    /// <summary>Our fonts only have Latin letters: anything else is drawn with a system font that has them.</summary>
    static SKFont FontFor(SKTypeface face, float size, string text)
    {
        var font = new SKFont(face, size) { Edging = SKFontEdging.Antialias, Subpixel = true };
        if (!font.ContainsGlyphs(text))
        {
            int cp = text.EnumerateRunes().FirstOrDefault(r => !font.ContainsGlyph(r.Value)).Value;
            var fallback = SKFontManager.Default.MatchCharacter(cp);
            if (fallback is not null) font = new SKFont(fallback, size) { Edging = SKFontEdging.Antialias, Subpixel = true };
        }
        return font;
    }

    static string Fit(string text, SKFont font, float max)
    {
        if (font.MeasureText(text) <= max) return text;
        while (text.Length > 1 && font.MeasureText(text + "…") > max) text = text[..^1];
        return text.TrimEnd() + "…";
    }

    /// <summary>The page's background at 720×480 (squeezed for 16:9), as a PNG.</summary>
    public static void Background(MenuPage page, string discTitle, IReadOnlyList<string> names, IReadOnlyList<TimeSpan> lengths,
        IReadOnlyList<string?> thumbnails, string pngPath)
    {
        using var design = new SKBitmap(MenuLayout.DesignW, MenuLayout.DesignH);
        using (var c = new SKCanvas(design))
        {
            using var bgPaint = new SKPaint
            {
                Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(MenuLayout.DesignW, MenuLayout.DesignH),
                    [Bg2, Bg], null, SKShaderTileMode.Clamp),
            };
            c.DrawRect(0, 0, MenuLayout.DesignW, MenuLayout.DesignH, bgPaint);

            // a faint film strip across the top
            using var strip = new SKPaint { Color = Sky.WithAlpha(28), IsAntialias = true };
            for (int x = 8; x < MenuLayout.DesignW; x += 28) c.DrawRoundRect(new SKRect(x, 10, x + 14, 20), 3, 3, strip);

            using var white = new SKPaint { Color = Ink, IsAntialias = true };
            using var muted = new SKPaint { Color = Muted, IsAntialias = true };
            using var dark = new SKPaint { Color = SKColor.Parse("#14163A"), IsAntialias = true };

            var titleFont = FontFor(Display, 38, discTitle);
            c.DrawText(Fit(discTitle, titleFont, 560), 60, 78, SKTextAlign.Left, titleFont, white);
            string sub = page.PageCount > 1
                ? $"{names.Count} videos · {Planner.Length(TimeSpan.FromTicks(lengths.Sum(l => l.Ticks)))} · page {page.Number} of {page.PageCount}"
                : $"{names.Count} {(names.Count == 1 ? "video" : "videos")} · {Planner.Length(TimeSpan.FromTicks(lengths.Sum(l => l.Ticks)))}";
            var subFont = FontFor(Body, 15, sub);
            c.DrawText(sub, 62, 104, SKTextAlign.Left, subFont, muted);

            // Play all
            using var sun = new SKPaint { Color = Sun, IsAntialias = true };
            var pa = MenuLayout.PlayAll;
            c.DrawRoundRect(new SKRect(pa.Left, pa.Top, pa.Right, pa.Bottom), 24, 24, sun);
            DrawPlay(c, pa.Left + 30, pa.MidY, 9, dark);
            var paFont = FontFor(Display, 21, "Play all");
            c.DrawText("Play all", pa.Left + 48, pa.MidY + 7, SKTextAlign.Left, paFont, dark);

            using var cardPaint = new SKPaint { Color = Card, IsAntialias = true };
            using var thumbBg = new SKPaint { Color = SKColor.Parse("#0E1030") };
            foreach (var b in page.Buttons.Where(b => b.Kind == ButtonKind.Title))
            {
                int i = b.Title - 1;
                var r = b.Box;
                c.DrawRoundRect(new SKRect(r.Left, r.Top, r.Right, r.Bottom), 10, 10, cardPaint);
                var thumbRect = new SKRect(r.Left + 6, r.Top + 6, r.Right - 6, r.Top + MenuLayout.ThumbH);
                c.Save();
                c.ClipRoundRect(new SKRoundRect(thumbRect, 6, 6), antialias: true);
                c.DrawRect(thumbRect, thumbBg);
                if (thumbnails[i] is { } tp && File.Exists(tp))
                {
                    using var img = SKBitmap.Decode(tp);
                    if (img is not null)
                    {
                        // cover the box, cropping the middle
                        float scale = Math.Max(thumbRect.Width / img.Width, thumbRect.Height / img.Height);
                        float w = img.Width * scale, h = img.Height * scale;
                        var dst = new SKRect(thumbRect.MidX - w / 2, thumbRect.MidY - h / 2, thumbRect.MidX + w / 2, thumbRect.MidY + h / 2);
                        using var imgPaint = new SKPaint { IsAntialias = true };
                        c.DrawImage(SKImage.FromBitmap(img), dst, new SKSamplingOptions(SKCubicResampler.Mitchell), imgPaint);
                    }
                }
                else
                {
                    DrawPlay(c, thumbRect.MidX, thumbRect.MidY, 14, new SKPaint { Color = Sky.WithAlpha(120), IsAntialias = true });
                }
                // length badge
                string len = Planner.Length(lengths[i]);
                var lenFont = FontFor(Body, 12, len);
                float lw = lenFont.MeasureText(len) + 12;
                using var badge = new SKPaint { Color = new SKColor(0, 0, 0, 170), IsAntialias = true };
                c.DrawRoundRect(new SKRect(thumbRect.Right - lw - 6, thumbRect.Bottom - 24, thumbRect.Right - 6, thumbRect.Bottom - 6), 6, 6, badge);
                c.DrawText(len, thumbRect.Right - lw, thumbRect.Bottom - 11, SKTextAlign.Left, lenFont, white);
                c.Restore();

                var nameFont = FontFor(Display, 17, names[i]);
                c.DrawText(Fit(names[i], nameFont, r.Width - 16), r.Left + 8, r.Bottom - 10, SKTextAlign.Left, nameFont, white);
            }

            foreach (var b in page.Buttons.Where(b => b.Kind is ButtonKind.PreviousPage or ButtonKind.NextPage))
            {
                var r = b.Box;
                c.DrawRoundRect(new SKRect(r.Left, r.Top, r.Right, r.Bottom), 12, 12, cardPaint);
                using var arrow = new SKPaint { Color = Sky, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 4, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
                float cx = r.MidX, cy = r.MidY, d = b.Kind == ButtonKind.NextPage ? 1 : -1;
                using var path = new SKPath();
                path.MoveTo(cx - 5 * d, cy - 11);
                path.LineTo(cx + 6 * d, cy);
                path.LineTo(cx - 5 * d, cy + 11);
                c.DrawPath(path, arrow);
            }
        }

        // Squeeze to 720×480: a 16:9 DVD frame has wide pixels.
        using var dvd = design.Resize(new SKImageInfo(720, 480), new SKSamplingOptions(SKCubicResampler.Mitchell));
        Save(dvd, pngPath);
    }

    static void DrawPlay(SKCanvas c, float cx, float cy, float r, SKPaint paint)
    {
        using var p = new SKPath();
        p.MoveTo(cx - r * 0.6f, cy - r);
        p.LineTo(cx + r, cy);
        p.LineTo(cx - r * 0.6f, cy + r);
        p.Close();
        c.DrawPath(p, paint);
    }

    /// <summary>
    /// A highlight image for spumux: 720×480, transparent, with a solid outline round each button in one colour and
    /// no antialiasing (a DVD subpicture has 4 colours at most).
    /// </summary>
    public static void Highlight(MenuPage page, SKColor color, bool letterbox, string pngPath)
    {
        using var bmp = new SKBitmap(new SKImageInfo(720, 480, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bmp.Erase(SKColors.Transparent);
        using (var c = new SKCanvas(bmp))
        {
            using var paint = new SKPaint { Color = color, IsAntialias = false, Style = SKPaintStyle.Fill };
            foreach (var b in page.Buttons)
            {
                var r = MenuLayout.ToDvd(Grow(b.Box, 5), letterbox);
                int t = letterbox ? 2 : 4; // the outline's thickness
                c.DrawRect(new SKRect(r.Left, r.Top, r.Right, r.Top + t), paint);
                c.DrawRect(new SKRect(r.Left, r.Bottom - t, r.Right, r.Bottom), paint);
                c.DrawRect(new SKRect(r.Left, r.Top, r.Left + 3, r.Bottom), paint);
                c.DrawRect(new SKRect(r.Right - 3, r.Top, r.Right, r.Bottom), paint);
            }
        }
        Save(bmp, pngPath);
    }

    static SKRectI Grow(SKRectI r, int by) => new(r.Left - by, r.Top - by, r.Right + by, r.Bottom + by);

    static void Save(SKBitmap bmp, string path)
    {
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }

    /// <summary>The spumux description of a page's buttons and their highlight images.</summary>
    public static string SpumuxXml(MenuPage page, string highlightPng, string selectPng, bool letterbox)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<subpictures format=\"NTSC\">");
        sb.AppendLine("  <stream>");
        sb.AppendLine($"    <spu start=\"00:00:00.00\" force=\"yes\" transparent=\"000000\" highlight=\"{Esc(highlightPng)}\" select=\"{Esc(selectPng)}\">");
        foreach (var b in page.Buttons)
        {
            var r = MenuLayout.ToDvd(Grow(b.Box, 5), letterbox);
            sb.Append(CultureInfo.InvariantCulture, $"      <button name=\"{b.Name}\" x0=\"{r.Left}\" y0=\"{r.Top}\" x1=\"{r.Right}\" y1=\"{r.Bottom}\"");
            if (page.Neighbours.TryGetValue(b.Name, out var n))
            {
                if (n.Up is not null) sb.Append($" up=\"{n.Up}\"");
                if (n.Down is not null) sb.Append($" down=\"{n.Down}\"");
                if (n.Left is not null) sb.Append($" left=\"{n.Left}\"");
                if (n.Right is not null) sb.Append($" right=\"{n.Right}\"");
            }
            sb.AppendLine("/>");
        }
        sb.AppendLine("    </spu>");
        sb.AppendLine("  </stream>");
        sb.AppendLine("</subpictures>");
        return sb.ToString();
    }

    internal static string Esc(string s) => System.Security.SecurityElement.Escape(s) ?? s;

    public static readonly SKColor HighlightColor = Sun, SelectColor = SKColors.White;
}
