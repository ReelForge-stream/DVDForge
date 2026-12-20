using System.Buffers.Binary;
using System.Text;

namespace DVDForge.Core;

/// <summary>
/// Writes a DVD-Video disc image (.iso): a UDF 1.02 file system with an ISO 9660 bridge, both pointing at the same
/// file data, laid out the way DVD players need it:
///   VIDEO_TS.IFO, VIDEO_TS.VOB, VIDEO_TS.BUP, then for each title set VTS_nn_0.IFO, VTS_nn_0.VOB, VTS_nn_1.VOB…,
///   VTS_nn_0.BUP, back to back. Players find title sets by sector number from VIDEO_TS.IFO, so the order matters,
///   and a general-purpose image builder (alphabetical: .BUP before .IFO) gets it wrong.
/// </summary>
public static class DvdImage
{
    const int S = 2048;

    sealed class Node
    {
        public required string Name;            // as on the disc, upper case
        public string? Source;                  // a file's path on disk
        public long Size;
        public bool IsDir => Source is null;
        public List<Node> Children { get; } = [];
        public Node? Parent;
        public long DataSector;                 // absolute sector of the data (file) or ISO directory record (dir)
        public long FeLbn;                      // UDF File Entry, as a block in the partition
        public long FidLbn;                     // UDF directory's FIDs (dirs)
        public int FidSectors;
        public int IsoDirNumber;                // path table number (dirs)
        public ulong UniqueId;
    }

    /// <summary>Writes the image of <paramref name="discFolder"/> (holding VIDEO_TS, and AUDIO_TS if there).</summary>
    public static void Write(string discFolder, string isoPath, string volumeName, IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        string videoTs = Path.Combine(discFolder, "VIDEO_TS");
        if (!File.Exists(Path.Combine(videoTs, "VIDEO_TS.IFO")))
            throw new FileNotFoundException("There's no VIDEO_TS\\VIDEO_TS.IFO to put on the disc.");

        var root = new Node { Name = "" };
        var vts = new Node { Name = "VIDEO_TS", Parent = root };
        var ats = new Node { Name = "AUDIO_TS", Parent = root };
        root.Children.AddRange([ats, vts]); // ISO 9660 lists names in order
        foreach (var f in DvdOrder(Directory.GetFiles(videoTs)))
            vts.Children.Add(new Node { Name = Path.GetFileName(f).ToUpperInvariant(), Source = f, Size = new FileInfo(f).Length, Parent = vts });
        foreach (var f in vts.Children)
            if (f.Size > 0xFFFF_FFFFL - S)
                throw new InvalidOperationException($"{f.Name} is too big for a DVD file (over 4 GB).");

        var dirs = new[] { root, ats, vts };
        var files = vts.Children;

        // ---------- layout ----------
        const long IsoPvd = 16, IsoTerm = 17, Bea = 18, Nsr = 19, Tea = 20;
        const long MainVds = 32, ReserveVds = 48, Lvid = 64, Anchor = 256;
        const long PartStart = 257;
        long next = PartStart;
        long Take(long n) { long at = next; next += n; return at; }

        long fsd = Take(1) - PartStart;   // File Set Descriptor at block 0 of the partition
        Take(1);                          // its terminator
        ulong uid = 16;
        root.UniqueId = 0;
        foreach (var d in dirs)
        {
            d.FeLbn = Take(1) - PartStart;
            d.FidSectors = (int)Math.Max(1, Ceil(FidBytes(d), S));
            d.FidLbn = Take(d.FidSectors) - PartStart;
            if (d != root) d.UniqueId = uid++;
        }
        foreach (var f in files) { f.FeLbn = Take(1) - PartStart; f.UniqueId = uid++; }

        // ISO 9660 path tables and directories (outside nothing: plain sectors in the partition's range are fine)
        long pathL = Take(1), pathM = Take(1);
        foreach (var d in dirs) d.DataSector = Take(1);
        root.IsoDirNumber = 1; ats.IsoDirNumber = 2; vts.IsoDirNumber = 3;

        // File data, in DVD order, back to back (title-set starts checked against VIDEO_TS.IFO)
        var expected = TitleSetStarts(files);
        long vmgStart = 0;
        foreach (var f in files)
        {
            if (f.Name == "VIDEO_TS.IFO") vmgStart = next;
            var m = System.Text.RegularExpressions.Regex.Match(f.Name, @"^VTS_(\d\d)_0\.IFO$");
            if (m.Success && expected.TryGetValue(int.Parse(m.Groups[1].Value), out var rel))
            {
                long want = vmgStart + rel;
                if (want < next) throw new InvalidOperationException($"{f.Name} can't start where VIDEO_TS.IFO says (sector {want}).");
                next = want; // pad up to it
            }
            f.DataSector = Take(Ceil(f.Size, S));
        }
        long partEnd = next;
        long partLength = partEnd - PartStart;
        long lastAnchor = Take(1);
        long total = next;

        // ---------- write ----------
        var now = DateTime.UtcNow;
        string vol = IsoName(volumeName, 32);
        using var fs = new FileStream(isoPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        fs.SetLength(total * S);
        void Put(long sector, byte[] data) { fs.Position = sector * S; fs.Write(data); }

        // UDF Volume Recognition Sequence
        Put(Bea, Vrs("BEA01"));
        Put(Nsr, Vrs("NSR02"));
        Put(Tea, Vrs("TEA01"));

        // UDF Volume Descriptor Sequence (main and reserve copies)
        foreach (long at in new[] { MainVds, ReserveVds })
        {
            Put(at + 0, Pvd(at + 0, vol, now));
            Put(at + 1, Iuvd(at + 1, vol));
            Put(at + 2, Pd(at + 2, PartStart, partLength));
            Put(at + 3, Lvd(at + 3, vol, fsd, Lvid));
            Put(at + 4, Usd(at + 4));
            Put(at + 5, Td(at + 5));
        }
        Put(Lvid, LogicalVolumeIntegrity(Lvid, now, partLength, uid, files.Count, dirs.Length));
        Put(Lvid + 1, Td(Lvid + 1));
        Put(Anchor, Avdp(Anchor, MainVds, ReserveVds));
        Put(lastAnchor, Avdp(lastAnchor, MainVds, ReserveVds));

        // UDF file set, directories and files
        Put(PartStart + fsd, Fsd(fsd, vol, root.FeLbn, now));
        Put(PartStart + fsd + 1, Td(fsd + 1));
        foreach (var d in dirs)
        {
            var fids = Fids(d);
            Put(PartStart + d.FeLbn, FileEntry(d.FeLbn, true, fids.Length, [(d.FidLbn, fids.Length)], d.UniqueId,
                links: 1 + d.Children.Count(c => c.IsDir), now));
            Put(PartStart + d.FidLbn, Pad(fids, d.FidSectors * S));
        }
        foreach (var f in files)
        {
            // short_ad extents hold under 1 GB each; split bigger files
            var extents = new List<(long Lbn, long Len)>();
            long remain = f.Size, lbn = f.DataSector - PartStart;
            const long MaxExtent = 0x3FFF_F800; // a multiple of the sector size under 2^30
            do
            {
                long len = Math.Min(remain, MaxExtent);
                extents.Add((lbn, len));
                lbn += Ceil(len, S);
                remain -= len;
            } while (remain > 0);
            Put(PartStart + f.FeLbn, FileEntry(f.FeLbn, false, f.Size, extents, f.UniqueId, links: 1, now));
        }

        // ISO 9660
        Put(IsoPvd, IsoPrimary(vol, total, root, pathL, pathM, PathTable(dirs, littleEndian: true).Length, now));
        Put(IsoTerm, IsoTerminator());
        Put(pathL, Pad(PathTable(dirs, true), S));
        Put(pathM, Pad(PathTable(dirs, false), S));
        foreach (var d in dirs) Put(d.DataSector, Pad(IsoDirectory(d, now), S));

        // The files themselves
        long written = 0, all = Math.Max(1, files.Sum(f => f.Size));
        var buffer = new byte[1 << 20];
        foreach (var f in files)
        {
            fs.Position = f.DataSector * S;
            using var src = File.OpenRead(f.Source!);
            int n;
            while ((n = src.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                fs.Write(buffer, 0, n);
                written += n;
                progress?.Report((double)written / all);
            }
        }
        fs.Flush(true);
    }

    /// <summary>VIDEO_TS first (IFO, VOB, BUP), then each title set: IFO, menu VOB, title VOBs, BUP.</summary>
    internal static IEnumerable<string> DvdOrder(IEnumerable<string> paths)
    {
        static (int Set, int Part) Key(string name)
        {
            name = name.ToUpperInvariant();
            if (name.StartsWith("VIDEO_TS.", StringComparison.Ordinal))
                return (0, name.EndsWith(".IFO") ? 0 : name.EndsWith(".VOB") ? 1 : 2);
            var m = System.Text.RegularExpressions.Regex.Match(name, @"^VTS_(\d\d)_(\d)\.(IFO|VOB|BUP)$");
            if (!m.Success) return (100, 0);
            int set = int.Parse(m.Groups[1].Value), n = int.Parse(m.Groups[2].Value);
            return (set, m.Groups[3].Value switch { "IFO" => 0, "BUP" => 99, _ => 1 + n });
        }
        return paths.OrderBy(p => Key(Path.GetFileName(p))).ThenBy(p => p, StringComparer.Ordinal);
    }

    /// <summary>Where VIDEO_TS.IFO says each title set starts, in sectors from the start of VIDEO_TS.IFO.</summary>
    static Dictionary<int, long> TitleSetStarts(List<Node> files)
    {
        var result = new Dictionary<int, long>();
        var ifo = files.FirstOrDefault(f => f.Name == "VIDEO_TS.IFO");
        if (ifo?.Source is null) return result;
        byte[] b = File.ReadAllBytes(ifo.Source);
        if (b.Length < 0xC8 || Encoding.ASCII.GetString(b, 0, 12) != "DVDVIDEO-VMG") return result;
        long tt = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(0xC4)) * (long)S; // TT_SRPT
        if (tt == 0 || tt + 8 > b.Length) return result;
        int titles = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan((int)tt));
        for (int i = 0; i < titles; i++)
        {
            int e = (int)tt + 8 + i * 12;
            if (e + 12 > b.Length) break;
            int set = b[e + 6];
            long start = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(e + 8));
            result.TryAdd(set, start);
        }
        return result;
    }

    static long Ceil(long a, long b) => (a + b - 1) / b;

    static byte[] Pad(byte[] data, int size)
    {
        var r = new byte[Math.Max(size, (int)Ceil(data.Length, S) * S)];
        data.CopyTo(r, 0);
        return r;
    }

    // ================= UDF =================

    static void U16(byte[] b, int o, int v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), (ushort)v);
    static void U32(byte[] b, int o, long v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), (uint)v);
    static void U64(byte[] b, int o, long v) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o), (ulong)v);

    /// <summary>Fills in a descriptor tag: id, version 2, CRC over the rest, checksum, location.</summary>
    static void Tag(byte[] b, int offset, int id, long location, int length)
    {
        U16(b, offset + 0, id);
        U16(b, offset + 2, 2);
        U16(b, offset + 6, 0);                       // serial
        int crcLen = length - 16;
        U16(b, offset + 8, Crc(b.AsSpan(offset + 16, crcLen)));
        U16(b, offset + 10, crcLen);
        U32(b, offset + 12, location);
        int sum = 0;
        for (int i = 0; i < 16; i++) if (i != 4) sum += b[offset + i];
        b[offset + 4] = (byte)sum;
    }

    /// <summary>CRC-ITU-T (CCITT, x^16 + x^12 + x^5 + 1), as UDF uses.</summary>
    internal static int Crc(ReadOnlySpan<byte> data)
    {
        int crc = 0;
        foreach (byte x in data)
        {
            crc ^= x << 8;
            for (int i = 0; i < 8; i++)
                crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x1021) & 0xFFFF : (crc << 1) & 0xFFFF;
        }
        return crc;
    }

    static void CharSpec(byte[] b, int o)
    {
        b[o] = 0; // CS0
        Encoding.ASCII.GetBytes("OSTA Compressed Unicode").CopyTo(b, o + 1);
    }

    /// <summary>A dstring: 8-bit compressed Unicode, the length in the last byte.</summary>
    static void DString(byte[] b, int o, int size, string s)
    {
        var chars = Latin(s, size - 2);
        if (chars.Length == 0) return;
        b[o] = 8;
        chars.CopyTo(b, o + 1);
        b[o + size - 1] = (byte)(chars.Length + 1);
    }

    static byte[] Latin(string s, int max)
    {
        var bytes = s.Select(c => c < 256 ? (byte)c : (byte)'_').ToArray();
        return bytes.Length > max ? bytes[..max] : bytes;
    }

    static void RegId(byte[] b, int o, string id, byte[]? suffix = null)
    {
        Encoding.ASCII.GetBytes(id).CopyTo(b, o + 1);
        suffix?.CopyTo(b, o + 24);
    }

    static readonly byte[] UdfSuffix = [0x02, 0x01, 0, 0, 0, 0, 0, 0];   // UDF 1.02
    static readonly byte[] DomainSuffix = [0x02, 0x01, 0x03, 0, 0, 0, 0, 0]; // 1.02, hard + soft write-protect
    const string Impl = "*DVDForge";

    static void Time(byte[] b, int o, DateTime t)
    {
        U16(b, o, 0x1000); // type 1 (local time), offset 0 = UTC
        U16(b, o + 2, t.Year);
        b[o + 4] = (byte)t.Month;
        b[o + 5] = (byte)t.Day;
        b[o + 6] = (byte)t.Hour;
        b[o + 7] = (byte)t.Minute;
        b[o + 8] = (byte)t.Second;
    }

    static void LongAd(byte[] b, int o, long length, long lbn)
    {
        U32(b, o, length);
        U32(b, o + 4, lbn);
        U16(b, o + 8, 0); // partition reference 0
    }

    static byte[] Vrs(string id)
    {
        var b = new byte[S];
        b[0] = 0;
        Encoding.ASCII.GetBytes(id).CopyTo(b, 1);
        b[6] = 1;
        return b;
    }

    static byte[] Avdp(long at, long main, long reserve)
    {
        var b = new byte[S];
        U32(b, 16, 16 * S); U32(b, 20, main);
        U32(b, 24, 16 * S); U32(b, 28, reserve);
        Tag(b, 0, 2, at, 512);
        return b;
    }

    static byte[] Pvd(long at, string vol, DateTime now)
    {
        var b = new byte[S];
        U32(b, 16, 0);              // VDS number
        U32(b, 20, 0);              // PVD number
        DString(b, 24, 32, vol);
        U16(b, 56, 1); U16(b, 58, 1);   // volume 1 of 1
        U16(b, 60, 2); U16(b, 62, 2);   // interchange level
        U32(b, 64, 1); U32(b, 68, 1);   // character set lists
        DString(b, 72, 128, $"{now:yyyyMMddHHmmss} {vol}"); // volume set id: unique-ish first 16 chars
        CharSpec(b, 200);
        CharSpec(b, 264);
        RegId(b, 344, Impl);            // application
        Time(b, 376, now);
        RegId(b, 388, Impl, UdfSuffix);
        Tag(b, 0, 1, at, 512);
        return b;
    }

    static byte[] Iuvd(long at, string vol)
    {
        var b = new byte[S];
        U32(b, 16, 1);
        RegId(b, 20, "*UDF LV Info", UdfSuffix);
        CharSpec(b, 52);
        DString(b, 116, 128, vol);
        RegId(b, 352, Impl, UdfSuffix);
        Tag(b, 0, 4, at, 512);
        return b;
    }

    static byte[] Pd(long at, long start, long length)
    {
        var b = new byte[S];
        U32(b, 16, 2);
        U16(b, 20, 1);                  // allocated
        U16(b, 22, 0);                  // partition number
        RegId(b, 24, "+NSR02");
        U32(b, 184, 1);                 // read only
        U32(b, 188, start);
        U32(b, 192, length);
        RegId(b, 196, Impl, UdfSuffix);
        Tag(b, 0, 5, at, 512);
        return b;
    }

    static byte[] Lvd(long at, string vol, long fsd, long lvid)
    {
        var b = new byte[S];
        U32(b, 16, 3);
        CharSpec(b, 20);
        DString(b, 84, 128, vol);
        U32(b, 212, S);
        RegId(b, 216, "*OSTA UDF Compliant", DomainSuffix);
        LongAd(b, 248, S, fsd);         // the file set
        U32(b, 264, 6);                 // map table length
        U32(b, 268, 1);                 // one partition map
        RegId(b, 272, Impl, UdfSuffix);
        U32(b, 432, 2 * S); U32(b, 436, lvid); // integrity sequence
        b[440] = 1; b[441] = 6; U16(b, 442, 1); U16(b, 444, 0); // type 1 map: volume 1, partition 0
        Tag(b, 0, 6, at, 446);
        return b;
    }

    static byte[] Usd(long at)
    {
        var b = new byte[S];
        U32(b, 16, 4);
        U32(b, 20, 0);
        Tag(b, 0, 7, at, 24);
        return b;
    }

    static byte[] Td(long at)
    {
        var b = new byte[S];
        Tag(b, 0, 8, at, 512);
        return b;
    }

    static byte[] LogicalVolumeIntegrity(long at, DateTime now, long partLength, ulong nextUid, int files, int dirs)
    {
        var b = new byte[S];
        Time(b, 16, now);
        U32(b, 28, 1);                  // closed
        U64(b, 40, (long)nextUid);      // logical volume contents use: next unique id
        U32(b, 72, 1);                  // partitions
        U32(b, 76, 46);                 // implementation use length
        U32(b, 80, 0);                  // free space
        U32(b, 84, partLength);         // size
        RegId(b, 88, Impl, UdfSuffix);
        U32(b, 120, files);
        U32(b, 124, dirs);
        U16(b, 128, 0x102); U16(b, 130, 0x102); U16(b, 132, 0x102);
        Tag(b, 0, 9, at, 134);
        return b;
    }

    static byte[] Fsd(long at, string vol, long rootFe, DateTime now)
    {
        var b = new byte[S];
        Time(b, 16, now);
        U16(b, 28, 3); U16(b, 30, 3);
        U32(b, 32, 1); U32(b, 36, 1);
        U32(b, 40, 0); U32(b, 44, 0);
        CharSpec(b, 48);
        DString(b, 112, 128, vol);
        CharSpec(b, 240);
        DString(b, 304, 32, vol);
        LongAd(b, 400, S, rootFe);      // root directory
        RegId(b, 416, "*OSTA UDF Compliant", DomainSuffix);
        Tag(b, 0, 256, at, 512);
        return b;
    }

    static byte[] FileEntry(long at, bool dir, long length, IReadOnlyList<(long Lbn, long Len)> extents, ulong uid, int links, DateTime now)
    {
        var b = new byte[S];
        // ICB tag
        U16(b, 20, 4);                  // strategy 4
        U16(b, 24, 1);                  // max entries
        b[27] = (byte)(dir ? 4 : 5);
        U16(b, 34, 0);                  // short allocation descriptors
        U32(b, 36, uint.MaxValue);      // uid: not specified
        U32(b, 40, uint.MaxValue);      // gid
        U32(b, 44, dir ? 0x14A5 : 0x1084); // read (and list) for everyone
        U16(b, 48, links);
        U64(b, 56, length);
        U64(b, 64, extents.Sum(e => Ceil(e.Len, S)));
        Time(b, 72, now); Time(b, 84, now); Time(b, 96, now);
        U32(b, 108, 1);                 // checkpoint
        RegId(b, 128, Impl, UdfSuffix);
        U64(b, 160, (long)uid);
        U32(b, 168, 0);                 // extended attributes
        U32(b, 172, extents.Count * 8);
        int o = 176;
        foreach (var (lbn, len) in extents)
        {
            U32(b, o, len);             // type 0: recorded and allocated
            U32(b, o + 4, lbn);
            o += 8;
        }
        Tag(b, 0, 261, at, o);
        return b;
    }

    static int FidSize(int nameLen) => (38 + nameLen + 3) & ~3;

    static long FidBytes(Node d) => FidSize(0) + d.Children.Sum(c => FidSize(c.Name.Length + 1));

    /// <summary>A directory's File Identifier Descriptors: its parent, then each entry.</summary>
    static byte[] Fids(Node d)
    {
        var parent = d.Parent ?? d;
        var list = new List<byte[]> { Fid(d.FidLbn, 0, parent.FeLbn, "", isDir: true, isParent: true) };
        long offset = list[0].Length;
        foreach (var c in d.Children)
        {
            long lbn = d.FidLbn + offset / S;
            var fid = Fid(lbn, offset, c.FeLbn, c.Name, c.IsDir, false);
            list.Add(fid);
            offset += fid.Length;
        }
        return list.SelectMany(x => x).ToArray();
    }

    static byte[] Fid(long lbn, long offsetInDir, long icb, string name, bool isDir, bool isParent)
    {
        int l = name.Length == 0 ? 0 : name.Length + 1;
        var b = new byte[FidSize(l)];
        U16(b, 16, 1);
        b[18] = (byte)((isDir ? 2 : 0) | (isParent ? 8 : 0));
        b[19] = (byte)l;
        LongAd(b, 20, S, icb);
        U16(b, 36, 0);
        if (l > 0)
        {
            b[38] = 8;
            Latin(name, 254).CopyTo(b, 39);
        }
        Tag(b, 0, 257, lbn, b.Length);
        return b;
    }

    // ================= ISO 9660 =================

    static void Both16(byte[] b, int o, int v)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), (ushort)v);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(o + 2), (ushort)v);
    }

    static void Both32(byte[] b, int o, long v)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), (uint)v);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o + 4), (uint)v);
    }

    static void Text(byte[] b, int o, int size, string s)
    {
        for (int i = 0; i < size; i++) b[o + i] = (byte)' ';
        Encoding.ASCII.GetBytes(s.Length > size ? s[..size] : s).CopyTo(b, o);
    }

    /// <summary>A volume name in ISO 9660's d-characters: A–Z, 0–9 and _.</summary>
    internal static string IsoName(string s, int max)
    {
        var sb = new StringBuilder();
        foreach (char c in s.ToUpperInvariant())
            sb.Append(c is >= 'A' and <= 'Z' or >= '0' and <= '9' ? c : '_');
        string r = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), "_+", "_").Trim('_');
        if (r.Length == 0) r = "DVD";
        return r.Length > max ? r[..max] : r;
    }

    static byte[] DirRecord(string id, long sector, long size, bool dir, DateTime now)
    {
        byte[] name = id switch
        {
            "\0" => [0],
            "\u0001" => [1],
            _ => Encoding.ASCII.GetBytes(dir ? id : id + ";1"),
        };
        int len = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0);
        var b = new byte[len];
        b[0] = (byte)len;
        Both32(b, 2, sector);
        Both32(b, 10, size);
        b[18] = (byte)(now.Year - 1900); b[19] = (byte)now.Month; b[20] = (byte)now.Day;
        b[21] = (byte)now.Hour; b[22] = (byte)now.Minute; b[23] = (byte)now.Second; b[24] = 0;
        b[25] = (byte)(dir ? 2 : 0);
        Both16(b, 28, 1);
        b[32] = (byte)name.Length;
        name.CopyTo(b, 33);
        return b;
    }

    static byte[] IsoDirectory(Node d, DateTime now)
    {
        var parent = d.Parent ?? d;
        var parts = new List<byte[]>
        {
            DirRecord("\0", d.DataSector, S, true, now),
            DirRecord("\u0001", parent.DataSector, S, true, now),
        };
        foreach (var c in d.Children.OrderBy(c => c.Name, StringComparer.Ordinal))
            parts.Add(c.IsDir ? DirRecord(c.Name, c.DataSector, S, true, now) : DirRecord(c.Name, c.DataSector, c.Size, false, now));
        var all = parts.SelectMany(x => x).ToArray();
        if (all.Length > S) throw new InvalidOperationException("Too many files in one folder for the disc image.");
        return all;
    }

    static byte[] PathTable(Node[] dirs, bool littleEndian)
    {
        var ms = new MemoryStream();
        foreach (var d in dirs)
        {
            byte[] name = d.Name.Length == 0 ? [0] : Encoding.ASCII.GetBytes(d.Name);
            var e = new byte[8 + name.Length + (name.Length % 2)];
            e[0] = (byte)name.Length;
            if (littleEndian)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(2), (uint)d.DataSector);
                BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(6), (ushort)(d.Parent?.IsoDirNumber ?? 1));
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(e.AsSpan(2), (uint)d.DataSector);
                BinaryPrimitives.WriteUInt16BigEndian(e.AsSpan(6), (ushort)(d.Parent?.IsoDirNumber ?? 1));
            }
            name.CopyTo(e, 8);
            ms.Write(e);
        }
        return ms.ToArray();
    }

    static byte[] IsoPrimary(string vol, long total, Node root, long pathL, long pathM, int pathSize, DateTime now)
    {
        var b = new byte[S];
        b[0] = 1;
        Encoding.ASCII.GetBytes("CD001").CopyTo(b, 1);
        b[6] = 1;
        Text(b, 8, 32, "");
        Text(b, 40, 32, vol);
        Both32(b, 80, total);
        Both16(b, 120, 1);
        Both16(b, 124, 1);
        Both16(b, 128, S);
        Both32(b, 132, pathSize);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(140), (uint)pathL);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(148), (uint)pathM);
        DirRecord("\0", root.DataSector, S, true, now).CopyTo(b, 156);
        Text(b, 190, 128, "");
        Text(b, 318, 128, "");
        Text(b, 446, 128, "");
        Text(b, 574, 128, "DVDFORGE");
        Text(b, 702, 37, ""); Text(b, 739, 37, ""); Text(b, 776, 37, "");
        string date = now.ToString("yyyyMMddHHmmss00");
        Encoding.ASCII.GetBytes(date).CopyTo(b, 813); b[829] = 0;
        Encoding.ASCII.GetBytes(date).CopyTo(b, 830); b[846] = 0;
        Encoding.ASCII.GetBytes("0000000000000000").CopyTo(b, 847); b[863] = 0;
        Encoding.ASCII.GetBytes("0000000000000000").CopyTo(b, 864); b[880] = 0;
        b[881] = 1;
        return b;
    }

    static byte[] IsoTerminator()
    {
        var b = new byte[S];
        b[0] = 255;
        Encoding.ASCII.GetBytes("CD001").CopyTo(b, 1);
        b[6] = 1;
        return b;
    }
}
