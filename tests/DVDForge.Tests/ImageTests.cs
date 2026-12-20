using System.Buffers.Binary;
using System.Text;
using DVDForge.Core;

namespace DVDForge.Tests;

public class ImageTests
{
    [Fact]
    public void Files_go_on_the_disc_in_DVD_order()
    {
        string[] names = ["VTS_01_0.BUP", "VTS_02_1.VOB", "VIDEO_TS.BUP", "VTS_01_2.VOB", "VIDEO_TS.IFO", "VTS_01_0.IFO",
            "VTS_01_1.VOB", "VIDEO_TS.VOB", "VTS_01_0.VOB", "VTS_02_0.IFO", "VTS_02_0.BUP"];
        Assert.Equal(
            ["VIDEO_TS.IFO", "VIDEO_TS.VOB", "VIDEO_TS.BUP", "VTS_01_0.IFO", "VTS_01_0.VOB", "VTS_01_1.VOB", "VTS_01_2.VOB",
             "VTS_01_0.BUP", "VTS_02_0.IFO", "VTS_02_1.VOB", "VTS_02_0.BUP"],
            DvdImage.DvdOrder(names).ToArray());
    }

    [Fact]
    public void Udf_crc_matches_the_standard_check_value()
    {
        // CRC-16/XMODEM (CCITT, init 0) of "123456789" is 0x31C3
        Assert.Equal(0x31C3, DvdImage.Crc(Encoding.ASCII.GetBytes("123456789")));
    }

    [Fact]
    public void Volume_names_use_only_letters_digits_and_underscores()
    {
        Assert.Equal("ROAD_TRIP_MOVIES_2026", DvdImage.IsoName("Road Trip Movies! (2026)", 32));
        Assert.Equal("DVD", DvdImage.IsoName("✨", 32));
        Assert.Equal(32, DvdImage.IsoName(new string('a', 50), 32).Length);
    }

    /// <summary>Reads an image's ISO 9660 side: each file in VIDEO_TS and the sector it starts at.</summary>
    internal static Dictionary<string, (long Sector, long Size)> IsoFiles(string iso)
    {
        using var fs = File.OpenRead(iso);
        byte[] Sector(long n) { var b = new byte[2048]; fs.Position = n * 2048; fs.ReadExactly(b); return b; }
        var pvd = Sector(16);
        Assert.Equal("CD001", Encoding.ASCII.GetString(pvd, 1, 5));
        long rootAt = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(156 + 2));
        IEnumerable<(string Name, long Sector, long Size)> Records(long at)
        {
            var d = Sector(at);
            for (int o = 0; o < 2048 && d[o] != 0; o += d[o])
            {
                int len = d[o + 32];
                yield return (Encoding.ASCII.GetString(d, o + 33, len), BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + 2)),
                    BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + 10)));
            }
        }
        var videoTs = Records(rootAt).First(r => r.Name == "VIDEO_TS");
        return Records(videoTs.Sector).Where(r => r.Name.EndsWith(";1")).ToDictionary(r => r.Name[..^2], r => (r.Sector, r.Size));
    }

    /// <summary>Every title set starts exactly where VIDEO_TS.IFO says, counted from VIDEO_TS.IFO.</summary>
    internal static void TitleSetsWhereTheMenuSays(string iso)
    {
        var files = IsoFiles(iso);
        using var fs = File.OpenRead(iso);
        long vmg = files["VIDEO_TS.IFO"].Sector;
        var ifo = new byte[files["VIDEO_TS.IFO"].Size];
        fs.Position = vmg * 2048;
        fs.ReadExactly(ifo);
        Assert.Equal("DVDVIDEO-VMG", Encoding.ASCII.GetString(ifo, 0, 12));
        long tt = BinaryPrimitives.ReadUInt32BigEndian(ifo.AsSpan(0xC4)) * 2048L;
        int titles = BinaryPrimitives.ReadUInt16BigEndian(ifo.AsSpan((int)tt));
        Assert.True(titles > 0);
        for (int i = 0; i < titles; i++)
        {
            int e = (int)tt + 8 + i * 12;
            int set = ifo[e + 6];
            long start = BinaryPrimitives.ReadUInt32BigEndian(ifo.AsSpan(e + 8));
            Assert.Equal(files[$"VTS_{set:00}_0.IFO"].Sector, vmg + start);
        }
        // and the files follow one another with no gaps, in DVD order
        var ordered = files.OrderBy(f => f.Value.Sector).Select(f => f.Key).ToList();
        Assert.Equal(DvdImage.DvdOrder(files.Keys).ToList(), ordered);
    }
}
