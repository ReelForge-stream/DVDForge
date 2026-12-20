using System.Text;

namespace DVDForge.Core;

/// <summary>The dvdauthor description of the whole disc: menus in the VMG, every title in one 16:9 title set.</summary>
public static class Authoring
{
    /// <summary>
    /// Builds dvdauthor's XML.
    ///   - The disc starts on menu page 1.
    ///   - A title button plays that title (g0 = 0) and comes back to its page.
    ///   - Play all (g0 = 1) runs the titles back to back, then returns to page 1.
    ///   - Menus carry two highlight streams: widescreen TVs use stream 0, 4:3 TVs (letterboxed) stream 1.
    /// </summary>
    public static string Xml(string dest, IReadOnlyList<MenuPage> pages, IReadOnlyList<string> menuFiles,
        IReadOnlyList<string> titleFiles, IReadOnlyList<TimeSpan> lengths, bool[] surround)
    {
        string E(string s) => MenuRenderer.Esc(s);
        var sb = new StringBuilder();
        sb.AppendLine($"<dvdauthor dest=\"{E(dest)}\">");
        sb.AppendLine("  <vmgm>");
        sb.AppendLine("    <fpc>g0 = 0; jump vmgm menu 1;</fpc>");
        sb.AppendLine("    <menus>");
        sb.AppendLine("      <video format=\"ntsc\" aspect=\"16:9\" widescreen=\"nopanscan\"/>");
        sb.AppendLine("      <audio format=\"ac3\" channels=\"2\"/>");
        sb.AppendLine("      <subpicture lang=\"en\">");
        sb.AppendLine("        <stream id=\"0\" mode=\"widescreen\"/>");
        sb.AppendLine("        <stream id=\"1\" mode=\"letterbox\"/>");
        sb.AppendLine("      </subpicture>");
        for (int p = 0; p < pages.Count; p++)
        {
            var page = pages[p];
            sb.AppendLine(p == 0 ? "      <pgc entry=\"title\">" : "      <pgc>");
            sb.AppendLine($"        <vob file=\"{E(menuFiles[p])}\" pause=\"inf\"/>");
            foreach (var b in page.Buttons)
            {
                string cmd = b.Kind switch
                {
                    ButtonKind.PlayAll => "g0 = 1; jump title 1;",
                    ButtonKind.Title => $"g0 = 0; jump title {b.Title};",
                    ButtonKind.PreviousPage => $"jump vmgm menu {page.Number - 1};",
                    _ => $"jump vmgm menu {page.Number + 1};",
                };
                sb.AppendLine($"        <button name=\"{b.Name}\">{cmd}</button>");
            }
            sb.AppendLine("      </pgc>");
        }
        sb.AppendLine("    </menus>");
        sb.AppendLine("  </vmgm>");

        sb.AppendLine("  <titleset>");
        sb.AppendLine("    <titles>");
        sb.AppendLine("      <video format=\"ntsc\" aspect=\"16:9\" widescreen=\"nopanscan\"/>");
        // One audio stream per title, described once for the set (Planner.SameSound keeps them alike).
        sb.AppendLine($"      <audio format=\"ac3\" channels=\"{(surround.Length > 0 && surround.All(s => s) ? 6 : 2)}\"/>");
        for (int t = 0; t < titleFiles.Count; t++)
        {
            int number = t + 1;
            int page = (number - 1) / MenuLayout.PerPage + 1;
            sb.AppendLine("      <pgc>");
            sb.AppendLine($"        <vob file=\"{E(titleFiles[t])}\" chapters=\"{Planner.Chapters(lengths[t])}\"/>");
            string post = number < titleFiles.Count
                ? $"if (g0 == 1) jump title {number + 1}; call vmgm menu {page};"
                : "g0 = 0; call vmgm menu 1;";
            if (number == titleFiles.Count && page != 1)
                post = $"if (g0 == 1) {{ g0 = 0; call vmgm menu 1; }} call vmgm menu {page};";
            sb.AppendLine($"        <post>{post}</post>");
            sb.AppendLine("      </pgc>");
        }
        sb.AppendLine("    </titles>");
        sb.AppendLine("  </titleset>");
        sb.AppendLine("</dvdauthor>");
        return sb.ToString();
    }
}
