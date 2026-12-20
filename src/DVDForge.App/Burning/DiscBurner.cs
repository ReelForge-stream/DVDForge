using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace DVDForge.App.Burning;

/// <summary>A disc drive that can write DVDs.</summary>
public sealed record Drive(string Id, string Label)
{
    public override string ToString() => Label;
}

/// <summary>What's in a drive right now.</summary>
public sealed record DiscState(bool Ready, bool DualLayer, long FreeBytes, string Message);

/// <summary>
/// Burns an ISO with Windows' own disc engine (IMAPI2), so no burning software is needed.
/// Every call runs on its own STA thread, as IMAPI2 expects. COM is reached by late binding, so nothing here
/// needs a generated interop assembly.
/// </summary>
public static class DiscBurner
{
    const int SectorBytes = 2048;

    // IMAPI_MEDIA_PHYSICAL_TYPE
    const int Unknown = 0, CdRom = 1, CdR = 2, CdRw = 3, DvdRom = 4, DvdRam = 5, DvdPlusR = 6, DvdPlusRw = 7, DvdPlusRDl = 8,
        DvdDashR = 9, DvdDashRw = 10, DvdDashRDl = 11, DvdPlusRwDl = 13;

    /// <summary>Drives that can write DVDs. Empty when there are none, or the disc engine isn't available.</summary>
    public static Task<IReadOnlyList<Drive>> DrivesAsync() => Sta<IReadOnlyList<Drive>>(() =>
    {
        var list = new List<Drive>();
        object master = Create("IMAPI2.MsftDiscMaster2");
        try
        {
            if (!(bool)Get(master, "IsSupportedEnvironment")) return list;
            int count = (int)Get(master, "Count");
            for (int i = 0; i < count; i++)
            {
                string id = (string)Get(master, "Item", i);
                object rec = Create("IMAPI2.MsftDiscRecorder2");
                try
                {
                    Call(rec, "InitializeDiscRecorder", id);
                    object fmt = Create("IMAPI2.MsftDiscFormat2Data");
                    try
                    {
                        if (!(bool)Call(fmt, "IsRecorderSupported", rec)) continue;
                    }
                    finally { Release(fmt); }
                    string vendor = ((string)Get(rec, "VendorId")).Trim(), product = ((string)Get(rec, "ProductId")).Trim();
                    string letter = "";
                    if (Get(rec, "VolumePathNames") is object[] { Length: > 0 } paths) letter = paths[0]?.ToString()?.TrimEnd('\\') ?? "";
                    list.Add(new Drive(id, $"{(letter.Length > 0 ? letter + "  " : "")}{vendor} {product}".Trim()));
                }
                catch (COMException) { /* a drive that won't answer isn't offered */ }
                finally { Release(rec); }
            }
            return list;
        }
        finally { Release(master); }
    });

    /// <summary>Checks the disc in a drive: is it a blank DVD we can write, and how big.</summary>
    public static Task<DiscState> CheckAsync(Drive drive) => Sta(() =>
    {
        object rec = Create("IMAPI2.MsftDiscRecorder2");
        object fmt = Create("IMAPI2.MsftDiscFormat2Data");
        try
        {
            Call(rec, "InitializeDiscRecorder", drive.Id);
            Set(fmt, "Recorder", rec);
            int type;
            try { type = (int)Get(fmt, "CurrentPhysicalMediaType"); }
            catch (COMException) { return new DiscState(false, false, 0, "No disc in the drive. Put in a blank DVD."); }
            switch (type)
            {
                case Unknown: return new DiscState(false, false, 0, "No disc in the drive. Put in a blank DVD.");
                case CdRom or CdR or CdRw: return new DiscState(false, false, 0, "That's a CD. Put in a blank DVD.");
                case DvdRom: return new DiscState(false, false, 0, "That DVD can't be written. Put in a blank DVD.");
                case DvdRam: return new DiscState(false, false, 0, "DVD-RAM discs don't play in DVD players. Use DVD-R or DVD+R.");
            }
            if (!(bool)Call(fmt, "IsCurrentMediaSupported", rec))
                return new DiscState(false, false, 0, "This drive can't write that disc.");
            if (!(bool)Get(fmt, "MediaHeuristicallyBlank"))
                return new DiscState(false, false, 0, type is DvdPlusRw or DvdDashRw or DvdPlusRwDl
                    ? "That disc isn't blank. Erase it in Windows first, or use a new disc."
                    : "That disc isn't blank. Put in a blank DVD.");
            long free = Convert.ToInt64(Get(fmt, "FreeSectorsOnMedia")) * SectorBytes;
            bool dl = type is DvdPlusRDl or DvdDashRDl or DvdPlusRwDl;
            return new DiscState(true, dl, free, $"Blank {(dl ? "dual-layer " : "")}DVD ready, {free / 1e9:0.0} GB.");
        }
        finally { Release(fmt); Release(rec); }
    });

    /// <summary>Burns <paramref name="isoPath"/> to the disc in <paramref name="drive"/> and closes the disc.</summary>
    /// <param name="progress">0..1 as it writes, with words for what it's doing.</param>
    public static Task BurnAsync(Drive drive, string isoPath, IProgress<(double Fraction, string Detail)>? progress, CancellationToken ct, bool eject = true) =>
        Sta(() =>
        {
            long isoBytes = new FileInfo(isoPath).Length;
            object rec = Create("IMAPI2.MsftDiscRecorder2");
            object fmt = Create("IMAPI2.MsftDiscFormat2Data");
            IStream? stream = null;
            Events? sink = null;
            try
            {
                Call(rec, "InitializeDiscRecorder", drive.Id);
                Set(fmt, "Recorder", rec);
                Set(fmt, "ClientName", "DVDForge");
                Set(fmt, "ForceMediaToBeClosed", true);
                long free = Convert.ToInt64(Get(fmt, "FreeSectorsOnMedia")) * SectorBytes;
                if (free > 0 && isoBytes > free)
                    throw new IOException($"The disc holds {free / 1e9:0.00} GB but this DVD is {isoBytes / 1e9:0.00} GB.");

                int hr = SHCreateStreamOnFileEx(isoPath, 0x00000000 /* STGM_READ */ | 0x00000020 /* STGM_SHARE_DENY_WRITE */, 0, false, null, out stream);
                Marshal.ThrowExceptionForHR(hr);

                sink = Events.TryConnect(fmt, progress, ct);
                progress?.Report((0, "Getting the drive ready"));
                try
                {
                    fmt.GetType().InvokeMember("Write", BindingFlags.InvokeMethod, null, fmt, [new UnknownWrapper(stream)]);
                }
                catch (TargetInvocationException e) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException("Burning was stopped.", e.InnerException, ct);
                }
                catch (TargetInvocationException e) when (e.InnerException is COMException c)
                {
                    throw new IOException(Explain(c), c);
                }
                ct.ThrowIfCancellationRequested();
                progress?.Report((1, "Done"));
                if (eject)
                {
                    try { Call(rec, "EjectMedia"); } catch (COMException) { /* some drives can't */ }
                }
            }
            finally
            {
                sink?.Dispose();
                if (stream != null) Marshal.ReleaseComObject(stream);
                Release(fmt);
                Release(rec);
            }
        });

    /// <summary>Plain words for the disc engine's common errors.</summary>
    static string Explain(COMException e) => (uint)e.HResult switch
    {
        0xC0AA0002 => "Burning was stopped.",
        0xC0AA0202 => "There's no disc in the drive.",
        0xC0AA0205 => "The disc is not blank.",
        0xC0AA0204 or 0xC0AA0206 => "This drive can't write that kind of disc.",
        0xC0AA0207 => "The disc is write-protected.",
        0xC0AA0210 => "Another program is using the drive. Close it and try again.",
        0xC0AA0402 => "The drive stopped responding while writing. The disc may be ruined; try a new one, or a slower brand.",
        0xC0AA0403 => "The drive lost the disc while writing. The disc may be ruined; try a new one.",
        0xC0AA0407 => "The disc is too small for this DVD.",
        _ => $"The drive reported a problem (0x{e.HResult:X8}): {e.Message}",
    };

    // ----- the burn's progress, from IMAPI2's DDiscFormat2DataEvents -----

    [ComImport, Guid("2735413C-7F64-5B0F-8F00-5D77AFBE261E"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    public interface IDiscFormat2DataEvents
    {
        [DispId(0x200)]
        void Update([In, MarshalAs(UnmanagedType.IDispatch)] object sender, [In, MarshalAs(UnmanagedType.IDispatch)] object progress);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    sealed class Events : IDiscFormat2DataEvents, IDisposable
    {
        readonly IProgress<(double, string)>? progress;
        readonly CancellationToken ct;
        IConnectionPoint? point;
        int cookie;

        Events(IProgress<(double, string)>? progress, CancellationToken ct) { this.progress = progress; this.ct = ct; }

        /// <summary>Listens for progress. If Windows won't connect us, burning still works, just without a moving bar.</summary>
        public static Events? TryConnect(object format, IProgress<(double, string)>? progress, CancellationToken ct)
        {
            try
            {
                var e = new Events(progress, ct);
                var container = (IConnectionPointContainer)format;
                var iid = typeof(IDiscFormat2DataEvents).GUID;
                container.FindConnectionPoint(ref iid, out var cp);
                if (cp is null) return null;
                cp.Advise(e, out e.cookie);
                e.point = cp;
                return e;
            }
            catch (Exception) { return null; }
        }

        public void Update(object sender, object args)
        {
            try
            {
                if (ct.IsCancellationRequested)
                {
                    try { Call(sender, "CancelWrite"); } catch (Exception) { }
                    return;
                }
                int action = Convert.ToInt32(Get(args, "CurrentAction"));
                long start = Convert.ToInt64(Get(args, "StartLba")), count = Convert.ToInt64(Get(args, "SectorCount"));
                long last = Convert.ToInt64(Get(args, "LastWrittenLba"));
                // IMAPI_FORMAT2_DATA_WRITE_ACTION
                (double f, string d) = action switch
                {
                    0 => (0.0, "Checking the disc"),
                    1 => (0.0, "Formatting the disc"),
                    2 => (0.0, "Getting the drive ready"),
                    3 => (0.0, "Getting up to speed"),
                    4 => (count > 0 ? Math.Clamp((double)(last - start) / count, 0, 1) : 0, "Writing"),
                    5 => (1.0, "Finishing the disc"),
                    6 => (1.0, "Done"),
                    _ => (0.0, "Working"),
                };
                if (action == 4)
                {
                    int left = Convert.ToInt32(Get(args, "RemainingTime"));
                    if (left > 0) d = $"Writing · about {(left >= 90 ? $"{(left + 30) / 60} min" : $"{left} s")} left";
                }
                progress?.Report((f, d));
            }
            catch (Exception) { /* progress is a nicety */ }
        }

        public void Dispose()
        {
            try { point?.Unadvise(cookie); } catch (Exception) { }
            if (point != null) Marshal.ReleaseComObject(point);
            point = null;
        }
    }

    // ----- plumbing -----

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = true)]
    static extern int SHCreateStreamOnFileEx(string file, uint mode, uint attributes, bool create, IStream? template, out IStream stream);

    static object Create(string progId)
    {
        var type = Type.GetTypeFromProgID(progId, throwOnError: false)
            ?? throw new PlatformNotSupportedException("Windows' disc burning service (IMAPI2) isn't available on this PC.");
        return Activator.CreateInstance(type)!;
    }

    static object Get(object o, string name, params object[] index) =>
        Unwrap(() => o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, index)!);

    static void Set(object o, string name, object value) =>
        Unwrap(() => o.GetType().InvokeMember(name, BindingFlags.SetProperty, null, o, [value]));

    static object Call(object o, string name, params object[] args) =>
        Unwrap(() => o.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, o, args)!);

    static T Unwrap<T>(Func<T> f)
    {
        try { return f(); }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    static void Unwrap(Action f) => Unwrap(() => { f(); return 0; });

    static void Release(object o)
    {
        try { if (Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); } catch (Exception) { }
    }

    /// <summary>Runs <paramref name="work"/> on a fresh STA thread, as IMAPI2 wants.</summary>
    static Task<T> Sta<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            try { done.SetResult(work()); }
            catch (Exception e) { done.SetException(e); }
        }) { IsBackground = true, Name = "DVDForge burner" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return done.Task;
    }

    static Task Sta(Action work) => Sta(() => { work(); return 0; });
}
